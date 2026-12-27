using System;
using System.IO;
using System.Reflection;
using System.Reflection.Emit;
using HawChow.GTFOKillFeed;

internal static class NameFileTests
{
    internal static void Run(Action<bool, string> check)
    {
        EnemyNames.SetSharedServiceForTests(null);
        string scratch = Environment.GetEnvironmentVariable("PI_SCRATCH_DIR");
        if (string.IsNullOrWhiteSpace(scratch)) throw new InvalidOperationException("PI_SCRATCH_DIR is required for name-file tests.");
        BepInEx.Paths.ConfigPath = Path.Combine(scratch, "killfeed-name-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(BepInEx.Paths.ConfigPath);
        EnemyNames.Initialize();
        check(File.Exists(EnemyNames.FilePath), "first load creates full names file in isolated scratch");
        int initialRevision = EnemyNames.Revision;
        check(initialRevision > 0, "successful initial load publishes a name-table revision");
        check(EnemyNames.Resolve(13, "Shooter") == "小白", "actual name loader reads bundled default table");
        check(EnemyNames.Resolve(11, "Striker") == "菜花", "actual name loader retains upstream vocabulary");
        check(EnemyNames.Resolve(9000, "CustomBoss") == "CustomBoss", "actual name loader handles unknown mod IDs");
        File.WriteAllText(EnemyNames.FilePath, "{\"Rules\":[{\"DataBlockId\":13,\"RawName\":\"CustomShooter\",\"DisplayName\":\"测试射手\"}]}");
        File.SetLastWriteTimeUtc(EnemyNames.FilePath, DateTime.UtcNow.AddSeconds(2));
        EnemyNames.Tick(3f);
        check(EnemyNames.Resolve(13, "CustomShooter") == "测试射手", "saving custom name reloads without engine");
        check(EnemyNames.Revision > initialRevision, "valid custom-name reload advances revision for cached HUD labels");
        File.WriteAllText(EnemyNames.FilePath, "{broken json");
        File.SetLastWriteTimeUtc(EnemyNames.FilePath, DateTime.UtcNow.AddSeconds(4));
        EnemyNames.Tick(6f);
        check(EnemyNames.Resolve(13, "CustomShooter") == "测试射手", "malformed file keeps previous good custom names");
        File.WriteAllText(EnemyNames.FilePath, "{\"UseHikariaDefaults\":false,\"Rules\":[]}");
        File.SetLastWriteTimeUtc(EnemyNames.FilePath, DateTime.UtcNow.AddSeconds(6));
        EnemyNames.Tick(9f);
        check(EnemyNames.Resolve(13, "Shooter") == "Shooter", "file switch disables Hikaria defaults");
        string before = File.ReadAllText(EnemyNames.FilePath);
        EnemyNames.Initialize();
        check(File.ReadAllText(EnemyNames.FilePath) == before, "initialization never overwrites existing name config");
        File.WriteAllText(EnemyNames.FilePath, "{\"Rules\":[" +
            "{\"RawName\":\"Raw\",\"DisplayName\":\"generic\"}," +
            "{\"DataBlockId\":13,\"RawName\":\"Raw\",\"DisplayName\":\"first\"}," +
            "{\"DataBlockId\":13,\"RawName\":\"Raw\",\"DisplayName\":\"second\"}]}");
        File.SetLastWriteTimeUtc(EnemyNames.FilePath, DateTime.UtcNow.AddSeconds(8));
        EnemyNames.Tick(12f);
        check(EnemyNames.Resolve(13, "Raw") == "first" && EnemyNames.Resolve(0, "Raw") == "generic"
            && EnemyNames.Resolve(13, "raw") == "小白", "specific before generic, first duplicate wins, ordinal match");
        long start = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; i++) EnemyNames.Resolve(13, "Raw");
        check(GC.GetAllocatedBytesForCurrentThread() == start, "repeated valid name lookups allocate no enumerators");

        // Shared service present (auto-discovered by exact type/method shape) -> delegates to shared Resolve.
        Type fakeType = EmitFakeSharedType();
        check(fakeType.FullName == "HawCore.HawEnemyNames", "test fake uses the production service type name");
        EnemyNames.ResetSharedServiceForTests();
        EnemyNames.Initialize();
        check(EnemyNames.Resolve(13, "Raw") == "共享恒定结果", "KillFeed Resolve delegates to loaded HawCore.HawEnemyNames");
        check((string)fakeType.GetField("LastFallback").GetValue(null) == "first", "KillFeed passes its local resolved result as fallback");
        int revBefore = EnemyNames.Revision;
        fakeType.GetField("Rev").SetValue(null, 99);
        check(EnemyNames.Revision != revBefore, "shared revision change invalidates KillFeed cached names");

        // Incomplete or throwing service never breaks KillFeed; falls back to the local name table.
        EnemyNames.AttachSharedServiceType(typeof(LocalOnlyProbe));
        check(EnemyNames.Resolve(13, "Raw") == "first", "type without matching Resolve(uint,string,string) keeps local behavior");
        EnemyNames.AttachSharedServiceType(fakeType);
        fakeType.GetField("ThrowMode").SetValue(null, 1);
        check(EnemyNames.Resolve(13, "Raw") == "first", "throwing shared service falls back to local result without throwing");
        int callsAfterDetach = (int)fakeType.GetField("Calls").GetValue(null);
        check(EnemyNames.Resolve(13, "Raw") == "first" && (int)fakeType.GetField("Calls").GetValue(null) == callsAfterDetach,
            "after a service failure KillFeed stays on its local fallback without per-call retries");

        // Healthy shared service keeps hot-path lookup allocation-free too.
        EnemyNames.AttachSharedServiceType(fakeType);
        fakeType.GetField("ThrowMode").SetValue(null, 0);
        long sharedStart = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; i++) { EnemyNames.Resolve(13, "Raw"); _ = EnemyNames.Revision; }
        check(GC.GetAllocatedBytesForCurrentThread() == sharedStart, "shared-service lookups allocate zero bytes per call");

