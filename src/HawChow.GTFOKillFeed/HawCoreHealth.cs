using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;

namespace HawChow.GTFOKillFeed;

// Task 3: KillFeed's health source. On a client, HawCore Host data is preferred when a loaded
// HawCore plugin exposes a non-stale snapshot for the enemy; the local host takes its valid native
// Damage.Health reading directly without opening a client query. Either way the local origin is
// labelled DamageSyncCompat when the DamageSync plugin is present and LocalFallback otherwise.
// Pure C# (no BepInEx/Unity) so the headless suite drives the same selection code.
public enum HealthOrigin
{
    Host,
    DamageSyncCompat,
    LocalFallback
}

public readonly struct HealthReading
{
    public readonly float Health;
    public readonly float MaxHealth;
    public readonly HealthOrigin Origin;
    public readonly bool Stale;

    public HealthReading(float health, float maxHealth, HealthOrigin origin, bool stale)
    {
        Health = health;
        MaxHealth = maxHealth;
        Origin = origin;
        Stale = stale;
    }
}

public interface IHawCoreHealthLink
{
    string Version { get; }

    bool TryGetHostHealth(long enemyId, out HealthReading reading);
}

public static class HawCoreHealthLink
{
    public const string PluginGuid = "HawChow.HawCore";
    private const string PluginTypeName = "HawCore.HawCorePlugin";

    private static IHawCoreHealthLink active;
    private static long _nextProbeTick;
    private static int _degradeLogged;
    private static int _failureLogged;
    private static Action<string> _log;
    // 1.2.55: bounded, redacted health-source receipts distinguish Host / local fallback / failure.
    private static readonly RepeatedLogBudget HealthSourceBudget = new RepeatedLogBudget();

    public static bool Attached => active != null;

    public static IHawCoreHealthLink Active => active;

    public static void Attach(Func<IHawCoreHealthLink> discover, Action<string> log)
    {
        _log = log;
        Volatile.Write(ref _nextProbeTick, Environment.TickCount64 + 1000L);
        IHawCoreHealthLink found = null;
        try
        {
            found = discover != null ? discover() : null;
        }
        catch (Exception error)
        {
            log?.Invoke($"[HAWCORE] probe failed ({error.Message}); KillFeed uses local health fallback.");
        }

        active = found;
        if (found == null)
        {
            if (Interlocked.Exchange(ref _degradeLogged, 1) == 0)
                log?.Invoke("[HAWCORE] HawCore is not loaded; KillFeed uses local health (DamageSyncCompat when DamageSync is present, else LocalFallback).");
            return;
        }

        Interlocked.Exchange(ref _degradeLogged, 0);
        log?.Invoke($"[HAWCORE] attached HawCore {found.Version}; KillFeed prefers Host health, then local health fallback.");
    }

    public static void Detach()
    {
        active = null;
        _log = null;
    }

    public static void ResetLogBudget()
    {
        Interlocked.Exchange(ref _failureLogged, 0);
        Interlocked.Exchange(ref _degradeLogged, 0);
        HealthSourceBudget.Reset();
        Volatile.Write(ref _nextProbeTick, 0L);
    }

    public static void ReportSummary()
    {
        if (HealthSourceBudget.Suppressed > 0)
            _log?.Invoke($"[HAWCORE] health-diagnostics=summary;seen={HealthSourceBudget.Seen};printed={HealthSourceBudget.Printed};suppressed={HealthSourceBudget.Suppressed};policy=first-3-and-every-100-per-reason");
    }

    private static void NoteSource(string reason)
    {
        if (HealthSourceBudget.TryLog(reason)) _log?.Invoke("[HAWCORE] health-source=" + reason);
    }

    // Pure source selection: Host (non-stale, usable max) > local reading, labelled DamageSyncCompat
    // when the DamageSync plugin is present and LocalFallback otherwise. A stale or missing Host
    // snapshot never replaces the local reading; an unusable local reading is marked Stale.
    // 1.2.57: the original five-argument Read stays the public entry point unchanged so already
    // compiled callers and reflection keep binding to (long, float, float, bool, bool). The
    // role-aware selection lives in ReadWithRole: on the local host a valid finite native reading
    // is already the authoritative live value (the host opens no client handshake, so HawCore's
    // Host snapshot API can only ever answer "missing" for it) and is taken without any client
    // query, still labelled as a local origin, never Host.
    public static HealthReading Read(long enemyId, float localHealth, float localMaxHealth, bool localUsable, bool damageSyncPresent)
        => ReadWithRole(enemyId, localHealth, localMaxHealth, localUsable, damageSyncPresent, false);

