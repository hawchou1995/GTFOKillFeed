using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

// 1.2.60: ClassInjector (Il2CppInterop.Runtime 1.4.1) walks every DECLARED INSTANCE method of an injected
// MonoBehaviour: Type.GetMethods(DeclaredOnly | Instance | Public | NonPublic), then IsMethodEligible.
// IsMethodEligible only rejects [HideFromIl2Cpp], Finalize, static (already excluded) and unsupported
// return/parameter types; IsTypeSupported accepts ANY value type, so 1.2.59's
// MatchLimb(bool, Vector3, out LimbProof) stayed eligible, reached ConvertMethodInfo and crashed in the
// byref branch: GetNativeClassPointer(LimbProof) == 0 -> il2cpp_class_get_type(0) -> wrapped null native
// type -> NullReferenceException. This gate reads the compiled assembly (including compiler-generated
// methods) with the same rule: every non-callback instance method of HitMarkerHud must carry
// [HideFromIl2Cpp]; only the IntPtr constructor and the Unity callbacks stay visible.
internal static class InjectionSafetyTests
{
    private static readonly string[] UnityCallbacks = { "Update", "OnGUI" };

    internal static void Run(Action<bool, string> check)
    {
        string dll = Path.Combine(ProjectRoot(), "bin", "Release", "GTFOKillFeed.dll");
        check(File.Exists(dll), "inject 1.2.60: compiled GTFOKillFeed.dll exists for the ClassInjector signature gate");
        if (!File.Exists(dll)) return;
        using var stream = File.OpenRead(dll);
        using var pe = new PEReader(stream);
        MetadataReader reader = pe.GetMetadataReader();

        TypeDefinitionHandle found = default;
        bool hasHud = false;
        foreach (TypeDefinitionHandle handle in reader.TypeDefinitions)
        {
            TypeDefinition candidate = reader.GetTypeDefinition(handle);
            if (reader.GetString(candidate.Namespace) + "." + reader.GetString(candidate.Name) == "HawChow.GTFOKillFeed.HitMarkerHud")
            {
                found = handle;
                hasHud = true;
                break;
            }
        }
        check(hasHud, "inject 1.2.60: compiled HitMarkerHud type exists");
        if (!hasHud) return;

        TypeDefinition hud = reader.GetTypeDefinition(found);
        bool sawMatchLimb = false;
        int hiddenHelpers = 0;
        foreach (MethodDefinitionHandle methodHandle in hud.GetMethods())
        {
            MethodDefinition method = reader.GetMethodDefinition(methodHandle);
            string name = reader.GetString(method.Name);
            bool isStatic = (method.Attributes & MethodAttributes.Static) != 0;
            bool isCtor = (method.Attributes & MethodAttributes.SpecialName) != 0 && name == ".ctor";
            bool hidden = HasHideFromIl2Cpp(reader, method);
            bool callback = Array.IndexOf(UnityCallbacks, name) >= 0;
            if (name == "MatchLimb" || name.StartsWith("<MatchLimb>", StringComparison.Ordinal)) sawMatchLimb = true;

            // ClassInjector only walks declared INSTANCE methods (GetMethods excludes constructors, and
            // the static flag is not in BindingFlags 54). The IntPtr constructor is handled separately.
            if (isStatic || isCtor) continue;
            if (callback)
            {
                check(!hidden, "inject 1.2.60: Unity callback HitMarkerHud." + name + " stays visible to IL2CPP");
                continue;
            }
            check(hidden, "inject 1.2.60: exported instance method HitMarkerHud." + name
                + " must be [HideFromIl2Cpp] (ClassInjector must never convert a managed helper signature)");
            if (hidden) hiddenHelpers++;
        }
        check(sawMatchLimb, "inject 1.2.60: 1.2.59 sentry helper MatchLimb is present (hidden, not deleted)");
        check(hiddenHelpers > 0, "inject 1.2.60: managed HitMarkerHud helpers are hidden from IL2CPP");
        check(CountVisibleCallbacks(reader, hud) == 2,
            "inject 1.2.60: HitMarkerHud keeps exactly Update and OnGUI visible for Unity");

        // ---- Plugin.Load isolation: a failed HitMarkerHud registration/attach must not abort Load ----
        string plugin = Source("Plugin.cs");
        string register = Slice(plugin, "private static bool RegisterComponent<T>", "// Bounded receipts");
        check(register.Contains("private static bool RegisterComponent<T>") && register.Contains("try")
            && register.Contains("ClassInjector.RegisterTypeInIl2Cpp<T>();") && register.Contains("catch (Exception error)")
            && register.Contains("return false;") && register.Contains("IsTypeRegisteredInIl2Cpp(typeof(T))")
            && register.Contains("return registered;"),
            "inject 1.2.60: RegisterComponent<T> isolates ClassInjector failures and returns the registration verdict");
        string load = Slice(plugin, "bool killHudRegistered = RegisterComponent<KillHud>(Log);", "KillTracker.LogPatchReceipts(harmony, Log);");
        check(load.Length > 0
            && load.Contains("bool killHudRegistered = RegisterComponent<KillHud>(Log);")
            && load.Contains("bool corpseRegistered = RegisterComponent<CorpseVisualLease>(Log);")
            && load.Contains("bool hitMarkerRegistered = RegisterComponent<HitMarkerHud>(Log);")
            && load.Contains("if (killHudRegistered) KillHud.Instance = AddComponent<KillHud>();")
            && load.Contains("if (hitMarkerRegistered)") && load.Contains("HitMarkerHud.Instance = AddComponent<HitMarkerHud>();")
            && load.Contains("HitMarkerHud.Instance = null;")
            && load.Contains("if (hitMarkerAttached) HitMarkerHud.ApplyPatches(harmony, Log);")
            && load.Contains("custom hit/kill lines disabled; vanilla indicators stay"),
            "inject 1.2.60: HitMarkerHud registration/attach failure is logged and only its own custom lines fall back to vanilla");
        check(load.Contains("\n        harmony.PatchAll(typeof(Plugin).Assembly);")
            && load.IndexOf("harmony.PatchAll(typeof(Plugin).Assembly);", StringComparison.Ordinal) > 0
            && load.IndexOf("harmony.PatchAll(typeof(Plugin).Assembly);", StringComparison.Ordinal) < load.IndexOf("if (hitMarkerAttached) HitMarkerHud.ApplyPatches(", StringComparison.Ordinal)
            && load.Contains("HawCoreHealthLink.Attach(") && load.Contains("HawCoreHostKillsLink.Attach(")
            && load.Contains("KillTracker.Reset(\"plugin-load\");") && load.Contains("EnemyNames.Initialize();"),
            "inject 1.2.60: Harmony PatchAll, cards/score/counter/enemy-bar HUD, diagnostics and HawCore network links still run regardless of HitMarkerHud");
        string failBlock = Slice(load, "if (!hitMarkerAttached)", "var harmony = new Harmony(PluginInfo.Guid);");
        check(reader.GetAssemblyDefinition().Version.ToString() == "1.2.60.0",
            "inject 1.2.60: compiled GTFOKillFeed.dll is version 1.2.60.0");
        check(failBlock.Length > 0 && !failBlock.Contains("return;") && !failBlock.Contains("throw"),
            "inject 1.2.60: the HitMarkerHud failure path only logs and falls back, it never aborts Load");
    }

