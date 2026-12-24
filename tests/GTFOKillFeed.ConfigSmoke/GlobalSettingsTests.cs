using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Reflection.Emit;
using BepInEx.Configuration;
using HawChow.GTFOKillFeed;

// 1.2.49: drives the production KillGlobalSettings wiring through BepInEx's real ConfigFile.
// The HawCore side is a dynamic stand-in for HawCore.HawSettings (Root + Register) registered in
// the AppDomain under the exact full name the production code reflects on.
public static class GlobalSettingsTests
{
    public sealed class HawModuleStub
    {
        public ConfigFile Config { get; set; }
        public bool Active { get; set; } = true;
    }


    private static string _root;
    private static int _registerCalls;
    private static bool _registerThrows;
    private static bool _registerReturnsNull;
    private static bool _lastDefaultEnabled;
    private static bool _lastRestartRequired;
    private static string _lastId;

    // Called from the emitted HawSettings.Register stand-in.
    private static bool _moduleActive = true;
    internal static void SetModuleActive(bool active) { _moduleActive = active; }

    public static object HawBridgeRegister(string id, string name, string category, string description, bool defaultEnabled, bool restartRequired)
    {
        _registerCalls++;
        _lastId = id;
        _lastDefaultEnabled = defaultEnabled;
        _lastRestartRequired = restartRequired;
        if (_registerThrows) throw new InvalidOperationException("probe register failure");
        if (_registerReturnsNull) return null;
        string path = Path.Combine(_root, id + ".cfg");
        Directory.CreateDirectory(_root);
        var config = new ConfigFile(path, true);
        config.Bind("模组管理", "启用模组", defaultEnabled, "HawCore stub master switch");
        config.Save();
        return new HawModuleStub { Config = config, Active = _moduleActive };
    }

