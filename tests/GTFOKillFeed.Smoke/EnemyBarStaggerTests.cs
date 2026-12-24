using System;
using System.Globalization;
using HawChow.GTFOKillFeed;

// 1.2.25 regression: the anatomy-classified stagger row under the focused-enemy bar shows ONE number per item - the
// theoretical MAXIMUM threshold - and OMITS an item it cannot confirm from positive evidence (never a dash, never a 0,
// no blank line). Everything asserted here is a production function the shipped read/draw path calls
// (BarPolicy.BodyGroup, LimbBreakIsHitreact, StaggerGroupBuilder/GroupValue, StaggerTokens/StaggerLine/
// StaggerTokenCount, ThresholdValue, IsUsableThreshold, StaggerFontPixels, StaggerRows, StaggerAvailableWidth,
// StaggerRowLeft, TextOriginX), so a range instead of a maximum, a swapped current/maximum value, a resurrected
// remaining/current combination, a fabricated 0, a clamped "ceiling" number, a centred row, a blank line or an
// off-screen row fails here instead of only looking right in a source grep. The compiled wiring itself (which
// style/content/colour/fields the row uses, that the accumulator is NOT read, and that a stale target cannot carry the
// row) is pinned by scripts/Test-EnemyBarStaggerIl.ps1 and scripts/Verify.ps1 on the real assembly/source.
internal static class EnemyBarStaggerTests
{
    // The focused-enemy bar's own weakspot default, duplicated on purpose so a change to either colour has to be a
    // deliberate, reviewed decision.
    private const float WeakspotRed = 0.937f;
    private const float WeakspotGreen = 0.298f;
    private const float WeakspotBlue = 0.298f;

    private static BarPolicy.StaggerValues Values(BarPolicy.StaggerGroupBuilder limbs, BarPolicy.StaggerGroupBuilder torso,
        bool hasNormal, float normalThreshold)
        => new BarPolicy.StaggerValues(limbs.Build(), torso.Build(), hasNormal, normalThreshold);

    internal static void Run(Action<bool, string> check)
    {
        // ---- the requested shape: the theoretical maximum of each item, nothing else ----------------------------
        var limbs40 = new BarPolicy.StaggerGroupBuilder();
        limbs40.Add(40f);
        var torso50 = new BarPolicy.StaggerGroupBuilder();
        torso50.Add(50f);
        var full = Values(limbs40, torso50, true, 80f);
        check(BarPolicy.StaggerLine(full, "zh") == "四肢 40 · 躯体 50 · 阈值 80",
            "the row reads 四肢 <max> · 躯体 <max> · 阈值 <threshold>: one compact item per confirmable value");
        check(BarPolicy.StaggerLine(full, "en") == "Limb 40 · Torso 50 · Thresh 80",
            "the same values follow the configured language instead of hard-coding Chinese");
        check(BarPolicy.StaggerTokenCount(full) == 3, "a row with three confirmable items counts three tokens");

        // ---- ONE maximum per group: 40 and 60 print 60, never a range and never a minimum ------------------------
        var spread = new BarPolicy.StaggerGroupBuilder();
        spread.Add(40f);
        spread.Add(60f);
        check(BarPolicy.GroupValue(spread.Build()) == "60",
            "a group whose parts have 40 and 60 prints the maximum (60), never the range 40-60 or the minimum 40");
        var mirrored = new BarPolicy.StaggerGroupBuilder();
        mirrored.Add(60f);
        mirrored.Add(40f);
        check(BarPolicy.GroupValue(mirrored.Build()) == "60",
            "the maximum does not depend on the order the game reports the parts in");
        var torsoSpread = new BarPolicy.StaggerGroupBuilder();
        torsoSpread.Add(50f);
        torsoSpread.Add(80f);
        check(BarPolicy.GroupValue(torsoSpread.Build()) == "80",
            "the torso group keeps its own maximum");
        check(!BarPolicy.StaggerLine(Values(spread, torsoSpread, false, 0f), "zh").Contains("-"),
            "no item may render a 40-60 style range: the player asked for the maximum only");
        var half = new BarPolicy.StaggerGroupBuilder();
        half.Add(40f);
        check(BarPolicy.GroupValue(half.Build()) == "40",
            "a limb with capacity 40 shows 40 and never a current/capacity pair such as 15/40");
        check(!BarPolicy.StaggerLine(Values(half, new BarPolicy.StaggerGroupBuilder(), true, 80f), "zh").Contains("/"),
            "no item of the row may contain a current/remaining/ceiling combination");

        // ---- an item without confirmable evidence is OMITTED, never a dash and never a 0 ------------------------
        var noTorso = new BarPolicy.StaggerGroupBuilder();
        noTorso.Add(40f);
        string limbsOnly = BarPolicy.StaggerLine(Values(noTorso, new BarPolicy.StaggerGroupBuilder(), false, 0f), "zh");
        check(limbsOnly == "四肢 40",
            "a body without a confirmable torso/normal item prints only the limb group");
        check(BarPolicy.StaggerTokenCount(Values(noTorso, new BarPolicy.StaggerGroupBuilder(), false, 0f)) == 1,
            "one confirmable item counts one token, so the wrap plan cannot reserve a line for it");
        var torsoOnly = new BarPolicy.StaggerGroupBuilder();
        torsoOnly.Add(30f);
        check(BarPolicy.StaggerLine(Values(new BarPolicy.StaggerGroupBuilder(), torsoOnly, true, 12f), "zh")
            == "躯体 30 · 阈值 12",
            "a body without a confirmable limb item still shows the torso and normal items");
        check(BarPolicy.StaggerLine(Values(new BarPolicy.StaggerGroupBuilder(), new BarPolicy.StaggerGroupBuilder(), true, 80f), "zh")
            == "阈值 80",
            "with no part at all only the independent normal threshold is shown");
        check(BarPolicy.StaggerLine(Values(noTorso, torsoOnly, true, 80f), "en") == "Limb 40 · Torso 30 · Thresh 80",
            "all three items in the English row");

        // ---- nothing confirmable at all: an EMPTY row, which the caller must not draw or reserve space for ----
        var nothing = BarPolicy.StaggerValues.None;
        check(BarPolicy.StaggerLine(nothing, "zh") == string.Empty && BarPolicy.StaggerLine(nothing, "en") == string.Empty,
            "with no confirmable item the row is the empty string, so nothing is drawn and nothing is reserved");
        check(BarPolicy.StaggerTokenCount(nothing) == 0, "no confirmable item means zero tokens, i.e. no line at all");
        foreach (string empty in new[] { BarPolicy.StaggerLine(nothing, "zh"), limbsOnly })
        {
            check(!empty.Contains("\u2014") && !empty.EndsWith(" 0") && !empty.Contains(" 0 ") && !empty.Contains("免疫"),
                "an omitted item is neither a dash, nor a fabricated 0, nor the C-Foam immune sentinel");
        }

        // ---- broken/unreadable values never build a group ------------------------------------------------------
        var broken = new BarPolicy.StaggerGroupBuilder();
        broken.Add(0f);
        broken.Add(-5f);
        broken.Add(float.NaN);
        broken.Add(float.PositiveInfinity);
        broken.Add(float.NegativeInfinity);
        check(!broken.Build().HasValue && BarPolicy.GroupValue(broken.Build()) == string.Empty,
            "a 0, a negative, NaN or Infinity capacity is not a group value, so the group is omitted");
        var mixedGroup = new BarPolicy.StaggerGroupBuilder();
        mixedGroup.Add(float.NaN);
        mixedGroup.Add(25f);
        mixedGroup.Add(0f);
        mixedGroup.Add(70f);
        check(BarPolicy.GroupValue(mixedGroup.Build()) == "70",
            "a mixed group keeps only the readable capacities and still prints the single maximum (70)");
        var mixedSmall = new BarPolicy.StaggerGroupBuilder();
        mixedSmall.Add(float.NaN);
        mixedSmall.Add(25f);
        mixedSmall.Add(0f);
        check(BarPolicy.GroupValue(mixedSmall.Build()) == "25",
            "an unreadable part cannot poison the confirmable ones: the readable maximum wins");

        // ---- threshold formatting: the stored float itself, never rounded up, clamped or converted -------------
        check(BarPolicy.ThresholdValue(40f) == "40" && BarPolicy.ThresholdValue(12.5f) == "12.5"
            && BarPolicy.ThresholdValue(0.375f) == "0.375",
            "a threshold keeps its precision: 40, 12.5 and 0.375 stay exactly that");
        check(BarPolicy.ThresholdValue(39.9999f) == "39.9999",
            "the stored 39.9999 is printed as 39.9999, never rounded up to 40");
        check(BarPolicy.ThresholdValue(0.0001f) == "0.0001",
            "a very small positive threshold keeps its real value instead of degenerating to 0");
        check(BarPolicy.ThresholdValue(1e-6f) == "1E-06" || BarPolicy.ThresholdValue(1e-6f) == "0.000001",
            "a sub-microscopic threshold still renders a real (round-trip) number");
        check(BarPolicy.ThresholdValue(12345678f) == "12345678",
            "a very large capacity keeps its real magnitude instead of being pinned to a printable ceiling");
        check(BarPolicy.ThresholdValue(float.MaxValue) == float.MaxValue.ToString("G", CultureInfo.InvariantCulture),
            "the largest float prints its own shortest round-trip form, not a fabricated 9999999");
        foreach (float probe in new[] { 0.0001f, 0.5f, 7f, 12.5f, 40f, 39.9999f, 12345.678f, 1e-6f, 1e12f, float.MaxValue })
        {
            string text = BarPolicy.ThresholdValue(probe);
            check(text.Length > 0
                && float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out float back)
                && back == probe,
                "every printed threshold round-trips to the SAME float (" + probe.ToString("G", CultureInfo.InvariantCulture) + ")");
        }
        check(BarPolicy.ThresholdValue(0f) == string.Empty && BarPolicy.ThresholdValue(-3f) == string.Empty
            && BarPolicy.ThresholdValue(float.NaN) == string.Empty
            && BarPolicy.ThresholdValue(float.PositiveInfinity) == string.Empty
            && BarPolicy.ThresholdValue(float.NegativeInfinity) == string.Empty,
            "0, negative, NaN and Infinity have no text at all (the item is omitted, never shown as 0)");
        check(BarPolicy.IsUsableThreshold(0.001f) && !BarPolicy.IsUsableThreshold(0f)
            && !BarPolicy.IsUsableThreshold(-1f) && !BarPolicy.IsUsableThreshold(float.NaN)
            && !BarPolicy.IsUsableThreshold(float.PositiveInfinity),
            "a threshold is usable only when it is finite and strictly positive");

