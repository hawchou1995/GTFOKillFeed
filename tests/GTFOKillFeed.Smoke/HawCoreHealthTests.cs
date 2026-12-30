using System;
using System.IO;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HawChow.GTFOKillFeed;

internal static class HawCoreHealthTests
{
    internal static void Run(Action<bool, string> check)
    {
        var logs = new List<string>();
        HawCoreHealthLink.Attach(() => null, logs.Add);
        check(!HawCoreHealthLink.Attached && logs.Count == 1 && logs[0].Contains("HawCore"),
            "hawcore: missing core degrades with one log line");
        HealthReading fallback = HawCoreHealthLink.Read(7, 40f, 100f, true, false);
        check(fallback.Origin == HealthOrigin.LocalFallback && fallback.Health == 40f && fallback.MaxHealth == 100f && !fallback.Stale,
            "hawcore: missing core keeps local health as LocalFallback");
        HealthReading compat = HawCoreHealthLink.Read(7, 40f, 100f, true, true);
        check(compat.Origin == HealthOrigin.DamageSyncCompat && compat.Health == 40f,
            "hawcore: local reading with DamageSync loaded is DamageSyncCompat");

        var fake = new FakeCore { Reading = new HealthReading(75f, 100f, HealthOrigin.Host, false) };
        logs.Clear();
        HawCoreHealthLink.Attach(() => fake, logs.Add);
        check(HawCoreHealthLink.Attached && logs.Count == 1 && logs[0].Contains("attached"),
            "hawcore: present core attaches and logs");
        HealthReading host = HawCoreHealthLink.Read(7, 40f, 100f, true, true);
        check(host.Origin == HealthOrigin.Host && host.Health == 75f && host.MaxHealth == 100f && !host.Stale,
            "hawcore: Host snapshot wins over local and DamageSyncCompat");

        fake.Reading = new HealthReading(75f, 100f, HealthOrigin.Host, true);
        HealthReading stale = HawCoreHealthLink.Read(7, 40f, 100f, true, false);
        check(stale.Origin == HealthOrigin.LocalFallback && stale.Health == 40f && !stale.Stale,
            "hawcore: stale Host snapshot falls back to local");
        fake.Reading = new HealthReading(75f, 100f, HealthOrigin.DamageSyncCompat, false);
        HealthReading low = HawCoreHealthLink.Read(7, 40f, 100f, true, false);
        check(low.Origin == HealthOrigin.LocalFallback && low.Health == 40f,
            "hawcore: non-Host snapshot is not used");
        fake.Reading = new HealthReading(75f, 0f, HealthOrigin.Host, false);
        HealthReading noMax = HawCoreHealthLink.Read(7, 40f, 100f, true, false);
        check(noMax.Origin == HealthOrigin.LocalFallback, "hawcore: Host snapshot without MaxHealth is rejected");
        HealthReading none = HawCoreHealthLink.Read(7, 0f, 0f, false, false);
        check(none.Stale && none.Origin == HealthOrigin.LocalFallback, "hawcore: unusable local reading is stale LocalFallback");

        HawCoreHealthLink.Attach(() => new ThrowingCore(), logs.Add);
        HealthReading thrown = HawCoreHealthLink.Read(7, 40f, 100f, true, false);
        check(thrown.Origin == HealthOrigin.LocalFallback && thrown.Health == 40f,
            "hawcore: throwing core falls back without crashing");
        HawCoreHealthLink.Attach(() => throw new InvalidOperationException("probe"), logs.Add);
        check(!HawCoreHealthLink.Attached, "hawcore: throwing probe degrades");
        HawCoreHealthLink.Detach();
        check(HawCoreHealthLink.Discover(new[] { typeof(HawCoreHealthTests).Assembly }) == null,
            "hawcore: discovery without plugin returns null");
        var reflected = new ReflectionHawCoreHealth(BuildReflectionConsumer(73f, 120f));
        check(reflected.TryGetHostHealth(7, out HealthReading reflectedReading)
            && reflectedReading.Origin == HealthOrigin.Host && reflectedReading.Health == 73f && reflectedReading.MaxHealth == 120f,
            "hawcore: reflection adapter reads public readonly fields of HawHostHealth");
        var recording = new RecordingCore();
        HawCoreHealthLink.Attach(() => recording, null);
        check(HawCoreHealthLink.Read(0, 41f, 100f, true, false).Origin == HealthOrigin.LocalFallback && recording.Calls == 0,
            "hawcore: unassigned/invalid network monster id never queries host snapshots");
        HawCoreHealthLink.Read(731, 41f, 100f, true, false);
        check(recording.Calls == 1 && recording.LastId == 731L, "hawcore: Read passes cross-end monster id unchanged to HawCore");
        recording.Reading = new HealthReading(float.NaN, 100f, HealthOrigin.Host, false);
        check(HawCoreHealthLink.Read(731, 41f, 100f, true, false).Origin == HealthOrigin.LocalFallback,
            "hawcore: non-finite host health falls back to local");
        recording.Reading = new HealthReading(75f, float.PositiveInfinity, HealthOrigin.Host, false);
        check(HawCoreHealthLink.Read(731, 41f, 100f, true, false).Origin == HealthOrigin.LocalFallback,
            "hawcore: non-finite host max health falls back to local");
        HawCoreHealthLink.Detach();

        string barSource = ReadEnemyBarSource();
        check(!barSource.Contains("HawCoreHealthLink.Read(SafeId(enemy)"),
            "EnemyBar.ReadHealth must pass cross-end network GlobalID, not local Unity instance id");
        check(barSource.Contains("GlobalID"), "EnemyBar health query uses EnemyAgent.GlobalID");
        // 1.2.57: the original five-argument entry point stays binary compatible for compiled callers
        // and reflection; the role-aware path is a differently named method so no overload ambiguity
        // exists, and EnemyBar calls it with the live local role.
        var readMethods = new List<MethodInfo>();
        foreach (var m in typeof(HawCoreHealthLink).GetMethods(BindingFlags.Public | BindingFlags.Static))
        {
            if (m.Name == "Read" || m.Name == "ReadWithRole") readMethods.Add(m);
        }
        MethodInfo legacyRead = readMethods.Find(m => m.Name == "Read");
        MethodInfo roleRead = readMethods.Find(m => m.Name == "ReadWithRole");
        check(readMethods.FindAll(m => m.Name == "Read").Count == 1
            && legacyRead != null && legacyRead.ReturnType == typeof(HealthReading)
            && legacyRead.GetParameters().Length == 5
            && legacyRead.GetParameters()[0].ParameterType == typeof(long)
            && legacyRead.GetParameters()[1].ParameterType == typeof(float)
            && legacyRead.GetParameters()[2].ParameterType == typeof(float)
            && legacyRead.GetParameters()[3].ParameterType == typeof(bool)
            && legacyRead.GetParameters()[4].ParameterType == typeof(bool),
            "1.2.57: original public static Read(long, float, float, bool, bool) stays unchanged for compiled callers and reflection");
        check(roleRead != null && roleRead.ReturnType == typeof(HealthReading)
            && roleRead.GetParameters().Length == 6
            && roleRead.GetParameters()[5].ParameterType == typeof(bool),
            "1.2.57: role-aware selection is exposed as a distinct ReadWithRole method");
        string readHealth = ReadHealthSource(barSource);
        check(readHealth.Contains("SNetwork.SNet.IsMaster")
            && readHealth.Contains("HawCoreHealthLink.ReadWithRole(SafeNetworkId(enemy), localHealth, localMax, localUsable, Plugin.DamageSyncLoaded, localHost)"),
            "1.2.57: EnemyBar.ReadHealth reads the live local host role and passes it into ReadWithRole");
        var roleLogs = new List<string>();
        var roleCore = new RecordingCore();
        HawCoreHealthLink.ResetLogBudget();
        HawCoreHealthLink.Attach(() => roleCore, roleLogs.Add);
        roleLogs.Clear();
        object legacyBoxed = legacyRead.Invoke(null, new object[] { 732L, 40f, 100f, true, false });
        check(legacyBoxed is HealthReading legacyClient
            && legacyClient.Origin == HealthOrigin.Host && legacyClient.Health == 80f && roleCore.Calls == 1,
            "1.2.57: original Read still serves the client Host snapshot through reflection");
        roleCore.Calls = 0;
        roleLogs.Clear();
        HealthReading native = HawCoreHealthLink.ReadWithRole(732, 40f, 100f, true, false, true);
        check(native.Origin == HealthOrigin.LocalFallback && native.Health == 40f && native.MaxHealth == 100f
            && !native.Stale && roleCore.Calls == 0,
            "1.2.57: host native health bypasses the client Host snapshot query");
        check(!roleLogs.Exists(l => l.Contains("host-missing"))
            && roleLogs.Exists(l => l.Contains("health-source=local-host;source=local-native")),
            "1.2.57: host native health logs its own receipt instead of host-missing");
        HealthReading nativeCompat = HawCoreHealthLink.ReadWithRole(732, 40f, 100f, true, true, true);
        check(nativeCompat.Origin == HealthOrigin.DamageSyncCompat && nativeCompat.Health == 40f && roleCore.Calls == 0,
            "1.2.57: host native health keeps the DamageSyncCompat label without querying");
        HealthReading nativeDead = HawCoreHealthLink.ReadWithRole(732, 0f, 100f, true, false, true);
        check(nativeDead.Health == 0f && nativeDead.MaxHealth == 100f && !nativeDead.Stale
            && nativeDead.Origin == HealthOrigin.LocalFallback && roleCore.Calls == 0,
            "1.2.57: host native death (0 health) is adopted as-is");
        HealthReading asClient = HawCoreHealthLink.ReadWithRole(732, 40f, 100f, true, false, false);
        check(asClient.Origin == HealthOrigin.Host && asClient.Health == 80f && roleCore.Calls == 1,
            "1.2.57: client role still prefers the HawCore Host snapshot");
        HealthReading backToHost = HawCoreHealthLink.ReadWithRole(732, 40f, 100f, true, false, true);
        check(backToHost.Origin == HealthOrigin.LocalFallback && backToHost.Health == 40f && roleCore.Calls == 1,
            "1.2.57: a later host role is honoured again without a latched client role");
        // 1.2.57: localUsable=true is not enough on the role-aware path; the numbers themselves must be
        // finite with health >= 0 and max > 0. Invalid values never bypass the query and never become
        // a trusted local reading.
        roleLogs.Clear();
        HealthReading hostNegative = HawCoreHealthLink.ReadWithRole(732, -5f, 100f, true, false, true);
        check(roleCore.Calls == 2 && hostNegative.Origin == HealthOrigin.Host && !hostNegative.Stale,
            "1.2.57: negative host health does not bypass the client query path");
        HealthReading hostNaN = HawCoreHealthLink.ReadWithRole(732, float.NaN, 100f, true, false, true);
        check(roleCore.Calls == 3 && hostNaN.Origin == HealthOrigin.Host,
            "1.2.57: NaN host health does not bypass the client query path");
        HealthReading hostInfMax = HawCoreHealthLink.ReadWithRole(732, 40f, float.PositiveInfinity, true, false, true);
        check(roleCore.Calls == 4 && hostInfMax.Origin == HealthOrigin.Host,
            "1.2.57: infinite host max health does not bypass the client query path");
        HealthReading hostMissingNum = HawCoreHealthLink.ReadWithRole(732, 40f, 100f, false, false, true);
        check(roleCore.Calls == 5 && hostMissingNum.Origin == HealthOrigin.Host,
            "1.2.57: a caller-declared unusable host reading does not bypass the client query path");
        HawCoreHealthLink.Attach(() => new FakeCore(), roleLogs.Add);
        roleLogs.Clear();
        HealthReading staleNegative = HawCoreHealthLink.ReadWithRole(732, -5f, 100f, true, false, true);
        check(staleNegative.Origin == HealthOrigin.LocalFallback && staleNegative.Stale
            && roleLogs.Exists(l => l.Contains("host-missing")),
            "1.2.57: negative native health without a ready snapshot degrades as stale, never trusted");
        HealthReading staleNaN = HawCoreHealthLink.ReadWithRole(732, float.NaN, 100f, true, true, true);
        check(staleNaN.Origin == HealthOrigin.LocalFallback && staleNaN.Stale && staleNaN.MaxHealth == 100f,
            "1.2.57: NaN native health is never labelled trusted or DamageSyncCompat");
        HealthReading staleInfMax = HawCoreHealthLink.ReadWithRole(732, 40f, float.PositiveInfinity, true, false, true);
        check(staleInfMax.Origin == HealthOrigin.LocalFallback && staleInfMax.Stale,
            "1.2.57: infinite native max health is never trusted");
        HealthReading staleNaNMax = HawCoreHealthLink.ReadWithRole(732, 40f, float.NaN, true, false, true);
        check(staleNaNMax.Origin == HealthOrigin.LocalFallback && staleNaNMax.Stale,
            "1.2.57: NaN native max health is never trusted");
        HealthReading staleDeclaredUnusable = HawCoreHealthLink.ReadWithRole(732, 40f, 100f, false, false, true);
        check(staleDeclaredUnusable.Origin == HealthOrigin.LocalFallback && staleDeclaredUnusable.Stale,
            "1.2.57: a caller-declared unusable local reading stays an untrusted fallback");
        HealthReading deadZero = HawCoreHealthLink.ReadWithRole(732, 0f, 20f, true, false, true);
        check(deadZero.Health == 0f && deadZero.MaxHealth == 20f && !deadZero.Stale
            && deadZero.Origin == HealthOrigin.LocalFallback,
            "1.2.57: zero-health death with no ready snapshot is still a valid trusted native reading");
        roleLogs.Clear();
        HealthReading hostNoId = HawCoreHealthLink.ReadWithRole(0, 41f, 100f, true, false, true);
        check(hostNoId.Origin == HealthOrigin.LocalFallback && hostNoId.Health == 41f && !hostNoId.Stale
            && roleLogs.Exists(l => l.Contains("invalid-id")),
            "1.2.57: invalid monster id keeps the invalid-id fallback on host too");
        roleLogs.Clear();
        HawCoreHealthLink.ResetLogBudget();
        HealthReading hostUnusable = HawCoreHealthLink.ReadWithRole(732, 0f, 0f, false, false, true);
        check(hostUnusable.Stale && hostUnusable.Origin == HealthOrigin.LocalFallback
            && roleLogs.Exists(l => l.Contains("host-missing")),
            "1.2.57: host with an unusable local reading keeps the real host-missing degradation");
        HawCoreHealthLink.ResetLogBudget();
        roleLogs.Clear();
        HealthReading clientAbsent = HawCoreHealthLink.ReadWithRole(732, 40f, 100f, true, false, false);
        check(clientAbsent.Origin == HealthOrigin.LocalFallback && clientAbsent.Health == 40f
            && roleLogs.Exists(l => l.Contains("host-missing")),
            "1.2.57: client without a ready Host snapshot still reports host-missing");
        HawCoreHealthLink.Detach();

        BuildHawCoreProbeTypes(out Type reloadPluginType, out Type reloadConsumerType);
        PublishDynamicHawCore(reloadPluginType, reloadConsumerType, 73f, 120f);
        HawCoreHealthLink.ResetLogBudget();
        HawCoreHealthLink.Attach(HawCoreHealthLink.Discover, logs.Add);
        check(HawCoreHealthLink.Attached, "hawcore: discovery attaches a loaded HawCore plugin");
        HealthReading attached = HawCoreHealthLink.Read(7, 40f, 100f, true, false);
        check(attached.Origin == HealthOrigin.Host && attached.Health == 73f,
            "hawcore: attached consumer serves Host health");

        PublishDynamicHawCore(reloadPluginType, reloadConsumerType, 21f, 90f);
        HawCoreHealthLink.ResetLogBudget();
        HealthReading reloaded = HawCoreHealthLink.Read(7, 40f, 100f, true, false);
        check(reloaded.Origin == HealthOrigin.Host && reloaded.Health == 21f,
            "hawcore: cached consumer refreshes after HawCore unload/reload");

        reloadPluginType.GetProperty("Current", BindingFlags.Public | BindingFlags.Static).SetValue(null, null);
        HawCoreHealthLink.ResetLogBudget();
        HealthReading unloaded = HawCoreHealthLink.Read(7, 40f, 100f, true, false);
        check(unloaded.Origin == HealthOrigin.LocalFallback && unloaded.Health == 40f,
            "hawcore: unloading HawCore after a reload falls back to local health");
        HawCoreHealthLink.Detach();
    }

