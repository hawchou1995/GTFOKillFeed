using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;

namespace HawChow.GTFOKillFeed;

// Task 3: KillFeed's health source. HawCore Host data is preferred when a loaded HawCore plugin
// exposes a non-stale snapshot for the enemy; otherwise the local Damage.Health reading is used,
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
    private static int _degradeLogged;
    private static int _failureLogged;

    public static bool Attached => active != null;

    public static IHawCoreHealthLink Active => active;

    public static void Attach(Func<IHawCoreHealthLink> discover, Action<string> log)
    {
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

    public static void Detach() => active = null;

    public static void ResetLogBudget()
    {
        Interlocked.Exchange(ref _failureLogged, 0);
        Interlocked.Exchange(ref _degradeLogged, 0);
    }

    // Pure source selection: Host (non-stale, usable max) > local reading, labelled DamageSyncCompat
    // when the DamageSync plugin is present and LocalFallback otherwise. A stale or missing Host
    // snapshot never replaces the local reading; an unusable local reading is marked Stale.
    public static HealthReading Read(long enemyId, float localHealth, float localMaxHealth, bool localUsable, bool damageSyncPresent)
    {
        var core = active;
        if (core != null)
        {
            try
            {
                if (core.TryGetHostHealth(enemyId, out var host) && host.Origin == HealthOrigin.Host
                    && !host.Stale && host.MaxHealth > 0f)
                {
                    return new HealthReading(host.Health, host.MaxHealth, HealthOrigin.Host, false);
                }
            }
            catch (Exception error)
            {
                if (Interlocked.Exchange(ref _failureLogged, 1) == 0)
                {
                    System.Diagnostics.Debug.WriteLine("[HAWCORE] host health read failed: " + error.GetType().Name);
                }
            }
        }

        if (!localUsable)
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