        // ---- the game's own limb-destruction switch: only POSITIVE evidence allows the part items ---------------
        check(BarPolicy.HitreactUnspecified == 0 && BarPolicy.HitreactNone == 1 && BarPolicy.HitreactMicro == 2
            && BarPolicy.HitreactLight == 3 && BarPolicy.HitreactHeavy == 4 && BarPolicy.HitreactToDeath == 5
            && BarPolicy.HitreactInstantRagdollDeath == 6,
            "the pinned ES_HitreactType values match the installed interop");
        check(BarPolicy.LimbBreakIsHitreact(BarPolicy.HitreactMicro)
            && BarPolicy.LimbBreakIsHitreact(BarPolicy.HitreactLight)
            && BarPolicy.LimbBreakIsHitreact(BarPolicy.HitreactHeavy),
            "an authored Micro/Light/Heavy limb-destruction reaction is the positive evidence the part items need");
        check(!BarPolicy.LimbBreakIsHitreact(BarPolicy.HitreactNone),
            "None means the game plays no hitreact when a limb breaks, so no part threshold is claimed");
        check(!BarPolicy.LimbBreakIsHitreact(BarPolicy.HitreactUnspecified),
            "Unspecified is unauthored/unknown: the part items are omitted (this is NOT a claim of immunity)");
        check(!BarPolicy.LimbBreakIsHitreact(BarPolicy.HitreactToDeath)
            && !BarPolicy.LimbBreakIsHitreact(BarPolicy.HitreactInstantRagdollDeath),
            "a death reaction is not a stagger threshold, so the part items are omitted");
        check(!BarPolicy.LimbBreakIsHitreact(7) && !BarPolicy.LimbBreakIsHitreact(-1) && !BarPolicy.LimbBreakIsHitreact(99),
            "an unknown/mod enum value is unproven and never enables the part items");
        check(!BarPolicy.LimbBreakIsHitreact(BarPolicy.HitreactMicro - 1)
            && BarPolicy.LimbBreakIsHitreact(BarPolicy.HitreactMicro + 1),
            "the gate is an exact whitelist, not a threshold on the raw value");

        // ---- the normal item is independent of the parts -------------------------------------------------------
        check(BarPolicy.StaggerLine(Values(new BarPolicy.StaggerGroupBuilder(), new BarPolicy.StaggerGroupBuilder(), true, 0.5f), "zh")
            == "阈值 0.5",
            "the normal threshold is shown on its own even when no part is confirmable");
        check(BarPolicy.StaggerLine(Values(limbs40, torso50, false, 0f), "zh") == "四肢 40 · 躯体 50",
            "the parts are shown on their own when the normal threshold is unusable: the two are independent");
        check(!BarPolicy.IsUsableThreshold(0f) && !BarPolicy.IsUsableThreshold(float.NaN),
            "an unusable normal threshold removes only the normal item");

