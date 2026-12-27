using System;
using System.IO;
using System.Runtime.CompilerServices;

namespace HawChow.GTFOKillFeed;

// Independent regression tests for the focus ray's observation-window handling (TOA security door case).
// The Smoke project compiles the Unity-free FocusRayPolicy.cs alongside this file, so the real policy
// decisions run as behaviour assertions in the normal Smoke suite, not just as source gates. The gates
// additionally check that the Unity adapter in EnemyFocus.cs is wired to those policies and fails closed.
internal static class EnemyFocusTests
{
    private const string DefaultSource = "D:/Documents/PI/Games/GTFOKillFeed/EnemyFocus.cs";

#if !FOCUS_NO_AUTORUN
    [ModuleInitializer]
    internal static void AutoRun()
    {
        Run(DefaultCheck);
    }
#endif

    private static void DefaultCheck(bool condition, string name)
    {
        if (!condition) throw new InvalidOperationException("FAIL " + name);
        Console.WriteLine("PASS " + name);
    }

    internal static void Run(Action<bool, string> check)
    {
        string source = ReadSource();
        string code = StripLineComments(source);

        // ---- Behaviour: the real FocusRayPolicy.Resolve over synthetic hit lists -------------------
        FocusRayOutcome o;
        // Transparent window in front of the enemy: only the proven glass pane is skipped, the enemy behind
        // keeps its own distance and no blocker is recorded.
        check(Accepted(Hit(2.8f, window: true), Hit(5.6f, enemy: true), out o)
                && o.NearestIndex == 1 && Near(o.NearestDistance, 5.6f) && o.SkippedWindowHits == 1
                && Near(o.BlockerDistance, 5.6f),
            "focus-ray: glass -> enemy skips the confirmed window and keeps the enemy at 5.6 m");
        // Glass, then a solid door blade, then the enemy: the door blade still blocks.
        check(!Accepted(Hit(2.8f, window: true), Hit(3.0f), Hit(5.6f, enemy: true), out o)
                && Near(o.BlockerDistance, 3.0f) && Near(o.NearestDistance, 5.6f) && o.SkippedWindowHits == 1,
            "focus-ray: glass -> door blade -> enemy is blocked by the door blade at 3.0 m");
        // Glass, then a wall, then the enemy: the wall still blocks.
        check(!Accepted(Hit(2.8f, window: true), Hit(4.5f), Hit(5.6f, enemy: true), out o)
                && Near(o.BlockerDistance, 4.5f),
            "focus-ray: glass -> wall -> enemy is blocked by the wall at 4.5 m");
        // Window frame (solid) in front of the enemy: blocked.
        check(!Accepted(Hit(2.9f), Hit(5.6f, enemy: true), out o) && Near(o.BlockerDistance, 2.9f),
            "focus-ray: solid window frame blocks the enemy behind it");
        // Same door: glass + solid blade + clamps; nearest solid wins.
        check(!Accepted(Hit(2.8f, window: true), Hit(2.95f), Hit(3.4f), Hit(5.6f, enemy: true), out o)
                && Near(o.BlockerDistance, 2.95f),
            "focus-ray: same-door solid blade/clamp still blocks next to the skipped glass");
        // Solid close to the camera.
        check(!Accepted(Hit(0.2f), Hit(5.6f, enemy: true), out o) && Near(o.BlockerDistance, 0.2f),
            "focus-ray: a solid wall at 0.2 m blocks");
        // Sub-centimetre solid: no positive threshold may drop it.
        check(!Accepted(Hit(0.004f), Hit(5.6f, enemy: true), out o) && Near(o.BlockerDistance, 0.004f),
            "focus-ray: a 4 mm solid hit still blocks (no positive distance threshold)");
        // Unknown solid exactly at the origin: blocks everything behind it, never leaks.
        check(!Accepted(Hit(0f), Hit(5.6f, enemy: true), out o) && o.BlockerDistance == 0f
                && Near(o.NearestDistance, 5.6f),
            "focus-ray: an unknown collider at distance 0 blocks the enemy behind it");
        check((o = Resolve(Hit(0f))).NearestIndex == -1 && o.BlockerDistance == 0f,
            "focus-ray: an unknown collider at distance 0 yields no target");
        // Unknown object between camera and enemy (not a window, not an enemy): stays a blocker.
        check(!Accepted(Hit(2.8f), Hit(5.6f, enemy: true), out o) && Near(o.BlockerDistance, 2.8f),
            "focus-ray: an unknown object at 2.8 m blocks");
        // 8x4 door has no window collider at all: the enemy behind is simply the first hit.
        check(Accepted(Hit(5.6f, enemy: true), out o) && Near(o.NearestDistance, 5.6f)
                && o.SkippedWindowHits == 0 && Near(o.BlockerDistance, 5.6f),
            "focus-ray: 8x4 door without a window collider acquires the enemy at 5.6 m with no exception");
        // Normal ray, no window involved.
        check(Accepted(Hit(13.6f, enemy: true), out o) && Near(o.NearestDistance, 13.6f),
            "focus-ray: a normal ray acquires an enemy at 13.6 m");
        check((o = Resolve(Hit(3.0f))).NearestIndex == -1 && Near(o.BlockerDistance, 3.0f),
            "focus-ray: a normal solid-only ray has no target and keeps the blocker at 3.0 m");
        check((o = Resolve()).NearestIndex == -1 && float.IsPositiveInfinity(o.BlockerDistance),
            "focus-ray: an empty hit list has no target and no blocker");
        // The local player's own collider at distance 0 is excluded, never a blocker.
        check(Accepted(Hit(0f, self: true), Hit(5.6f, enemy: true), out o)
                && Near(o.BlockerDistance, 5.6f),
            "focus-ray: the local self hit at distance 0 is skipped and never blocks");
        // Invalid distances are ignored as before.
        check(Accepted(Hit(-1f), Hit(float.NaN), Hit(float.PositiveInfinity), Hit(5.6f, enemy: true), out o)
                && Near(o.BlockerDistance, 5.6f),
            "focus-ray: negative, NaN and infinite distances are ignored");
        // A zero-distance enemy collider is not dropped: it stays the closest hit (old behaviour kept).
        check(Accepted(Hit(0f, enemy: true), out o) && o.NearestDistance == 0f && o.BlockerDistance == 0f,
            "focus-ray: a zero-distance enemy collider is not dropped and stays the nearest hit");
        // Hit order must not matter.
        check(Accepted(Hit(5.6f, enemy: true), Hit(2.8f, window: true), out o)
                && o.NearestIndex == 0 && o.SkippedWindowHits == 1,
            "focus-ray: hit order does not matter for the glass skip");
        // A confirmed window at distance 0 is still just glass and is skipped.
        check(Accepted(Hit(0f, window: true), Hit(5.6f, enemy: true), out o)
                && Near(o.BlockerDistance, 5.6f),
            "focus-ray: a confirmed exclusive window at distance 0 is skipped like any glass pane");
        // Mixed mesh / mixed material is classified as solid, so it blocks.
        check(!Accepted(Hit(2.8f), Hit(5.6f, enemy: true), out o) && Near(o.BlockerDistance, 2.8f),
            "focus-ray: a rejected (mixed/unknown) window collider blocks like solid geometry");
        // Blocker tolerance is unchanged (0.05 m).
        check(!FocusRayPolicy.IsBlocked(3.0f, 2.95f) && FocusRayPolicy.IsBlocked(3.06f, 3.0f),
            "focus-ray: the 0.05 m blocker tolerance is unchanged");

        // ---- Behaviour: WindowColliderPolicy classification ------------------------------------------
        check(WindowColliderPolicy.IsExclusiveTransparentWindow(Glass(true)),
            "focus-window: the exclusive transparent glass probe is accepted");
        check(!WindowColliderPolicy.IsExclusiveTransparentWindow(Glass(false, meshCollider: false)),
            "focus-window: a box/capsule collider on the window node is never skipped");
        check(!WindowColliderPolicy.IsExclusiveTransparentWindow(Glass(false, node: "g_securityDoor_LeftDoor")),
            "focus-window: a solid door blade node is never skipped");
        check(!WindowColliderPolicy.IsExclusiveTransparentWindow(Glass(false, node: "g_SecurityDoorFrame")),
            "focus-window: the door frame node is never skipped");
        check(!WindowColliderPolicy.IsExclusiveTransparentWindow(Glass(false, mesh: "g_securityDoor_LeftDoor")),
            "focus-window: a merged door mesh is never skipped");
        check(!WindowColliderPolicy.IsExclusiveTransparentWindow(Glass(false, meshMatchesFilter: false)),
            "focus-window: a collider mesh that is not the rendered glass mesh is never skipped");
        check(!WindowColliderPolicy.IsExclusiveTransparentWindow(Glass(false, subMeshes: 2)),
            "focus-window: a multi-submesh collision mesh is never skipped");
        check(!WindowColliderPolicy.IsExclusiveTransparentWindow(Glass(false, materials: 2)),
            "focus-window: a multi-material window node is never skipped");
        check(!WindowColliderPolicy.IsExclusiveTransparentWindow(Glass(false, material: "securityDoor_4x4_bulkhead")),
            "focus-window: an opaque door-blade material is never skipped");
        check(!WindowColliderPolicy.IsExclusiveTransparentWindow(Glass(false, material: "securityDoor_8x4_tech_bulkhead")),
            "focus-window: the opaque 8x4 frame material is never skipped");
        check(!WindowColliderPolicy.IsExclusiveTransparentWindow(Glass(false, collidersOnNode: 2)),
            "focus-window: a window node carrying an extra collider is never skipped");
        check(!WindowColliderPolicy.IsExclusiveTransparentWindow(Glass(false, collidersOnNode: 0)),
            "focus-window: a missing collider count is never treated as glass");
        // Native identity of the two meshes must be non-null, non-zero and equal.
        check(!WindowColliderPolicy.IsExclusiveTransparentWindow(Glass(true, colliderPointer: IntPtr.Zero, autoPointers: false)),
            "focus-window: a zero native collider mesh pointer is never skipped");
        check(!WindowColliderPolicy.IsExclusiveTransparentWindow(Glass(true, filterPointer: IntPtr.Zero, autoPointers: false)),
            "focus-window: a zero native filter mesh pointer is never skipped");
        check(!WindowColliderPolicy.IsExclusiveTransparentWindow(Glass(true, colliderPointer: new IntPtr(7), filterPointer: new IntPtr(8), autoPointers: false)),
            "focus-window: different non-zero native mesh pointers are never skipped");
        // Source gates: the production Scan must route through the shared policies, keep the original
        // blocker gate, carry no positive distance threshold, and never allowlist a door prefab or layer.
        check(code.Contains("FocusRayPolicy.Resolve(HitBuffer, used)"),
            "focus-source: Scan resolves hits through FocusRayPolicy.Resolve");
        check(code.Contains("WindowColliderPolicy.IsExclusiveTransparentWindow(probe)"),
            "focus-source: collider classification goes through WindowColliderPolicy");
        check(code.Contains("FocusRayPolicy.IsBlocked(nearestDistance, blocker)"),
            "focus-source: the accept gate uses FocusRayPolicy.IsBlocked with the original tolerance");
        check(!code.Contains("FocusHitPolicy") && !code.Contains("MinHitDistanceMetres") && !code.Contains("IsUsableHit"),
            "focus-source: the unsupported positive distance threshold is gone");
        check(!code.Contains("securityDoor_4x4_tech") && !code.Contains("securityDoor_8x4_tech")
                && !code.Contains("gate_4x4_security_door") && !code.Contains("gate_8x4_security_door"),
            "focus-source: no door prefab name is allowlisted");
        check(!code.Contains("LAYER_SECURITY_DOOR") && !code.Contains("MASK_DOOR"),
            "focus-source: no whole-layer door bypass is introduced");
        check(code.Contains("GetComponentInParent<EnemyAgent>()") && code.Contains("IsChildOf(_playerRoot)"),
            "focus-source: enemy resolution and self-exclusion are unchanged");
        check(code.Contains("focus-scan;") && code.Contains("blocker=") && code.Contains("target=")
                && code.Contains("EnemyBarLogFocus") && code.Contains("ScanDiagnosticBudget.TryUse(")
                && code.Contains("0.###"),
            "focus-source: the opt-in bounded scan diagnostic reports blocker and target at three decimals");
        // Adapter wiring gates: native class cast, native pointer identity, and no fallback diagnostic pollution.
        check(code.Contains("collider.TryCast<MeshCollider>()") && !code.Contains("collider as MeshCollider"),
            "focus-source: MeshCollider is resolved with TryCast, not a managed `as` cast");
        check(code.Contains("ColliderMeshPointer = sharedPointer") && code.Contains("FilterMeshPointer = filterPointer")
                && code.Contains("shared.Pointer") && code.Contains("filterMesh.Pointer")
                && !code.Contains("ReferenceEquals(shared, filter.sharedMesh)"),
            "focus-source: collider/filter mesh match uses non-null non-zero native pointer identity");
        check(code.Contains("bool recordDiagnostic") && code.Contains("if (recordDiagnostic)")
                && code.Contains("recordDiagnostic: false") && code.Contains("blocker = curatedBlocker;"),
            "focus-source: the fallback scan never pollutes primary scan diagnostics or blocker");
    }

