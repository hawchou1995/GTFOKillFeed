using System;
#if !FOCUS_POLICY_ONLY
using System.Collections.Generic;
using System.Globalization;
using Enemies;
using GameData;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using Player;
using UnityEngine;
#endif

namespace HawChow.GTFOKillFeed;

#if !FOCUS_POLICY_ONLY
// Resolves the one enemy the crosshair is actually pointing at, and the world point above its head.
// Everything here is read-only: no damage calls, no network packets, no Harmony patches.
internal static class EnemyFocus
{
    private const int RayBufferSize = 48;
    private const float HeadPaddingMetres = 0.12f;
    // Renderer bounds in GTFO can be inflated by clothing and effect renderers to several metres,
    // sometimes tens of metres, so they are only trusted inside this window around the anchor.
    private const float MaxBoundsAboveHeadMetres = 2f;
    private const float MaxBoundsAboveRootMetres = 6f;
    private const float MaxBoundsBelowAnchorMetres = 0.6f;
    private const float FallbackBodyHeightMetres = 1.6f;

    private static readonly Il2CppStructArray<RaycastHit> Hits = new(new RaycastHit[RayBufferSize]);
    private static Transform _playerRoot;
    // Bounded per-target cache (review F4): several head consumers run every frame (up to twelve head
    // icons, the focus bar, the downed teammate marks), so a single slot re-enumerated every Renderer
    // whenever two targets alternated. HeadBoundsCache keeps one sample per target for its window.
    private static readonly HeadBoundsCache Bounds = new();

    internal static EnemyAgent Target { get; private set; }
    internal static float Distance { get; private set; }
    // 1.2.38: straight-line distance (metres) between the local player and the focused enemy, in the same sense the
    // kill card prints. `Distance` above stays the crosshair ray length that gates focus, so the hiding rules do not
    // change; this value is only ever what the column displays.
    internal static float PlayerDistance { get; private set; }
    internal static string Reason { get; private set; } = "idle";
    internal static int MaskValue { get; private set; }
    internal static int HitsSeen { get; private set; }
    internal static int EnemyHits { get; private set; }
    internal static bool GlueGunWielded { get; private set; }
    // Where the crosshair ray actually landed on the focused enemy, and what that collider belongs to.
    // The bar's focus outline is decided from these three values only.
    internal static Vector3 HitPoint { get; private set; }
    internal static bool HitIsWeakspot { get; private set; }
    internal static float BackDot { get; private set; } = float.NaN;
    // Scan bookkeeping for the bounded diagnostic: the nearest solid blocker and the target hit that
    // produced this frame's outcome, plus how many exclusive transparent window hits were skipped.
    internal static int SkippedWindowHits => _skippedWindowHits;
    private static readonly FocusRayHit[] HitBuffer = new FocusRayHit[RayBufferSize];
    private static readonly EnemyAgent[] HitEnemies = new EnemyAgent[RayBufferSize];
    private static readonly Collider[] HitColliders = new Collider[RayBufferSize];
    private static readonly Vector3[] HitPoints = new Vector3[RayBufferSize];
    private static int _skippedWindowHits;
    private static float _firstBlockerDistance = float.PositiveInfinity;
    private static string _firstBlockerName = string.Empty;
    private static float _targetHitDistance = float.PositiveInfinity;
    private static string _targetHitName = string.Empty;
    private static float _scanLogAt = float.NegativeInfinity;
    private static readonly DiagnosticBudget ScanDiagnosticBudget = new();
    internal static void Reset()
    {
        Target = null;
        GlueGunWielded = false;
        Distance = 0f;
        PlayerDistance = 0f;
        Reason = "idle";
        ClearSilhouette();
        HitsSeen = 0;
        EnemyHits = 0;
        Bounds.Clear();
        HitPoint = Vector3.zero;
        HitIsWeakspot = false;
        BackDot = float.NaN;
        ResetScanDiagnostic();
        _scanLogAt = float.NegativeInfinity;
    }

