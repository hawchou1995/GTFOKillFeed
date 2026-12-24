using System;
using System.Collections.Generic;
using HawChow.GTFOKillFeed;


// BFV hit/kill lines, the heavy-kill classification and the new damage-number flight, all without Unity.
internal static class HitMarkerTests
{
    internal static void Run(Action<bool, string> check)
    {
        // ---- event -> line mapping ---------------------------------------------------------
        check(HitMarkerPolicy.KindFor(false, false, false) == HitMarkerKind.Normal,
            "hitmarker: a normal hit draws the plain line");
        check(HitMarkerPolicy.KindFor(true, false, false) == HitMarkerKind.Weakspot,
            "hitmarker: a weakspot hit draws the weakspot line");
        check(HitMarkerPolicy.KindFor(false, true, false) == HitMarkerKind.Armor,
            "hitmarker: an armour hit draws the armour brackets");
        check(HitMarkerPolicy.KindFor(true, true, false) == HitMarkerKind.Armor,
            "hitmarker: the local armour verdict wins over the weakspot flag of the same event");
        check(HitMarkerPolicy.KindFor(false, false, true) == HitMarkerKind.Kill
            && HitMarkerPolicy.KindFor(true, true, true) == HitMarkerKind.Kill,
            "hitmarker: a kill draws the kill line whatever the limb was");
        check(HitMarkerPolicy.IconKey(HitMarkerKind.Normal) == "hitmark-normal"
            && HitMarkerPolicy.IconKey(HitMarkerKind.Weakspot) == "hitmark-weakspot"
            && HitMarkerPolicy.IconKey(HitMarkerKind.Armor) == "hitmark-armor"
            && HitMarkerPolicy.IconKey(HitMarkerKind.Kill) == "hitmark-kill"
            && HitMarkerPolicy.IconKey(HitMarkerKind.None) == string.Empty,
            "hitmarker: each state maps to its own icon slot, none maps to nothing");
        check(HitMarkerPolicy.IconFile(HitMarkerKind.Kill) == "hitmark-kill.png"
            && HitMarkerPolicy.IconFile(HitMarkerKind.None) == string.Empty,
            "hitmarker: the kill line is a bundled PNG of its own, never the head-top kill icon");

        // ---- size / lifetime / alpha ------------------------------------------------------
        check(Math.Abs(HitMarkerPolicy.Size(64f) - 64f) < 0.0001f
            && Math.Abs(HitMarkerPolicy.Size(1f) - HitMarkerPolicy.MinSize) < 0.0001f
            && Math.Abs(HitMarkerPolicy.Size(9999f) - HitMarkerPolicy.MaxSize) < 0.0001f
            && Math.Abs(HitMarkerPolicy.Size(float.NaN) - HitMarkerPolicy.DefaultSize) < 0.0001f,
            "hitmarker: size clamps into range and NaN falls back to the 64 px default");
        check(HitMarkerPolicy.SizeScale(HitMarkerKind.Weakspot) > 1f
            && HitMarkerPolicy.SizeScale(HitMarkerKind.Armor) < 1f
            && Math.Abs(HitMarkerPolicy.SizeScale(HitMarkerKind.Normal) - 1f) < 0.0001f,
            "hitmarker: the three hit states also differ in size, so the state is never colour-only");
        check(HitMarkerPolicy.SizeScale(HitMarkerKind.Kill) > HitMarkerPolicy.SizeScale(HitMarkerKind.Weakspot),
            "hitmarker: the kill line is the largest line, so a kill reads differently from a weakspot hit");
        check(HitMarkerPolicy.Lifetime(HitMarkerKind.Kill) > HitMarkerPolicy.Lifetime(HitMarkerKind.Normal)
            && HitMarkerPolicy.Lifetime(HitMarkerKind.Kill) <= HitMarkerPolicy.MaxDurationSeconds
            && HitMarkerPolicy.Lifetime(HitMarkerKind.Armor) == HitMarkerPolicy.DefaultHitDurationSeconds,
            "hitmarker: the kill line stays up longer than a hit line but is still bounded");
        check(Math.Abs(HitMarkerPolicy.Alpha(0f, 0.18f) - 1f) < 0.0001f
            && Math.Abs(HitMarkerPolicy.Alpha(0.09f, 0.18f) - 0.5f) < 0.001f
            && HitMarkerPolicy.Alpha(0.18f, 0.18f) == 0f
            && HitMarkerPolicy.Alpha(0.5f, 0.18f) == 0f,
            "hitmarker: alpha fades linearly and reaches exactly zero at the end");
        check(HitMarkerPolicy.Alpha(float.NaN, 0.18f) == 0f
            && HitMarkerPolicy.Alpha(-1f, 0.18f) == 0f,
            "hitmarker: a broken age never draws");
        check(HitMarkerPolicy.Alpha(HitMarkerPolicy.Lifetime(HitMarkerKind.Kill) * 0.5f, HitMarkerPolicy.Lifetime(HitMarkerKind.Kill)) > 0.4f,
            "hitmarker: the kill line is still clearly visible half-way through its life");
        check(Math.Abs(HitMarkerPolicy.Duration(0.001f) - HitMarkerPolicy.MinDurationSeconds) < 0.0001f
            && Math.Abs(HitMarkerPolicy.Duration(9f) - HitMarkerPolicy.MaxDurationSeconds) < 0.0001f
            && Math.Abs(HitMarkerPolicy.Duration(float.NaN) - HitMarkerPolicy.DefaultHitDurationSeconds) < 0.0001f,
            "hitmarker: duration clamps into range and NaN falls back to the default");
        check(HitMarkerPolicy.Capacity(0) == HitMarkerPolicy.DefaultCapacity
            && HitMarkerPolicy.Capacity(-3) == HitMarkerPolicy.DefaultCapacity
            && HitMarkerPolicy.Capacity(999) == HitMarkerPolicy.MaxCapacity
            && HitMarkerPolicy.Capacity(5) == 5,
            "hitmarker: the marker queue is capped, so simultaneous targets can never grow it without bound");
        check(!HitMarkerPolicy.ShouldDraw(false, HitMarkerKind.Normal, 1f)
            && !HitMarkerPolicy.ShouldDraw(true, HitMarkerKind.None, 1f)
            && !HitMarkerPolicy.ShouldDraw(true, HitMarkerKind.Normal, 0f)
            && HitMarkerPolicy.ShouldDraw(true, HitMarkerKind.Kill, 0.5f),
            "hitmarker: nothing is drawn when disabled, unnamed or fully faded");

        // ---- world projection gating ------------------------------------------------------
        check(HitMarkerPolicy.IsProjectable(1f, 960f, 540f, 1920f, 1080f, 0f),
            "hitmarker: an impact in front of the camera and on screen is drawable");
        check(!HitMarkerPolicy.IsProjectable(-1f, 960f, 540f, 1920f, 1080f, 0f),
            "hitmarker: an impact behind the camera is never drawn (and never swallows the vanilla indicator)");
        check(!HitMarkerPolicy.IsProjectable(0.01f, 960f, 540f, 1920f, 1080f, 0f),
            "hitmarker: a point at the near plane is rejected instead of being drawn at a bogus spot");
        check(HitMarkerPolicy.IsProjectable(1f, -10f, 540f, 1920f, 1080f, 24f)
            && !HitMarkerPolicy.IsProjectable(1f, -40f, 540f, 1920f, 1080f, 24f),
            "hitmarker: off-screen impacts are clipped by the margin, and a generous margin still has a limit");
        check(!HitMarkerPolicy.IsProjectable(float.NaN, 960f, 540f, 1920f, 1080f, 0f)
            && !HitMarkerPolicy.IsProjectable(1f, float.PositiveInfinity, 540f, 1920f, 1080f, 0f)
            && !HitMarkerPolicy.IsProjectable(1f, 960f, 540f, 0f, 1080f, 0f),
            "hitmarker: NaN/Infinity or a zero-sized screen never projects");

        // ---- impact-scope association (armour verdict) -------------------------------------
        check(HitMarkerPolicy.ImpactMatches(10, 10, 0f) && HitMarkerPolicy.ImpactMatches(10, 9, 0f),
            "hitmarker: a scope from this frame (or the previous one) can describe the indicator event");
        check(!HitMarkerPolicy.ImpactMatches(12, 10, 0f) && !HitMarkerPolicy.ImpactMatches(9, 10, 0f),
            "hitmarker: a stale or out-of-order scope never matches, so a leaked context cannot eat another event");
        check(HitMarkerPolicy.ImpactMatches(10, 10, HitMarkerPolicy.ImpactMatchDistanceSquared)
            && !HitMarkerPolicy.ImpactMatches(10, 10, HitMarkerPolicy.ImpactMatchDistanceSquared + 0.01f),
            "hitmarker: the scope match distance is tight (0.25 m) and inclusive at its edge");
        check(HitMarkerPolicy.ImpactMatchDistanceMetres * 2f < 1f,
            "hitmarker: the impact association radius stays sub-metre, so two enemies standing next to each other cannot trade verdicts");
        check(Math.Abs(HitMarkerPolicy.DistanceSquared(0f, 0f, 0f, 1f, 0f, 0f) - 1f) < 0.0001f
            && float.IsPositiveInfinity(HitMarkerPolicy.DistanceSquared(float.NaN, 0f, 0f, 1f, 0f, 0f)),
            "hitmarker: distance is squared and a broken position never matches anything");

        // ---- one event, one line: merge ONLY on a proven event identity (review F3) --------
        check(HitMarkerPolicy.Resolve(HitMarkerKind.None, 0, HitMarkerKind.Normal, 7) == HitMarkerAction.Added,
            "hitmarker: an isolated hit adds a line");
        check(HitMarkerPolicy.Resolve(HitMarkerKind.Normal, 7, HitMarkerKind.Kill, 7) == HitMarkerAction.Upgraded,
            "hitmarker: the kill line of the SAME damage event upgrades its own hit line instead of drawing a second line");
        check(HitMarkerPolicy.Resolve(HitMarkerKind.Kill, 7, HitMarkerKind.Normal, 7) == HitMarkerAction.Merged
            && HitMarkerPolicy.Resolve(HitMarkerKind.Kill, 7, HitMarkerKind.Weakspot, 7) == HitMarkerAction.Merged,
            "hitmarker: a hit that belongs to the same event as an existing kill line is merged into it");
        check(HitMarkerPolicy.Resolve(HitMarkerKind.Normal, 7, HitMarkerKind.Weakspot, 7) == HitMarkerAction.Merged,
            "hitmarker: two events of the same identity refresh one line instead of stacking");
        check(HitMarkerPolicy.Resolve(HitMarkerKind.Kill, 7, HitMarkerKind.Normal, 8) == HitMarkerAction.Added,
            "hitmarker: a hit from a DIFFERENT event keeps its own line even next to an existing kill (enemy A dies, enemy B is hit)");
        check(HitMarkerPolicy.Resolve(HitMarkerKind.Normal, 7, HitMarkerKind.Kill, 8) == HitMarkerAction.Added,
            "hitmarker: a kill from a different event never upgrades another event's hit line");
        check(HitMarkerPolicy.Resolve(HitMarkerKind.Normal, 7, HitMarkerKind.Normal, 8) == HitMarkerAction.Added,
            "hitmarker: two hits on the same enemy are two events (two fresh lines), not one merged line");
        check(HitMarkerPolicy.Resolve(HitMarkerKind.Normal, 0, HitMarkerKind.Kill, 0) == HitMarkerAction.Added
            && HitMarkerPolicy.Resolve(HitMarkerKind.Kill, 0, HitMarkerKind.Normal, 0) == HitMarkerAction.Added,
            "hitmarker: without an identity nothing is merged - unknown sources are drawn separately rather than swallowed");
        check(HitMarkerPolicy.Resolve(HitMarkerKind.Kill, 7, HitMarkerKind.Normal, 0) == HitMarkerAction.Added
            && HitMarkerPolicy.Resolve(HitMarkerKind.Normal, 0, HitMarkerKind.Kill, 7) == HitMarkerAction.Added,
            "hitmarker: a half-known pair never merges either (identity must be proven on both sides)");
        check(HitMarkerPolicy.Resolve(HitMarkerKind.Normal, 7, HitMarkerKind.None, 7) == HitMarkerAction.Dropped,
            "hitmarker: a none-kind event is dropped");

        // ---- heavy kill classification -----------------------------------------------------
        check(KillPolicy.IsHeavy(1000f, KillPolicy.DefaultHeavyHealthThreshold)
            && !KillPolicy.IsHeavy(999.9f, KillPolicy.DefaultHeavyHealthThreshold),
            "kill-icon: the heavy icon starts exactly at the 1000 HP elite line");
        check(!KillPolicy.IsHeavy(float.NaN, 1000f) && !KillPolicy.IsHeavy(0f, 1000f) && !KillPolicy.IsHeavy(-5f, 1000f),
            "kill-icon: a broken or empty health pool is never heavy");
        check(KillPolicy.IsHeavy(500f, 400f) && !KillPolicy.IsHeavy(500f, 600f),
            "kill-icon: the threshold is configurable in both directions");
        check(Math.Abs(KillPolicy.HeavyHealthThreshold(float.NaN) - KillPolicy.DefaultHeavyHealthThreshold) < 0.0001f
            && Math.Abs(KillPolicy.HeavyHealthThreshold(0f) - KillPolicy.MinHeavyHealthThreshold) < 0.0001f
            && Math.Abs(KillPolicy.HeavyHealthThreshold(9e9f) - KillPolicy.MaxHeavyHealthThreshold) < 0.0001f,
            "kill-icon: the threshold clamps into range and NaN falls back to 1000");
        check(KillPolicy.IconKey(KillKind.Normal, true) == "kill-heavy.png"
            && KillPolicy.IconKey(KillKind.Weakspot, true) == "kill-heavy.png"
            && KillPolicy.IconKey(KillKind.Weakspot, false) == "kill-weakspot.png"
            && KillPolicy.IconKey(KillKind.Normal, false) == "kill-normal.png",
            "kill-icon: heavy wins over weakspot, and the other two keep the BFV light/medium icons");

        // ---- plain-number flight: random line through the body ------------------------------
        FeedbackPolicy.FlightTarget(960f, 540f, 1080f, 7, out float bodyX, out float bodyY, out float exitX, out float exitY);
        check(Math.Abs(bodyX - 960f) < 0.0001f
            && Math.Abs(bodyY - (540f + FeedbackPolicy.BodyDropFraction * 1080f)) < 0.0001f,
            "number-flight: the body point sits centred, slightly below the reticle");
        bool alwaysBelow = true;
        for (int seed = 0; seed < 128; seed++)
        {
            FeedbackPolicy.FlightTarget(960f, 540f, 1080f, seed, out float bx0, out float by0, out float ex0, out float ey0);
            if (!(ey0 > by0)) alwaysBelow = false;
        }
        check(alwaysBelow, "number-flight: every one of 128 seeds exits below the body point, never upward");
        check(Math.Abs(FeedbackPolicy.FlightProgress(FeedbackPolicy.BodyCrossFraction * 0.72f, 0.72f) - FeedbackPolicy.BodyCrossFraction) < 0.001f,
            "number-flight: the crossing lands at the configured fraction of the lifetime, not of the eased curve");
        check(exitY > bodyY && Math.Abs(exitY - bodyY) > 1f,
            "number-flight: the exit is always below the body point, so the glyph passes through");
        check(Math.Abs(FeedbackPolicy.SegmentedAxis(0f, 100f, 400f, FeedbackPolicy.BodyCrossFraction) - 100f) < 0.001f,
            "number-flight: the path crosses the body point exactly at the crossing fraction");
        check(Math.Abs(FeedbackPolicy.SegmentedAxis(0f, 100f, 400f, 0f) - 0f) < 0.0001f
            && Math.Abs(FeedbackPolicy.SegmentedAxis(0f, 100f, 400f, 1f) - 400f) < 0.0001f,
            "number-flight: the path starts where the number spawned and ends at the exit point");
        float justBefore = FeedbackPolicy.SegmentedAxis(0f, 100f, 400f, FeedbackPolicy.BodyCrossFraction - 0.001f);
        float justAfter = FeedbackPolicy.SegmentedAxis(0f, 100f, 400f, FeedbackPolicy.BodyCrossFraction + 0.001f);
        check(Math.Abs(justAfter - justBefore) < 2f,
            "number-flight: the two legs join without a jump");
        check(FeedbackPolicy.SegmentedAxis(float.NaN, 100f, 400f, 0.5f) is float broken && float.IsNaN(broken),
            "number-flight: a broken spawn coordinate is passed through instead of producing NaN mid-path");
        float firstAngle = FeedbackPolicy.NumberFlyRadians(11);
        float secondAngle = FeedbackPolicy.NumberFlyRadians(12);
        check(firstAngle != secondAngle
            && Math.Abs(firstAngle) <= FeedbackPolicy.NumberFlyJitterDegrees * (float)(Math.PI / 180.0) + 0.0001f
            && Math.Abs(secondAngle) <= FeedbackPolicy.NumberFlyJitterDegrees * (float)(Math.PI / 180.0) + 0.0001f,
            "number-flight: every number gets its own bounded bearing");
        FeedbackPolicy.FlightTarget(960f, 540f, 1080f, 11, out float ax, out float ay, out float aex, out float aey);
        FeedbackPolicy.FlightTarget(960f, 540f, 1080f, 12, out float bx, out float by, out float bex, out float bey);
        check(aex != bex || aey != bey,
            "number-flight: two different seeds do not draw the same line");
        FeedbackPolicy.FlightTarget(float.NaN, 540f, 1080f, 3, out float nx, out float ny, out float nex, out float ney);
        check(float.IsNaN(nx) && ny == 540f,
            "number-flight: a broken centre leaves the target alone instead of inventing coordinates");

        // ---- marker motion: A outward / B rebound, pure geometry ------------------------------
        check(!HitMarkerMotion.IsRebound("A", true) && !HitMarkerMotion.IsRebound(" a ", true)
            && HitMarkerMotion.IsRebound("B", false) && HitMarkerMotion.IsRebound(" b ", false),
            "marker-motion: A/B wins over the per-line default whatever the case or the blanks");
        check(!HitMarkerMotion.IsRebound(null, false) && !HitMarkerMotion.IsRebound(string.Empty, false)
            && HitMarkerMotion.IsRebound(null, true) && HitMarkerMotion.IsRebound("C", true)
            && !HitMarkerMotion.IsRebound("AB", false),
            "marker-motion: blank and unknown values fall back to hit A / kill B");

        var strokes = new MarkerStroke[HitMarkerMotion.MaxStrokes];
        check(HitMarkerMotion.Build(HitMarkerKind.Normal, false, false, 0f, strokes) == 4
            && HitMarkerMotion.Build(HitMarkerKind.Armor, false, false, 0f, strokes) == 8
            && HitMarkerMotion.Build(HitMarkerKind.Weakspot, false, false, 0f, strokes) == 8,
            "marker-motion: a hit writes 4 arms, 4 brackets (8 arms) or 4 double ticks (8 strokes)");
        check(HitMarkerMotion.Build(HitMarkerKind.Normal, true, true, 0f, strokes) == 8
            && HitMarkerMotion.Build(HitMarkerKind.Armor, true, true, 0f, strokes) == 12
            && HitMarkerMotion.Build(HitMarkerKind.Weakspot, true, true, 0f, strokes) == 12
            && HitMarkerMotion.Build(HitMarkerKind.None, true, true, 0f, strokes) == 4,
            "marker-motion: a kill adds the red inner X, and None keeps that inner X alone");

        // First frame widths, measured the way the preview sheet measures them (dark underlay excluded).
        float hitNormal = MarkerSpanX(HitMarkerKind.Normal, false, false, 0f);
        float hitArmor = MarkerSpanX(HitMarkerKind.Armor, false, false, 0f);
        float hitWeak = MarkerSpanX(HitMarkerKind.Weakspot, false, false, 0f);
        float killNormal = MarkerSpanX(HitMarkerKind.Normal, true, false, 0f);
        float killArmor = MarkerSpanX(HitMarkerKind.Armor, true, false, 0f);
        float killWeak = MarkerSpanX(HitMarkerKind.Weakspot, true, false, 0f);
        check(Math.Abs(hitNormal - 20f) <= 1f && Math.Abs(hitArmor - 22f) <= 1f && Math.Abs(hitWeak - 24f) <= 1f,
            "marker-motion: first frame of a hit is 20 / 22 / 24 px wide (+-1)");
        check(Math.Abs(killNormal - 26f) <= 1f && Math.Abs(killArmor - 28f) <= 1f && Math.Abs(killWeak - 30f) <= 1f,
            "marker-motion: first frame of a kill is 26 / 28 / 30 px wide (+-1)");

        // Nothing draws outside its lifetime, and no part outside its contract.
        check(HitMarkerMotion.Build(HitMarkerKind.Normal, false, false, 0.18f, strokes) == 0
            && HitMarkerMotion.Build(HitMarkerKind.Normal, false, false, 0.17f, strokes) == 4
            && HitMarkerMotion.Build(HitMarkerKind.Armor, true, true, 0.34f, strokes) == 0
            && HitMarkerMotion.Build(HitMarkerKind.Armor, true, true, 0.20f, strokes) == 12
            && HitMarkerMotion.Build(HitMarkerKind.Armor, true, true, 0.25f, strokes) == 4,
            "marker-motion: lifetimes are exclusive, and the kill's outer layer dies before its red core");
        check(HitMarkerMotion.Build(HitMarkerKind.None, false, false, 0f, strokes) == 0
            && HitMarkerMotion.Build(HitMarkerKind.Normal, false, false, -0.01f, strokes) == 0
            && HitMarkerMotion.Build(HitMarkerKind.Normal, false, false, float.NaN, strokes) == 0
            && HitMarkerMotion.Build(HitMarkerKind.Normal, false, false, float.PositiveInfinity, strokes) == 0,
            "marker-motion: no part, negative age, NaN and infinity draw nothing");
        check(HitMarkerMotion.Build(HitMarkerKind.Normal, false, false, 0f, null) == 0
            && HitMarkerMotion.Build(HitMarkerKind.Normal, false, false, 0f, new MarkerStroke[4]) == 0,
            "marker-motion: a buffer below MaxStrokes is refused instead of overflowing");

        // The centre hole stays open, and the two motions really differ.
        float nearA = MarkerNearestRadius(HitMarkerKind.Armor, true, false, 0.08f);
        float nearB = MarkerNearestRadius(HitMarkerKind.Armor, true, true, 0.04f);
        check(nearA >= 3.39f && nearB >= 3.39f,
            "marker-motion: the nearest stroke point never reaches the 3.4 px centre hole");
        check(Math.Abs(MarkerSpanX(HitMarkerKind.Normal, true, false, 0.08f)
            - MarkerSpanX(HitMarkerKind.Normal, true, true, 0.08f)) > 1f,
            "marker-motion: A keeps pushing out at 80 ms while B has already pinched in");

        // The red inner X is never pinched, and the amber pair never closes its gap.
        float innerAt0 = MarkerInnerSpanX(0.0f, true);
        float innerAt80 = MarkerInnerSpanX(0.08f, true);
        check(Math.Abs(innerAt0 - innerAt80) <= 1.5f,
            "marker-motion: the red inner X holds its size while B pinches and springs");
        float gap0 = WeakPairGap(0f, true);
        float gap80 = WeakPairGap(0.08f, true);
        check(gap0 > 0.4f && Math.Abs(gap80 - gap0) < 0.01f,
            "marker-motion: the two amber ticks keep a constant gap, so they never merge");
        float clearance0 = MarkerClearanceToInner(0f, true);
        float clearance80 = MarkerClearanceToInner(0.08f, true);
        check(clearance0 >= 0.35f && clearance80 >= 0.35f,
            "marker-motion: the amber ticks stay clear of the red X in every frame");

        // Both arms of a bracket share their corner in every frame, so the L never splits.
        check(BracketCornersShared(0f, false) && BracketCornersShared(0.09f, false)
            && BracketCornersShared(0f, true) && BracketCornersShared(0.08f, true),
            "marker-motion: a bracket's two arms keep one shared corner through the motion");

        // ---- gap, length and continuity, swept over both motions at 2 ms steps -----------------
        float minLen = float.MaxValue, minGap = float.MaxValue, minClear = float.MaxValue;
        float maxInnerStep = 0f, prevInner = -1f;
        for (int s = 0; s < 2; s++)
        {
            bool rebound = s == 1;
            for (int k = 0; k < 3; k++)
            {
                HitMarkerKind part = k == 0 ? HitMarkerKind.Normal : (k == 1 ? HitMarkerKind.Armor : HitMarkerKind.Weakspot);
                for (int kill = 0; kill < 2; kill++)
                {
                    bool isKill = kill == 1;
                    float limit = isKill ? 0.34f : 0.18f;
                    for (float age = 0f; age < limit; age += 0.002f)
                    {
                        int n = HitMarkerMotion.Build(part, isKill, rebound, age, strokes);
                        for (int i = 0; i < n; i++)
                        {
                            float dx = strokes[i].X2 - strokes[i].X1, dy = strokes[i].Y2 - strokes[i].Y1;
                            float len = (float)Math.Sqrt(dx * dx + dy * dy);
                            if (len < minLen) minLen = len;
                        }
                    }
                }
                if (k == 2)
                {
                    prevInner = -1f;                 // every sweep starts fresh
                    for (float age = 0f; age < 0.34f; age += 0.002f)
                    {
                        float gap = WeakPairGap(age, rebound);
                        if (gap != -1f && gap < minGap) minGap = gap;
                        float clear = MarkerClearanceToInner(age, rebound);
                        if (clear != -1f && clear < minClear) minClear = clear;
                        float span = MarkerInnerSpanX(age, rebound);
                        if (span < 0f) { prevInner = -1f; continue; }   // the red core is gone
                        if (prevInner < 0f) { prevInner = span; continue; }
                        float step = Math.Abs(span - prevInner);
                        if (step > maxInnerStep) maxInnerStep = step;
                        prevInner = span;
                    }
                }
            }
        }
        check(minLen >= 0.35f,
            "marker-motion: no stroke ever folds over itself - the shortest tick stays above 0.35 px");
        check(minGap >= 1.2f && minGap <= 2.2f,
            "marker-motion: the amber pair keeps its 1.70 px gap in every frame of both motions");
        check(minClear >= 0.25f,
            "marker-motion: the amber pair never touches the red X, in either motion");
        check(maxInnerStep <= 0.6f,
            "marker-motion: the red inner X never jumps in length when the motion crosses zero pinch");
    }