        // ---- anatomical classification: the shipped CD_BodypartType values, never magnitude/index/name --------
        check(BarPolicy.BodyGroup(BarPolicy.PartArmUpperRight) == BarPolicy.StaggerBodyGroup.Limbs
            && BarPolicy.BodyGroup(BarPolicy.PartArmLowerRight) == BarPolicy.StaggerBodyGroup.Limbs
            && BarPolicy.BodyGroup(BarPolicy.PartArmUpperLeft) == BarPolicy.StaggerBodyGroup.Limbs
            && BarPolicy.BodyGroup(BarPolicy.PartArmLowerLeft) == BarPolicy.StaggerBodyGroup.Limbs,
            "both upper/lower arms (and their hands) are 四肢");
        check(BarPolicy.BodyGroup(BarPolicy.PartLegUpperRight) == BarPolicy.StaggerBodyGroup.Limbs
            && BarPolicy.BodyGroup(BarPolicy.PartLegLowerRight) == BarPolicy.StaggerBodyGroup.Limbs
            && BarPolicy.BodyGroup(BarPolicy.PartLegUpperLeft) == BarPolicy.StaggerBodyGroup.Limbs
            && BarPolicy.BodyGroup(BarPolicy.PartLegLowerLeft) == BarPolicy.StaggerBodyGroup.Limbs,
            "both upper/lower legs (and their feet) are 四肢");
        check(BarPolicy.BodyGroup(BarPolicy.PartChest) == BarPolicy.StaggerBodyGroup.Torso
            && BarPolicy.BodyGroup(BarPolicy.PartStomach) == BarPolicy.StaggerBodyGroup.Torso
            && BarPolicy.BodyGroup(BarPolicy.PartHips) == BarPolicy.StaggerBodyGroup.Torso,
            "chest/stomach/hips are 躯体");
        check(BarPolicy.BodyGroup(BarPolicy.PartHead) == BarPolicy.StaggerBodyGroup.Unknown
            && BarPolicy.BodyGroup(BarPolicy.PartUnspecified) == BarPolicy.StaggerBodyGroup.Unknown
            && BarPolicy.BodyGroup(13) == BarPolicy.StaggerBodyGroup.Unknown
            && BarPolicy.BodyGroup(99) == BarPolicy.StaggerBodyGroup.Unknown,
            "head, Unspecified and every future/mod enum value are Unknown and never folded into 四肢 or 躯体");
        check(BarPolicy.BodyGroup(15) == BarPolicy.StaggerBodyGroup.Unknown
            && BarPolicy.BodyGroup(40) == BarPolicy.StaggerBodyGroup.Unknown,
            "a numeric value such as 15 or 40 is never treated as a body part just because it looks like a limb HP");
        check(BarPolicy.BodyGroup(BarPolicy.PartHead) != BarPolicy.StaggerBodyGroup.Limbs
            && BarPolicy.BodyGroup(BarPolicy.PartHead) != BarPolicy.StaggerBodyGroup.Torso,
            "the head (a kill, not a limb break) cannot enter either group");

        // ---- target switching cannot leave a stale row ---------------------------------------------------------
        var switchA = new BarPolicy.StaggerGroupBuilder();
        switchA.Add(40f);
        string firstTarget = BarPolicy.StaggerLine(Values(switchA, new BarPolicy.StaggerGroupBuilder(), true, 80f), "zh");
        string cleared = BarPolicy.StaggerLine(BarPolicy.StaggerValues.None, "zh");
        var switchB = new BarPolicy.StaggerGroupBuilder();
        switchB.Add(30f);
        string secondTarget = BarPolicy.StaggerLine(Values(switchB, new BarPolicy.StaggerGroupBuilder(), true, 12f), "zh");
        string switchToNothing = BarPolicy.StaggerLine(
            Values(new BarPolicy.StaggerGroupBuilder(), new BarPolicy.StaggerGroupBuilder(), false, 0f), "zh");
        check(firstTarget == "四肢 40 · 阈值 80" && cleared == string.Empty
            && secondTarget == "四肢 30 · 阈值 12",
            "switching targets rebuilds every item from the new enemy; the cleared state is an empty row, not the old values");
        check(switchToNothing == string.Empty,
            "switching to a target with no confirmable item yields an empty row, so the old numbers cannot be reused");

        // ---- row layout is computed independently of DrawLabel ------------------------------------------------
        int small = BarPolicy.StaggerFontPixels(BarPolicy.DefaultNumberSize, 720);
        int large = BarPolicy.StaggerFontPixels(BarPolicy.DefaultNumberSize, 2160);
        check(small >= BarPolicy.StaggerMinFontPixels(720) && large >= small,
            "the row derives its own font pixels from the configured size and screen height (never from DrawLabel)");
        check(BarPolicy.StaggerFontPixels(1f, 1080) >= BarPolicy.StaggerMinFontPixels(1080),
            "an out-of-range configured size still yields a legible minimum instead of a zero-size row");

        // The old centred helper turned 960 into 860 for a 200 px row. The left anchor must keep the name/bar x.
        float margin = BarPolicy.StaggerRowMargin(1080);
        check(Math.Abs(BarPolicy.StaggerRowLeft(960f, 200f, 1920, 1080) - 960f) < 0.01f,
            "the row keeps the monster name's x (960) instead of centring itself at 860 under a 200 px row");
        check(Math.Abs(BarPolicy.StaggerRowLeft(0f, 200f, 1920, 1080) - margin) < 0.01f
            && BarPolicy.StaggerRowLeft(1919f, 200f, 1920, 1080) <= 1920f - margin - 200f + 0.01f,
            "the left anchor is clamped inside the screen margins at both edges");
        check(Math.Abs(BarPolicy.StaggerAvailableWidth(100f, 1920, 1080) - (1920f - margin - 100f)) < 0.01f
            && Math.Abs(BarPolicy.StaggerAvailableWidth(0f, 1920, 1080) - (1920f - margin * 2f)) < 0.01f
            && BarPolicy.StaggerAvailableWidth(0f, 0, 1080) == 0f,
            "the available width starts at the aligned glyph and never leaves the screen margin");

        // 1920/300/320 are 1/2/3 rows: the wide row is scaled or wrapped, never silently dropped.
        check(BarPolicy.StaggerRows(300f, 200f, 250f, 150f, 3) == 1
            && BarPolicy.StaggerRows(300f, 320f, 250f, 150f, 3) == 2
            && BarPolicy.StaggerRows(300f, 320f, 320f, 150f, 3) == 3
            && BarPolicy.StaggerRows(0f, 200f, 250f, 150f, 3) == 3,
            "a full row fits on one line; a narrow screen wraps at group boundaries (2/3 lines) instead of hiding");
        // A row that lost an item must never be planned as an empty line.
        check(BarPolicy.StaggerRows(300f, 200f, 200f, 200f, 1) == 1
            && BarPolicy.StaggerRows(300f, 400f, 400f, 200f, 1) == 1,
            "a single-item row is always one line, even when it has to be scaled or clamped");
        check(BarPolicy.StaggerRows(300f, 400f, 200f, 200f, 2) == 2,
            "a two-item row that does not fit becomes exactly two lines (never two lines plus an empty one)");
        check(BarPolicy.StaggerRows(300f, 200f, 200f, 200f, 0) == 0
            && BarPolicy.StaggerRows(0f, 200f, 250f, 150f, 0) == 0,
            "a row with no item plans zero lines, so the caller draws nothing at all");
        check(BarPolicy.StaggerRows(300f, 200f, 200f, 200f, 9) == 1
            && BarPolicy.StaggerRows(0f, 200f, 250f, 150f, 9) == BarPolicy.MaxStaggerTokens,
            "an impossible token count is clamped to the three shipped items");
        check(BarPolicy.StaggerRowY(100f, 1080) > 100f,
            "the row hangs below the bar instead of overlapping it");

        // ---- the real first-glyph origin includes rect + alignment + padding/offset ---------------------------
        float leftOrigin = BarPolicy.TextOriginX(100f, 300f, 120f, 7f, 5f, 2f, BarPolicy.TextAlignLeft);
        float centreOrigin = BarPolicy.TextOriginX(100f, 300f, 120f, 7f, 5f, 2f, BarPolicy.TextAlignCenter);
        float rightOrigin = BarPolicy.TextOriginX(100f, 300f, 120f, 7f, 5f, 2f, BarPolicy.TextAlignRight);
        check(Math.Abs(leftOrigin - 109f) < 0.01f,
            "left-aligned text starts at rect.x + padding.left + contentOffset (100 + 7 + 2 = 109), not at rect.x");
        check(Math.Abs(centreOrigin - 193f) < 0.01f,
            "centred text adds half of the inner width after padding (109 + (288-120)/2 = 193)");
        check(Math.Abs(rightOrigin - 277f) < 0.01f,
            "right-aligned text ends at the padded right edge (109 + 288 - 120 = 277)");
        check(BarPolicy.TextOriginX(float.NaN, -1f, float.NaN, float.NaN, float.NaN, float.NaN, BarPolicy.TextAlignLeft) == 0f,
            "unreadable rect/padding values fall back to a finite origin instead of NaN/Infinity");

