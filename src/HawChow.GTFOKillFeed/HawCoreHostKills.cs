using System;
using System.Collections.Generic;
using System.Reflection;

namespace HawChow.GTFOKillFeed;

// 1.2.55: runtime-only reflection bridge to HawCore's fixed host-kill contract.
// No compile-time reference to HawCore: an older HawCore (or none at all) simply leaves the
// subscription absent and KillFeed's original client estimation unchanged.
internal static class HawCoreHostKillsLink
{
    private const string PluginTypeName = "HawCore.HawCorePlugin";
    private static readonly Type CallbackType = typeof(Action<long, long, ushort, ulong, float, byte, bool, sbyte, bool>);
    private static readonly MethodInfo BridgeMethod = typeof(HawCoreHostKillsLink)
        .GetMethod("OnHostKill", BindingFlags.NonPublic | BindingFlags.Static);
    private static readonly RepeatedLogBudget StatusBudget = new RepeatedLogBudget();

    private static Func<object> _discover;
    private static Action<object> _callback;
    private static Action<string> _log;
    private static IDisposable _subscription;
    private static object _consumer;
    private static bool _captureActive;
    // Cached HawCore reflection members: event-time Refresh reads Current/Consumer/Active
    // through these instead of scanning every loaded assembly for each kill.
    private static Type _cachedPluginType;
    private static PropertyInfo _cachedCurrent, _cachedConsumer, _cachedActive;
    private static MethodInfo _cachedSubscribe;

    public static bool Attached => _subscription != null;
    public static bool CaptureActive => _captureActive;

    public static void Attach(Func<object> discover, Action<object> callback, Action<string> log)
    {
        Detach();
        _discover = discover;
        _callback = callback;
        _log = log;
        Refresh(true);
    }

    public static void Detach()
    {
        Unsubscribe();
        _consumer = null;
        _captureActive = false;
        _discover = null;
        _callback = null;
        _log = null;
        ClearCache();
    }

    private static void ClearCache()
    {
        _cachedPluginType = null;
        _cachedCurrent = _cachedConsumer = _cachedActive = null;
        _cachedSubscribe = null;
    }

    // Called on round/level state changes and plugin reloads. Re-subscribes only when the Consumer
    // instance changes, and refreshes HostKillCaptureActive so a host taking over or stepping down
    // switches between authoritative credit and the original estimation without a restart.
    public static void Refresh() => Refresh(false);

    // forceDiscover is used only on state changes (attach, level entry, reset). Event-time Refresh()
    // reads cached HawCore members, so a kill never scans all loaded assemblies.
    public static void Refresh(bool forceDiscover)
    {
        object consumer = null;
        bool fromCache = false;
        if (!forceDiscover && _cachedCurrent != null)
        {
            try
            {
                object current = _cachedCurrent.GetValue(null);
                if (current != null) consumer = _cachedConsumer?.GetValue(current);
                fromCache = _cachedActive != null && _cachedSubscribe != null;
            }
            catch (Exception error)
            {
                ClearCache();
                Note("host-kill-state-unreadable;" + error.GetType().Name);
            }
        }
        if (!fromCache || (consumer == null && _subscription != null))
        {
            // With no HawCore discovered and no subscription, state changes (Refresh(true)) drive discovery.
            if (!forceDiscover && _cachedPluginType == null && _subscription == null) return;
            try { consumer = _discover != null ? _discover() : null; }
            catch (Exception error)
            {
                Note("host-kill-probe-failed;" + error.GetType().Name);
                return;
            }
        }
        if (consumer == null)
        {
            if (_subscription != null)
            {
                Unsubscribe();
                _consumer = null;
                Note("host-kill-subscription-released;reason=consumer-gone");
            }
            _captureActive = false;
            return;
        }
        bool active;
        try
        {
            var activeProperty = fromCache ? _cachedActive : consumer.GetType().GetProperty("HostKillCaptureActive",
                BindingFlags.Public | BindingFlags.Instance);
            active = activeProperty != null && activeProperty.PropertyType == typeof(bool)
                && (bool)(activeProperty.GetValue(consumer) ?? false);
        }
        catch (Exception error)
        {
            Note("host-kill-state-unreadable;" + error.GetType().Name);
            return;
        }
        _captureActive = active;
        if (ReferenceEquals(_consumer, consumer) && _subscription != null) return;
        Unsubscribe();
        _consumer = consumer;
        try
        {
            var subscribe = fromCache ? _cachedSubscribe : consumer.GetType().GetMethod("SubscribeHostKills",
                BindingFlags.Public | BindingFlags.Instance, null, new[] { CallbackType }, null);
            if (subscribe == null || subscribe.ReturnType != typeof(IDisposable))
            {
                _consumer = null;
                return;
            }
            var typed = Delegate.CreateDelegate(CallbackType, BridgeMethod);
            _subscription = subscribe.Invoke(consumer, new object[] { typed }) as IDisposable;
            if (StatusBudget.TryLog("host-kill-subscribed"))
                _log?.Invoke("[HAWCORE] host-kill-subscribed;active=" + (_captureActive ? "true" : "false"));
        }
        catch (Exception error)
        {
            _consumer = null;
            _subscription = null;
            Note("host-kill-subscribe-failed;" + error.GetType().Name);
        }
    }

