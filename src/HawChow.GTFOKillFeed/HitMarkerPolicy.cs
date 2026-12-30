using System;

namespace HawChow.GTFOKillFeed;

// Which BFV line a marker draws. Normal / Weakspot / Armor are the three hit states; Kill is the separate
// kill line the vanilla death indicator used to draw (a different effect from the head-top kill icon).
internal enum HitMarkerKind
{
    None = 0,
    Normal = 1,
    Weakspot = 2,
    Armor = 3,
    Kill = 4,
}

// The same impact may upgrade from a hit to a kill. Repeated reports keep the current animation clock.
internal enum HitMarkerAction
{
    Dropped = 0,
    Added = 1,
    Upgraded = 2,
    Merged = 3,
}

// 1.2.59: three-way projection verdict. Invalid is a genuine failure (camera/exception/non-finite/screen),
// Offscreen is a finite camera result outside the screen or behind the near plane; only a proven local
// sentry may block the vanilla indicator on an explicit Offscreen projection.
internal enum ProjectionVerdict
{
    Invalid = 0,
    Offscreen = 1,
    OnScreen = 2,
}

// Pure policy for the world-anchored BFV hit/kill lines: kind mapping, per-kind lifetime and size,
// projection gating, the local-damage ticket window and the queue merge rules. No UnityEngine reference -
// the Smoke project compiles this file on its own, so every rule below is asserted without the game.
internal static class HitMarkerPolicy
{
    internal const bool DefaultEnabled = true;
    internal const float DefaultSize = 64f;        // px at 1080p; the BFV source raster is 64x64
    internal const float MinSize = 16f;
    internal const float MaxSize = 200f;

    // A hit line is a quick confirmation; the kill line is the "that one died" beat and stays readable a
    // little longer. Both are clamped, so a broken value can never pin a marker on screen.
    internal const float DefaultHitDurationSeconds = 0.18f;
    internal const float DefaultKillDurationSeconds = 0.34f;
    internal const float MinDurationSeconds = 0.05f;
    internal const float MaxDurationSeconds = 1.0f;

    // Queue bounds: simultaneous targets are supported, but the HUD can never accumulate markers.
    internal const int DefaultCapacity = 12;
    internal const int MaxCapacity = 24;

    // (Review F3) Two markers are only ever merged when they carry the SAME event identity: the never-reused
    // id of one local damage scope. Proximity alone is not evidence - two enemies standing half a metre
    // apart, a remote hit next to a local kill, or two hits on the same enemy are all separate events and
    // must keep their own line. The old 0.9 m merge radius is gone on purpose: unknown sources are drawn
    // separately rather than one being swallowed.

    // Association between a local damage impact (published by the KillTracker prefix, i.e. BEFORE the
    // original damage method runs) and the indicator event the game may show from inside that method.
    // The match radius is deliberately much tighter than the visual merge radius: two enemies standing next
    // to each other must never trade armour verdicts. The frame window bounds a leaked scope (a finalizer
    // that never ran); it is not a substitute for the Harmony scope itself.
    internal const float ImpactMatchDistanceMetres = 0.25f;
    internal const float ImpactMatchDistanceSquared = ImpactMatchDistanceMetres * ImpactMatchDistanceMetres;
    internal const int ImpactFrameWindow = 1;
    internal const int MaxImpactDepth = 8;

    internal const float WeakspotSizeScale = 1.18f;
    internal const float ArmorSizeScale = 0.92f;
    internal const float KillSizeScale = 1.35f;

    // Colours come from the source mod's own palettes (light white, medium orange, HD2 assist cyan); the
    // kill line uses the BFV heavy red so it never reads as another hit.
    internal const string DefaultNormalColor = "#F5F9FA";
    internal const string DefaultWeakspotColor = "#FFB548";
    internal const string DefaultArmorColor = "#71D8F4";
    internal const string DefaultKillColor = "#FF554E";

    internal static float Size(float configured)
    {
        if (float.IsNaN(configured) || float.IsInfinity(configured)) return DefaultSize;
        if (configured < MinSize) return MinSize;
        if (configured > MaxSize) return MaxSize;
        return configured;
    }

    internal static float Duration(float configured)
    {
        if (float.IsNaN(configured) || float.IsInfinity(configured)) return DefaultHitDurationSeconds;
        if (configured < MinDurationSeconds) return MinDurationSeconds;
        if (configured > MaxDurationSeconds) return MaxDurationSeconds;
        return configured;
    }