    private static string ReadEnemyBarSource()
    {
        var dir = SourceLayout.SourceDir();
        if (dir == null) throw new InvalidOperationException("EnemyBar source root missing");
        return File.ReadAllText(Path.Combine(dir.FullName, "EnemyBar.cs"));
    }

    private static string ReadHealthSource(string barSource)
    {
        int start = barSource.IndexOf("private static void ReadHealth(", StringComparison.Ordinal);
        if (start < 0) return string.Empty;
        int end = barSource.IndexOf("private static long SafeNetworkId(", start, StringComparison.Ordinal);
        return end > start ? barSource.Substring(start, end - start) : barSource.Substring(start);
    }



    private static void BuildHawCoreProbeTypes(out Type pluginType, out Type consumerType)
    {
        var assembly = AssemblyBuilder.DefineDynamicAssembly(new AssemblyName("HawCoreReloadProbe" + Guid.NewGuid().ToString("N")), AssemblyBuilderAccess.Run);
        var module = assembly.DefineDynamicModule("HawCoreReloadProbe");
        var view = module.DefineType("HawCore.HawHostHealth", TypeAttributes.Public | TypeAttributes.Sealed | TypeAttributes.Class);
        var healthField = view.DefineField("Health", typeof(float), FieldAttributes.Public | FieldAttributes.InitOnly);
        var maxField = view.DefineField("MaxHealth", typeof(float), FieldAttributes.Public | FieldAttributes.InitOnly);
        var viewCtor = view.DefineConstructor(MethodAttributes.Public, CallingConventions.Standard, new[] { typeof(float), typeof(float) });
        var viewIl = viewCtor.GetILGenerator();
        viewIl.Emit(OpCodes.Ldarg_0);
        viewIl.Emit(OpCodes.Call, typeof(object).GetConstructor(Type.EmptyTypes));
        viewIl.Emit(OpCodes.Ldarg_0);
        viewIl.Emit(OpCodes.Ldarg_1);
        viewIl.Emit(OpCodes.Stfld, healthField);
        viewIl.Emit(OpCodes.Ldarg_0);
        viewIl.Emit(OpCodes.Ldarg_2);
        viewIl.Emit(OpCodes.Stfld, maxField);
        viewIl.Emit(OpCodes.Ret);
        var viewType = view.CreateType();

        var consumer = module.DefineType("FakeHawConsumer", TypeAttributes.Public | TypeAttributes.Class);
        var cHealth = consumer.DefineField("health", typeof(float), FieldAttributes.Private);
        var cMax = consumer.DefineField("max", typeof(float), FieldAttributes.Private);
        var consumerCtor = consumer.DefineConstructor(MethodAttributes.Public, CallingConventions.Standard, new[] { typeof(float), typeof(float) });
        var cCtorIl = consumerCtor.GetILGenerator();
        cCtorIl.Emit(OpCodes.Ldarg_0);
        cCtorIl.Emit(OpCodes.Call, typeof(object).GetConstructor(Type.EmptyTypes));
        cCtorIl.Emit(OpCodes.Ldarg_0);
        cCtorIl.Emit(OpCodes.Ldarg_1);
        cCtorIl.Emit(OpCodes.Stfld, cHealth);
        cCtorIl.Emit(OpCodes.Ldarg_0);
        cCtorIl.Emit(OpCodes.Ldarg_2);
        cCtorIl.Emit(OpCodes.Stfld, cMax);
        cCtorIl.Emit(OpCodes.Ret);
        var versionProp = consumer.DefineProperty("Version", PropertyAttributes.None, typeof(string), null);
        var versionGet = consumer.DefineMethod("get_Version", MethodAttributes.Public | MethodAttributes.SpecialName | MethodAttributes.HideBySig, typeof(string), Type.EmptyTypes);
        var vIl = versionGet.GetILGenerator();
        vIl.Emit(OpCodes.Ldstr, "1.1");
        vIl.Emit(OpCodes.Ret);
        versionProp.SetGetMethod(versionGet);
        var method = consumer.DefineMethod("TryGetHostHealth", MethodAttributes.Public | MethodAttributes.HideBySig,
            typeof(bool), new[] { typeof(long), viewType.MakeByRefType() });
        var il = method.GetILGenerator();
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, cHealth);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, cMax);
        il.Emit(OpCodes.Newobj, viewCtor);
        il.Emit(OpCodes.Stobj, viewType);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Ret);
        consumerType = consumer.CreateType();

        var plugin = module.DefineType("HawCore.HawCorePlugin", TypeAttributes.Public | TypeAttributes.Class);
        var currentField = plugin.DefineField("current", typeof(object), FieldAttributes.Private | FieldAttributes.Static);
        var currentProp = plugin.DefineProperty("Current", PropertyAttributes.None, typeof(object), null);
        var getter = plugin.DefineMethod("get_Current", MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.SpecialName | MethodAttributes.HideBySig, typeof(object), Type.EmptyTypes);
        var gIl = getter.GetILGenerator();
        gIl.Emit(OpCodes.Ldsfld, currentField);
        gIl.Emit(OpCodes.Ret);
        var setter = plugin.DefineMethod("set_Current", MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.SpecialName | MethodAttributes.HideBySig, typeof(void), new[] { typeof(object) });
        var sIl = setter.GetILGenerator();
        sIl.Emit(OpCodes.Ldarg_0);
        sIl.Emit(OpCodes.Stsfld, currentField);
        sIl.Emit(OpCodes.Ret);
        currentProp.SetGetMethod(getter);
        currentProp.SetSetMethod(setter);
        var consumerField = plugin.DefineField("consumer", typeof(object), FieldAttributes.Private);
        var consumerProp = plugin.DefineProperty("Consumer", PropertyAttributes.None, typeof(object), null);
        var cGetter = plugin.DefineMethod("get_Consumer", MethodAttributes.Public | MethodAttributes.SpecialName | MethodAttributes.HideBySig, typeof(object), Type.EmptyTypes);
        var cIl = cGetter.GetILGenerator();
        cIl.Emit(OpCodes.Ldarg_0);
        cIl.Emit(OpCodes.Ldfld, consumerField);
        cIl.Emit(OpCodes.Ret);
        consumerProp.SetGetMethod(cGetter);
        var pluginCtor = plugin.DefineConstructor(MethodAttributes.Public, CallingConventions.Standard, new[] { typeof(object) });
        var pIl = pluginCtor.GetILGenerator();
        pIl.Emit(OpCodes.Ldarg_0);
        pIl.Emit(OpCodes.Call, typeof(object).GetConstructor(Type.EmptyTypes));
        pIl.Emit(OpCodes.Ldarg_0);
        pIl.Emit(OpCodes.Ldarg_1);
        pIl.Emit(OpCodes.Stfld, consumerField);
        pIl.Emit(OpCodes.Ret);
        pluginType = plugin.CreateType();
    }

    private static void PublishDynamicHawCore(Type pluginType, Type consumerType, float health, float max)
    {
        object consumer = Activator.CreateInstance(consumerType, health, max);
        object plugin = Activator.CreateInstance(pluginType, consumer);
        pluginType.GetProperty("Current", BindingFlags.Public | BindingFlags.Static).SetValue(null, plugin);
    }
    private static object BuildReflectionConsumer(float health, float max)
    {
        var assembly = AssemblyBuilder.DefineDynamicAssembly(new AssemblyName("HawCoreHealthProbe"), AssemblyBuilderAccess.Run);
        var module = assembly.DefineDynamicModule("HawCoreHealthProbe");
        var view = module.DefineType("HawCore.HawHostHealth", TypeAttributes.Public | TypeAttributes.Sealed | TypeAttributes.Class);
        var healthField = view.DefineField("Health", typeof(float), FieldAttributes.Public | FieldAttributes.InitOnly);
        var maxField = view.DefineField("MaxHealth", typeof(float), FieldAttributes.Public | FieldAttributes.InitOnly);
        var ctor = view.DefineConstructor(MethodAttributes.Public, CallingConventions.Standard, new[] { typeof(float), typeof(float) });
        var ctorIl = ctor.GetILGenerator();
        ctorIl.Emit(OpCodes.Ldarg_0);
        ctorIl.Emit(OpCodes.Call, typeof(object).GetConstructor(Type.EmptyTypes));
        ctorIl.Emit(OpCodes.Ldarg_0);
        ctorIl.Emit(OpCodes.Ldarg_1);
        ctorIl.Emit(OpCodes.Stfld, healthField);
        ctorIl.Emit(OpCodes.Ldarg_0);
        ctorIl.Emit(OpCodes.Ldarg_2);
        ctorIl.Emit(OpCodes.Stfld, maxField);
        ctorIl.Emit(OpCodes.Ret);
        var viewType = view.CreateType();

        var consumer = module.DefineType("FakeHawConsumer", TypeAttributes.Public | TypeAttributes.Class);
        var method = consumer.DefineMethod("TryGetHostHealth", MethodAttributes.Public | MethodAttributes.HideBySig,
            typeof(bool), new[] { typeof(long), viewType.MakeByRefType() });
        var il = method.GetILGenerator();
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Ldc_R4, health);
        il.Emit(OpCodes.Ldc_R4, max);
        il.Emit(OpCodes.Newobj, ctor);
        il.Emit(OpCodes.Stobj, viewType);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Ret);
        return Activator.CreateInstance(consumer.CreateType());
    }

    private sealed class RecordingCore : IHawCoreHealthLink
    {
        public int Calls;
        public long LastId;
        public HealthReading Reading = new HealthReading(80f, 100f, HealthOrigin.Host, false);
        public string Version => "1.0";
        public bool TryGetHostHealth(long enemyId, out HealthReading reading)
        {
            Calls++;
            LastId = enemyId;
            reading = Reading;
            return true;
        }
    }

    private sealed class FakeCore : IHawCoreHealthLink
    {
        public HealthReading? Reading;

        public string Version => "1.0";

        public bool TryGetHostHealth(long enemyId, out HealthReading reading)
        {
            if (Reading.HasValue)
            {
                reading = Reading.Value;
                return true;
            }
            reading = default;
            return false;
        }
    }

    private sealed class ThrowingCore : IHawCoreHealthLink
    {
        public string Version => "1.0";

        public bool TryGetHostHealth(long enemyId, out HealthReading reading)
            => throw new InvalidOperationException("boom");
    }
}