    private static FocusRayHit Hit(float distance, bool enemy = false, bool window = false, bool self = false)
        => new FocusRayHit { Distance = distance, IsEnemy = enemy, IsExclusiveTransparentWindow = window, IsSelf = self };

    private static FocusRayOutcome Resolve(params FocusRayHit[] hits)
    {
        return FocusRayPolicy.Resolve(hits, hits.Length);
    }

    private static bool Accepted(params FocusRayHit[] hits)
    {
        return Accepted(hits, out _);
    }

    private static bool Accepted(FocusRayHit[] hits, out FocusRayOutcome outcome)
    {
        outcome = FocusRayPolicy.Resolve(hits, hits.Length);
        if (outcome.NearestIndex < 0) return false;
        return !FocusRayPolicy.IsBlocked(outcome.NearestDistance, outcome.BlockerDistance);
    }

    private static bool Accepted(FocusRayHit a, out FocusRayOutcome outcome) => Accepted(new[] { a }, out outcome);
    private static bool Accepted(FocusRayHit a, FocusRayHit b, out FocusRayOutcome outcome) => Accepted(new[] { a, b }, out outcome);
    private static bool Accepted(FocusRayHit a, FocusRayHit b, FocusRayHit c, out FocusRayOutcome outcome) => Accepted(new[] { a, b, c }, out outcome);
    private static bool Accepted(FocusRayHit a, FocusRayHit b, FocusRayHit c, FocusRayHit d, out FocusRayOutcome outcome) => Accepted(new[] { a, b, c, d }, out outcome);
    private static bool Accepted(FocusRayHit a, FocusRayHit b, FocusRayHit c, FocusRayHit d, FocusRayHit e, out FocusRayOutcome outcome) => Accepted(new[] { a, b, c, d, e }, out outcome);
    private static bool Accepted(FocusRayHit a, FocusRayHit b, FocusRayHit c, FocusRayHit d, FocusRayHit e, FocusRayHit f, out FocusRayOutcome outcome) => Accepted(new[] { a, b, c, d, e, f }, out outcome);