        // ---- the fixed light green is independent of the weakspot and C-Foam colours --------------------------
        check(Math.Abs(BarPolicy.StaggerTextRed - 120f / 255f) < 0.0001f
            && Math.Abs(BarPolicy.StaggerTextGreen - 220f / 255f) < 0.0001f
            && Math.Abs(BarPolicy.StaggerTextBlue - 160f / 255f) < 0.0001f,
            "the stagger row is the fixed light green #78DCA0 (120/220/160)");
        check(BarPolicy.StaggerTextRed != WeakspotRed || BarPolicy.StaggerTextGreen != WeakspotGreen
            || BarPolicy.StaggerTextBlue != WeakspotBlue,
            "the stagger green is a different colour from the weakspot red it sits next to");
        check(Math.Abs(BarPolicy.StaggerTextRed - BarPolicy.CfoamTagRed) > 0.0001f
            || Math.Abs(BarPolicy.StaggerTextGreen - BarPolicy.CfoamTagGreen) > 0.0001f
            || Math.Abs(BarPolicy.StaggerTextBlue - BarPolicy.CfoamTagBlue) > 0.0001f,
            "the stagger green is a different colour from the C-Foam amber, so glue mode cannot recolour it");
        check(BarPolicy.SelectEnemyTag(true, true, "[头 1.5×]", "[结沫*3]") == "[结沫*3]"
            && BarPolicy.SelectEnemyTag(false, true, "[头 1.5×]", "[结沫*3]") == "[头 1.5×]",
            "the existing weakspot/C-Foam tag selector still decides the line above the bar, untouched by the green row");
        check(BarPolicy.CfoamTag(9f) == "[结沫*3]" && BarPolicy.CfoamTag(BarPolicy.CfoamImmuneTolerance) == "[结沫*免疫]",
            "the C-Foam tag keeps its own amber wording and immune sentinel");

        // ---- 1.2.38: the compact row is ONE line, items joined by a single separator ---------------------------
        check(BarPolicy.StaggerJoin("四肢 40", "躯体 50", "阈值 80") == "四肢 40 · 躯体 50 · 阈值 80",
            "three confirmable items join with exactly one separator between neighbours");
        check(BarPolicy.StaggerJoin("四肢 40", "", "阈值 80") == "四肢 40 · 阈值 80"
            && BarPolicy.StaggerJoin("", "躯体 50", "") == "躯体 50"
            && BarPolicy.StaggerJoin("", "", "阈值 80") == "阈值 80"
            && BarPolicy.StaggerJoin("", "", "") == string.Empty,
            "an omitted item leaves no leading, trailing or doubled separator");
        check(!BarPolicy.StaggerJoin("四肢 40", "", "阈值 80").Contains("· ·")
            && !BarPolicy.StaggerJoin("", "躯体 50", "阈值 80").StartsWith("·"),
            "two present items can never produce a doubled or leading separator");

        // ---- 1.2.38: the printed distance is player->enemy, one decimal, invariant ----------------------------
        check(BarPolicy.DistanceText(BarPolicy.DistanceDecimetres(12.34f)) == "12.3 m",
            "12.34 m prints one decimal place as 12.3 m");
        check(BarPolicy.DistanceText(BarPolicy.DistanceDecimetres(0f)) == "0.0 m"
            && BarPolicy.DistanceText(BarPolicy.DistanceDecimetres(59.96f)) == "60.0 m"
            && BarPolicy.DistanceText(BarPolicy.DistanceDecimetres(7f)) == "7.0 m",
            "a whole metre still shows its tenth (7.0 m) and 59.96 rounds up to 60.0 m");
        check(BarPolicy.DistanceDecimetres(float.NaN) == -1 && BarPolicy.DistanceDecimetres(-1f) == -1
            && BarPolicy.DistanceText(-1) == BarPolicy.NoDistanceText,
            "an unreadable or negative distance has no number at all, so the row is omitted instead of printing 0");
        check(BarPolicy.DistanceDecimetres(999999f) == 99999 && BarPolicy.DistanceText(99999) == "9999.9 m",
            "an absurd distance is clamped to the printable maximum instead of overflowing the row");
        check(BarPolicy.DistanceText(123) == "12.3 m" && BarPolicy.DistanceDecimetres(12.3f) == 123,
            "the decimetre cache and the formatter agree, so a cached string is never one step stale");

        // ---- 1.2.38: the frozen kill frame holds 0.30 s, fades 0.15 s, then draws nothing -------------------
        check(BarPolicy.DeathAlpha(0f) == 1f && BarPolicy.DeathAlpha(0.299f) == 1f,
            "the kill frame is fully opaque for the whole 0.30 s hold");
        check(Math.Abs(BarPolicy.DeathAlpha(0.375f) - 0.5f) < 0.001f,
            "halfway through the 0.15 s fade the frame is at half opacity");
        check(BarPolicy.DeathAlpha(0.45f) == 0f && BarPolicy.DeathAlpha(5f) == 0f
            && BarPolicy.DeathAlpha(float.NaN) == 0f && BarPolicy.DeathAlpha(-1f) == 0f,
            "after 0.45 s (and for an unreadable clock) nothing is drawn at all");
        check(!BarPolicy.DeathFinished(BarPolicy.DeathHoldSeconds)
            && BarPolicy.DeathFinished(BarPolicy.DeathHoldSeconds + BarPolicy.DeathFadeSeconds),
            "the freeze ends at the end of the fade, never during the hold");
        check(BarPolicy.DeathName("小白", "zh") == "小白 已击杀"
            && BarPolicy.DeathName("Charger", "en") == "Charger Killed",
            "the death suffix follows a single space without parentheses");
        check(BarPolicy.DeathName(string.Empty, "zh") == "已击杀" && BarPolicy.DeathSuffix("en") == "Killed",
            "with the name hidden the suffix stands alone instead of printing a bare separator");

        // ---- 1.2.38: the column is one stack, measured once, and an absent row spends no gap -----------------
        float gap = BarPolicy.RowGap(1080);
        BarPolicy.BarRows allRows = BarPolicy.StackRows(5f, 20f, 22f, 22f, 20f, gap);
        check(Math.Abs(allRows.Height - (20f + gap + 22f + gap + 5f + gap + 20f)) < 0.01f,
            "one shared name and health row, status immediately under the bar");
        check(allRows.DistanceY == 0f && Math.Abs(allRows.NameY - (20f + gap)) < 0.01f
            && Math.Abs(allRows.BarY - (20f + gap + 22f + gap)) < 0.01f,
            "the rows stack top-down and the bar sits exactly under the name row");
        check(allRows.HealthY == allRows.NameY && allRows.HealthY < allRows.BarY
            && Math.Abs(allRows.StaggerY - (allRows.BarY + 5f + gap)) < 0.01f,
            "health shares the name baseline, stagger starts below the bar");
        BarPolicy.BarRows noName = BarPolicy.StackRows(5f, 0f, 0f, 22f, 0f, gap);
        check(Math.Abs(noName.Height - (5f + gap + 22f)) < 0.01f && noName.BarY == 22f + gap && noName.NameHeight == 0f
            && noName.HealthY == 0f,
            "with the name and the stagger row hidden the column shrinks instead of reserving empty rows");
        check(BarPolicy.StackRows(0f, 0f, 0f, 0f, 0f, gap).Height == 0f,
            "a column with nothing to draw has zero height, so nothing is placed and nothing is reserved");

