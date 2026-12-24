using System;
using System.IO;
using System.Reflection;
using BepInEx;
using BepInEx.Configuration;

namespace HawChow.GTFOKillFeed;

// Production wiring to the optional HawCore module registry. When HawCore is loaded, the
// plugin's whole config file is the global HawCore module config (<HawSettings.Root>/KillFeed.cfg)
// so every Bind / KillViewConfigFile.Read / SoundBinding / hot reload / save path uses one file.
// Without HawCore (or if any step fails) the original per-profile BasePlugin.Config stays in use.
internal static class KillGlobalSettings
{
    internal const string HawCoreSettingsType = "HawCore.HawSettings";
    internal const string HawCorePluginGuid = "HawChow.HawCore";
    internal const string ModuleId = "KillFeed";
    internal const string ModuleName = "击杀反馈";
    internal const string ModuleCategory = "辅助";
    internal const string ModuleDescription = "本地击杀时显示击杀卡片、头顶击杀图标、命中与击杀音效、伤害数字、尸体特效、聚焦敌人血条与倒地队友标记；关闭后不显示任何击杀反馈。可在 HawCore 模组设置中开关，修改后实时生效。";
    internal const string ModuleConfigFileName = ModuleId + ".cfg";
    internal const string MasterSection = "模组管理";
    internal const string MasterKey = "启用模组";
    private const string LegacySection = "General";
    private const string LegacyEnabledKey = "Enabled";

    internal static ConfigFile Config { get; private set; }
    internal static bool HawCoreActive { get; private set; }
    internal static string GlobalRoot { get; private set; }
    internal static bool HawCoreModuleActive { get; private set; } = true;
    internal static bool LegacyEnabled { get; private set; } = KillDefaults.Enabled;

    // The core wiring is deliberately free of Plugin/BasePlugin so the exact global-config logic
    // (seed from legacy, keep existing global, resolve data files) runs in the game-independent
    // test hosts against BepInEx's real ConfigFile. Plugin.Load passes its own Config handle and
    // the one-line BasePlugin.Config redirect.
    internal static void Initialize(ConfigFile legacyConfig, Func<ConfigFile, bool> redirect, Action<string> logInfo, Action<string> logWarning)
    {
        Config = legacyConfig;
        HawCoreActive = false;
        HawCoreModuleActive = true;
        GlobalRoot = null;
        LegacyEnabled = ReadLegacyEnabled(legacyConfig != null ? legacyConfig.ConfigFilePath : null) ?? KillDefaults.Enabled;
        if (legacyConfig == null) return;

        try
        {
            Type settings = FindLoadedType(HawCoreSettingsType);
            if (settings == null)
            {
                logInfo?.Invoke($"[HAWCORE] {HawCorePluginGuid} is not loaded; KillFeed keeps its per-profile config.");
                return;
            }

            string root = ReadStaticString(settings, "Root");
            if (string.IsNullOrWhiteSpace(root)) return;

            string globalPath = Path.Combine(root, ModuleConfigFileName);
            bool globalExisted = File.Exists(globalPath);
            if (!globalExisted)
            {
                // First global run: seed the global file from this profile's legacy cfg exactly as-is.
                // Existing global files are never overwritten and always win.
                CopyExistingFile(legacyConfig.ConfigFilePath, globalPath, logInfo, logWarning, "config");
            }

            bool? legacyEnabled = ReadLegacyEnabled(globalExisted ? globalPath : legacyConfig.ConfigFilePath)
                ?? ReadLegacyEnabled(legacyConfig.ConfigFilePath);
            LegacyEnabled = legacyEnabled ?? KillDefaults.Enabled;

            MethodInfo register = settings.GetMethod(
                "Register",
                BindingFlags.Public | BindingFlags.Static,
                null,
                new[] { typeof(string), typeof(string), typeof(string), typeof(string), typeof(bool), typeof(bool) },
                null);
            if (register == null)
            {
                logWarning?.Invoke("[HAWCORE] HawSettings.Register(string,string,string,string,bool,bool) was not found; KillFeed keeps its per-profile config.");
                return;
            }

            object module = register.Invoke(null, new object[]
            {
                ModuleId, ModuleName, ModuleCategory, ModuleDescription, LegacyEnabled, false
            });
            PropertyInfo configProperty = module?.GetType().GetProperty("Config", BindingFlags.Public | BindingFlags.Instance);
            ConfigFile hawConfig = configProperty?.GetValue(module) as ConfigFile;
            if (hawConfig == null)
            {
                logWarning?.Invoke("[HAWCORE] HawSettings.Register returned no ConfigFile; KillFeed keeps its per-profile config.");
                return;
            }

            if (redirect == null || !redirect(hawConfig))
            {
                logWarning?.Invoke("[HAWCORE] could not redirect BasePlugin.Config; KillFeed keeps its per-profile config.");
                return;
            }

            Config = hawConfig;
            GlobalRoot = root;
            HawCoreActive = true;
            HawCoreModuleActive = ReadInstanceBool(module, "Active", true);
            logInfo?.Invoke($"[HAWCORE] module={ModuleId};globalConfig={hawConfig.ConfigFilePath};seededFromLegacy={!globalExisted};legacyEnabled={LegacyEnabled};restartRequired=false;hawModuleActive={HawCoreModuleActive};hotSwitch=true;master=[{MasterSection}] {MasterKey}");
        }
        catch (Exception error)
        {
            Config = legacyConfig;
            HawCoreActive = false;
            GlobalRoot = null;
            logWarning?.Invoke("[HAWCORE] global settings unavailable (" + error.GetType().Name + ": " + error.Message + "); KillFeed keeps its per-profile config.");
        }
    }