    // X span of one marker exactly as the preview sheet measures it: quad corners, full width.
    private static float MarkerSpanX(HitMarkerKind part, bool kill, bool rebound, float age)
    {
        var buf = new MarkerStroke[HitMarkerMotion.MaxStrokes];
        int n = HitMarkerMotion.Build(part, kill, rebound, age, buf);
        float min = float.MaxValue, max = float.MinValue;
        for (int i = 0; i < n; i++)
        {
            float dx = buf[i].X2 - buf[i].X1, dy = buf[i].Y2 - buf[i].Y1;
            float len = (float)Math.Sqrt(dx * dx + dy * dy);
            if (len < 0.0001f) continue;
            float nx = -dy / len * buf[i].Width * 0.5f;
            float ny = dx / len * buf[i].Width * 0.5f;
            Span1(buf[i].X1 + nx, ref min, ref max); Span1(buf[i].X2 + nx, ref min, ref max);
            Span1(buf[i].X2 - nx, ref min, ref max); Span1(buf[i].X1 - nx, ref min, ref max);
            _ = ny;
        }
        return max < min ? 0f : max - min;
    }

    private static void Span1(float v, ref float min, ref float max)
    {
        if (v < min) min = v;
        if (v > max) max = v;
    }

    private static float MarkerNearestRadius(HitMarkerKind part, bool kill, bool rebound, float age)
    {
        var buf = new MarkerStroke[HitMarkerMotion.MaxStrokes];
        int n = HitMarkerMotion.Build(part, kill, rebound, age, buf);
        float near = float.MaxValue;
        for (int i = 0; i < n; i++)
        {
            float dx = buf[i].X2 - buf[i].X1, dy = buf[i].Y2 - buf[i].Y1;
            float len = (float)Math.Sqrt(dx * dx + dy * dy);
            if (len < 0.0001f) continue;
            float nx = -dy / len * buf[i].Width * 0.5f;
            float ny = dx / len * buf[i].Width * 0.5f;
            Corner(buf[i].X1 + nx, buf[i].Y1 + ny, ref near);
            Corner(buf[i].X2 + nx, buf[i].Y2 + ny, ref near);
            Corner(buf[i].X2 - nx, buf[i].Y2 - ny, ref near);
            Corner(buf[i].X1 - nx, buf[i].Y1 - ny, ref near);
        }
        return near == float.MaxValue ? 0f : near;
    }