    public static HealthReading ReadWithRole(long enemyId, float localHealth, float localMaxHealth, bool localUsable, bool damageSyncPresent, bool localHost)
    {
        if (enemyId <= 0L)
        {
            NoteSource("fallback;reason=invalid-id");
            return Local(localHealth, localMaxHealth, localUsable, damageSyncPresent);
        }
        if (localHost && UsableLocal(localHealth, localMaxHealth, localUsable))
        {
            HealthReading native = Local(localHealth, localMaxHealth, localUsable, damageSyncPresent);
            NoteSource("local-host;source=" + (native.Origin == HealthOrigin.DamageSyncCompat ? "damagesync-compat" : "local-native"));
            return native;
        }
        var core = RefreshActive();
        if (core == null) NoteSource("fallback;reason=core-absent");
        else
        {
            try
            {
                if (core.TryGetHostHealth(enemyId, out var host))
                {
                    string reason = host.Stale ? "host-stale"
                        : host.Origin != HealthOrigin.Host ? "host-origin-not-host"
                        : host.MaxHealth <= 0f || !float.IsFinite(host.MaxHealth) ? "host-invalid-max"
                        : host.Health < 0f || !float.IsFinite(host.Health) ? "host-invalid-health"
                        : null;
                    if (reason == null)
                    {
                        NoteSource("host");
                        return new HealthReading(host.Health, host.MaxHealth, HealthOrigin.Host, false);
                    }
                    NoteSource("fallback;reason=" + reason);
                }
                else NoteSource("fallback;reason=host-missing");
            }
            catch (Exception error)
            {
                if (Interlocked.Exchange(ref _failureLogged, 1) == 0)
                    System.Diagnostics.Debug.WriteLine("[HAWCORE] host health read failed: " + error.GetType().Name);
                NoteSource("failed;reason=host-read-exception;" + error.GetType().Name);
            }
        }

        HealthReading result = Local(localHealth, localMaxHealth, localUsable, damageSyncPresent);
        if (core != null)
            NoteSource("fallback;reason=local;" + (result.Stale ? "local-stale"
                : result.Origin == HealthOrigin.DamageSyncCompat ? "damagesync-compat" : "local-fallback"));
        return result;
    }

    // Keeps the cached link in sync with the live HawCore plugin: HawCore can unload/reload while
    // KillFeed stays loaded, replacing its Consumer instance (a cached consumer would stay silent).
    private static IHawCoreHealthLink RefreshActive()
    {
        var core = active;
        if (core != null && !(core is ReflectionHawCoreHealth)) return core;
        var now = Environment.TickCount64;
        if (now < Volatile.Read(ref _nextProbeTick)) return core;
        Volatile.Write(ref _nextProbeTick, now + 1000L);
        IHawCoreHealthLink fresh = null;
        try { fresh = Discover(); } catch { fresh = null; }
        if (fresh == null)
        {
            if (core != null)
            {
                active = null;
                _log?.Invoke("[HAWCORE] cached HawCore consumer is gone (plugin unloaded); KillFeed falls back to local health.");
            }
            return null;
        }
        if (core is ReflectionHawCoreHealth cached && ReferenceEquals(cached.Consumer, ((ReflectionHawCoreHealth)fresh).Consumer))
        {
            return cached;
        }
        active = fresh;
        if (core != null)
        {
            _log?.Invoke($"[HAWCORE] re-attached HawCore {fresh.Version} after plugin reload; KillFeed prefers Host health again.");
        }
        else
        {
            Interlocked.Exchange(ref _degradeLogged, 0);
            _log?.Invoke($"[HAWCORE] attached HawCore {fresh.Version}; KillFeed prefers Host health, then local health fallback.");
        }
        return fresh;
    }

    // A local reading is trusted only when the caller marked it usable and the numbers are finite and
    // in range (health >= 0, max > 0); death at exactly 0 health stays a valid trusted reading.
    private static bool UsableLocal(float localHealth, float localMaxHealth, bool localUsable)
        => localUsable && localMaxHealth > 0f && float.IsFinite(localMaxHealth)
            && localHealth >= 0f && float.IsFinite(localHealth);