    private static WindowColliderProbe Glass(bool valid, string node = "g_securityDoor_window",
        string mesh = "g_securityDoor_window", bool meshCollider = true, bool meshMatchesFilter = true,
        int subMeshes = 1, int materials = 1, string material = "securityDoor_window", int collidersOnNode = 1,
        IntPtr colliderPointer = default, IntPtr filterPointer = default, bool autoPointers = true)
    {
        if (autoPointers)
        {
            colliderPointer = new IntPtr(1);
            filterPointer = meshMatchesFilter ? new IntPtr(1) : new IntPtr(2);
        }
        return new WindowColliderProbe
        {
            IsMeshCollider = meshCollider,
            NodeName = node,
            MeshName = mesh,
            ColliderMeshPointer = colliderPointer,
            FilterMeshPointer = filterPointer,
            SubMeshCount = subMeshes,
            MaterialCount = materials,
            MaterialName = material,
            ColliderCountOnNode = collidersOnNode,
        };
    }

    private static bool Near(float a, float b, float tolerance = 0.0005f) => Math.Abs(a - b) <= tolerance;

    private static string StripLineComments(string text)
    {
        var lines = text.Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            int cut = lines[i].IndexOf("//", StringComparison.Ordinal);
            if (cut >= 0) lines[i] = lines[i].Substring(0, cut);
        }
        return string.Join("\n", lines);
    }

    private static string ReadSource()
    {
        string env = Environment.GetEnvironmentVariable("ENEMY_FOCUS_SOURCE");
        if (!string.IsNullOrEmpty(env) && File.Exists(env)) return File.ReadAllText(env);
        if (File.Exists(DefaultSource)) return File.ReadAllText(DefaultSource);
        DirectoryInfo dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            string candidate = Path.Combine(dir.FullName, "EnemyFocus.cs");
            if (File.Exists(candidate)) return File.ReadAllText(candidate);
            dir = dir.Parent;
        }
        throw new FileNotFoundException("EnemyFocus.cs not found from " + AppContext.BaseDirectory);
    }
}