    internal static void Update(float configuredMaxDistance)
    {
        GlueGunWielded = false;
        Target = null;
        Distance = 0f;
        PlayerDistance = 0f;
        HitsSeen = 0;
        EnemyHits = 0;
        HitPoint = Vector3.zero;
        HitIsWeakspot = false;
        BackDot = float.NaN;
        ResetScanDiagnostic();
        float maxDistance = BarPolicy.MaxDistance(configuredMaxDistance);
        try
        {
            if (!PlayerManager.HasLocalPlayerAgent())
            {
                Reason = "no-local-player";
                return;
            }
            PlayerAgent player = PlayerManager.GetLocalPlayerAgent();
            if (player == null)
            {
                Reason = "no-local-player";
                return;
            }
            if (!player.IsLocallyOwned)
            {
                Reason = "not-local-owner";
                return;
            }
            try
            {
                // WieldedItem is typed ItemEquippable, so the shared probe must compare native classes.
                GlueGunWielded = GlueGunWield.IsHeld(player.FPItemHolder);
            }
            catch { GlueGunWielded = false; }
            FPSCamera fpsCamera = player.FPSCamera;
            if (fpsCamera == null)
            {
                Reason = "no-camera";
                return;
            }
            Vector3 origin = fpsCamera.CameraRayPos;
            if (!KillPolicy.IsFinite(origin.x) || !KillPolicy.IsFinite(origin.y) || !KillPolicy.IsFinite(origin.z) || origin.sqrMagnitude < 0.0001f)
                origin = fpsCamera.Position;
            Vector3 direction = fpsCamera.CameraRayDir;
            if (!KillPolicy.IsFinite(direction.x) || !KillPolicy.IsFinite(direction.y) || !KillPolicy.IsFinite(direction.z) || direction.sqrMagnitude < 0.0001f)
                direction = fpsCamera.Forward;
            if (!KillPolicy.IsFinite(origin.x) || !KillPolicy.IsFinite(origin.y) || !KillPolicy.IsFinite(origin.z) ||
                !KillPolicy.IsFinite(direction.x) || !KillPolicy.IsFinite(direction.y) || !KillPolicy.IsFinite(direction.z) ||
                direction.sqrMagnitude < 0.0001f)
            {
                Reason = "no-ray";
                return;
            }
            direction = direction.normalized;
            _playerRoot = player.transform;

            int mask = LayerManager.MASK_BULLETWEAPON_RAY
                | LayerManager.MASK_CAMERA_RAY
                | LayerManager.MASK_ENEMY
                | LayerManager.MASK_ENEMY_DAMAGABLE;
            MaskValue = mask;

            Scan(origin, direction, maxDistance, mask, out EnemyAgent nearest, out float nearestDistance, out float blocker, out Vector3 nearestPoint, out Collider nearestCollider, recordDiagnostic: true);
            if (nearest == null)
            {
                // No enemy collider answered the curated masks, so probe the enemy layers directly.
                // The curated pass still supplies the blocker distance, so the fallback can never
                // reveal an enemy that is actually behind geometry.
                float curatedBlocker = blocker;
                int enemyMask = LayerBit(LayerManager.LAYER_ENEMY)
                    | LayerBit(LayerManager.LAYER_ENEMY_DAMAGABLE)
                    | LayerManager.MASK_ENEMY
                    | LayerManager.MASK_ENEMY_DAMAGABLE;
                Scan(origin, direction, maxDistance, enemyMask, out EnemyAgent fallback, out float fallbackDistance, out _, out Vector3 fallbackPoint, out Collider fallbackCollider, recordDiagnostic: false);
                if (fallback != null && fallbackDistance <= curatedBlocker + FocusRayPolicy.BlockerTolerance)
                {
                    nearest = fallback;
                    nearestDistance = fallbackDistance;
                    blocker = curatedBlocker;
                    nearestPoint = fallbackPoint;
                    nearestCollider = fallbackCollider;
                }
            }

            if (nearest == null)
            {
                Reason = "no-enemy";
                return;
            }
            if (FocusRayPolicy.IsBlocked(nearestDistance, blocker))
            {
                Reason = "blocked";
                return;
            }
            if (!IsAlive(nearest))
            {
                Reason = "target-not-alive";
                return;
            }
            Target = nearest;
            CaptureHitGeometry(nearest, nearestPoint, nearestCollider);
            Distance = nearestDistance;
            // 1.2.38: the number the column PRINTS is the straight-line distance between the local player and the
            // enemy - the same pair of world positions KillTracker uses for the kill card - not the crosshair ray hit
            // length, which measures one collider along the view ray and was never what the player reads.
            PlayerDistance = Vector3.Distance(player.transform.position, nearest.transform.position);
            Reason = "enemy";
        }
        catch (Exception error)
        {
            Target = null;
            Distance = 0f;
            Reason = "error:" + error.GetType().Name;
        }
        finally
        {
            ReportScanDiagnostic();
        }
    }