    private static void Corner(float x, float y, ref float near)
    {
        float r = (float)Math.Sqrt(x * x + y * y);
        if (r < near) near = r;
    }

    private static float MarkerInnerSpanX(float age, bool rebound)
    {
        var buf = new MarkerStroke[HitMarkerMotion.MaxStrokes];
        int n = HitMarkerMotion.Build(HitMarkerKind.Normal, true, rebound, age, buf);
        bool seen = false;
        float min = float.MaxValue, max = float.MinValue;
        for (int i = 0; i < n; i++)
        {
            if (!buf[i].Inner) continue;
            seen = true;
            Span1(buf[i].X1, ref min, ref max); Span1(buf[i].X2, ref min, ref max);
        }
        return seen ? max - min : -1f;
    }

    // Radial distance between the two amber ticks of one arm (weakspot kill).
    private static float WeakPairGap(float age, bool rebound)
    {
        var buf = new MarkerStroke[HitMarkerMotion.MaxStrokes];
        int n = HitMarkerMotion.Build(HitMarkerKind.Weakspot, true, rebound, age, buf);
        if (n < 6) return -1f;
        float near = (float)Math.Sqrt(buf[4].X2 * buf[4].X2 + buf[4].Y2 * buf[4].Y2);
        float next = (float)Math.Sqrt(buf[5].X1 * buf[5].X1 + buf[5].Y1 * buf[5].Y1);
        return next - near;
    }