        // ---- 1.2.38: placement uses the whole projected SILHOUETTE, never the head point -----------------------
        BarPolicy.BarRows column = BarPolicy.StackRows(5f, 20f, 22f, 22f, 20f, gap);   // 73 px tall at 1080p
        float headClearance = BarPolicy.BlockClearancePixels * BarPolicy.ResolutionScale(1080);
        float reticleHalf = BarPolicy.ReticleSafeHalfPixels * BarPolicy.ResolutionScale(1080);
        float retLeft = 960f - reticleHalf, retRight = 960f + reticleHalf;
        float retTop = 540f - reticleHalf, retBottom = 540f + reticleHalf;
        const int W = 1920, H = 1080;
        var tall = new BarPolicy.ScreenBox(860f, 300f, 1060f, 700f, true);
        var wideShoulders = new BarPolicy.ScreenBox(700f, 60f, 1200f, 400f, true);   // head 960, shoulder edge 1200
        BarPolicy.BlockPlacement above = BarPolicy.PlaceBlock(BarPolicy.BarPlacement.Above, tall, 200f, column, W, H, 0.10f, 0.46f, 0f);
        check(above.Mode == BarPolicy.BarPlacement.Above
            && Math.Abs(above.Top + above.Height - (tall.Top - headClearance)) < 0.01f,
            "above: the column's BOTTOM sits the clearance above the projected silhouette top");
        check(Math.Abs(above.Left + above.Width * 0.5f - 960f) < 0.01f,
            "above: the column is centred on the silhouette");
        check(!BarPolicy.RectsOverlap(above.Left, above.Top, above.Left + above.Width, above.Top + above.Height,
                retLeft, retTop, retRight, retBottom),
            "above: the whole column clears the reticle keep-out square");

        // A silhouette whose top edge is already at the crosshair: the column is lifted ABOVE the reticle instead of
        // dropping its health/stagger rows onto it.
        var lowTop = new BarPolicy.ScreenBox(860f, 590f, 1060f, 900f, true);
        BarPolicy.BlockPlacement lifted = BarPolicy.PlaceBlock(BarPolicy.BarPlacement.Above, lowTop, 200f, column, W, H, 0.10f, 0.46f, 0f);
        check(lifted.Mode == BarPolicy.BarPlacement.Above && Math.Abs(lifted.Top - (retTop - column.Height)) < 0.01f,
            "the whole column is lifted above the reticle when its bottom would otherwise cross it");
        check(!BarPolicy.RectsOverlap(lifted.Left, lifted.Top, lifted.Left + lifted.Width, lifted.Top + lifted.Height,
                retLeft, retTop, retRight, retBottom),
            "the lifted column - stagger row included - still clears the reticle");

        // WIDE SHOULDERS: the head point is 960 but the silhouette ends at 1200, so the side column must start at 1206.
        // This is the exact case the reviewer rejected (a column standing ~70 px on the shoulder).
        BarPolicy.BlockPlacement right = BarPolicy.PlaceBlock(BarPolicy.BarPlacement.Above, wideShoulders, 200f, column, W, H, 0.10f, 0.46f, 0f);
        check(right.Mode == BarPolicy.BarPlacement.Right
            && Math.Abs(right.Left - (wideShoulders.Right + BarPolicy.SideGapPixels)) < 0.01f,
            "a side placement starts at the SILHOUETTE edge plus the gap, never at the head point");
        check(!BarPolicy.RectsOverlap(right.Left, right.Top, right.Left + right.Width, right.Top + right.Height,
                wideShoulders.Left, wideShoulders.Top, wideShoulders.Right, wideShoulders.Bottom),
            "a side placement never overlaps the silhouette it was measured from");

        var rightEdge = new BarPolicy.ScreenBox(1500f, 60f, 1900f, 400f, true);
        BarPolicy.BlockPlacement left = BarPolicy.PlaceBlock(BarPolicy.BarPlacement.Above, rightEdge, 200f, column, W, H, 0.10f, 0.46f, 0f);
        check(left.Mode == BarPolicy.BarPlacement.Left
            && Math.Abs(left.Left + left.Width - (rightEdge.Left - BarPolicy.SideGapPixels)) < 0.01f,
            "on the right edge the column flips to the LEFT silhouette edge plus the gap");

        // A side column whose centred position would cross the reticle dodges it vertically rather than sitting on the
        // crosshair.
        float fractional = BarPolicy.ResolutionScale(844);
        var fractionalRows = BarPolicy.StackRows(5f * fractional, 7f + 8f * fractional, 9f + 8f * fractional,
            9f + 8f * fractional, 9f + 8f * fractional, BarPolicy.RowGap(844));
        var narrow = BarPolicy.PlaceBlock(BarPolicy.BarPlacement.Hidden,
            new BarPolicy.ScreenBox(148.2f, 447.32f, 241.8f, 759.6f, true), 200f * fractional,
            fractionalRows, 390, 844, 0.10f, 0.46f, -8f);
        check(narrow.Mode == BarPolicy.BarPlacement.Above && narrow.Top + narrow.Height <= 422f - 26f * fractional,
            "fractional 390x844 scale keeps the exact bottom outside the reticle without dropping the bar");
        var nowFits = new BarPolicy.ScreenBox(700f, 150f, 900f, 930f, true);
        check(BarPolicy.PlaceBlock(BarPolicy.BarPlacement.Right, nowFits, 200f, column, W, H, 0.10f, 0.46f, 0f).Mode == BarPolicy.BarPlacement.Above,
            "the compact header lets this previously side-only silhouette return above");
        var crosshair = new BarPolicy.ScreenBox(700f, 100f, 900f, 980f, true);
        BarPolicy.BlockPlacement dodged = BarPolicy.PlaceBlock(BarPolicy.BarPlacement.Right, crosshair, 200f, column, W, H, 0.10f, 0.46f, 0f);
        check(dodged.Mode == BarPolicy.BarPlacement.Right && Math.Abs(dodged.Top - (retTop - column.Height)) < 0.01f,
            "a side column dodges the reticle vertically instead of covering the crosshair");
        check(!BarPolicy.RectsOverlap(dodged.Left, dodged.Top, dodged.Left + dodged.Width, dodged.Top + dodged.Height,
                retLeft, retTop, retRight, retBottom),
            "the dodged side column clears the reticle");