    private static void Scan(Vector3 origin, Vector3 direction, float maxDistance, int mask,
        out EnemyAgent nearest, out float nearestDistance, out float blocker,
        out Vector3 nearestPoint, out Collider nearestCollider, bool recordDiagnostic)
    {
        nearest = null;
        nearestDistance = float.PositiveInfinity;
        blocker = float.PositiveInfinity;
        nearestPoint = Vector3.zero;
        nearestCollider = null;
        int count = Physics.RaycastNonAlloc(origin, direction, Hits, maxDistance, mask, QueryTriggerInteraction.Ignore);
        if (count <= 0) return;
        if (recordDiagnostic) HitsSeen += count;
        int bounded = count < Hits.Length ? count : Hits.Length;
        if (bounded > HitBuffer.Length) bounded = HitBuffer.Length;
        int used = 0;
        for (int i = 0; i < bounded; i++)
        {
            RaycastHit hit = Hits[i];
            Collider collider = hit.collider;
            if (collider == null) continue;
            Transform hitTransform = collider.transform;
            if (hitTransform == null) continue;
            bool self = IsSelf(hitTransform);
            EnemyAgent enemy = self ? null : Resolve(collider);
            HitBuffer[used] = new FocusRayHit
            {
                Distance = hit.distance,
                IsSelf = self,
                IsEnemy = enemy != null,
                IsExclusiveTransparentWindow = !self && IsExclusiveTransparentWindow(collider),
            };
            HitEnemies[used] = enemy;
            HitColliders[used] = collider;
            HitPoints[used] = hit.point;
            used++;
        }
        if (used <= 0) return;
        FocusRayOutcome outcome = FocusRayPolicy.Resolve(HitBuffer, used);
        blocker = outcome.BlockerDistance;
        if (recordDiagnostic)
        {
            EnemyHits += outcome.EnemyHits;
            _skippedWindowHits += outcome.SkippedWindowHits;
            if (outcome.BlockerIndex >= 0 && outcome.BlockerDistance < _firstBlockerDistance)
            {
                _firstBlockerDistance = outcome.BlockerDistance;
                _firstBlockerName = SafeName(HitColliders[outcome.BlockerIndex]);
            }
        }
        if (outcome.NearestIndex >= 0)
        {
            nearest = HitEnemies[outcome.NearestIndex];
            nearestDistance = outcome.NearestDistance;
            nearestPoint = HitPoints[outcome.NearestIndex];
            nearestCollider = HitColliders[outcome.NearestIndex];
            if (recordDiagnostic && outcome.NearestDistance < _targetHitDistance)
            {
                _targetHitDistance = outcome.NearestDistance;
                _targetHitName = SafeName(nearestCollider);
            }
        }
    }

    // Gathers the resource-proven fields of a candidate collider and hands them to the pure window policy.
    // The cheap mesh-collider + node-name test runs first, so ordinary walls/doors never pay for component
    // lookups; anything that cannot be proven to be the exclusive transparent glass pane stays a blocker.
    private static bool IsExclusiveTransparentWindow(Collider collider)
    {
        try
        {
            MeshCollider meshCollider = collider.TryCast<MeshCollider>();
            if (meshCollider == null) return false;
            GameObject go = meshCollider.gameObject;
            if (go == null) return false;
            if (!string.Equals(go.name, WindowColliderPolicy.WindowNodeName, StringComparison.Ordinal)) return false;
            MeshFilter filter = go.GetComponent<MeshFilter>();
            MeshRenderer renderer = go.GetComponent<MeshRenderer>();
            if (filter == null || renderer == null) return false;
            Mesh shared = meshCollider.sharedMesh;
            Mesh filterMesh = filter.sharedMesh;
            IntPtr sharedPointer = shared != null ? shared.Pointer : IntPtr.Zero;
            IntPtr filterPointer = filterMesh != null ? filterMesh.Pointer : IntPtr.Zero;
            Material[] materials = renderer.sharedMaterials;
            var probe = new WindowColliderProbe
            {
                IsMeshCollider = true,
                NodeName = go.name,
                MeshName = shared != null ? shared.name : null,
                ColliderMeshPointer = sharedPointer,
                FilterMeshPointer = filterPointer,
                SubMeshCount = shared != null ? shared.subMeshCount : -1,
                MaterialCount = materials != null ? materials.Length : 0,
                MaterialName = materials != null && materials.Length == 1 && materials[0] != null ? materials[0].name : null,
                ColliderCountOnNode = go.GetComponentsInChildren<Collider>(true).Length,
            };
            return WindowColliderPolicy.IsExclusiveTransparentWindow(probe);
        }
        catch { return false; }
    }