    // Radial clearance between the amber pair's inner tick and the red X tip.
    private static float MarkerClearanceToInner(float age, bool rebound)
    {
        var buf = new MarkerStroke[HitMarkerMotion.MaxStrokes];
        int n = HitMarkerMotion.Build(HitMarkerKind.Weakspot, true, rebound, age, buf);
        if (n < 6) return -1f;
        float redTip = (float)Math.Sqrt(buf[0].X2 * buf[0].X2 + buf[0].Y2 * buf[0].Y2);
        float amberNear = (float)Math.Sqrt(buf[4].X1 * buf[4].X1 + buf[4].Y1 * buf[4].Y1);
        return amberNear - redTip;
    }

    // The two arms of every bracket must end on exactly the same corner point.
    private static bool BracketCornersShared(float age, bool kill)
    {
        var buf = new MarkerStroke[HitMarkerMotion.MaxStrokes];
        int n = HitMarkerMotion.Build(HitMarkerKind.Armor, kill, kill, age, buf);
        int first = kill ? 4 : 0;
        if (n < first + 8) return false;
        for (int i = first; i + 1 < n; i += 2)
        {
            if (Math.Abs(buf[i].X2 - buf[i + 1].X2) > 0.001f) return false;
            if (Math.Abs(buf[i].Y2 - buf[i + 1].Y2) > 0.001f) return false;
        }
        return true;
    }

}
