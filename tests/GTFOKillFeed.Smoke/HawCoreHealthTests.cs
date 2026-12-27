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
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "GTFOKillFeed.csproj"))) dir = dir.Parent;
        if (dir == null) throw new InvalidOperationException("EnemyBar source root missing");
        return File.ReadAllText(Path.Combine(dir.FullName, "EnemyBar.cs"));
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