    private static void ResetScanDiagnostic()
    {
        _skippedWindowHits = 0;
        _firstBlockerDistance = float.PositiveInfinity;
        _firstBlockerName = string.Empty;
        _targetHitDistance = float.PositiveInfinity;
        _targetHitName = string.Empty;
    }

    private static string SafeName(Collider collider)
    {
        try { return collider != null && !string.IsNullOrEmpty(collider.name) ? collider.name : "?"; }
        catch { return "?"; }
    }

    private static string Metres(float value)
    {
        if (float.IsNaN(value) || float.IsInfinity(value)) return "none";
        return value.ToString("0.###", CultureInfo.InvariantCulture) + "m";
    }

    // Opt-in and rate-limited: only when EnemyBar/LogFocus is on (default off), at most one line per 2 s and
    // at most eight lines per session. Prints the nearest solid blocker and the target hit at three decimals
    // so a real 0.00-0.05 m block cannot be mistaken for zero the way the old one-decimal line could.
    private static void ReportScanDiagnostic()
    {
        try
        {
            if (Plugin.EnemyBarLogFocus == null || !Plugin.EnemyBarLogFocus.Value) return;
            float now = Time.unscaledTime;
            if (now - _scanLogAt < 2f) return;
            if (!ScanDiagnosticBudget.TryUse(8)) return;
            _scanLogAt = now;
            Plugin.Instance?.Log.LogInfo($"[BAR] focus-scan;reason={Reason};hits={HitsSeen};enemyHits={EnemyHits};skippedGlass={_skippedWindowHits};blocker={Metres(_firstBlockerDistance)};blockerCollider={_firstBlockerName};target={Metres(_targetHitDistance)};targetCollider={_targetHitName}");
        }
        catch { }
    }

    // Records the accepted hit for the focus outline. The weakspot test reads the limb the collider
    // belongs to; the back test is the dot of the enemy's forward axis against the direction from the
    // enemy to the hit point. Any failure leaves BackDot NaN, and the policy treats NaN as "not back",
    // so a broken transform can never paint a misleading orange outline.
    private static void CaptureHitGeometry(EnemyAgent enemy, Vector3 point, Collider collider)
    {
        HitPoint = point;
        bool weakspot = false;
        try
        {
            Dam_EnemyDamageLimb limb = collider != null ? collider.GetComponentInParent<Dam_EnemyDamageLimb>() : null;
            if (limb != null) weakspot = limb.m_type == eLimbDamageType.Weakspot;
        }
        catch (Exception) { weakspot = false; }
        HitIsWeakspot = weakspot;
        float dot = float.NaN;
        try
        {
            if (enemy != null)
            {
                Vector3 forward = enemy.transform.forward;
                Vector3 toHit = point - enemy.transform.position;
                dot = FocusOutlinePolicy.DirectionDot(forward.x, forward.y, forward.z, toHit.x, toHit.y, toHit.z);
            }
        }
        catch (Exception) { dot = float.NaN; }
        BackDot = dot;
    }

    private static EnemyAgent Resolve(Collider collider)
    {
        try { return collider.GetComponentInParent<EnemyAgent>(); }
        catch { return null; }
    }

    private static bool IsAlive(EnemyAgent enemy)
    {
        try
        {
            if (enemy == null || !enemy.m_alive) return false;
            Dam_EnemyDamageBase damage = enemy.Damage;
            if (damage == null) return false;
            float health = damage.Health;
            return KillPolicy.IsFinite(health) && health > 0f;
        }
        catch { return false; }
    }