    // Global-preferred data file (EnemyNames). With HawCore: <global root>/<fileName>, migrated only
    // when the global file is missing and this profile already has one; existing global always wins.
    internal static string ResolveDataFile(string fileName)
    {
        try
        {
            if (!HawCoreActive || string.IsNullOrWhiteSpace(GlobalRoot)) return Path.Combine(Paths.ConfigPath, fileName);
            string globalPath = Path.Combine(GlobalRoot, fileName);
            if (!File.Exists(globalPath))
            {
                string legacyPath = Path.Combine(Paths.ConfigPath, fileName);
                if (File.Exists(legacyPath)) CopyExistingFile(legacyPath, globalPath, null, null, "data");
            }
            return globalPath;
        }
        catch
        {
            return Path.Combine(Paths.ConfigPath, fileName);
        }
    }

    private static void CopyExistingFile(string source, string destination, Action<string> logInfo, Action<string> logWarning, string kind)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(source) || string.IsNullOrWhiteSpace(destination)) return;
            if (File.Exists(destination) || !File.Exists(source)) return;
            string directory = Path.GetDirectoryName(destination);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            File.Copy(source, destination, false);
            logInfo?.Invoke($"[HAWCORE] seeded global {kind} file: {destination};source={source};overwrite=false");
        }
        catch (Exception error)
        {
            logWarning?.Invoke("[HAWCORE] global " + kind + " seed failed (" + error.GetType().Name + ": " + error.Message + "); continuing.");
        }
    }

    private static bool? ReadLegacyEnabled(string path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;
            string raw = KillViewConfigFile.Read(path).Raw(LegacySection, LegacyEnabledKey);
            if (string.IsNullOrWhiteSpace(raw)) return null;
            raw = raw.Trim();
            int comment = raw.IndexOf('#');
            if (comment >= 0) raw = raw.Substring(0, comment).Trim();
            return bool.TryParse(raw, out bool value) ? value : null;
        }
        catch
        {
            return null;
        }
    }

    private static Type FindLoadedType(string fullName)
    {
        foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
        {
            try
            {
                Type type = assembly.GetType(fullName, false);
                if (type != null) return type;
            }
            catch
            {
                // A dynamic/unreadable assembly cannot host the settings type.
            }
        }
        return null;
    }

    private static string ReadStaticString(Type type, string propertyName)
    {
        try
        {
            PropertyInfo property = type.GetProperty(propertyName, BindingFlags.Public | BindingFlags.Static);
            return property?.GetValue(null) as string;
        }
        catch
        {
            return null;
        }
    }

    // HawCore.HawModule exposes the running module state as an instance property; a stand-in or a
    // version without it falls back to the supplied default instead of failing the whole redirect.
    private static bool ReadInstanceBool(object instance, string propertyName, bool fallback)
    {
        try
        {
            PropertyInfo property = instance?.GetType().GetProperty(propertyName, BindingFlags.Public | BindingFlags.Instance);
            object value = property != null && property.PropertyType == typeof(bool) ? property.GetValue(instance) : null;
            return value is bool flag ? flag : fallback;
        }
        catch
        {
            return fallback;
        }
    }
}