    private static bool HasHideFromIl2Cpp(MetadataReader reader, MethodDefinition method)
    {
        foreach (CustomAttributeHandle handle in method.GetCustomAttributes())
        {
            CustomAttribute attribute = reader.GetCustomAttribute(handle);
            if (attribute.Constructor.Kind == HandleKind.MemberReference)
            {
                MemberReference ctor = reader.GetMemberReference((MemberReferenceHandle)attribute.Constructor);
                if (ctor.Parent.Kind == HandleKind.TypeReference)
                {
                    string name = reader.GetString(reader.GetTypeReference((TypeReferenceHandle)ctor.Parent).Name);
                    if (name == "HideFromIl2CppAttribute") return true;
                }
            }
            else if (attribute.Constructor.Kind == HandleKind.MethodDefinition)
            {
                MethodDefinition ctor = reader.GetMethodDefinition((MethodDefinitionHandle)attribute.Constructor);
                TypeDefinition owner = reader.GetTypeDefinition(ctor.GetDeclaringType());
                if (reader.GetString(owner.Name) == "HideFromIl2CppAttribute") return true;
            }
        }
        return false;
    }

    private static int CountVisibleCallbacks(MetadataReader reader, TypeDefinition hud)
    {
        int visible = 0;
        foreach (MethodDefinitionHandle handle in hud.GetMethods())
        {
            MethodDefinition method = reader.GetMethodDefinition(handle);
            string name = reader.GetString(method.Name);
            if ((method.Attributes & MethodAttributes.Static) != 0) continue;
            if (Array.IndexOf(UnityCallbacks, name) >= 0 && !HasHideFromIl2Cpp(reader, method)) visible++;
        }
        return visible;
    }

    private static string ProjectRoot()
    {
        DirectoryInfo root = SourceLayout.ProjectDir();
        if (root == null) throw new InvalidOperationException("killfeed source root missing");
        return root.FullName;
    }

    private static string Source(string name) => File.ReadAllText(Path.Combine(SourceLayout.SourceDir().FullName, name)).Replace("\r\n", "\n");

    private static string Slice(string text, string start, string end)
    {
        int a = text.IndexOf(start, StringComparison.Ordinal);
        if (a < 0) return string.Empty;
        int b = text.IndexOf(end, a + start.Length, StringComparison.Ordinal);
        return b > a ? text.Substring(a, b - a) : text.Substring(a);
    }
}