    private static bool IsSelf(Transform candidate)
    {
        if (_playerRoot == null || candidate == null) return false;
        try { return candidate == _playerRoot || candidate.IsChildOf(_playerRoot); }
        catch { return false; }
    }

    private static int LayerBit(int layer) => layer >= 0 && layer < 32 ? 1 << layer : 0;

    // The game's own data-block name, matching what KillTracker already writes into kill cards.
    internal static string RawNameOf(EnemyAgent enemy)
    {
        if (enemy == null) return "Unknown";
        try
        {
            EnemyDataBlock block = GameDataBlockBase<EnemyDataBlock>.GetBlock(enemy.EnemyDataID);
            if (block != null && !string.IsNullOrWhiteSpace(block.name)) return block.name;
        }
        catch { }
        try { return enemy.name; } catch { return "Unknown"; }
    }

    // Reports the enemy's configured weakspot limb, independent of the crosshair's current hit point.
    // Reads every configured weakspot's current runtime multiplier; this includes live mod adjustments.
    internal static string ResolveWeakspotParts(EnemyAgent enemy, string language)
    {
        if (enemy == null) return string.Empty;
        try
        {
            var labels = new List<WeakspotPartMultiplier>();
            var seen = new HashSet<IntPtr>();
            Dam_EnemyDamageLimb head = null;
            try { head = enemy.m_headLimb; } catch { }
            Dam_EnemyDamageBase damage = enemy.Damage;
            var limbs = damage != null ? damage.DamageLimbs : null;
            bool headIncluded = false;
            if (limbs != null)
            {
                for (int i = 0; i < limbs.Length; i++)
                {
                    Dam_EnemyDamageLimb limb = limbs[i];
                    if (limb == null || limb.m_type != eLimbDamageType.Weakspot) continue;
                    IntPtr pointer = SafeLimbPointer(limb);
                    if (pointer != IntPtr.Zero && !seen.Add(pointer)) continue;
                    bool isHead = head != null && SameLimb(limb, head);
                    if (isHead) headIncluded = true;
                    string label = isHead ? BarPolicy.HeadPartLabel(language) : BarPolicy.PartLabel(WeakspotDebugName(limb), language);
                    float multiplier;
                    try { multiplier = limb.m_weakspotDamageMulti; } catch { multiplier = float.NaN; }
                    labels.Add(new WeakspotPartMultiplier(label, multiplier));
                }
            }
            if (!headIncluded && head != null && head.m_type == eLimbDamageType.Weakspot)
            {
                float multiplier;
                try { multiplier = head.m_weakspotDamageMulti; } catch { multiplier = float.NaN; }
                labels.Add(new WeakspotPartMultiplier(BarPolicy.HeadPartLabel(language), multiplier));
            }
            return BarPolicy.WeakspotTags(labels, language);
        }
        catch { return string.Empty; }
    }
    internal static float GlueToleranceOf(EnemyAgent enemy)
    {
        if (enemy == null) return float.NaN;
        try
        {
            GameData.EnemyBalancingDataBlock balancing = enemy.EnemyBalancingData;
            return balancing != null ? balancing.GlueTolerance : float.NaN;
        }
        catch { return float.NaN; }
    }

    private static string WeakspotDebugName(Dam_EnemyDamageLimb limb)
    {
        try { if (!string.IsNullOrWhiteSpace(limb.DebugName)) return limb.DebugName; } catch { }
        try { return limb.transform != null ? limb.transform.name : string.Empty; } catch { return string.Empty; }
    }

    private static IntPtr SafeLimbPointer(Dam_EnemyDamageLimb limb)
    {
        try { return limb != null ? limb.Pointer : IntPtr.Zero; } catch { return IntPtr.Zero; }
    }

    private static bool SameLimb(Dam_EnemyDamageLimb left, Dam_EnemyDamageLimb right)
    {
        if (ReferenceEquals(left, right)) return true;
        IntPtr leftPointer = SafeLimbPointer(left), rightPointer = SafeLimbPointer(right);
        return leftPointer != IntPtr.Zero && leftPointer == rightPointer;
    }


