using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text.Json;
using BepInEx;

namespace HawChow.GTFOKillFeed;

internal static class EnemyNames
{
    private delegate string SharedResolveDelegate(uint id, string rawName, string fallback);
    private const string SharedTypeName = "HawCore.HawEnemyNames";
    private static Dictionary<(uint, string), string> _rules;
    private static Dictionary<uint, string> _defaults = new();
    private static NameFile _bundled;
    private static DateTime _stamp;
    private static float _checkAt;
    private static int _revision;
    private static SharedResolveDelegate _sharedResolve;
    private static Action<float> _sharedTick;
    private static Func<int> _sharedRevision;
    private static bool _sharedDiscovered;
    internal static int Revision
    {
        get
        {
            var readRevision = _sharedRevision;
            if (readRevision == null) return _revision;
            try { return unchecked((_revision * 397) ^ readRevision()); }
            catch { return _revision; }
        }
    }

    private static bool _useDefaults = true;
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true, ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true, WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    internal static string FilePath => KillGlobalSettings.ResolveDataFile("HawChow.KillFeed.EnemyNames.json");
    internal static void Initialize()
    {
        try
        {
            using var stream = typeof(Plugin).Assembly.GetManifestResourceStream("KillFeed.EnemyNames.defaults.json");
            if (stream == null) throw new InvalidOperationException("Bundled Hikaria name table missing.");
            _bundled = JsonSerializer.Deserialize<NameFile>(stream, JsonOptions);
            _defaults = BuildDefaults(_bundled.Names);
            if (!File.Exists(FilePath)) File.WriteAllText(FilePath, JsonSerializer.Serialize(_bundled, JsonOptions));
            Reload();
        }
        catch (Exception error) { Plugin.Instance.Log.LogWarning("[NAMES] initialization failed: " + error.Message); }
        EnsureSharedDiscovered();
    }
    internal static void Tick(float now)
    {
        try { _sharedTick?.Invoke(now); } catch (Exception error) { DetachShared("Tick failed: " + error.Message); }
        if (now < _checkAt) return;
        _checkAt = now + 2f;
        try { if (File.GetLastWriteTimeUtc(FilePath) != _stamp) Reload(); }
        catch (Exception error) { Plugin.Instance.Log.LogWarning("[NAMES] file check failed: " + error.Message); }
    }
    internal static string Resolve(uint id, string raw)
    {
        string local = EnemyNamePolicy.Resolve(id, raw, _rules, _useDefaults ? _defaults : null);
        var shared = _sharedResolve;
        if (shared == null) return local;
        try
        {
            string value = shared(id, raw, local);
            if (!string.IsNullOrEmpty(value)) return value;
        }
        catch (Exception error) { DetachShared("Resolve failed: " + error.Message); }
        return local;
    }

    // Optional HawCore shared-name service. Bound via cached delegates (no per-call reflection); when the
    // type, exact method, or service itself is unavailable or throws, the legacy local table above stays live.
    private static void EnsureSharedDiscovered()
    {
        if (_sharedDiscovered) return;
        _sharedDiscovered = true;
        Type type = null;
        foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
        {
            try { type = assembly.GetType(SharedTypeName, false); } catch { }
            if (type != null) break;
        }
        AttachSharedServiceType(type);
    }

    internal static void AttachSharedServiceType(Type type)
    {
        _sharedResolve = null; _sharedTick = null; _sharedRevision = null;
        _sharedDiscovered = true;
        if (type == null) return;
        try
        {
            MethodInfo resolve = type.GetMethod("Resolve", BindingFlags.Public | BindingFlags.Static, null, new[] { typeof(uint), typeof(string), typeof(string) }, null);
            if (resolve == null || resolve.ReturnType != typeof(string)) return;
            _sharedResolve = (SharedResolveDelegate)resolve.CreateDelegate(typeof(SharedResolveDelegate));
            MethodInfo tick = type.GetMethod("Tick", BindingFlags.Public | BindingFlags.Static, null, new[] { typeof(float) }, null);
            if (tick != null && tick.ReturnType == typeof(void)) _sharedTick = (Action<float>)tick.CreateDelegate(typeof(Action<float>));
            PropertyInfo revision = type.GetProperty("Revision", BindingFlags.Public | BindingFlags.Static);
            if (revision != null && revision.PropertyType == typeof(int) && revision.GetGetMethod() != null)
                _sharedRevision = (Func<int>)revision.GetGetMethod().CreateDelegate(typeof(Func<int>));
        }
        catch (Exception error)
        {
            _sharedResolve = null; _sharedTick = null; _sharedRevision = null;
            try { Plugin.Instance?.Log.LogWarning("[NAMES] shared service binding skipped: " + error.Message); } catch { }
        }
    }

    internal static void SetSharedServiceForTests(Type type) => AttachSharedServiceType(type);
    internal static void ResetSharedServiceForTests()
    {
        _sharedResolve = null; _sharedTick = null; _sharedRevision = null;
        _sharedDiscovered = false;
    }

    private static void DetachShared(string reason)
    {
        _sharedResolve = null; _sharedTick = null; _sharedRevision = null;
        try { Plugin.Instance?.Log.LogWarning("[NAMES] shared service detached, using local mappings: " + reason); } catch { }
    }

    private static void Reload()
    {
        try
        {
            _stamp = File.GetLastWriteTimeUtc(FilePath);
            var file = new FileInfo(FilePath);
            if (!file.Exists || file.Length > 256 * 1024) throw new FormatException("Name file missing or exceeds 256 KiB.");
            var config = JsonSerializer.Deserialize<NameFile>(File.ReadAllText(FilePath), JsonOptions);
            if (config?.Rules == null || config.Rules.Count > 1024) throw new FormatException("Rules must be an array with at most 1024 entries.");
            var rules = EnemyNamePolicy.Index(config.Rules);
            var defaults = BuildDefaults(config.Names ?? _bundled?.Names ?? new List<NameGroup>());
            _rules = rules; _defaults = defaults; _useDefaults = config.UseHikariaDefaults; _revision++;
            Plugin.Instance.Log.LogInfo($"[NAMES] defaults={_defaults.Count};enabled={_useDefaults};overrides={config.Rules.Count};file={FilePath};custom-rundown IDs may override defaults by exact raw name.");
        }
        catch (Exception error) { Plugin.Instance.Log.LogWarning("[NAMES] keeping previous valid mappings: " + error.Message); }
    }
    private static Dictionary<uint, string> BuildDefaults(List<NameGroup> groups)
    {
        if (groups == null || groups.Count > 1024) throw new FormatException("Invalid default name groups.");
        var result = new Dictionary<uint, string>();
        foreach (var group in groups)
        {
            if (group.IDs == null || group.IDs.Count > 1024 || string.IsNullOrWhiteSpace(group.Name) || group.Name.Length > 96 || group.Name.Contains('\n') || group.Name.Contains('\r')) throw new FormatException("Invalid name group.");
            foreach (uint id in group.IDs) if (id != 0) result[id] = group.Name;
        }
        if (result.Count > 4096) throw new FormatException("Default map exceeds 4096 IDs.");
        return result;
    }
    private sealed class NameFile
    {
        public NameFile() { }
        public string Source { get; set; }
        public bool UseHikariaDefaults { get; set; } = true;
        public List<NameGroup> Names { get; set; }
        public List<EnemyNameRule> Rules { get; set; } = new();
    }
    private sealed class NameGroup
    {
        public NameGroup() { }
        public List<uint> IDs { get; set; }
        public string Name { get; set; }
    }
}