    internal static float Lifetime(HitMarkerKind kind)
        => kind == HitMarkerKind.Kill ? DefaultKillDurationSeconds : DefaultHitDurationSeconds;

    internal static int Capacity(int configured)
    {
        if (configured <= 0) return DefaultCapacity;
        return configured > MaxCapacity ? MaxCapacity : configured;
    }

    // Fades linearly from 1 to 0 over the kind's lifetime; a broken age never draws.
    internal static float Alpha(float age, float lifetime)
    {
        if (float.IsNaN(age) || float.IsInfinity(age)) return 0f;
        float window = Duration(lifetime);
        if (age < 0f) return 0f;
        if (age >= window) return 0f;
        float alpha = 1f - (age / window);
        return alpha < 0f ? 0f : alpha > 1f ? 1f : alpha;
    }

    internal static bool ShouldDraw(bool enabled, HitMarkerKind kind, float alpha)
        => enabled && kind != HitMarkerKind.None && !float.IsNaN(alpha) && alpha > 0f;

    internal static bool ChannelEnabled(bool enabled, bool channel) => enabled && channel;

    // The global switch (HawCore 模组管理/启用模组 / General/Enabled) gates both marker channels as one.
    internal static bool MasterChannel(bool master, bool channelEnabled) => master && channelEnabled;

    internal static bool ChannelForKind(bool hitEnabled, bool killEnabled, HitMarkerKind kind)
        => kind == HitMarkerKind.Kill ? killEnabled : hitEnabled;

    // The single gate HitMarkerHud.Submit uses before any projection or queue work: a disabled
    // channel and the unresolved kind (None) are both rejected here.
    internal static bool AcceptsSubmission(bool channelEnabled, HitMarkerKind kind)
        => channelEnabled && kind != HitMarkerKind.None;

    // The three hit states come straight from the game's own hit-indicator event (isWeakspot) plus the
    // local-damage armour ticket; the kill flag comes from the death-indicator event.
    internal static HitMarkerKind KindFor(bool weakspot, bool armor, bool kill)
        => kill ? HitMarkerKind.Kill
            : armor ? HitMarkerKind.Armor
            : weakspot ? HitMarkerKind.Weakspot
            : HitMarkerKind.Normal;

    internal static string IconKey(HitMarkerKind kind)
        => kind == HitMarkerKind.Weakspot ? "hitmark-weakspot"
            : kind == HitMarkerKind.Armor ? "hitmark-armor"
            : kind == HitMarkerKind.Kill ? "hitmark-kill"
            : kind == HitMarkerKind.Normal ? "hitmark-normal"
            : string.Empty;

    internal static string IconFile(HitMarkerKind kind)
        => kind == HitMarkerKind.None ? string.Empty : IconKey(kind) + ".png";

    internal static float SizeScale(HitMarkerKind kind)
        => kind == HitMarkerKind.Weakspot ? WeakspotSizeScale
            : kind == HitMarkerKind.Armor ? ArmorSizeScale
            : kind == HitMarkerKind.Kill ? KillSizeScale
            : 1f;

    // Projection gate shared by the "can we replace this event" decision and the per-frame draw: the point
    // must be in front of the camera (z past the near plane) and inside the screen with a small margin.
    internal static ProjectionVerdict ClassifyProjection(float z, float x, float y, float screenWidth, float screenHeight, float margin)
    {
        if (!IsFinite(z) || !IsFinite(x) || !IsFinite(y)) return ProjectionVerdict.Invalid;
        if (!IsFinite(screenWidth) || !IsFinite(screenHeight) || screenWidth <= 0f || screenHeight <= 0f) return ProjectionVerdict.Invalid;
        if (margin < 0f || float.IsNaN(margin)) margin = 0f;
        if (z <= 0.05f) return ProjectionVerdict.Offscreen;
        bool inside = x >= -margin && x <= screenWidth + margin && y >= -margin && y <= screenHeight + margin;
        return inside ? ProjectionVerdict.OnScreen : ProjectionVerdict.Offscreen;
    }

    internal static bool IsProjectable(float z, float x, float y, float screenWidth, float screenHeight, float margin)
        => ClassifyProjection(z, x, y, screenWidth, screenHeight, margin) == ProjectionVerdict.OnScreen;