    // ---- 1.2.38: the projected SILHOUETTE the whole column is placed against -----------------------------------------
    // A head point has no width, so "6 px right of the head" stands on the shoulder of anything wide. The column needs
    // the monster's real footprint: the damage-limb COLLIDERS (tighter and cheaper than the renderers, which GTFO
    // inflates with clothing), unioned, clamped to a plausible window around the enemy, cached per target for the same
    // 0.35 s window the head measurement uses, and projected here into ONE screen rectangle.
    private const int SilhouetteSlots = 4;
    private const float SilhouetteRefreshSeconds = 0.35f;
    private const float MaxSilhouetteHalfMetres = 2.5f;

    private struct SilhouetteSlot
    {
        internal int Id;
        internal float At;
        internal Vector3 LocalMin;
        internal Vector3 LocalMax;
        internal bool Filled;
    }

    private static readonly SilhouetteSlot[] SilhouetteCache = new SilhouetteSlot[SilhouetteSlots];
    private static int _silhouetteCursor;

    // Forget the measured contour of ONE object (Setup/Despawn): a pooled clone must never inherit the previous
    // occupant's body, and a despawned enemy must not keep a cached box alive.
    internal static void InvalidateSilhouette(EnemyAgent enemy)
    {
        if (enemy == null) return;
        try
        {
            int id = enemy.GetInstanceID();
            if (id == 0 || id == int.MinValue) return;
            int slot = FindSilhouette(id);
            if (slot >= 0) SilhouetteCache[slot] = default;
        }
        catch { }
    }

    // Conservative screen rectangle of the enemy, rebuilt EVERY FRAME from the cached LOCAL contour and the CURRENT root
    // pose: walking and turning are exact (no 0.35 s lag), and the refresh window now only renews the contour itself,
    // which is what actually changes when a limb animates. Nothing on this path enumerates components.
    internal static bool TryGetScreenBox(EnemyAgent enemy, Camera camera, float headOffsetMetres, out BarPolicy.ScreenBox box)
    {
        box = default;
        if (enemy == null || camera == null) return false;
        Transform root;
        try { root = enemy.transform; } catch { return false; }
        if (root == null) return false;
        if (!TryGetLocalBounds(enemy, root, out Vector3 localMin, out Vector3 localMax)) return false;
        float left = float.PositiveInfinity, right = float.NegativeInfinity;
        float low = float.PositiveInfinity, high = float.NegativeInfinity;
        for (int i = 0; i < 8; i++)
        {
            Vector3 corner = new Vector3(
                (i & 1) == 0 ? localMin.x : localMax.x,
                (i & 2) == 0 ? localMin.y : localMax.y,
                (i & 4) == 0 ? localMin.z : localMax.z);
            Vector3 world;
            try { world = root.TransformPoint(corner); } catch { return false; }
            Vector3 screen = camera.WorldToScreenPoint(world);
            if (screen.z <= 0.1f) return false;
            if (!FiniteVector(screen)) return false;
            if (screen.x < left) left = screen.x;
            if (screen.x > right) right = screen.x;
            if (screen.y < low) low = screen.y;
            if (screen.y > high) high = screen.y;
        }
        int height = Screen.height;
        if (height <= 0) return false;
        float top = height - high;
        float bottom = height - low;
        // HeadOffsetMetres keeps its configured meaning on a RELIABLE contour: it lifts the top further, in metres,
        // exactly as the setting says. This extra point is the only cost of that.
        float offset = KillPolicy.IsFinite(headOffsetMetres) && headOffsetMetres > 0f ? headOffsetMetres : 0f;
        if (offset > 0f)
        {
            Vector3 topCentre = new Vector3((localMin.x + localMax.x) * 0.5f, localMax.y,
                (localMin.z + localMax.z) * 0.5f);
            try
            {
                Vector3 lifted = root.TransformPoint(topCentre) + Vector3.up * offset;
                Vector3 liftedScreen = camera.WorldToScreenPoint(lifted);
                if (liftedScreen.z > 0.1f && FiniteVector(liftedScreen))
                {
                    float liftedTop = height - liftedScreen.y;
                    if (liftedTop < top) top = liftedTop;
                }
            }
            catch { }
        }
        box = new BarPolicy.ScreenBox(left, top, right, bottom, true);
        return box.IsValid;
    }