        // Nothing fits: hide, never clip and never cover.
        BarPolicy.BlockPlacement none = BarPolicy.PlaceBlock(BarPolicy.BarPlacement.Above,
            new BarPolicy.ScreenBox(860f, 60f, 1060f, 400f, true), 1800f, column, W, H, 0.10f, 0.46f, 0f);
        check(none.Mode == BarPolicy.BarPlacement.Hidden,
            "when neither above nor either side fits, the column is hidden");
        // A head-point fallback has no width, so it may never produce a side placement.
        BarPolicy.BlockPlacement noContour = BarPolicy.PlaceBlock(BarPolicy.BarPlacement.Above,
            BarPolicy.HeadPointBox(200f, 60f), 200f, column, W, H, 0.10f, 0.46f, 0f);
        check(noContour.Mode == BarPolicy.BarPlacement.Hidden,
            "without a trustworthy contour a side placement is refused instead of guessed from the head point");
        check(BarPolicy.PlaceBlock(BarPolicy.BarPlacement.Above, tall, 200f, column, 0, 0, 0.10f, 0.46f, 0f).Mode
            == BarPolicy.BarPlacement.Hidden
            && BarPolicy.PlaceBlock(BarPolicy.BarPlacement.Above, tall, 0f, column, W, H, 0.10f, 0.46f, 0f).Mode
            == BarPolicy.BarPlacement.Hidden,
            "a zero screen or a zero-width column places nothing at all");

        // A side placement is a fallback: as soon as the top has room again it must go back to the top.
        BarPolicy.BlockPlacement backToTop = BarPolicy.PlaceBlock(BarPolicy.BarPlacement.Right,
            new BarPolicy.ScreenBox(300f, 300f, 500f, 700f, true), 200f, column, W, H, 0.10f, 0.46f, 0f);
        check(backToTop.Mode == BarPolicy.BarPlacement.Above,
            "a column that was on a side returns to the top as soon as the top fits again");
        BarPolicy.BlockPlacement staySide = BarPolicy.PlaceBlock(BarPolicy.BarPlacement.Right, wideShoulders, 200f,
            column, W, H, 0.10f, 0.46f, 0f);
        check(staySide.Mode == BarPolicy.BarPlacement.Right && Math.Abs(staySide.Left - right.Left) < 0.01f
            && Math.Abs(staySide.Top - right.Top) < 0.01f,
            "with no room above the same side is kept, and the same silhouette gives the same rect next frame");

        // Footprint helpers: the widest row wins, and the reticle test is exact at the touching edge.
        check(Math.Abs(BarPolicy.ColumnWidth(200f, 300f, 40f, 30f, 60f, 6f) - 366f) < 0.01f
            && Math.Abs(BarPolicy.ColumnWidth(200f, 100f, 0f, 30f, 60f, 6f) - 200f) < 0.01f,
            "the placement footprint fits the joined name/health header as well as the status row");
        check(BarPolicy.ColumnWidth(200, 56, 258, 40, 80, 6) == 258 && BarPolicy.JoinedWidth(0, 100, 6) == 100,
            "a wide status row drives the bounds and missing fields have no gap");
        string[] sparse = { "", "躯体 50", "阈值 80" };
        BarPolicy.CompactTokens(sparse);
        check(sparse[0] == "躯体 50" && sparse[1] == "阈值 80" && sparse[2] == "", "missing limb item cannot erase another token on wrap");
        check(!BarPolicy.RectsOverlap(0f, 0f, 10f, 10f, 10f, 0f, 20f, 10f)
            && BarPolicy.RectsOverlap(0f, 0f, 11f, 10f, 10f, 0f, 20f, 10f),
            "a rect that only touches the reticle square does not overlap it");

        // ---- 1.2.38d: no offset and no leftover state may put the column on the target or the reticle ---------
        // A POSITIVE vertical offset tries to move the column down: the hard bound stops it at the clearance line.
        BarPolicy.BlockPlacement pushedDown = BarPolicy.PlaceBlock(BarPolicy.BarPlacement.Above, tall, 200f, column,
            W, H, 0.10f, 0.46f, 120f);
        check(pushedDown.Mode == BarPolicy.BarPlacement.Above
            && Math.Abs(pushedDown.Top + pushedDown.Height - (tall.Top - headClearance)) < 0.01f,
            "a positive vertical offset cannot push the column past the clearance line above the silhouette");
        check(!BarPolicy.RectsOverlap(pushedDown.Left, pushedDown.Top, pushedDown.Left + pushedDown.Width,
                pushedDown.Top + pushedDown.Height, tall.Left, tall.Top, tall.Right, tall.Bottom),
            "the offset column never intersects the silhouette it hangs above");
        check(Math.Abs(BarPolicy.PlaceBlock(BarPolicy.BarPlacement.Above, tall, 200f, column, W, H, 0.10f, 0.46f, 400f).Top
            - pushedDown.Top) < 0.01f,
            "an absurd positive offset lands on the same hard bound instead of the monster");
        // A NEGATIVE offset tries to lift it out of the band: the band floor stops it, and the bar row stays inside.
        BarPolicy.BlockPlacement liftedTooFar = BarPolicy.PlaceBlock(BarPolicy.BarPlacement.Hidden, tall, 200f, column,
            W, H, 0.10f, 0.46f, -200f);
        check(liftedTooFar.Mode == BarPolicy.BarPlacement.Above
            && Math.Abs(liftedTooFar.Top - (0.10f * H - column.BarY)) < 0.01f,
            "a negative offset stops at the band floor: the BAR row, not the box, owns the configured band");
        check(Math.Abs(liftedTooFar.Top + column.BarY - 0.10f * H) < 0.01f,
            "the bar row sits exactly on MinScreenFraction after the clamp");
        // maxFraction is a real bound again: the bar row may not go below the configured bottom edge.
        var belowBand = new BarPolicy.ScreenBox(200f, 700f, 400f, 1050f, true);
        BarPolicy.BlockPlacement clampedToBand = BarPolicy.PlaceBlock(BarPolicy.BarPlacement.Hidden, belowBand, 200f,
            column, W, H, 0.10f, 0.46f, 0f);
        check(clampedToBand.Mode == BarPolicy.BarPlacement.Above
            && clampedToBand.Top + column.BarY + column.BarHeight <= 0.46f * H + 0.01f
            && Math.Abs(clampedToBand.Top + column.BarY + column.BarHeight - 0.46f * H) < 0.01f,
            "MaxScreenFraction still owns the bar row: it stops exactly on the configured bottom edge");
        // The deadband is bounded and state-only: a column that is ALREADY above may sit 4 px outside the band, a fresh
        // one may not - and neither is allowed to touch the silhouette.
        float nearFloor = H * 0.10f + (column.Height - column.BarY) + headClearance - 2f;
        var justBelowFloor = new BarPolicy.ScreenBox(860f, nearFloor, 1060f, 700f, true);
        BarPolicy.BlockPlacement keptAbove = BarPolicy.PlaceBlock(BarPolicy.BarPlacement.Above, justBelowFloor, 200f,
            column, W, H, 0.10f, 0.46f, 0f);
        check(keptAbove.Mode == BarPolicy.BarPlacement.Above
            && keptAbove.Top + column.BarY < 0.10f * H
            && keptAbove.Top + column.BarY >= 0.10f * H - BarPolicy.PlacementDeadbandPixels - 0.01f
            && Math.Abs(keptAbove.Top + keptAbove.Height - (justBelowFloor.Top - headClearance)) < 0.01f,
            "an already-above column keeps its seat inside the 4 px deadband above the band floor");
        BarPolicy.BlockPlacement freshAbove = BarPolicy.PlaceBlock(BarPolicy.BarPlacement.Hidden, justBelowFloor, 200f,
            column, W, H, 0.10f, 0.46f, 0f);
        check(freshAbove.Mode != BarPolicy.BarPlacement.Above,
            "a fresh placement does not borrow the deadband: without room inside the band the top is not used");
        check(freshAbove.Mode != BarPolicy.BarPlacement.Above || !BarPolicy.RectsOverlap(freshAbove.Left,
                freshAbove.Top, freshAbove.Left + freshAbove.Width, freshAbove.Top + freshAbove.Height,
                justBelowFloor.Left, justBelowFloor.Top, justBelowFloor.Right, justBelowFloor.Bottom),
            "the deadband never buys an intersection with the silhouette");