    internal static bool IsFinite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);

    internal static float DistanceSquared(float ax, float ay, float az, float bx, float by, float bz)
    {
        if (!IsFinite(ax) || !IsFinite(ay) || !IsFinite(az) || !IsFinite(bx) || !IsFinite(by) || !IsFinite(bz))
            return float.PositiveInfinity;
        float dx = ax - bx, dy = ay - by, dz = az - bz;
        return dx * dx + dy * dy + dz * dz;
    }

    // The same impact, inside the frame window. Out-of-order or stale scopes never match.
    internal static bool ImpactMatches(int currentFrame, int scopeFrame, float distanceSquared)
        => ImpactFrameCurrent(currentFrame, scopeFrame) && distanceSquared <= ImpactMatchDistanceSquared;

    internal static bool ImpactFrameCurrent(int currentFrame, int scopeFrame)
    {
        if (currentFrame < scopeFrame) return false;
        return currentFrame - scopeFrame <= ImpactFrameWindow;
    }

    // The single routing rule for an indicator event. `scopeMatched`/`scopeKind` come from the active local
    // damage scope (ImpactScopeStack); `weakspot` is the game's own flag for this event.
    //   * friendly fire is never ours;
    //   * a noDamage event is replaced ONLY by a confirmed local ARMOUR impact - an unconfirmed noDamage
    //     event, a normal/weakspot impact or a lost context always keeps the vanilla indicator;
    //   * every other event keeps the previous behaviour: weakspot flag + armour verdict from the scope.
    internal static bool TryDecide(bool enabled, bool friendly, bool noDamage, bool scopeMatched,
        HitKind scopeKind, bool weakspot, out HitMarkerKind kind)
    {
        kind = HitMarkerKind.None;
        if (!enabled || friendly) return false;
        bool armour = scopeMatched && scopeKind == HitKind.Armor;
        if (noDamage)
        {
            if (!armour) return false;
            kind = HitMarkerKind.Armor;
            return true;
        }
        kind = KindFor(weakspot, armour, false);
        return true;
    }

    // Queue decision for one event against the marker that carries the same event identity (review F3):
    //   * no identity, or a different identity -> Added. Two events are independent, whatever their
    //     distance: a nearby kill can never swallow another enemy's hit line (and the reverse);
    //   * the same identity, kill after hit      -> Upgraded (one lethal blow stays one line);
    //   * the same identity, hit after kill      -> Merged (the kill line already reports that event);
    //   * the same identity, two hits            -> Merged without a lifetime refresh.
    internal static HitMarkerAction Resolve(HitMarkerKind existing, int existingIdentity, HitMarkerKind incoming, int incomingIdentity)
    {
        if (incoming == HitMarkerKind.None) return HitMarkerAction.Dropped;
        if (existing == HitMarkerKind.None) return HitMarkerAction.Added;
        if (incomingIdentity <= 0 || incomingIdentity != existingIdentity) return HitMarkerAction.Added;
        if (incoming == HitMarkerKind.Kill && existing != HitMarkerKind.Kill) return HitMarkerAction.Upgraded;
        return HitMarkerAction.Merged;
    }

    // 1.2.58: the native hit indicator is gated by sourceAgent.IsLocallyOwned (true for the local player's
    // LocalPlayerAgent, false for remote PlayerAgents and non-player agents). The marker scope follows that
    // exact gate; root.LocalSource (score/card/sound attribution) is NOT widened.
    internal static bool ImpactIsLocal(bool rootLocal, bool playerAgent, bool locallyOwned)
        => rootLocal || (playerAgent && locallyOwned);
}

// 1.2.58: identity-free fallback reasons for the native hit/kill indicators we deliberately keep. Bounded per
// level (first two of each reason, at most 32 total) so real play can tell projection/armor/icon reasons apart.
internal enum HitMarkerFallbackReason { Disabled = 0, Friendly, NoArmorScope, Channel, Icon, Projection, Queue, Exception, Hud, Max }
internal sealed class HitMarkerFallbackBudget
{
    private readonly byte[] _perReason = new byte[(int)HitMarkerFallbackReason.Max];
    private int _total;
    internal bool TryTake(HitMarkerFallbackReason reason)
    {
        int i = (int)reason;
        if (i < 0 || i >= _perReason.Length || _total >= 32 || _perReason[i] >= 2) return false;
        _perReason[i]++;
        _total++;
        return true;
    }
    internal void Reset() { Array.Clear(_perReason, 0, _perReason.Length); _total = 0; }
}

