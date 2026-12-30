using System;
using HawChow.GTFOKillFeed;

// R5 coverage: a card that is already on screen must follow the *current* name mapping and distance
// ceiling, while the recorded kill (kind, tier, timestamp, captured distance/health) never changes.
internal static class CardPresentationTests
{
    internal static void Run(Action<bool, string> check)
    {
        var card = new KillCard(KillKind.Weakspot, KillTier.Elite, "MOD_Shooter", 100f, 120f, 12.5f, 999f, 13);
        check(card.EnemyName == "MOD_Shooter" && card.EnemyDataId == 13 && card.RawName == "MOD_Shooter",
            "card: the queue keeps the raw name and enemy id as stable inputs");
        check(card.DistanceText == "100m", "card: the captured distance stays readable before any refresh");

        string current = "小白";
        Func<uint, string, string> resolver = (id, raw) => id == 13 ? current : raw;

        KillCard shown = CardPresentation.Resolve(card, resolver, 999f);
        check(shown.EnemyName == "小白" && shown.DistanceText == "100m",
            "card: drawing resolves the display name from the current mapping");

        // The user edits the mapping (or the name JSON reloads) while the card is visible.
        current = "实验体";
        KillCard renamed = CardPresentation.Resolve(card, resolver, 999f);
        check(renamed.EnemyName == "实验体" && card.EnemyName == "MOD_Shooter",
            "card: a mapping change applies to the already-visible card, the queued card is untouched");

        // The user lowers Layout/MaxDistance while the card is visible.
        KillCard clamped = CardPresentation.Resolve(card, resolver, 25f);
        check(clamped.DistanceText == "25m+",
            "card: a hot-reloaded distance ceiling re-derives the already-visible distance text");
        check(clamped.Kind == KillKind.Weakspot && clamped.Tier == KillTier.Elite && clamped.CreatedAt == 12.5f
            && clamped.EnemyDataId == 13 && clamped.HealthText == "120 HP",
            "card: refreshing presentation never changes the kill kind, tier, timestamp, id or health");

        KillCard noResolver = CardPresentation.Resolve(card, null, 999f);
        check(noResolver.EnemyName == "MOD_Shooter", "card: a missing resolver keeps the recorded name");

        Func<uint, string, string> broken = (id, raw) => throw new InvalidOperationException("name table broken");
        KillCard survived = CardPresentation.Resolve(card, broken, 999f);
        check(survived.EnemyName == "MOD_Shooter",
            "card: a throwing resolver keeps the recorded name instead of losing the card");

        Func<uint, string, string> empty = (id, raw) => "   ";
        check(CardPresentation.Resolve(card, empty, 999f).EnemyName == "MOD_Shooter",
            "card: a blank mapping result never replaces a real name");

        // Preview cards (F9) go through the same resolver, so they show what the current table says
        // for their raw name; an unknown raw name is returned unchanged by the real table.
        var preview = new KillCard(KillKind.Normal, KillTier.Minor, "大壮", 27f, 80f, 0f);
        Func<uint, string, string> passThrough = (id, raw) => raw;
        check(CardPresentation.Resolve(preview, passThrough, 999f).EnemyName == "大壮",
            "card: the F9 preview card keeps its raw name through the production resolver shape");
        check(preview.EnemyName == "大壮" && preview.EnemyDataId == 0,
            "card: resolving a preview card never mutates it (no enemy id is invented)");

        // The queue itself must still hand back the recorded card (history/ownership unchanged).
        var queue = new KillCardQueue();
        check(ReferenceEquals(queue.Snapshot(1f, 2f, .5f, 3), Array.Empty<VisibleKillCard>()),
            "idle repaint reuses the shared empty snapshot");
        queue.Enqueue(card, 0f, 2f, 0.5f, 3);
        var snapshot = queue.Snapshot(0.1f, 2f, 0.5f, 3);
        var buffer = new VisibleKillCard[1];
        check(ReferenceEquals(buffer, queue.Snapshot(.2f, 2f, .5f, 3, buffer)) && buffer[0].Card == card,
            "an explicit HUD buffer receives the current queue");
        buffer[0] = default;
        check(snapshot[0].Card == card && queue.Snapshot(.3f, 2f, .5f, 3)[0].Card == card,
            "the HUD may rewrite its own buffer without changing independent snapshots or the queue");
        check(snapshot.Length == 1 && snapshot[0].Card.EnemyName == "MOD_Shooter"
            && snapshot[0].Card.DistanceText == "100m",
            "card: the queue snapshot still exposes the recorded values, not the refreshed presentation");

        var totals = new KillCounterTotals();
        totals.EnterLevel();
        var rifle = new GearCredit(GearOrigin.Primary, "突击步枪");
        var heavy = new GearCredit(GearOrigin.Special, "机关枪");
        var sentry = new GearCredit(GearOrigin.Sentry, "连发炮台");
        var mine = new GearCredit(GearOrigin.Mine, "绊雷部署器");
        var spear = new GearCredit(GearOrigin.Melee, "矛");
        foreach (var (gear, name) in new[] { (rifle, "突击步枪"), (heavy, "机关枪"), (sentry, "连发炮台"), (mine, "绊雷部署器"), (spear, "矛") })
            check(gear.Name == name, "card: only the localized name for " + gear.Origin);
        foreach (GearOrigin origin in Enum.GetValues<GearOrigin>())
            check(new GearCredit(origin).Name == string.Empty, "card: no fallback category for " + origin);
        check(string.IsNullOrEmpty(default(GearCredit).Name) && GearCredit.Clean("  A\r\nB  ") == "A  B", "card: unknown stays blank, no line breaks");
        totals.ScoreHit(1, 2, 20, 20, 8, 0, true);
        totals.ObserveClientHit(1, 2, 3, 0, 20, 8, null, rifle);
        totals.ScoreHit(1, 2, 20, 20, 8, 80, true);
        totals.ObserveClientHit(1, 2, 3, 80, 20, 8, null, rifle);
        totals.ScoreHit(1, 2, 20, 20, 8, 160, true);
        check(!totals.NeedsSource(1, 2, 3, 160, 20, 3) && totals.NeedsSource(1, 2, 3, 160, 20, 8), "equipment lookup only for the threshold-crossing hit");
        check(totals.ObserveClientHit(1, 2, 3, 160, 20, 8, null, heavy, true), "card: separate impacts cross the threshold");
        totals.ObserveClientHit(1, 2, 3, 163, 20, 4, null, sentry);
        check(totals.Score(164).Total == 20 && totals.Score(164).KillPoints == 0, "score: client damage capped at baseline without premature kill");
        check(totals.ConfirmClientDeath(1, 2, 3, 170, KillTier.Minor, false, out var ticket)
            && ticket.Source.Name == heavy.Name && ticket.Weak, "card: snapshot the threshold-crossing source, not the later equipment");
        check(!totals.ConfirmClientDeath(1, 2, 3, 172, KillTier.Minor, false), "card: double death cannot add a second pending card");
        check(totals.Score(173).Counter == "~30 PT" && totals.Score(173).Breakdown(true) == "命中 +20    击杀 +10", "score: estimate and breakdown");
        var lane = new KillCardQueue();
        var provisional = new KillCard(KillKind.Weakspot, KillTier.Minor, "白刺", 12, 20, 1f, source: ticket.Source, estimated: true, ticket: ticket);
        lane.Enqueue(provisional, 1, 2, .2f, 3);
        var sameSpecies = new KillCard(KillKind.Normal, KillTier.Minor, "白刺", 8, 20, 1.1f, source: mine, estimated: true, ticket: new KillEvidence(mine, false));
        lane.Enqueue(sameSpecies, 1.1f, 2, .2f, 3);
        var mapped = CardPresentation.Resolve(provisional, (id,raw) => "映射名", 6f);
        check(mapped.Estimated && mapped.Source.Name == heavy.Name && mapped.Ticket == ticket, "card: remap preserves evidence");
        var replace = totals.Add(KillTier.Elite, 1, 180);
        check(replace == ticket && totals.Score(180).Counter == "30 PT", "score: exact correction does not award again");
        var exact = new KillCard(KillKind.Normal, KillTier.Elite, "白刺", 12, 200, 1.4f, source: rifle, ticket: replace);
        check(lane.Enqueue(exact, 1.4f, 2, .2f, 3), "card: replace estimated entry");
        var pair = lane.Snapshot(1.5f, 2, .2f, 3);
        check(pair.Length == 2 && !pair[0].Card.Estimated && pair[0].Card.CreatedAt == 1 && pair[0].Card.Source.Name == rifle.Name
            && pair[1].Card.Estimated && pair[1].Card.Source.Name == mine.Name, "card: in-place upgrade preserves time and adjacent same-species kill");
        check(!lane.Enqueue(exact, 4, 2, .2f, 3) && lane.Count == 0, "card: no replay after expiry");
        totals.ScoreHit(1, 2, 20, 0, 40, 210, false);
        totals.Add(KillTier.Minor, 4, 230); totals.Add(KillTier.Minor, 5, 250); totals.Add(KillTier.Minor, 6, 270);
        check(totals.Score(270).Total == 120 && totals.Score(270).Streak == 4, "score: four kills add 10+20+30+40, confirmed damage cannot duplicate predicted hits");
        check(totals.Score(270).Breakdown(true).Contains("四杀 +40") && totals.Score(270).KillPoints == 100,
            "fourth kill displays the individual bonus alongside the accumulated points");
        totals.Add(KillTier.Minor, 7, 290); totals.Add(KillTier.Minor, 8, 310);
        check(totals.Score(310).Total == 220 && totals.Score(3309).Alpha > 0f && totals.Score(3310).Alpha == 0f,
            "score: bonus capped at 50 and pulse fades on the shared 3s window boundary");
        totals.Add(KillTier.Minor, 9, 3310);
        check(totals.Score(3310).KillPoints == 10 && totals.Score(3310).Streak == 1 && totals.Score(3310).HitPoints == 0,
            "score: shared window timeout resets the kill chain");
        totals.ForgetClientLife(1); totals.ScoreHit(1, 2, 20, 18, 100, 3410, false);
        totals.ScoreHit(1, 2, 18, 18, 100, 3411, false);
        totals.ScoreHit(1, 2, 18, 18, float.NaN, 3412, true);
        check(totals.Score(3412).Total == 232, "score: fresh life, real loss only, no immune or invalid points");
        totals.ScoreHit(1, 2, 18, 17, 1, 5200, false);
        check(totals.Score(6310).Streak == 0 && totals.Score(6310).Breakdown(true) == "命中 +3", "nonlethal hits cannot extend a kill streak");
        totals.Reset(); totals.ScoreHit(1, 2, 20, 0, 20, 2500, true);
        check(totals.Score(2500).Total == 0 && totals.Score(2500).Alpha == 0, "score: expedition reset and no lobby points");

        // Shared combo window: default 3000ms baseline, runtime injectable, hit/fade/kill chain read one value.
        var window = new KillCounterTotals();
        window.EnterLevel();
        window.Add(KillTier.Minor, 20, 0);
        window.Add(KillTier.Minor, 21, 2500);
        check(window.Score(2500).KillPoints == 30, "score: a 2.5s gap keeps the kill chain under the 3s baseline");
        window.Add(KillTier.Minor, 22, 2500 + 2999);
        check(window.Score(2500 + 2999).KillPoints == 60 && window.Score(2500 + 2999).Streak == 3, "score: 2999ms gap keeps the kill chain (below 3000 boundary)");
        window.Add(KillTier.Minor, 23, 2500 + 2999 + 3000);
        check(window.Score(2500 + 2999 + 3000).Total == 70 && window.Score(2500 + 2999 + 3000).KillPoints == 10 && window.Score(2500 + 2999 + 3000).Streak == 1, "score: 3000ms gap resets the kill chain to the 10 point base");
        var cleared = new KillCounterTotals();
        cleared.EnterLevel();
        cleared.Add(KillTier.Minor, 70, 0); cleared.Add(KillTier.Minor, 71, 100);
        cleared.Reset(); cleared.EnterLevel(); cleared.Add(KillTier.Minor, 72, 200);
        check(cleared.Score(200).KillPoints == 10 && cleared.Score(200).Total == 10, "score: round reset clears the kill chain back to the base 10 points");
        int savedWindow = RoundScore.WindowMs;
        try
        {
            RoundScore.WindowMs = 5200;
            var longReload = new KillCounterTotals();
            longReload.EnterLevel();
            longReload.Add(KillTier.Minor, 40, 0);
            longReload.Add(KillTier.Minor, 41, 5099);
            check(longReload.Score(5099).KillPoints == 30 && longReload.Score(5099).Streak == 2, "score: injected 5200ms window keeps a 5099ms gap (long reload)");
            longReload.Add(KillTier.Minor, 42, 5099 + 5200);
            check(longReload.Score(5099 + 5200).Total == 40 && longReload.Score(5099 + 5200).KillPoints == 10 && longReload.Score(5099 + 5200).Streak == 1,
                "score: injected 5200ms window resets at exactly 5200ms");
            check(longReload.Score(5099 + 5200 + 5199).Alpha > 0f && longReload.Score(5099 + 5200 + 5200).Alpha == 0f,
                "score: fade alpha follows the same injected 5200ms window");
            var hitChain = new KillCounterTotals();
            hitChain.EnterLevel();
            hitChain.Add(KillTier.Minor, 50, 0);
            hitChain.ScoreHit(50, 2, 20, 18, 20, 2500, false);
            hitChain.Add(KillTier.Minor, 51, 5500);
            check(hitChain.Score(5500).Total == 22 && hitChain.Score(5500).KillPoints == 10 && hitChain.Score(5500).HitPoints == 2,
                "score: hits never extend the kill chain (kill 0 -> hit 2500 -> kill 5500 pays the base 10)");
            var dynamicWindow = new KillCounterTotals();
            dynamicWindow.EnterLevel();
            RoundScore.WindowMs = 3000;
            dynamicWindow.Add(KillTier.Minor, 60, 0);
            RoundScore.WindowMs = 5200;
            dynamicWindow.Add(KillTier.Minor, 61, 4500);
            check(dynamicWindow.Score(4500).KillPoints == 30, "score: same-round window increase applies at the next kill");
            RoundScore.WindowMs = 3000;
            dynamicWindow.Add(KillTier.Minor, 62, 7500);
            check(dynamicWindow.Score(7500).Total == 40 && dynamicWindow.Score(7500).KillPoints == 10, "score: same-round window decrease resets the next kill chain");
        }
        finally { RoundScore.WindowMs = savedWindow; }

        var tr = new GearCredit(GearOrigin.Primary, "Malatack LX <color=#FF4005>[TR]</color>");
        check(tr.Name == "Malatack LX [TR]" && tr.StyledName.Runs.Length == 2
            && tr.StyledName.Runs[1].Text == "[TR]" && tr.StyledName.Runs[1].Rgba == 0xFF4005FFu,
            "Toa 7957: actual deployed primary name has an orange-red bracketed suffix");
        var multi = GearNameText.Parse("Drekker DEL P1-<color=#00A555>C</color> <color=#FF4005>[TR]</color>");
        check(multi.Plain == "Drekker DEL P1-C [TR]" && multi.Runs[1].Rgba == 0x00A555FFu
            && multi.Runs[2].Rgba == null && multi.Runs[3].Rgba == 0xFF4005FFu, "Toa 2490: independent colours and plain space");
        var nested = GearNameText.Parse("<COLOR=#f00>A<#abcdef80>B</color>C</COLOR>D");
        check(nested.Plain == "ABCD" && nested.Runs[1].Rgba == 0xABCDEF80u && nested.Runs[2].Rgba == 0xFF0000FFu
            && nested.Runs[3].Rgba == null, "nested TMP shorthand, alpha and close restore");
        check(GearNameText.Parse("<size=99><b>突击步枪</b></size><color=bad>[TR]</color>").Plain == "突击步枪[TR]",
            "markup cannot inject size or extra lines");
        check(GearNameText.Parse("<color=orange>AB</color><color=#zzzzzz>CD</color>").Runs[1].Rgba == null,
            "invalid colour returns to default");
        check(GearNameText.Parse("<color=#1234>蓝</color>").Runs[0].Rgba == 0x11223344u &&
            GearNameText.Parse("普通名") == null, "short RGBA and plain fast path");
        var trCard = new KillCard(KillKind.Normal, KillTier.Minor, "小白", 26, 20, 1, source: tr);
        check(CardPresentation.Resolve(trCard, null, 100).Source.StyledName == tr.StyledName,
            "a repaint reuses parsed runs without parsing the colour tags again");
        const string model = "Malatack LX <color=#FF4005>[TR]</color>";
        var local = new GearCredit(GearOrigin.Primary, GearNameText.DisplayName("突击步枪", "Malatack LX", model));
        check(local.Name == "突击步枪 [TR]" && local.StyledName.Runs[1].Rgba == 0xFF4005FFu,
            "use the localized CombatPanel name with the Toa model's coloured suffix");
        check(GearNameText.DisplayName("矛", "IsoCo Stinger", "IsoCo Stinger") == "矛"
            && GearNameText.DisplayName(null, "机关枪", "TechMan Veruta XII") == "机关枪",
            "archetype first, public item second, no model fallback");
        check(GearNameText.DisplayName(null, null, "IsoCo Stinger") == null, "missing display name leaves the equipment area blank");
        check(GearNameText.Parse(GearNameText.DisplayName("突击步枪[TR]", null, model)).Plain == "突击步枪 [TR]"
            && GearNameText.Parse(GearNameText.DisplayName("突击步枪 <color=#FF4005>[TR]</color>", null, model)).Plain == "突击步枪 [TR]",
            "coloured or plain existing suffix is never doubled");
        var huge = GearNameText.Parse(GearNameText.DisplayName(new string('外', 122) + "\U00020000长名称", null, model));
        check(huge.Plain.EndsWith("…[TR]") && huge.Plain.Length <= 128 && huge.BadgeIndex == 1
            && huge.Runs[1].Rgba == 0xFF4005FFu && !char.IsHighSurrogate(huge.Plain[huge.Plain.Length - 6]),
            "long source keeps the coloured badge without splitting a surrogate pair");
        var split = GearNameText.Parse(GearNameText.DisplayName("步枪", null, "Brand <#f00>[</color><#ff0>TR</color><#f00>]</color>"));
        check(split.Plain == "步枪 [TR]" && split.BadgeIndex == 1 && split.Runs.Length == 4
            && split.Runs[2].Rgba == 0xFFFF00FFu && split.Runs[3].Rgba == 0xFF0000FFu, "split badge keeps its individual colours");
        var whole = GearNameText.Parse("<#ff4005>突击步枪 [TR]</color>");
        check(whole.BadgeIndex == 1 && whole.Runs[1].Text == "[TR]" && whole.Runs[1].Rgba == 0xFF4005FFu,
            "badge is reserved even inside a shared colour span");
        check(GearNameText.DisplayName("<b></b>", "矛", "IsoCo Stinger") == "矛"
            && GearNameText.DisplayName("步枪", "公开名 [TR]", "[DEV] Malatack") == "步枪 [TR]",
            "empty tags fall back to the public label and non-suffix brackets are ignored");
        check(GearNameText.Parse("矛<color=#ff40").Plain == "矛" && GearNameText.Parse("<b>矛</b>\n").Plain == "矛",
            "malformed or trailing tags never reach the label");
        trCard.LayoutLogged = true;
        check(trCard.ReplaceEstimate(trCard).LayoutLogged, "late exact correction retains the original layout log state");
    }
}