    // The LOCAL contour, refreshed on the same 0.35 s window as the head measurement. Local space is what makes the
    // per-frame projection both cheap and correct: the box rides the root, so it cannot lag behind the enemy.
    private static bool TryGetLocalBounds(EnemyAgent enemy, Transform root, out Vector3 localMin, out Vector3 localMax)
    {
        localMin = default;
        localMax = default;
        int id;
        try { id = enemy.GetInstanceID(); } catch { id = int.MinValue; }
        float now = Time.unscaledTime;
        int slot = FindSilhouette(id);
        if (slot >= 0 && now >= SilhouetteCache[slot].At && now - SilhouetteCache[slot].At < SilhouetteRefreshSeconds)
        {
            localMin = SilhouetteCache[slot].LocalMin;
            localMax = SilhouetteCache[slot].LocalMax;
            return SilhouetteCache[slot].Filled;
        }
        // A miss is cached as a miss, exactly like the head measurement, so an enemy without usable colliders cannot
        // re-enumerate every frame.
        bool valid = MeasureLocalBounds(enemy, root, out localMin, out localMax);
        StoreSilhouette(id, now, localMin, localMax, valid);
        return valid;
    }

    private static int FindSilhouette(int id)
    {
        if (id == 0 || id == int.MinValue) return -1;
        for (int i = 0; i < SilhouetteCache.Length; i++)
        {
            if (SilhouetteCache[i].At <= 0f) continue;
            if (SilhouetteCache[i].Id == id) return i;
        }
        return -1;
    }

    private static void StoreSilhouette(int id, float now, Vector3 localMin, Vector3 localMax, bool filled)
    {
        if (id == 0 || id == int.MinValue || !KillPolicy.IsFinite(now)) return;
        int slot = FindSilhouette(id);
        if (slot < 0)
        {
            slot = _silhouetteCursor;
            _silhouetteCursor = (_silhouetteCursor + 1) % SilhouetteCache.Length;
        }
        SilhouetteCache[slot].Id = id;
        SilhouetteCache[slot].At = now;
        SilhouetteCache[slot].LocalMin = localMin;
        SilhouetteCache[slot].LocalMax = localMax;
        SilhouetteCache[slot].Filled = filled;
    }

    private static void ClearSilhouette()
    {
        for (int i = 0; i < SilhouetteCache.Length; i++) SilhouetteCache[i] = default;
        _silhouetteCursor = 0;
    }

    // The DAMAGE-limb colliders are the body. A trigger that is not a damage limb is a proximity volume, not the monster,
    // so it is skipped; the union is expressed in ROOT-LOCAL space and clamped to a plausible window, so a stray volume or
    // an inflated clothing collider cannot blow the contour across the screen.
    private static bool MeasureLocalBounds(EnemyAgent enemy, Transform root, out Vector3 localMin, out Vector3 localMax)
    {
        localMin = default;
        localMax = default;
        bool any = false;
        try
        {
            Il2CppArrayBase<Collider> colliders = enemy.GetComponentsInChildren<Collider>(true);
            if (colliders != null)
            {
                for (int i = 0; i < colliders.Length; i++)
                {
                    Collider collider = colliders[i];
                    if (collider == null || !collider.enabled) continue;
                    bool damageLimb;
                    try { damageLimb = collider.GetComponentInParent<Dam_EnemyDamageLimb>() != null; }
                    catch { damageLimb = false; }
                    if (collider.isTrigger && !damageLimb) continue;
                    Bounds bounds = collider.bounds;
                    if (!FiniteVector(bounds.min) || !FiniteVector(bounds.max)) continue;
                    if (bounds.max.x <= bounds.min.x || bounds.max.y <= bounds.min.y || bounds.max.z <= bounds.min.z) continue;
                    for (int corner = 0; corner < 8; corner++)
                    {
                        Vector3 world = new Vector3(
                            (corner & 1) == 0 ? bounds.min.x : bounds.max.x,
                            (corner & 2) == 0 ? bounds.min.y : bounds.max.y,
                            (corner & 4) == 0 ? bounds.min.z : bounds.max.z);
                        Vector3 local = root.InverseTransformPoint(world);
                        if (!FiniteVector(local)) continue;
                        if (!any) { localMin = local; localMax = local; any = true; }
                        else
                        {
                            localMin = Vector3.Min(localMin, local);
                            localMax = Vector3.Max(localMax, local);
                        }
                    }
                }
            }
        }
        catch { return false; }
        if (!any) return false;
        // Conservatism in LOCAL space: the root IS the enemy, so these are metres from it on every axis.
        localMin.x = Mathf.Max(localMin.x, -MaxSilhouetteHalfMetres);
        localMax.x = Mathf.Min(localMax.x, MaxSilhouetteHalfMetres);
        localMin.z = Mathf.Max(localMin.z, -MaxSilhouetteHalfMetres);
        localMax.z = Mathf.Min(localMax.z, MaxSilhouetteHalfMetres);
        localMin.y = Mathf.Max(localMin.y, -MaxBoundsBelowAnchorMetres);
        localMax.y = Mathf.Min(localMax.y, MaxBoundsAboveRootMetres);
        return localMax.x > localMin.x && localMax.y > localMin.y && localMax.z > localMin.z;
    }