    private static HealthReading Local(float localHealth, float localMaxHealth, bool localUsable, bool damageSyncPresent)
    {
        if (!UsableLocal(localHealth, localMaxHealth, localUsable))
            return new HealthReading(localHealth, localMaxHealth, HealthOrigin.LocalFallback, true);
        return new HealthReading(localHealth, localMaxHealth,
            damageSyncPresent ? HealthOrigin.DamageSyncCompat : HealthOrigin.LocalFallback, false);
    }

    public static IHawCoreHealthLink Discover() => Discover(AppDomain.CurrentDomain.GetAssemblies());

    public static IHawCoreHealthLink Discover(IEnumerable<Assembly> assemblies)
    {
        if (assemblies == null)
        {
            return null;
        }

        foreach (var assembly in assemblies)
        {
            Type pluginType;
            try
            {
                pluginType = assembly.GetType(PluginTypeName, false);
            }
            catch
            {
                continue;
            }
            if (pluginType == null)
            {
                continue;
            }

            object current;
            try
            {
                current = pluginType.GetProperty("Current", BindingFlags.Public | BindingFlags.Static)?.GetValue(null);
            }
            catch
            {
                continue;
            }
            if (current == null)
            {
                continue;
            }

            object service;
            try
            {
                service = pluginType.GetProperty("Consumer", BindingFlags.Public | BindingFlags.Instance)?.GetValue(current);
            }
            catch
            {
                continue;
            }
            if (service != null)
            {
                return new ReflectionHawCoreHealth(service);
            }
        }
        return null;
    }
}

internal sealed class ReflectionHawCoreHealth : IHawCoreHealthLink
{
    private readonly object consumer;
    private readonly Type consumerType;
    private readonly Type keyType;
    private readonly Type viewType;
    private readonly MethodInfo tryGetHostHealth;
    internal object Consumer => consumer;

    internal ReflectionHawCoreHealth(object consumer)
    {
        this.consumer = consumer;
        consumerType = consumer.GetType();
        keyType = consumerType.Assembly.GetType("HawCore.MonsterKey", false);
        viewType = consumerType.Assembly.GetType("HawCore.HawHostHealth", false);
        var candidate = viewType != null ? consumerType.GetMethod("TryGetHostHealth", new[] { typeof(long), viewType.MakeByRefType() }) : null;
        tryGetHostHealth = candidate;
        if (tryGetHostHealth == null && viewType != null)
        {
            foreach (var method in consumerType.GetMethods(BindingFlags.Public | BindingFlags.Instance))
            {
                if (method.Name != "TryGetHostHealth") continue;
                var parameters = method.GetParameters();
                if (parameters.Length == 2 && parameters[0].ParameterType == typeof(long)
                    && parameters[1].ParameterType == viewType.MakeByRefType())
                {
                    tryGetHostHealth = method;
                    break;
                }
            }
        }
    }

    public string Version
    {
        get
        {
            try
            {
                return consumerType.GetProperty("Version")?.GetValue(consumer)?.ToString() ?? "unknown";
            }
            catch
            {
                return "unknown";
            }
        }
    }

    public bool TryGetHostHealth(long enemyId, out HealthReading reading)
    {
        reading = default;
        if (tryGetHostHealth == null || viewType == null)
        {
            return false;
        }
        var arguments = new object[] { enemyId, null };
        if (!(tryGetHostHealth.Invoke(consumer, arguments) is bool found) || !found || arguments[1] == null)
        {
            return false;
        }
        var view = arguments[1];
        var health = ReadNumber(viewType, view, "Health");
        var max = ReadNumber(viewType, view, "MaxHealth");
        reading = new HealthReading(health, max, HealthOrigin.Host, false);
        return true;
    }

    private static float ReadNumber(Type type, object view, string name)
    {
        var property = type.GetProperty(name, BindingFlags.Public | BindingFlags.Instance);
        if (property != null) return Convert.ToSingle(property.GetValue(view) ?? 0f);
        var field = type.GetField(name, BindingFlags.Public | BindingFlags.Instance);
        return field != null ? Convert.ToSingle(field.GetValue(view) ?? 0f) : 0f;
    }
}