        // ---- 1.2.38e: production-policy replay - movement, reuse, Hidden-then-death, screen edges ------------
        // MOVEMENT: the contour is re-projected every frame, so the column follows the box exactly (no 0.35 s lag).
        var moved = new BarPolicy.ScreenBox(tall.Left + 200f, tall.Top + 150f, tall.Right + 200f, tall.Bottom + 150f, true);
        BarPolicy.BlockPlacement afterMove = BarPolicy.PlaceBlock(BarPolicy.BarPlacement.Above, moved, 200f, column, W, H,
            0.10f, 0.46f, 0f);
        check(afterMove.Mode == BarPolicy.BarPlacement.Above
            && Math.Abs((afterMove.Top + afterMove.Height) - (moved.Top - headClearance)) < 0.01f,
            "a moved silhouette moves the column with it on the very next frame");
        // REUSE: the geometry is identical for a recycled object, but the FREEZE must not be.
        BarPolicy.BlockPlacement sameGeometry = BarPolicy.PlaceBlock(BarPolicy.BarPlacement.Above, tall, 200f, column,
            W, H, 0.10f, 0.46f, 0f);
        check(sameGeometry.Mode == above.Mode && Math.Abs(sameGeometry.Top - above.Top) < 0.01f,
            "placement is pure geometry: it does not depend on which object owns the contour");
        check(!BarPolicy.CanFreezeDrawn(true, 0x1000, 77, 0x1000, 78),
            "a reused slot (same pointer, new instance id) may never freeze the old column");
        // HIDDEN-THEN-DEATH: a Hidden frame drops the drawn record, so nothing can be frozen afterwards.
        BarPolicy.BlockPlacement gone = BarPolicy.PlaceBlock(BarPolicy.BarPlacement.Above,
            new BarPolicy.ScreenBox(860f, 60f, 1060f, 400f, true), 1800f, column, W, H, 0.10f, 0.46f, 0f);
        check(gone.Mode == BarPolicy.BarPlacement.Hidden && !BarPolicy.CanFreezeDrawn(false, 0x1000, 77, 0x1000, 77),
            "after a Hidden frame there is no on-screen column left to freeze");
        // SCREEN EDGES: the column is clamped inside the margins and never leaves the screen.
        var leftEdge = new BarPolicy.ScreenBox(-40f, 300f, 120f, 700f, true);
        BarPolicy.BlockPlacement atLeft = BarPolicy.PlaceBlock(BarPolicy.BarPlacement.Above, leftEdge, 200f, column,
            W, H, 0.10f, 0.46f, 0f);
        check(atLeft.Mode == BarPolicy.BarPlacement.Above && atLeft.Left >= 12f
            && atLeft.Left + atLeft.Width <= W - 12f + 0.01f,
            "a silhouette hanging off the left edge still places a fully on-screen column");
        var rightEdge2 = new BarPolicy.ScreenBox(1840f, 300f, 1960f, 700f, true);
        BarPolicy.BlockPlacement atRight = BarPolicy.PlaceBlock(BarPolicy.BarPlacement.Above, rightEdge2, 200f, column,
            W, H, 0.10f, 0.46f, 0f);
        check(atRight.Mode == BarPolicy.BarPlacement.Above && atRight.Left + atRight.Width <= W - 12f + 0.01f,
            "a silhouette hanging off the right edge keeps the column inside the right margin");
        var aboveScreen = new BarPolicy.ScreenBox(860f, -80f, 1060f, 260f, true);
        BarPolicy.BlockPlacement high2 = BarPolicy.PlaceBlock(BarPolicy.BarPlacement.Above, aboveScreen, 200f, column,
            W, H, 0.10f, 0.46f, 0f);
        check(high2.Mode != BarPolicy.BarPlacement.Above || high2.Top >= 12f,
            "a silhouette above the screen never places the column off the top edge");
        var belowScreen = new BarPolicy.ScreenBox(860f, 900f, 1060f, 1200f, true);
        BarPolicy.BlockPlacement low2 = BarPolicy.PlaceBlock(BarPolicy.BarPlacement.Above, belowScreen, 200f, column,
            W, H, 0.10f, 0.46f, 0f);
        check(low2.Mode == BarPolicy.BarPlacement.Hidden ? true : low2.Top + low2.Height <= H - 12f + 0.01f,
            "a silhouette below the screen either hides the column or keeps it above the bottom margin");

        // ---- 1.2.38f: ONE pre-layout - the height the block reserves is the height that is painted -------
        float lineH = 20f;
        BarPolicy.BarRows oneLine = BarPolicy.StackRows(5f, 0f, 22f, 22f, lineH, gap);
        BarPolicy.BarRows twoLines = BarPolicy.StackRows(5f, 0f, 22f, 22f, lineH * 2f, gap);
        check(Math.Abs((twoLines.Height - oneLine.Height) - lineH) < 0.01f,
            "a two-line stagger row makes the block exactly one line taller, so nothing paints outside the reserved slot");
        check(Math.Abs(twoLines.StaggerY - oneLine.StaggerY) < 0.01f
            && Math.Abs(twoLines.Height - (twoLines.StaggerY + lineH * 2f)) < 0.01f,
            "the stagger slot starts at the same y for any line count and the block ends exactly at its last line");
        bool numbersOn = true, numbersOff = false;
        BarPolicy.BarRows withNumbers = BarPolicy.StackRows(5f, 0f, 22f, numbersOn ? 22f : 0f, lineH, gap);
        BarPolicy.BarRows withoutNumbers = BarPolicy.StackRows(5f, 0f, 22f, numbersOff ? 22f : 0f, lineH, gap);
        check(withNumbers.StaggerY == withoutNumbers.StaggerY && withNumbers.Height == withoutNumbers.Height,
            "health toggles horizontally and cannot shift the status row vertically");
        check(BarPolicy.StaggerRows(120f, 300f, 300f, 140f, 3) == 3,
            "a row that still cannot fit after shrinking plans one line per item (no content is dropped)");
        check(Math.Abs(BarPolicy.ColumnWidth(200f, 300f, 0f, 0f, 0f, 0f) - 300f) < 0.01f,
            "a long name widens the block so the widest line still cannot spill outside it");