        // Restore pure local state for any later test.
        EnemyNames.SetSharedServiceForTests(null);
        EnemyNames.Initialize();
        check(EnemyNames.Resolve(13, "Raw") == "first", "detached shared service restores original local behavior");
    }

    private sealed class LocalOnlyProbe
    {
        public static string Resolve(uint id) => "wrong";
    }

    private static Type EmitFakeSharedType()
    {
        var asm = AssemblyBuilder.DefineDynamicAssembly(new AssemblyName("FakeHawCoreNamesProbe"), AssemblyBuilderAccess.Run);
        var module = asm.DefineDynamicModule("main");
        var tb = module.DefineType("HawCore.HawEnemyNames", TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed);
        var lastFallback = tb.DefineField("LastFallback", typeof(string), FieldAttributes.Public | FieldAttributes.Static);
        var answer = tb.DefineField("Answer", typeof(string), FieldAttributes.Public | FieldAttributes.Static);
        var calls = tb.DefineField("Calls", typeof(int), FieldAttributes.Public | FieldAttributes.Static);
        var revField = tb.DefineField("Rev", typeof(int), FieldAttributes.Public | FieldAttributes.Static);
        var throwField = tb.DefineField("ThrowMode", typeof(int), FieldAttributes.Public | FieldAttributes.Static);

        var resolve = tb.DefineMethod("Resolve", MethodAttributes.Public | MethodAttributes.Static, typeof(string), new[] { typeof(uint), typeof(string), typeof(string) });
        var il = resolve.GetILGenerator();
        var noThrow = il.DefineLabel();
        il.Emit(OpCodes.Ldsfld, calls);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stsfld, calls);
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Stsfld, lastFallback);
        il.Emit(OpCodes.Ldsfld, throwField);
        il.Emit(OpCodes.Brfalse_S, noThrow);
        il.Emit(OpCodes.Newobj, typeof(InvalidOperationException).GetConstructor(Type.EmptyTypes));
        il.Emit(OpCodes.Throw);
        il.MarkLabel(noThrow);
        il.Emit(OpCodes.Ldsfld, answer);
        il.Emit(OpCodes.Ret);

        var tick = tb.DefineMethod("Tick", MethodAttributes.Public | MethodAttributes.Static, typeof(void), new[] { typeof(float) });
        il = tick.GetILGenerator();
        il.Emit(OpCodes.Ldsfld, revField);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stsfld, revField);
        il.Emit(OpCodes.Ret);

        var getRev = tb.DefineMethod("get_Revision", MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.SpecialName, typeof(int), Type.EmptyTypes);
        il = getRev.GetILGenerator();
        il.Emit(OpCodes.Ldsfld, revField);
        il.Emit(OpCodes.Ret);
        var prop = tb.DefineProperty("Revision", PropertyAttributes.None, typeof(int), Type.EmptyTypes);
        prop.SetGetMethod(getRev);

        Type built = tb.CreateType();
        built.GetField("Answer").SetValue(null, "共享恒定结果");
        built.GetField("Rev").SetValue(null, 7);
        return built;
    }
}

// Test-only host boundary. Production compiles against real BepInEx and Plugin.
namespace BepInEx
{
    internal static class Paths { internal static string ConfigPath; }
}
namespace BepInEx.Configuration
{
    // Test-only host boundary for KillGlobalSettings: production compiles against real BepInEx.ConfigFile.
    internal sealed class ConfigFile
    {
        internal string ConfigFilePath;
    }
}
namespace HawChow.GTFOKillFeed
{
    internal sealed class Plugin
    {
        internal static readonly Plugin Instance = new();
        internal readonly TestLog Log = new();
    }
    internal sealed class TestLog
    {
        internal void LogInfo(object message) { }
        internal void LogWarning(object message) => Console.WriteLine("EXPECTED_TEST_LOG: " + message);
    }
}
