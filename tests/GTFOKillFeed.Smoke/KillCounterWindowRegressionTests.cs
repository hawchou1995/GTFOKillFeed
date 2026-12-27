using System;
using System.Collections.Generic;
using System.IO;
using HawChow.GTFOKillFeed;

// 1.2.54 candidate: behavior regressions for the TOA client kill-count / kill-score loss.
//
// Only existing production APIs are exercised (KillCounterTotals / RoundScore), with the same arguments
// KillTracker passes on the client path:
//   EndLimb            -> ObserveClientHit(agent, damage, networkId, now, HealthBefore, Damage, volley)
//   RecordHit          -> ScoreHit(agent, damage, HealthBefore, Health, value, now, predicted)
//   EnemyAgent.OnDead  -> ConfirmClientDeath(agent, damage, networkId, now, tier, competing, out ticket)
// `now` is Environment.TickCount64 milliseconds.
//
// TOA evidence used here: L3329 [FEEDBACK] 33.67 Weakspot Melee -> L3330 candidate -> L3332 credited shows the
// client path working for a single lethal hit. L3283 / L3319 (melee FEEDBACK + native death feedback, no
// counter receipt) are NOT proven missed kills in this log: candidate/credited/CARD lines are capped at the
// first three and the native death feedback carries no enemy reference.
internal static class KillCounterWindowRegressionTests
{
    internal static void Run(Action<bool, string> check)
    {
        var failures = new List<string>();
        Action<bool, string> assert = (ok, name) =>
        {
            try { check(ok, name); }
            catch (Exception) { failures.Add(name); }
        };

        // ---- 1. Start-of-hit evidence, alive-at-start, death confirmation comes later ----
        // A 20 HP enemy takes three 8-damage local hits at 0 / 600 / 1000 ms; the death callback arrives at
        // 1040 ms. At hit start the local source is proven, the target has a valid positive life (20 HP) and the
        // hit has a positive value. The accumulated damage only reaches the baseline at the LAST hit, and the
        // death callback is the only thing that credits it. The old first-hit window (FirstAt + 750 ms) evicts
        // the run at 1000 ms, leaving 8 < 20, so the 1040 ms death is refused as non-lethal while the hit score
        // has already been awarded.
        var window = new KillCounterTotals();
        window.EnterLevel();
        window.ScoreHit(101, 201, 20f, 20f, 8f, 0, true);
        window.ObserveClientHit(101, 201, 301, 0, 20f, 8f, null);
        window.ScoreHit(101, 201, 20f, 20f, 8f, 600, true);
        window.ObserveClientHit(101, 201, 301, 600, 20f, 8f, null);
        assert(window.Get(KillTier.Minor) == 0 && window.Score(600).KillPoints == 0 && window.Score(600).HitPoints == 16,
            "1.2.54: hits alone never credit a kill (no death signal yet), only the hit score accumulates");
        // NeedsSource must use the same window as ObserveClientHit: at 1000 ms this hit crosses 16 + 8 >= 20.
        assert(window.NeedsSource(101, 201, 301, 1000, 20f, 8f),
            "1.2.54: NeedsSource and ObserveClientHit agree on the accumulation window (16 + 8 >= 20 at 1000 ms)");
        window.ScoreHit(101, 201, 20f, 20f, 8f, 1000, true);
        assert(window.ObserveClientHit(101, 201, 301, 1000, 20f, 8f, null),
            "1.2.54: a repeated local hit against the same unchanged baseline reaches lethal across the old first-hit window");
        assert(window.ConfirmClientDeath(101, 201, 301, 1040, KillTier.Minor, false, out _),
            "1.2.54: the death callback of that same life confirms exactly once (start-of-hit local evidence + real death)");
        assert(window.Get(KillTier.Minor, out bool estimated) == 1 && estimated,
            "1.2.54: the confirmed client kill is counted once and labelled estimated");
        ScoreView score = window.Score(1040);
        assert(score.HitPoints == 20 && score.KillPoints == 10 && score.Total == 30,
            "1.2.54: counter and score agree (20 hit + 10 kill = 30)");
        assert(!window.ConfirmClientDeath(101, 201, 301, 1041, KillTier.Minor, false)
            && window.Get(KillTier.Minor) == 1 && window.Score(1041).Total == 30,
            "1.2.54: a duplicate death callback (InstantDead + OnDead) never adds a second kill or score");

        // ---- 2. Delay / absolute LethalAt ceiling / sustained hits never renew the kill ----
        var delayed = new KillCounterTotals();
        delayed.EnterLevel();
        delayed.ObserveClientHit(110, 210, 310, 0, 20f, 8f, null);
        delayed.ObserveClientHit(110, 210, 310, 600, 20f, 8f, null);
        delayed.ObserveClientHit(110, 210, 310, 1000, 20f, 8f, null);
        assert(delayed.ConfirmClientDeath(110, 210, 310, 1750, KillTier.Minor, false),
            "1.2.54: a death confirmed exactly 750 ms after the lethal hit is still credited");
        var lateCeiling = new KillCounterTotals();
        lateCeiling.EnterLevel();
        lateCeiling.ObserveClientHit(111, 211, 311, 0, 20f, 8f, null);
        lateCeiling.ObserveClientHit(111, 211, 311, 600, 20f, 8f, null);
        lateCeiling.ObserveClientHit(111, 211, 311, 1000, 20f, 8f, null);
        assert(!lateCeiling.ConfirmClientDeath(111, 211, 311, 1751, KillTier.Minor, false)
            && lateCeiling.Get(KillTier.Minor) == 0,
            "1.2.54: the lethal anchor keeps its absolute 750 ms ceiling (751 ms is refused)");
        var sustained = new KillCounterTotals();
        sustained.EnterLevel();
        sustained.ObserveClientHit(112, 212, 312, 0, 20f, 8f, null);
        sustained.ObserveClientHit(112, 212, 312, 600, 20f, 8f, null);
        sustained.ObserveClientHit(112, 212, 312, 1000, 20f, 8f, null);
        sustained.ObserveClientHit(112, 212, 312, 1100, 20f, 8f, null);
        assert(!sustained.ConfirmClientDeath(112, 212, 312, 1751, KillTier.Minor, false),
            "1.2.54: a later hit on the same life never renews the lethal anchor");

        // ---- 3. Gaps: a hit separated by more than the window starts a fresh run ----
        var gap = new KillCounterTotals();
        gap.EnterLevel();
        gap.ObserveClientHit(102, 202, 302, 0, 20f, 10f, null);
        assert(!gap.NeedsSource(102, 202, 302, 800, 20f, 10f),
            "1.2.54: NeedsSource agrees that a hit 800 ms after the previous accepted hit cannot cross the baseline");
        gap.ObserveClientHit(102, 202, 302, 800, 20f, 10f, null);
        assert(!gap.ConfirmClientDeath(102, 202, 302, 810, KillTier.Minor, false) && gap.Get(KillTier.Minor) == 0,
            "1.2.54: a hit more than the window after the previous one starts a fresh run and cannot take a death 10 ms later");
        var over = new KillCounterTotals();
        over.EnterLevel();
        over.ObserveClientHit(103, 203, 303, 0, 20f, 8f, null);
        over.ObserveClientHit(103, 203, 303, 900, 20f, 25f, null);
        bool overCredited = over.ConfirmClientDeath(103, 203, 303, 920, KillTier.Minor, false);
        int overCount = over.Get(KillTier.Minor, out bool overEst);
        assert(overCredited && overCount == 1 && overEst,
            "1.2.54: a fresh lethal hit after a gap anchors its own kill");

        // ---- 4. Baseline lost or changed rebuilds; it never carries old damage across ----
        var rebased = new KillCounterTotals();
        rebased.EnterLevel();
        rebased.ObserveClientHit(120, 220, 320, 0, 20f, 12f, null);
        assert(!rebased.ObserveClientHit(120, 220, 320, 100, 8f, 6f, null)
            && !rebased.ConfirmClientDeath(120, 220, 320, 150, KillTier.Minor, false),
            "1.2.54: a synced baseline drop rebuilds the run and a non-lethal remainder never takes the death");
        var healed = new KillCounterTotals();
        healed.EnterLevel();
        healed.ObserveClientHit(121, 221, 321, 0, 20f, 8f, null);
        assert(!healed.ObserveClientHit(121, 221, 321, 100, 25f, 20f, null)
            && !healed.ConfirmClientDeath(121, 221, 321, 150, KillTier.Minor, false),
            "1.2.54: a baseline increase rebuilds the run instead of carrying old hits across a heal");
        var lostBaseline = new KillCounterTotals();
        lostBaseline.EnterLevel();
        assert(!lostBaseline.ObserveClientHit(122, 222, 322, 0, 0f, 25f, null)
            && !lostBaseline.ObserveClientHit(122, 222, 322, 10, float.NaN, 25f, null)
            && !lostBaseline.ObserveClientHit(122, 222, 322, 20, 20f, 0f, null)
            && !lostBaseline.ConfirmClientDeath(122, 222, 322, 30, KillTier.Minor, false),
            "1.2.54: a lost/zero/NaN baseline or non-positive hit can never build a candidate");

        // ---- 5. Exclusion: already dead at hit start, late hit on the same corpse, foreign attribution ----
        var deadAtStart = new KillCounterTotals();
        deadAtStart.EnterLevel();
        assert(!deadAtStart.ObserveClientHit(123, 223, 323, 0, 0f, 25f, null)
            && !deadAtStart.ObserveClientHit(123, 223, 323, 10, -1f, 25f, null)
            && !deadAtStart.ConfirmClientDeath(123, 223, 323, 20, KillTier.Minor, false)
            && deadAtStart.Get(KillTier.Minor) == 0,
            "1.2.54: an enemy already dead at hit start (non-positive baseline) never earns a candidate or a kill");
        var lateHit = new KillCounterTotals();
        lateHit.EnterLevel();
        lateHit.ObserveClientHit(124, 224, 324, 0, 20f, 25f, null);
        assert(lateHit.ConfirmClientDeath(124, 224, 324, 40, KillTier.Minor, false)
            && !lateHit.ObserveClientHit(124, 224, 324, 50, 20f, 25f, null)
            && !lateHit.ConfirmClientDeath(124, 224, 324, 60, KillTier.Minor, false)
            && lateHit.Get(KillTier.Minor) == 1,
            "1.2.54: a late hit on the already-confirmed corpse is refused and never credits a second kill");
        var rival = new KillCounterTotals();
        rival.EnterLevel();
        rival.ObserveClientHit(105, 205, 305, 0, 20f, 8f, null);
        rival.ObserveClientHit(105, 205, 305, 600, 20f, 8f, null);
        rival.ObserveClientHit(105, 205, 305, 1000, 20f, 8f, null);
        assert(!rival.ConfirmClientDeath(105, 205, 305, 1040, KillTier.Minor, true)
            && !rival.ConfirmClientDeath(105, 205, 305, 1050, KillTier.Minor, false)
            && rival.Get(KillTier.Minor) == 0 && rival.Score(1050).KillPoints == 0,
            "1.2.54: a known competing source vetoes the candidate and closes that life for good");
        var assist = new KillCounterTotals();
        assist.EnterLevel();
        assist.ObserveClientHit(104, 204, 304, 0, 20f, 5f, null);
        assert(!assist.ConfirmClientDeath(104, 204, 304, 40, KillTier.Minor, false)
            && assist.Get(KillTier.Minor) == 0 && assist.Score(40).KillPoints == 0,
            "1.2.54: a non-lethal local hit followed closely by a teammate's kill is never credited");

        // ---- 6. Identity generations, exact-over-estimate, cross-expedition isolation ----
        var pooled = new KillCounterTotals();
        pooled.EnterLevel();
        pooled.ObserveClientHit(106, 206, 306, 0, 20f, 8f, null);
        pooled.ObserveClientHit(106, 206, 306, 600, 20f, 8f, null);
        pooled.ObserveClientHit(106, 206, 306, 1000, 20f, 8f, null);
        pooled.ObserveClientHit(106, 207, 307, 1100, 20f, 5f, null);
        assert(!pooled.ConfirmClientDeath(106, 206, 306, 1150, KillTier.Minor, false)
            && pooled.Get(KillTier.Minor) == 0,
            "1.2.54: a recycled agent/damage/network generation cannot confirm the previous life's candidate");
        var exact = new KillCounterTotals();
        exact.EnterLevel();
        exact.ObserveClientHit(130, 230, 330, 0, 20f, 25f, null);
        exact.ConfirmClientDeath(130, 230, 330, 50, KillTier.Minor, false);
        int beforeExact = exact.Score(60).Total;
        exact.Add(KillTier.Elite, 130, 80);
        assert(exact.Get(KillTier.Elite, out bool exactEst) == 1 && !exactEst && exact.Score(80).Total == beforeExact,
            "1.2.54: an exact settlement replaces the estimate without awarding the kill score twice");
        window.Reset();
        window.EnterLevel();
        assert(!window.ConfirmClientDeath(101, 201, 301, 2000, KillTier.Minor, false)
            && window.Get(KillTier.Minor) == 0 && window.Score(2000).Total == 0,
            "1.2.54: a new expedition never inherits the previous run's candidate or score");

        // ---- 7. Settlement eligibility for the Alive-already-false path (production rule) ----
        assert(KillCounterPolicy.PublishableAtSettlement(true, false, false, false, false),
            "1.2.54: a live target at settlement still publishes a candidate");
        assert(KillCounterPolicy.PublishableAtSettlement(false, true, true, true, true),
            "1.2.54: a hit that started against a living target of the same life may publish after Alive turned false");
        assert(!KillCounterPolicy.PublishableAtSettlement(false, false, true, true, true),
            "1.2.54: a target already dead at hit start never publishes a candidate after settlement");
        assert(!KillCounterPolicy.PublishableAtSettlement(false, true, false, true, true)
            && !KillCounterPolicy.PublishableAtSettlement(false, true, true, false, true)
            && !KillCounterPolicy.PublishableAtSettlement(false, true, true, true, false),
            "1.2.54: a changed agent/damage/network identity never publishes the previous life's candidate");

        // ---- 8. Lethal-window parity between NeedsSource and ObserveClientHit (source capture gate) ----
        // Same life (agent 140 / damage 240 / network 340, baseline 20 HP):
        //   t=0   one 20-damage hit reaches lethal (LethalAt=0)
        //   t=700 a second, different-volley hit lands while the anchor is still live: it advances LastAt to 700
        //         but must never renew LethalAt (still 0)
        //   t=800 a different weapon lands an independent 25-damage hit: the anchor is expired (800 > 0+750), so
        //         ObserveClientHit rebuilds an independent lethal run that needs its own source ticket.
        // Old NeedsSource only checked LastAt and !life.Lethal, so it returned false here and KillTracker skipped
        // capturing the source for a ticket that ObserveClientHit then rebuilt with an Unknown source.
        var lethalParity = new KillCounterTotals();
        lethalParity.EnterLevel();
        var firstShot = new object();
        var midShot = new object();
        var lateShot = new object();
        lethalParity.ObserveClientHit(140, 240, 340, 0, 20f, 20f, firstShot);
        lethalParity.ObserveClientHit(140, 240, 340, 700, 20f, 5f, midShot);
        assert(!lethalParity.NeedsSource(140, 240, 340, 700, 20f, 5f, midShot),
            "1.2.54: NeedsSource needs no new source while the lethal anchor is still live (LastAt alone never decides)");
        assert(lethalParity.NeedsSource(140, 240, 340, 800, 20f, 25f, lateShot),
            "1.2.54: NeedsSource and ObserveClientHit agree after the lethal anchor expired: an independent lethal hit needs its own source (t=0 lethal, t=700 live-anchor hit, t=800 independent 25)");
        assert(lethalParity.ObserveClientHit(140, 240, 340, 800, 20f, 25f, new object()),
            "1.2.54: ObserveClientHit rebuilds an independent lethal run after the old anchor expired");
        assert(lethalParity.ConfirmClientDeath(140, 240, 340, 810, KillTier.Minor, false),
            "1.2.54: the rebuilt independent lethal run confirms once on a real death inside its own window");

        // A same-volley hit after the anchor expired neither needs a new source nor extends the old kill.
        var sameVolley = new KillCounterTotals();
        sameVolley.EnterLevel();
        var oneShot = new object();
        sameVolley.ObserveClientHit(141, 241, 341, 0, 20f, 25f, oneShot);
        sameVolley.ObserveClientHit(141, 241, 341, 800, 20f, 25f, oneShot);
        assert(!sameVolley.NeedsSource(141, 241, 341, 800, 20f, 25f, oneShot),
            "1.2.54: a same-volley hit after the lethal anchor expired never needs a new source");
        assert(!sameVolley.ConfirmClientDeath(141, 241, 341, 810, KillTier.Minor, false)
            && sameVolley.Get(KillTier.Minor) == 0,
            "1.2.54: a same-volley hit after the lethal anchor expired cannot extend the confirmation window or re-anchor the kill");

        // An independent non-lethal hit after the anchor expired never inherits the old candidate.
        var nonLethal = new KillCounterTotals();
        nonLethal.EnterLevel();
        nonLethal.ObserveClientHit(142, 242, 342, 0, 20f, 25f, new object());
        nonLethal.ObserveClientHit(142, 242, 342, 700, 20f, 5f, new object());
        assert(!nonLethal.NeedsSource(142, 242, 342, 800, 20f, 5f, new object()),
            "1.2.54: NeedsSource needs no source for an independent hit that cannot reach the baseline");
        assert(!nonLethal.ObserveClientHit(142, 242, 342, 800, 20f, 5f, new object())
            && !nonLethal.ConfirmClientDeath(142, 242, 342, 810, KillTier.Minor, false)
            && nonLethal.Get(KillTier.Minor) == 0,
            "1.2.54: an independent non-lethal hit after the anchor expired never inherits the old candidate");

        // ---- 9. PublishClientHit decision with two different GearCredits (old vs new weapon) ----
        // Same life (agent 150 / damage 250 / network 350, HP 20):
        //   t=0   lethal 20 with the OLD melee gear (checksum 0x1111), volley v0
        //   t=700 different-volley 5 while the anchor is still live (never renews LethalAt)
        //   t=800 a different weapon lands an independent lethal 25 with volley v2 (checksum 0x2222):
        //         NeedsSource decides whether KillTracker.PublishClientHit captures the new source.
        var oldGear = new GearCredit(GearOrigin.Melee, "旧矛", 0x1111u);
        var newGear = new GearCredit(GearOrigin.Primary, "新枪", 0x2222u);
        var gearLife = new KillCounterTotals();
        gearLife.EnterLevel();
        var v0 = new object();
        var v2 = new object();
        gearLife.ObserveClientHit(150, 250, 350, 0, 20f, 20f, v0, oldGear);
        gearLife.ObserveClientHit(150, 250, 350, 700, 20f, 5f, new object(), oldGear);
        GearCredit captured = default;
        if (gearLife.NeedsSource(150, 250, 350, 800, 20f, 25f, v2)) captured = newGear;
        assert(gearLife.NeedsSource(150, 250, 350, 800, 20f, 25f),
            "1.2.54: the legacy six-argument NeedsSource call stays compatible and agrees on the expired lethal anchor");
        bool gearCandidate = gearLife.ObserveClientHit(150, 250, 350, 800, 20f, 25f, v2, captured);
        bool gearCredited = gearLife.ConfirmClientDeath(150, 250, 350, 810, KillTier.Minor, false, out KillEvidence gearTicket);
        assert(gearCandidate && gearCredited && gearTicket != null
            && gearTicket.Source.Origin == GearOrigin.Primary && gearTicket.Source.Name == "新枪"
            && gearTicket.Source.GearChecksum == 0x2222u,
            "1.2.54: PublishClientHit captures the new weapon's source after the lethal anchor expired, so the confirmed ticket carries the new gear");
        assert(gearTicket != null && gearTicket.Source.Origin != GearOrigin.Melee
            && gearTicket.Source.Name != "旧矛" && gearTicket.Source.GearChecksum != 0x1111u,
            "1.2.54: the rebuilt candidate never reuses the old weapon's source");

        if (failures.Count > 0) throw new InvalidOperationException("FAILURES(" + failures.Count + "): " + string.Join(" | ", failures));
    }
}