// 1.2.59: sentry-only diagnostics have their own bounded budget, so ordinary gun/unknown fallback lines can
// never exhaust the receipts of proven local sentry events (and the reverse).
internal sealed class SentryMarkerBudget
{
    private readonly byte[] _perReason = new byte[(int)SentryMarkerReason.Max];
    private int _total;
    internal bool TryTake(SentryMarkerReason reason)
    {
        int i = (int)reason;
        if (i < 0 || i >= _perReason.Length || _total >= 32 || _perReason[i] >= 2) return false;
        _perReason[i]++;
        _total++;
        return true;
    }
    internal void Reset() { Array.Clear(_perReason, 0, _perReason.Length); _total = 0; }
}

// One line of a marker, in 1080p centre-relative pixels. The renderer scales by (size / 64) and by the
// display resolution, tints by the part and adds a dark underlay; nothing here knows about colour.
// Width is the FULL stroke width: a quad takes Width * 0.5 on each side of the axis.
internal struct MarkerStroke
{
    internal float X1;
    internal float Y1;
    internal float X2;
    internal float Y2;
    internal float Width;
    internal float Alpha;
    internal bool Inner;
}

// Geometry of the two motions agreed on the preview sheet, identical to markers.html:
//   A "outward" - the lines push out of the centre for the first 60 ms, decelerate, shorten and fade;
//   B "rebound" - the tips pinch in 2-3 px first, then spring back out.
// A/B is chosen per line, so a hit and a kill can differ; the shipping default is hit A, kill B.
// Pure math on purpose: no UnityEngine, no allocation, nothing to keep between frames.
internal static class HitMarkerMotion
{
    internal const int MaxStrokes = 12;            // armour kill: 4 inner arms + 4 brackets of 2 arms

    private const float Sqrt2 = 1.41421356f;
    private const float MinInnerRadius = 3.4f;     // keeps the centre hole open in every frame
    private const float InnerTipX = 6.9f;          // red X tip, in projected coordinates
    private const float HitMs = 180f;
    private const float HitCap = 0.45f;        // a shrinking hit tick keeps at least 55% of its length
    private const float KillCap = 0.30f;       // the kill's outer ticks keep 70%, so a pair never merges
    private const float KillMs = 340f;

    // "A"/"B" ignoring case and surrounding blanks. Anything else keeps the shipping default:
    // hits push out, kills pinch and spring. Manual scan on purpose: Trim() would allocate on every call.
    internal static bool IsRebound(string value, bool kill)
    {
        if (!string.IsNullOrEmpty(value))
        {
            int first = 0, last = value.Length - 1;
            while (first <= last && char.IsWhiteSpace(value[first])) first++;
            while (last >= first && char.IsWhiteSpace(value[last])) last--;
            if (last == first)
            {
                char c = value[first];
                if (c == 'A' || c == 'a') return false;
                if (c == 'B' || c == 'b') return true;
            }
        }
        return kill;
    }