        // ---- 1.2.38c: identity means "same object", so any conflict rejects -------------------------------
        check(BarPolicy.SameIdentity(0x1000, 77, 0x1000, 77),
            "the same native pointer AND the same instance id is the same object");
        check(!BarPolicy.SameIdentity(0x1000, 78, 0x1000, 77),
            "a matching pointer with a different instance id is a recycled slot, not the same enemy");
        check(!BarPolicy.SameIdentity(0x2000, 77, 0x1000, 77),
            "a matching instance id with a different pointer is a different object");
        check(BarPolicy.SameIdentity(0x1000, int.MinValue, 0x1000, 77)
            && BarPolicy.SameIdentity(0x1000, int.MinValue, 0x1000, int.MinValue)
            && BarPolicy.SameIdentity(0x1000, 77, 0x1000, int.MinValue),
            "an unreadable instance id on either side cannot veto the pointer the two sides agree on");
        check(!BarPolicy.SameIdentity(0, int.MinValue, 0x1000, 77)
            && !BarPolicy.SameIdentity(0x1000, 77, 0, int.MinValue)
            && !BarPolicy.SameIdentity(0, int.MinValue, 0, int.MinValue),
            "with nothing readable on either side there is no identity at all");
        check(BarPolicy.SameIdentity(0, 77, 0, 77) && !BarPolicy.SameIdentity(0, 78, 0, 77),
            "with no pointer the instance id decides on its own, and still rejects a mismatch");

        // Only a frame that was really drawn, by this very object, may be frozen.
        check(BarPolicy.CanFreezeDrawn(true, 0x1000, 77, 0x1000, 77),
            "a drawn frame of the same object may be frozen");
        check(!BarPolicy.CanFreezeDrawn(false, 0x1000, 77, 0x1000, 77),
            "a target that was never drawn has no frame to freeze");
        check(!BarPolicy.CanFreezeDrawn(true, 0x1000, 77, 0x1000, 78)
            && !BarPolicy.CanFreezeDrawn(true, 0x1000, 77, 0x2000, 77),
            "a frame drawn for another object (switched target or recycled slot) may never be frozen");
        check(!BarPolicy.CanFreezeDrawn(true, 0, int.MinValue, 0x1000, 77),
            "an empty drawn record can never authorise a freeze");

        // ---- 1.2.38: centred rows share one axis and one margin clamp -----------------------------------------
        check(Math.Abs(BarPolicy.CenterRowX(960f, 200f, 1920, 1080) - 860f) < 0.01f,
            "a centred row starts at axis - width/2 (960 - 100 = 860)");
        check(Math.Abs(BarPolicy.CenterRowX(5f, 200f, 1920, 1080) - margin) < 0.01f
            && BarPolicy.CenterRowX(1915f, 200f, 1920, 1080) <= 1920f - margin - 200f + 0.01f,
            "the centred row is clamped inside the screen margins at both edges");
        BarPolicy.CenterHeader(960f, 24f, 50f, 6f, 1920, 1080, out float nameX, out float healthX);
        check(nameX == 920f && healthX == 950f, "name and health share one centred 80 px group");
        BarPolicy.CenterHeader(375f, 70f, 44f, 6f, 1920, 1080, out nameX, out healthX);
        check(nameX == 315f && healthX == 391f, "the death suffix participates in centring on an off-centre bar");
        BarPolicy.CenterHeader(375f, 0f, 44f, 6f, 1920, 1080, out nameX, out healthX);
        check(healthX == 353f, "health alone is centred without a phantom gap");
        BarPolicy.CenterHeader(375f, 70f, 0f, 6f, 1920, 1080, out nameX, out healthX);
        check(nameX == 340f, "name alone is centred without a phantom gap");
        BarPolicy.CenterHeader(1918f, 70f, 44f, 6f, 1920, 1080, out nameX, out healthX);
        check(healthX + 44f == 1920f - margin && healthX - nameX == 76f, "clamp the header once, preserving its spacing");
        check(BarPolicy.NoteFontPixels(12) == 10 && BarPolicy.NoteFontPixels(9) == 7
            && BarPolicy.NoteFontPixels(0) == 7,
            "the weakspot note and the distance line are one font step smaller, with a 7 px floor");
        // ---- 1.2.38g: the REAL book, replayed - what may clear a drawn frame and what may freeze one ---------------
        // Everything below drives BarPolicy.FreezeBook itself (the type EnemyBar owns one instance of), so the order
        // EnemyBar.OnDeath / OnSetup / OnDespawn / Draw rely on is exercised without re-implementing it here.
        var fresh = new BarPolicy.FreezeBook();
        check(!fresh.Frozen && !fresh.Drawn && !fresh.TryBeginFreeze(0x1000, 77),
            "a fresh book has no drawn frame, so a death before the first paint freezes nothing");
        var a = new BarPolicy.FreezeBook();
        a.RecordDrawn(0x1000, 77);
        check(a.Drawn && !a.ReleasesOnSetup(0x2000, 78, 0x1000, 77),
            "a Setup for ANOTHER object is not ours: it may not release the drawn frame or the focused target");
        check(a.TryBeginFreeze(0x1000, 77) && a.Frozen && a.IsFrozenOwner(0x1000, 77),
            "A dies after B was set up: A's own drawn frame is still there and freezes");
        check(a.KeepsFrozenFrameOnFocusLoss(0x1000, 77) && !a.KeepsFrozenFrameOnFocusLoss(0x2000, 78)
            && !a.KeepsFrozenFrameOnFocusLoss(0x1000, 78),
            "a despawn of the frozen owner keeps the frozen text and rect, another object's despawn never reaches it");
        check(a.IsFrozenOwner(0x1000, 77) && !a.IsFrozenOwner(0x1000, 78),
            "a duplicate death callback is recognised by the frozen identity and cannot restart or extend the hold");
        a.RecordDrawn(0x2000, 78);
        check(a.Frozen && a.IsFrozenOwner(0x1000, 77) && !a.IsFrozenOwner(0x2000, 78),
            "a frame drawn for another object cannot move the frozen frame onto it");
        a.ClearFreeze();
        a.ClearDrawn();
        check(!a.Frozen && !a.Drawn && !a.TryBeginFreeze(0x1000, 77),
            "once the hold is over the same rect cannot be frozen again by a repeated notification");
        var neverDrawn = new BarPolicy.FreezeBook();
        neverDrawn.RecordDrawn(0x1000, 77);
        neverDrawn.ClearDrawn();
        check(!neverDrawn.TryBeginFreeze(0x2000, 78)
            && !neverDrawn.TryBeginFreeze(0x1000, 77),
            "after a target switch or an unusable frame there is no drawn frame for anyone: no inherited position");
        var reusedSlot = new BarPolicy.FreezeBook();
        reusedSlot.RecordDrawn(0x1000, 77);
        check(reusedSlot.TryBeginFreeze(0x1000, 77) && reusedSlot.ReleasesOnSetup(0x1000, 77, 0x1000, 77),
            "the same object set up again is a NEW generation: its own Setup releases the frozen frame");
        check(!reusedSlot.ReleasesOnSetup(0x1000, 78, 0x1000, 77) && reusedSlot.IsFrozenOwner(0x1000, 77),
            "a recycled slot (same pointer, new instance id) is a different object: the freeze keeps playing");
        // The frozen block is the block that was measured: one StackRows plan paints both, so the death frame cannot be
        // taller or wider than the frame the player saw.
        BarPolicy.BarRows frozenRows = BarPolicy.StackRows(5f, 22f, 22f, 22f, 0f, gap);
        BarPolicy.BlockPlacement frozenPlace = BarPolicy.PlaceBlock(BarPolicy.BarPlacement.Above, tall, 200f,
            frozenRows, W, H, 0.10f, 0.46f, 0f);
        check(frozenPlace.Mode == BarPolicy.BarPlacement.Above && frozenPlace.Top > 0f,
            "the frozen frame keeps a real above placement for the reserved slot (no stagger, no weakspot note)");
    }
}