    private static bool FiniteVector(Vector3 value)
        => KillPolicy.IsFinite(value.x) && KillPolicy.IsFinite(value.y) && KillPolicy.IsFinite(value.z);

    // World-space top of the focused enemy. The head limb gives the reliable skull position; renderer bounds are only
    // trusted inside a small window around it.
    internal static bool TryGetHeadWorld(EnemyAgent enemy, float headOffsetMetres, out Vector3 world)
    {
        world = Vector3.zero;
        if (enemy == null) return false;
        try
        {
            Vector3 anchor;
            bool anchoredOnHead;
            Dam_EnemyDamageLimb head = enemy.m_headLimb;
            if (head != null)
            {
                Transform headTransform = head.transform;
                if (headTransform == null) return false;
                anchor = headTransform.position;
                anchoredOnHead = true;
            }
            else
            {
                Transform model = enemy.MainModelTransform;
                anchor = model != null ? model.position : enemy.transform.position;
                anchoredOnHead = false;
            }
            if (!KillPolicy.IsFinite(anchor.x) || !KillPolicy.IsFinite(anchor.y) || !KillPolicy.IsFinite(anchor.z)) return false;

            float baseY = anchoredOnHead ? anchor.y : anchor.y + FallbackBodyHeightMetres;
            float top = TopY(enemy);
            float lower = anchor.y - MaxBoundsBelowAnchorMetres;
            float upper = anchor.y + (anchoredOnHead ? MaxBoundsAboveHeadMetres : MaxBoundsAboveRootMetres);
            if (top >= lower && top <= upper && top > baseY) baseY = top;

            world = new Vector3(anchor.x, baseY + HeadPaddingMetres + headOffsetMetres, anchor.z);
            return KillPolicy.IsFinite(world.x) && KillPolicy.IsFinite(world.y) && KillPolicy.IsFinite(world.z);
        }
        catch { return false; }
    }

    // One measurement per target per refresh window (review F4). The cache itself is pure and bounded;
    // this method only supplies the measurement, and a thrown/empty measurement is cached as 0 exactly
    // like before, so an enemy without an enabled renderer never re-enumerates every frame.
    private static float TopY(EnemyAgent enemy)
    {
        int id;
        try { id = enemy.GetInstanceID(); } catch { id = int.MinValue; }
        return Bounds.Top(id, Time.unscaledTime, () => MeasureTopY(enemy));
    }

    private static float MeasureTopY(EnemyAgent enemy)
    {
        float top = float.NegativeInfinity;
        try
        {
            Il2CppArrayBase<Renderer> renderers = enemy.GetComponentsInChildren<Renderer>(true);
            if (renderers != null)
            {
                for (int i = 0; i < renderers.Length; i++)
                {
                    Renderer renderer = renderers[i];
                    if (renderer == null || !renderer.enabled) continue;
                    float maxY = renderer.bounds.max.y;
                    if (KillPolicy.IsFinite(maxY) && maxY > top) top = maxY;
                }
            }
        }
        catch { top = float.NegativeInfinity; }
        // An enemy with no enabled renderer (spawning, pooled, or invisible) caches the miss as 0.
        return top == float.NegativeInfinity ? 0f : top;
    }
}
#endif
