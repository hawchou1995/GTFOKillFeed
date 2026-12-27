using System;

namespace HawChow.GTFOKillFeed;

// Focus-ray hit resolution, kept free of Unity types so the regression suite can run the real decisions
// off-engine. Only a collider proven to be the exclusive transparent glass pane of a security-door
// observation window may be skipped; every other hit (door blade, frame, wall, unknown object, mixed
// mesh, and any hit at distance 0) stays a blocker, so a zero-distance solid hit blocks everything behind
// it instead of leaking. No positive distance threshold is used: the log's 0.0m is one-decimal rounded.
internal struct FocusRayHit
{
    internal float Distance;
    internal bool IsSelf;
    internal bool IsEnemy;
    internal bool IsExclusiveTransparentWindow;
}

internal struct FocusRayOutcome
{
    internal int NearestIndex;
    internal float NearestDistance;
    internal int BlockerIndex;
    internal float BlockerDistance;
    internal int EnemyHits;
    internal int SkippedWindowHits;
}

internal static class FocusRayPolicy
{
    internal const float BlockerTolerance = 0.05f;

    internal static FocusRayOutcome Resolve(FocusRayHit[] hits, int count)
    {
        var outcome = new FocusRayOutcome
        {
            NearestIndex = -1,
            NearestDistance = float.PositiveInfinity,
            BlockerIndex = -1,
            BlockerDistance = float.PositiveInfinity,
        };
        if (hits == null || count <= 0) return outcome;
        int bounded = count < hits.Length ? count : hits.Length;
        for (int i = 0; i < bounded; i++)
        {
            FocusRayHit hit = hits[i];
            if (hit.IsSelf) continue;
            if (!IsFiniteDistance(hit.Distance) || hit.Distance < 0f) continue;
            // Only a collider proven to be the exclusive transparent glass pane is skipped. Every other
            // hit (solid blade, frame, wall, unknown object, mixed mesh, and any hit at distance 0) stays
            // a blocker, so a zero-distance solid hit blocks everything behind it instead of leaking.
            if (hit.IsExclusiveTransparentWindow)
            {
                outcome.SkippedWindowHits++;
                continue;
            }
            if (hit.Distance < outcome.BlockerDistance)
            {
                outcome.BlockerDistance = hit.Distance;
                outcome.BlockerIndex = i;
            }
            if (!hit.IsEnemy) continue;
            outcome.EnemyHits++;
            if (hit.Distance < outcome.NearestDistance)
            {
                outcome.NearestDistance = hit.Distance;
                outcome.NearestIndex = i;
            }
        }
        return outcome;
    }

    internal static bool IsFiniteDistance(float distance)
        => !float.IsNaN(distance) && !float.IsInfinity(distance);

    // Same acceptance gate as before: a real blocker in front of the enemy refuses focus.
    internal static bool IsBlocked(float nearestDistance, float blockerDistance)
        => nearestDistance > blockerDistance + BlockerTolerance;
}

// Whether a collider is the exclusive transparent glass pane of a security-door observation window.
// Resource evidence (sharedassets23 prefab): the g_securityDoor_window node of securityDoor_4x4_tech is a
// leaf carrying MeshFilter + MeshRenderer(material securityDoor_window) + one convex MeshCollider whose
// sharedMesh is that same g_securityDoor_window mesh (single submesh, single transparent material). The
// door blades, clamps and frame each own different solid meshes/materials, and the 8x4 window has no
// collider at all. Anything less certain (other node/mesh/material names, a collider mesh that is not the
// rendered glass mesh, several submeshes/materials, a non-mesh collider, extra colliders on the node) is
// never skipped.
internal struct WindowColliderProbe
{
    internal bool IsMeshCollider;
    internal string NodeName;
    internal string MeshName;
    // IL2CPP can hand out different managed wrappers for the same native Mesh, so managed
    // ReferenceEquals fails closed; only equal non-null, non-zero native pointers prove identity.
    internal IntPtr ColliderMeshPointer;
    internal IntPtr FilterMeshPointer;
    internal int SubMeshCount;
    internal int MaterialCount;
    internal string MaterialName;
    internal int ColliderCountOnNode;
}

internal static class WindowColliderPolicy
{
    internal const string WindowNodeName = "g_securityDoor_window";
    internal const string WindowMeshName = "g_securityDoor_window";
    internal const string WindowMaterialName = "securityDoor_window";

    internal static bool IsExclusiveTransparentWindow(WindowColliderProbe probe)
    {
        if (!probe.IsMeshCollider) return false;
        if (!string.Equals(probe.NodeName, WindowNodeName, StringComparison.Ordinal)) return false;
        if (!string.Equals(probe.MeshName, WindowMeshName, StringComparison.Ordinal)) return false;
        if (probe.ColliderMeshPointer == IntPtr.Zero || probe.FilterMeshPointer == IntPtr.Zero
            || probe.ColliderMeshPointer != probe.FilterMeshPointer) return false;
        if (probe.SubMeshCount != 1) return false;
        if (probe.MaterialCount != 1) return false;
        if (!string.Equals(probe.MaterialName, WindowMaterialName, StringComparison.Ordinal)) return false;
        if (probe.ColliderCountOnNode != 1) return false;
        return true;
    }
}