    private static Type BuildHawSettingsStandIn(string root)
    {
        _root = root;
        AssemblyBuilder assembly = AssemblyBuilder.DefineDynamicAssembly(new AssemblyName("HawCoreProbe"), AssemblyBuilderAccess.Run);
        ModuleBuilder module = assembly.DefineDynamicModule("HawCoreProbe");
        TypeBuilder settings = module.DefineType("HawCore.HawSettings", TypeAttributes.Public | TypeAttributes.Class | TypeAttributes.Abstract | TypeAttributes.Sealed);
        FieldBuilder rootField = settings.DefineField("root", typeof(string), FieldAttributes.Private | FieldAttributes.Static);
        PropertyBuilder rootProperty = settings.DefineProperty("Root", PropertyAttributes.None, typeof(string), Type.EmptyTypes);
        MethodBuilder rootGetter = settings.DefineMethod("get_Root", MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig | MethodAttributes.SpecialName, typeof(string), Type.EmptyTypes);
        ILGenerator rootIl = rootGetter.GetILGenerator();
        rootIl.Emit(OpCodes.Ldsfld, rootField);
        rootIl.Emit(OpCodes.Ret);
        rootProperty.SetGetMethod(rootGetter);
        MethodBuilder register = settings.DefineMethod("Register",
            MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig, typeof(object),
            new[] { typeof(string), typeof(string), typeof(string), typeof(string), typeof(bool), typeof(bool) });
        ILGenerator il = register.GetILGenerator();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Ldarg_3);
        il.Emit(OpCodes.Ldarg, 4);
        il.Emit(OpCodes.Ldarg, 5);
        il.Emit(OpCodes.Call, typeof(GlobalSettingsTests).GetMethod(nameof(HawBridgeRegister), BindingFlags.Public | BindingFlags.Static));
        il.Emit(OpCodes.Ret);
        Type built = settings.CreateType();
        built.GetField("root", BindingFlags.NonPublic | BindingFlags.Static).SetValue(null, root);
        return built;
    }

    private static void SetConfigPath(string path)
    {
        FieldInfo field = typeof(BepInEx.Paths).GetField("<ConfigPath>k__BackingField", BindingFlags.NonPublic | BindingFlags.Static);
        field.SetValue(null, path);
    }

    internal static void Run(Action<bool, string> check, string scratch)
    {
        string work = Path.Combine(scratch, "global-settings-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        string previousConfigPath = BepInEx.Paths.ConfigPath;
        try
        {
            // ---- 1. no HawCore: per-profile fallback, legacy General/Enabled still read ----
            string profileA = Path.Combine(work, "profileA");
            string profileB = Path.Combine(work, "profileB");
            string sharedRoot = Path.Combine(work, "hawcore-root");
            Directory.CreateDirectory(profileA);
            Directory.CreateDirectory(profileB);
            Directory.CreateDirectory(sharedRoot);

            string legacyA = Path.Combine(profileA, "HawChow.GTFOKillFeed.cfg");
            File.WriteAllText(legacyA,
                "[General]\r\nEnabled = false\r\nLanguage = zh\r\n" +
                "[HitSound]\r\nEnabled = true\r\nHitEnabled = false\r\nKillEnabled = false\r\nHitVolume = 0.4\r\nKillVolume = 0.4\r\nVolume = 0.8\r\n");
            SetConfigPath(profileA);
            var legacyConfigA = new ConfigFile(legacyA, false);
            bool redirected = false;
            var logs = new List<string>();
            KillGlobalSettings.Initialize(legacyConfigA, _ => { redirected = true; return true; }, logs.Add, logs.Add);
            check(!KillGlobalSettings.HawCoreActive && ReferenceEquals(KillGlobalSettings.Config, legacyConfigA)
                && !redirected && KillGlobalSettings.GlobalRoot == null,
                "global: without HawCore the per-profile config stays in use");
            check(KillGlobalSettings.ResolveDataFile("HawChow.KillFeed.EnemyNames.json")
                == Path.Combine(profileA, "HawChow.KillFeed.EnemyNames.json"),
                "global: without HawCore the names file stays in the profile config dir");
            check(KillGlobalSettings.LegacyEnabled == false,
                "global: legacy General/Enabled=false is read without HawCore");

            // ---- 2. A profile, first global run: seed from legacy, legacy off is not overridden ----
            Type hawSettings = BuildHawSettingsStandIn(sharedRoot);
            string globalPath = Path.Combine(sharedRoot, "KillFeed.cfg");
            redirected = false;
            ConfigFile handed = null;
            logs.Clear();
            KillGlobalSettings.Initialize(legacyConfigA, config => { redirected = true; handed = config; return true; }, logs.Add, logs.Add);
            check(KillGlobalSettings.HawCoreActive && KillGlobalSettings.GlobalRoot == sharedRoot,
                "global: A profile first run activates HawCore global settings");
            string seededText = File.Exists(globalPath) ? File.ReadAllText(globalPath) : string.Empty;
            check(File.Exists(globalPath) && seededText.Contains("Enabled = false") && seededText.Contains("HitVolume = 0.4")
                && seededText.Contains("MaxCards") == false && seededText.Contains("[HitSound]"),
                "global: A profile first run seeds KillFeed.cfg from the legacy cfg before HawCore adds its master key");
            check(redirected && handed != null && Path.GetFullPath(handed.ConfigFilePath) == Path.GetFullPath(globalPath)
                && ReferenceEquals(KillGlobalSettings.Config, handed) && Path.GetFullPath(KillGlobalSettings.Config.ConfigFilePath) == Path.GetFullPath(globalPath),
                "global: every read/write handle (Config) points at the one global KillFeed.cfg");
            check(_lastId == "KillFeed" && !_lastDefaultEnabled && !_lastRestartRequired && _registerCalls == 1,
                "global: HawCore.Register got KillFeed, legacy enum state and live-reload flag");
            check(KillGlobalSettings.LegacyEnabled == false,
                "global: a legacy General/Enabled=false is preserved as the master default, not reset to true");
            ConfigEntry<bool> master = KillGlobalSettings.Config.Bind("模组管理", "启用模组", KillGlobalSettings.LegacyEnabled, "stub");
            check(master.Value == false, "global: old off state is not overridden by the default-on master key");
            check(File.ReadAllText(globalPath).Contains("Enabled = false"),
                "global: the seeded global file keeps the legacy off value on disk");
            string dataGlobal = KillGlobalSettings.ResolveDataFile("HawChow.KillFeed.EnemyNames.json");
            check(dataGlobal == Path.Combine(sharedRoot, "HawChow.KillFeed.EnemyNames.json"),
                "global: names file resolves to the global root when HawCore is active");
            check(KillGlobalSettings.HawCoreModuleActive,
                "global: HawModule.Active=true is recorded as the running HawCore module state");

            // ---- 3. B profile with existing global values: global wins, never overwritten ----
            string legacyB = Path.Combine(profileB, "HawChow.GTFOKillFeed.cfg");
            File.WriteAllText(legacyB, "[General]\r\nEnabled = true\r\nLanguage = zh\r\n[Layout]\r\nMaxCards = 6\r\n");
            string globalBefore = "[General]\r\nEnabled = true\r\nLanguage = en\r\n[Layout]\r\nMaxCards = 2\r\n";
            File.WriteAllText(globalPath, globalBefore);
            string namesGlobal = Path.Combine(sharedRoot, "HawChow.KillFeed.EnemyNames.json");
            File.WriteAllText(namesGlobal, "{\"Rules\":[{\"DataBlockId\":13,\"RawName\":\"Raw\",\"DisplayName\":\"全局\"}]}");
            string namesLegacyB = Path.Combine(profileB, "HawChow.KillFeed.EnemyNames.json");
            File.WriteAllText(namesLegacyB, "{\"Rules\":[{\"DataBlockId\":13,\"RawName\":\"Raw\",\"DisplayName\":\"本地\"}]}");
            SetConfigPath(profileB);
            var legacyConfigB = new ConfigFile(legacyB, false);
            _registerCalls = 0;
            logs.Clear();
            KillGlobalSettings.Initialize(legacyConfigB, config => { handed = config; return true; }, logs.Add, logs.Add);
            check(Path.GetFullPath(KillGlobalSettings.Config.ConfigFilePath) == Path.GetFullPath(globalPath)
                && KillGlobalSettings.Config.Bind("General", "Language", "zh", "").Value == "en"
                && KillGlobalSettings.Config.Bind("Layout", "MaxCards", 3, "").Value == 2,
                "global: B profile with an existing global file reads the existing global values");
            string afterB = File.ReadAllText(globalPath);
            check(afterB.Contains("Language = en") && afterB.Contains("MaxCards = 2") && afterB.Contains("启用模组 = true"),
                "global: an existing global KillFeed.cfg is never overwritten by a second profile (values stay)");
            check(KillGlobalSettings.ResolveDataFile("HawChow.KillFeed.EnemyNames.json") == namesGlobal
                && File.ReadAllText(namesGlobal) == "{\"Rules\":[{\"DataBlockId\":13,\"RawName\":\"Raw\",\"DisplayName\":\"全局\"}]}",
                "global: EnemyNames JSON prefers the existing global file over the profile copy");
            check(KillGlobalSettings.Config.Bind("模组管理", "启用模组", KillGlobalSettings.LegacyEnabled, "").Value == true,
                "global: master switch reads the global value");

            // ---- 4. names file migrates once from profile when global is missing ----
            File.Delete(namesGlobal);
            string migrated = KillGlobalSettings.ResolveDataFile("HawChow.KillFeed.EnemyNames.json");
            check(migrated == namesGlobal && File.Exists(namesGlobal) && File.ReadAllText(namesGlobal).Contains("本地"),
                "global: a missing global names file is seeded once from the profile file");

            // ---- 5. global master off wins over a legacy profile on ----
            File.WriteAllText(globalPath, "[General]\r\nEnabled = false\r\n[模组管理]\r\n启用模组 = false\r\n");
            KillGlobalSettings.Initialize(legacyConfigB, config => { handed = config; return true; }, logs.Add, logs.Add);
            ConfigEntry<bool> masterOff = KillGlobalSettings.Config.Bind("模组管理", "启用模组", KillGlobalSettings.LegacyEnabled, "");
            check(masterOff.Value == false, "global: an existing global master-off is kept (legacy on never re-enables)");
            SetModuleActive(false);
            try
            {
                logs.Clear();
                KillGlobalSettings.Initialize(legacyConfigB, config => { handed = config; return true; }, logs.Add, logs.Add);
                check(!KillGlobalSettings.HawCoreModuleActive && KillGlobalSettings.HawCoreActive
                    && KillGlobalSettings.Config.Bind("模组管理", "启用模组", true, "").Value == false
                    && logs.Exists(line => line.Contains("hawModuleActive=False")),
                    "global: HawModule.Active=false is recorded while the global config stays editable through the same handle");
            }
            finally { SetModuleActive(true); }
            KillGlobalSettings.Initialize(legacyConfigB, config => { handed = config; return true; }, logs.Add, logs.Add);
            check(KillGlobalSettings.HawCoreModuleActive,
                "global: re-enabling HawModule.Active is picked up on the next initialization (hot switch, no restart)");

            // ---- 6. hot reload on the global file through the production sequence ----
            string edited = "[General]\r\nEnabled = false\r\nLanguage = en\r\n[模组管理]\r\n启用模组 = true\r\n[Layout]\r\nMaxCards = 5\r\n";
            File.WriteAllText(globalPath, edited);
            bool saveOnConfigSet = KillGlobalSettings.Config.SaveOnConfigSet;
            try
            {
                KillGlobalSettings.Config.SaveOnConfigSet = false;
                KillGlobalSettings.Config.Reload();
            }
            finally { KillGlobalSettings.Config.SaveOnConfigSet = saveOnConfigSet; }
            check(File.ReadAllText(globalPath) == edited,
                "global: reloading the global file through the production sequence writes nothing back");
            check(KillGlobalSettings.Config.Bind("Layout", "MaxCards", 3, "").Value == 5
                && KillGlobalSettings.Config.Bind("模组管理", "启用模组", true, "").Value == true,
                "global: editing the global file hot-reloads every bound value in place");

            // ---- 7. HawCore failures fall back to the per-profile config ----
            _registerThrows = true;
            logs.Clear();
            KillGlobalSettings.Initialize(legacyConfigB, config => { handed = config; return true; }, logs.Add, logs.Add);
            check(!KillGlobalSettings.HawCoreActive && ReferenceEquals(KillGlobalSettings.Config, legacyConfigB)
                && KillGlobalSettings.GlobalRoot == null,
                "global: throwing HawCore.Register falls back to the per-profile config");
            _registerThrows = false;
            _registerReturnsNull = true;
            KillGlobalSettings.Initialize(legacyConfigB, config => { handed = config; return true; }, logs.Add, logs.Add);
            check(!KillGlobalSettings.HawCoreActive && ReferenceEquals(KillGlobalSettings.Config, legacyConfigB),
                "global: Register returning no module falls back to the per-profile config");
            _registerReturnsNull = false;
            KillGlobalSettings.Initialize(legacyConfigB, config => false, logs.Add, logs.Add);
            check(!KillGlobalSettings.HawCoreActive && ReferenceEquals(KillGlobalSettings.Config, legacyConfigB),
                "global: a rejected config redirect falls back to the per-profile config");
        }
        catch (Exception error)
        {
            check(false, "harness error: " + error);
        }
        finally
        {
            SetConfigPath(previousConfigPath);
            try { Directory.Delete(work, true); } catch { }
        }
    }
}
