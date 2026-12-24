using System;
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