    private static void Unsubscribe()
    {
        IDisposable subscription = _subscription;
        _subscription = null;
        try { subscription?.Dispose(); }
        catch (Exception error) { Note("host-kill-unsubscribe-failed;" + error.GetType().Name); }
    }

    private static void Note(string reason)
    {
        if (StatusBudget.TryLog(reason))
            _log?.Invoke("[HAWCORE] " + reason);
    }

    private static void OnHostKill(long sessionToken, long seq, ushort globalId, ulong killerLookup,
        float maxHealth, byte cause, bool isScout, sbyte sleeping, bool remote)
    {
        try
        {
            _callback?.Invoke(new HostKillEvent(sessionToken, seq, globalId, killerLookup,
                maxHealth, cause, isScout, sleeping, remote));
        }
        catch (Exception error) { Note("host-kill-callback-failed;" + error.GetType().Name); }
    }

    public static object Discover() => Discover(AppDomain.CurrentDomain.GetAssemblies());

    public static object Discover(IEnumerable<Assembly> assemblies)
    {
        if (assemblies == null) return null;
        foreach (var assembly in assemblies)
        {
            Type pluginType;
            try { pluginType = assembly.GetType(PluginTypeName, false); }
            catch { continue; }
            if (pluginType == null) continue;
            object current;
            try { current = pluginType.GetProperty("Current", BindingFlags.Public | BindingFlags.Static)?.GetValue(null); }
            catch { continue; }
            if (current == null) continue;
            object consumer;
            try { consumer = pluginType.GetProperty("Consumer", BindingFlags.Public | BindingFlags.Instance)?.GetValue(current); }
            catch { continue; }
            if (consumer == null) continue;
            Type consumerType = consumer.GetType();
            var active = consumerType.GetProperty("HostKillCaptureActive", BindingFlags.Public | BindingFlags.Instance);
            var subscribe = consumerType.GetMethod("SubscribeHostKills", BindingFlags.Public | BindingFlags.Instance,
                null, new[] { CallbackType }, null);
            if (active != null && active.PropertyType == typeof(bool)
                && subscribe != null && subscribe.ReturnType == typeof(IDisposable))
            {
                _cachedPluginType = pluginType;
                _cachedCurrent = pluginType.GetProperty("Current", BindingFlags.Public | BindingFlags.Static);
                _cachedConsumer = pluginType.GetProperty("Consumer", BindingFlags.Public | BindingFlags.Instance);
                _cachedActive = active;
                _cachedSubscribe = subscribe;
                return consumer;
            }
        }
        return null;
    }
}