    // Writes the strokes of one marker at ageSeconds into output and returns how many were written.
    // Zero means "draw nothing": unknown part, expired age, broken time, or a buffer below MaxStrokes.
    internal static int Build(HitMarkerKind part, bool kill, bool rebound, float ageSeconds, MarkerStroke[] output)
    {
        if (output == null || output.Length < MaxStrokes) return 0;
        if (float.IsNaN(ageSeconds) || float.IsInfinity(ageSeconds) || ageSeconds < 0f) return 0;

        float ms = ageSeconds * 1000f;
        if (ms >= (kill ? KillMs : HitMs)) return 0;

        bool known = part == HitMarkerKind.Normal || part == HitMarkerKind.Armor || part == HitMarkerKind.Weakspot;
        if (!known && !(kill && part == HitMarkerKind.None)) return 0;

        // ---- rhythm -------------------------------------------------------------------------
        float push = 0f, pinch = 0f, shrink = 1f, aOuter = 1f, aInner = 1f, pushInner = 0f;
        if (!rebound)
        {
            if (!kill)
            {
                push = ms < 60f ? 5.4f * EaseOut3(ms / 60f) : 5.4f + 1.8f * (1f - Exponential(-(ms - 60f) / 68f));
                shrink = 1f - 0.42f * Clamp01((ms - 40f) / 140f);
                aOuter = aInner = ms < 72f ? 1f : 1f - Clamp01((ms - 72f) / 108f);
            }
            else if (ms < 55f)
            {
                aInner = aOuter = 1f;
            }
            else
            {
                float u = ms - 55f;
                push = 9f * (1f - Exponential(-u / 86f));
                shrink = 1f - 0.34f * Clamp01(u / 150f);
                aOuter = 1f - Clamp01(u / 175f);
                pushInner = 2.2f * (1f - Exponential(-u / 120f));
                aInner = 1f - Clamp01((ms - 215f) / 125f);
            }
        }
        else if (!kill)
        {
            pinch = ms < 34f
                ? -2.6f * EaseOut(ms / 34f)
                : -2.6f + 5.6f * EaseOut3(Clamp01((ms - 34f) / 56f));
            shrink = 1f - 0.18f * Clamp01((ms - 60f) / 120f);
            aOuter = aInner = ms < 96f ? 1f : 1f - Clamp01((ms - 96f) / 84f);
        }
        else if (ms < 40f)
        {
            pinch = -2.8f * EaseOut(ms / 40f);
            aInner = aOuter = 1f;
        }
        else
        {
            float u = ms - 40f;
            pinch = -2.8f + 8.0f * EaseOut3(Clamp01(u / 80f)) - 0.7f * Clamp01((u - 80f) / 120f);
            shrink = 1f - 0.16f * Clamp01(u / 140f);
            aOuter = 1f - Clamp01((u - 50f) / 150f);
            aInner = 1f - Clamp01((ms - 230f) / 110f);
        }

        bool springOut = pinch > 0f;
        int n = 0;

        if (kill)
        {
            // The red inner X: four short thick arms, never pinched, so the middle stays open.
            for (int i = 0; i < 4; i++)
            {
                float sx = (i == 0 || i == 3) ? 1f : -1f;
                float sy = (i < 2) ? 1f : -1f;
                Emit(output, ref n, sx * 2.6f, sy * 2.6f, sx * InnerTipX, sy * InnerTipX, 3.0f,
                    true, false, false, 0f, aInner, pushInner, pushInner, 0f, shrink, false, KillCap);
            }
        }

        switch (part)
        {
            case HitMarkerKind.Normal:
                if (!kill)
                {
                    for (int i = 0; i < 4; i++)
                    {
                        float sx = (i == 0 || i == 3) ? 1f : -1f;
                        float sy = (i < 2) ? 1f : -1f;
                        Emit(output, ref n, sx * 3.6f, sy * 3.6f, sx * 9.22f, sy * 9.22f, 2.2f,
                            false, false, false, 0f, aOuter, push, push, pinch, shrink, springOut, HitCap);
                    }
                }
                else
                {
                    for (int i = 0; i < 4; i++)
                    {
                        float sx = (i == 0 || i == 3) ? 1f : -1f;
                        float sy = (i < 2) ? 1f : -1f;
                        Emit(output, ref n, sx * 8.3f, sy * 8.3f, sx * 12.29f, sy * 12.29f, 2.0f,
                            false, false, false, 0f, aOuter, push, push, pinch, shrink, springOut, KillCap);
                    }
                }
                break;

            case HitMarkerKind.Armor:
            {
                float reach = kill ? 13f : 10f;
                for (int i = 0; i < 4; i++)
                {
                    float sx = (i == 0 || i == 3) ? 1f : -1f;
                    float sy = (i < 2) ? 1f : -1f;
                    float cx = sx * reach, cy = sy * reach;
                    // Two arms sharing the corner: one shared translation, shortening pulls toward it.
                    Emit(output, ref n, cx - sx * 6f, cy, cx, cy, 2.0f,
                        false, true, false, 0f, aOuter, push, push, pinch, shrink, springOut, (kill ? KillCap : HitCap));
                    Emit(output, ref n, cx, cy - sy * 6f, cx, cy, 2.0f,
                        false, true, false, 0f, aOuter, push, push, pinch, shrink, springOut, (kill ? KillCap : HitCap));
                }
                break;
            }

            case HitMarkerKind.Weakspot:
            {
                // Two ticks per arm. Both take the same offset, so the 1.70 px gap never closes,
                // and the offset floor keeps the pair clear of the red X.
                float innerR = 8.2f * Sqrt2;
                float room = innerR - InnerTipX * Sqrt2 - 0.4f;
                if (room < 0f) room = 0f;
                float groupTr = push + pinch;
                if (groupTr < push)
                {
                    float floor = push - room;
                    if (groupTr < floor) groupTr = floor;
                }

                if (!kill)
                {
                    for (int i = 0; i < 4; i++)
                    {
                        float sx = (i == 0 || i == 3) ? 1f : -1f;
                        float sy = (i < 2) ? 1f : -1f;
                        Emit(output, ref n, sx * 3.6f, sy * 3.6f, sx * 7.0f, sy * 7.0f, 2.2f,
                            false, false, false, 0f, aOuter, push, push, pinch, shrink, springOut, HitCap);
                        Emit(output, ref n, sx * 9.2f, sy * 9.2f, sx * 11.22f, sy * 11.22f, 2.0f,
                            false, false, false, 0f, aOuter, push, push, pinch, shrink, springOut, HitCap);
                    }
                }
                else
                {
                    for (int i = 0; i < 4; i++)
                    {
                        float sx = (i == 0 || i == 3) ? 1f : -1f;
                        float sy = (i < 2) ? 1f : -1f;
                        Emit(output, ref n, sx * 8.2f, sy * 8.2f, sx * 11.0f, sy * 11.0f, 1.9f,
                            false, false, true, groupTr, aOuter, push, push, pinch, shrink, springOut, KillCap);
                        Emit(output, ref n, sx * 12.2f, sy * 12.2f, sx * 14.29f, sy * 14.29f, 1.8f,
                            false, false, true, groupTr, aOuter, push, push, pinch, shrink, springOut, KillCap);
                    }
                }
                break;
            }
        }

        return n;
    }

    private static void Emit(MarkerStroke[] output, ref int n, float x1, float y1, float x2, float y2, float width,
        bool inner, bool rigid, bool translate, float translateBy, float alpha,
        float pushIn, float pushOut, float pinch, float shrink, bool springOut, float cap)
    {
        if (alpha <= 0.001f || n >= MaxStrokes) return;

        float rIn = Sqrt(x1 * x1 + y1 * y1);
        float rOut = Sqrt(x2 * x2 + y2 * y2);
        if (rOut < 0.0001f) return;
        float uox = x2 / rOut, uoy = y2 / rOut;

        float ax, ay, bx, by;
        if (translate)
        {
            // A paired tick moves on the caller's offset, which already carries the clearance floor.
            float tr = translateBy;
            ax = x1 + uox * tr; ay = y1 + uoy * tr;
            bx = x2 + uox * tr; by = y2 + uoy * tr;
        }
        else if (!rigid && springOut && !inner)
        {
            // Springing back: the whole segment moves, so its length and gaps are untouched.
            float tr = pushOut + pinch;
            ax = x1 + uox * tr; ay = y1 + uoy * tr;
            bx = x2 + uox * tr; by = y2 + uoy * tr;
        }
        else if (rigid)
        {
            // Both arms of a bracket share the corner vector; shortening pulls the free end into the
            // corner, so the two arms can never come apart or skew.
            float tr = pushOut + pinch;
            float vx = uox * tr, vy = uoy * tr;
            float cx = x2 + vx, cy = y2 + vy;
            float fx = x1 + vx, fy = y1 + vy;
            ax = cx + (fx - cx) * shrink; ay = cy + (fy - cy) * shrink;
            bx = cx; by = cy;
        }
        else
        {
            float uix = rIn > 0.0001f ? x1 / rIn : 0f;
            float uiy = rIn > 0.0001f ? y1 / rIn : 0f;
            float pin = pushIn;
            if (rIn + pin < MinInnerRadius) pin = MinInnerRadius - rIn;
            // A pinch may never eat more than its own length, or a tick would fold over itself.
            float p = pinch;
            if (!inner && p < 0f)
            {
                float limit = (rOut - rIn) * cap;
                if (-p > limit) p = -limit;
            }
            ax = x1 + uix * pin; ay = y1 + uiy * pin;
            bx = x2 + uox * (pushOut + p); by = y2 + uoy * (pushOut + p);
            bx = ax + (bx - ax) * shrink; by = ay + (by - ay) * shrink;
        }

        output[n].X1 = ax;
        output[n].Y1 = ay;
        output[n].X2 = bx;
        output[n].Y2 = by;
        output[n].Width = width;
        output[n].Alpha = alpha;
        output[n].Inner = inner;
        n++;
    }

    private static float Sqrt(float v) { return (float)Math.Sqrt(v); }
    private static float Exponential(float v) { return (float)Math.Exp(v); }
    private static float Clamp01(float v) { return v < 0f ? 0f : (v > 1f ? 1f : v); }
    private static float EaseOut(float u) { return 1f - (1f - u) * (1f - u); }
    private static float EaseOut3(float u) { float k = 1f - u; return 1f - k * k * k; }
}

