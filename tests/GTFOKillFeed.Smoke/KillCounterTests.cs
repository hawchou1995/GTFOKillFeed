using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using HawChow.GTFOKillFeed;

internal static class KillCounterTests
{
    internal static void Run(Action<bool, string> check)
    {
        var totals = new KillCounterTotals();
        foreach (KillTier tier in new[] { KillTier.Minor, KillTier.Elite, KillTier.Boss })
        { check(totals.Get(tier) == 0, "counter begins at zero: " + tier); totals.Add(tier); }
        check(totals.Get(KillTier.Minor) == 1 && totals.Get(KillTier.Elite) == 1 && totals.Get(KillTier.Boss) == 1,
            "counter keeps three presentation tiers independent");
        totals.Add((KillTier)(-1)); totals.Add((KillTier)3);
        check(totals.Get((KillTier)3) == 0 && totals.Get(KillTier.Boss) == 1, "counter refuses invalid tiers");
        Parallel.For(0, 10000, _ => totals.Add(KillTier.Minor));
        check(totals.Get(KillTier.Minor) == 10001, "counter does not lose concurrent local credits");
        totals.Reset();
        check(totals.Get(KillTier.Minor) + totals.Get(KillTier.Elite) + totals.Get(KillTier.Boss) == 0, "counter resets all tiers together");
        var counts = (int[])typeof(KillCounterTotals).GetField("_counts", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance).GetValue(totals);
        counts[2] = int.MaxValue; totals.Add(KillTier.Boss);
        check(totals.Get(KillTier.Boss) == int.MaxValue, "counter saturates instead of wrapping negative");
        totals.Reset();
        check(KillCounterTotals.Format(int.MaxValue) == "2147483647" && KillCounterTotals.Format(0) == "0",
            "counter never abbreviates a full ten-digit count or zero");
        var ledger = new KillLedger();
        for (int i = 0; i < 4; i++) if (ledger.TryCredit(42)) totals.Add(KillTier.Elite);
        check(totals.Get(KillTier.Elite) == 1, "existing kill ledger admits one death exactly once");
        var client = new KillCounterTotals();
        var shot = new object();
        check(!client.ObserveClientHit(11, 21, 31, 1000, 20, 25, null), "lobby cannot register a candidate");
        client.EnterLevel();
        check(!client.ConfirmClientDeath(90, 91, 92, 1001, KillTier.Minor, false), "death without a local hit never earns a count");
        check(!client.ObserveClientHit(11, 21, 31, 1000, 20, 4.25f, shot)
            && client.ObserveClientHit(11, 21, 31, 1010, 20, 16, shot)
            && client.Get(KillTier.Minor) == 0, "same-shot pellets reach lethal without crediting a living target");
        check(!client.ConfirmClientDeath(11, 22, 31, 1050, KillTier.Minor, false)
            && !client.ConfirmClientDeath(11, 21, 32, 1050, KillTier.Minor, false), "network and damage identity must both match");
        check(client.ConfirmClientDeath(11, 21, 31, 1080, KillTier.Minor, false)
            && !client.ConfirmClientDeath(11, 21, 31, 1081, KillTier.Minor, false)
            && client.Get(KillTier.Minor, out bool estimate) == 1 && estimate, "late confirmed death credits once and is labelled estimated");
        client.Add(KillTier.Elite, 11);
        check(client.Get(KillTier.Minor) == 0 && client.Get(KillTier.Elite, out estimate) == 1 && !estimate,
            "exact settlement replaces the estimate even if the tier changed");
        check(!client.ObserveClientHit(11, 21, 31, 1090, 20, 99, null), "same-life exact credit closes the fallback");
        client.ForgetClientLife(11);
        check(client.ObserveClientHit(11, 21, 31, 1100, 20, 25, shot)
            && client.ConfirmClientDeath(11, 21, 31, 1130, KillTier.Elite, false)
            && client.Get(KillTier.Elite, out estimate) == 2 && estimate, "recycled enemy gets a new credit, but keeps old totals");
        // 1.2.38: separate shots against the same baseline now accumulate inside the run window. The single-volley rule
        // this replaces made a client unable to count a kill it emptied a magazine into, so the assertion is inverted.
        client.ObserveClientHit(12, 22, 32, 2000, 20, 10, shot);
        check(client.ObserveClientHit(12, 22, 32, 2001, 20, 10, new object())
            && client.ConfirmClientDeath(12, 22, 32, 2020, KillTier.Minor, false),
            "separate shots inside the run window accumulate into one lethal candidate");
        check(!client.ConfirmClientDeath(12, 22, 32, 2021, KillTier.Minor, false),
            "a second death notification for the same life never credits again");
        client.ObserveClientHit(13, 23, 33, 2000, 20, 25, shot);
        client.ObserveClientHit(13, 23, 33, 2500, 20, 25, shot);
        check(!client.ConfirmClientDeath(13, 23, 33, 2001 + KillCounterTotals.ClientWindowMs, KillTier.Minor, false),
            "an expired candidate cannot take a later kill; extra same-shot pellets do not refresh it");
        client.ObserveClientHit(14, 24, 34, 2000, 20, 25, null);
        check(!client.ConfirmClientDeath(14, 24, 34, 2050, KillTier.Minor, true), "known competing source vetoes a candidate");
        // A private instance keeps this assertion about ONE life: an earlier case now legitimately leaves another
        // life's estimate outstanding, so the shared instance can no longer express "this life has no estimate".
        var exactFirst = new KillCounterTotals(); exactFirst.EnterLevel();
        exactFirst.ObserveClientHit(15, 25, 35, 2100, 20, 25, null);
        exactFirst.Add(KillTier.Minor, 15);
        check(!exactFirst.ConfirmClientDeath(15, 25, 35, 2150, KillTier.Minor, false)
            && exactFirst.Get(KillTier.Minor, out estimate) == 1 && !estimate,
            "exact-first path blocks an estimate for the same life");
        client.ObserveClientHit(16, 26, 36, 2200, 20, 25, null); client.Reset(); client.EnterLevel();
        check(!client.ConfirmClientDeath(16, 26, 36, 2250, KillTier.Minor, false) && client.Get(KillTier.Elite, out estimate) == 0 && !estimate,
            "new expedition cannot consume the old life or retain estimates");
        foreach (float screen in new[] { 1280f, 1920f, 2560f, 3440f, 3840f })
        foreach (float width in new[] { 138f, 250f, 400f })
        {
            check(KillCounterPolicy.TryLayout(screen * 0.25f, 500f, 1f, width, screen, 1080f, out var row)
                && Math.Abs(row.X + row.Width - screen * 0.25f) < 0.01f && row.X >= 7.99f && row.Y > 500f,
                "counter row fits screen and keeps exact health-bar right edge " + screen + "/" + width);
        }
        check(!KillCounterPolicy.TryLayout(float.NaN, 500, 1, 180, 1920, 1080, out _)
            && !KillCounterPolicy.TryLayout(500, 1075, 1, 180, 1920, 1080, out _)
            && !KillCounterPolicy.TryLayout(0, 0, 1, 180, 1920, 1080, out _), "counter does not invent an anchor for invalid/offscreen geometry");
        foreach (int fps in new[] { 30, 60, 144 })
        {
            var retry = new CorpseFadeRetry();
            for (int frame = 0; frame < fps; frame++)
            {
                float age = frame / (float)fps;
                if (retry.CanPrepare(age, 0.85f)) retry.Observe(age, CorpseFadeAttempt.Retry);
            }
            check(retry.Attempts == 2 && !retry.Resolved && !retry.CanPrepare(0.9f, 0.85f), "fade reserves one final attempt and never retries after EndAt at " + fps + "fps");
            retry.Observe(0.85f, CorpseFadeAttempt.Started);
            check(retry.Resolved && retry.Attempts == CorpseFadeRetry.MaxAttempts && !retry.CanPrepare(0.84f, 0.85f), "fade never replays an already-started renderer");
        }
        check(CorpseFadeRetry.IsTransient(CorpseFadeSkip.ConcurrencyCap) && CorpseFadeRetry.IsTransient(CorpseFadeSkip.NoFreeInstance)
            && !CorpseFadeRetry.IsTransient(CorpseFadeSkip.PatchedByThirdParty) && !CorpseFadeRetry.IsTransient(CorpseFadeOutcome.PoolArmFailed),
            "fade retries only capacity/pool shortages, never native failures or third-party ownership");
        var stopped = new CorpseFadeRetry(); stopped.Observe(0.4f, CorpseFadeAttempt.Finished);
        check(!stopped.CanPrepare(0.7f, 0.85f), "permanent fade refusal terminates preparation");
        var boundary = new CorpseFadeRetry();
        check(!boundary.CanPrepare(0.49f, 1f) && boundary.CanPrepare(0.5f, 1f), "fade preparation starts exactly at the lead-window boundary");
        boundary.Observe(0.5f, CorpseFadeAttempt.Retry);
        check(!boundary.CanPrepare(0.74f, 1f) && boundary.CanPrepare(0.75f, 1f), "fade capacity retries respect the minimum interval");
        boundary.Observe(0.75f, CorpseFadeAttempt.Retry);
        check(!boundary.CanPrepare(0.99f, 1f) && boundary.Attempts == CorpseFadeRetry.MaxAttempts - 1,
            "fade preparation cannot consume the reserved EndAt attempt");
        var committed = new CorpseFadeRetry(); committed.Observe(0.5f, CorpseFadeAttempt.Started);
        check(committed.Started && committed.Resolved && (FeedbackPolicy.ShouldHideCorpse(0, true) || committed.Started),
            "a late inactive state cannot undo a successfully started dissolve");
        committed.Observe(0.75f, CorpseFadeAttempt.Retry);
        check(committed.Started && committed.Resolved, "fade commitment remains monotonic after observations");

        // ---- 1.2.38 client-counter regression: accumulation, expiry, rebase, revocation, one credit per life ----
        var acc = new KillCounterTotals(); acc.EnterLevel();
        acc.ObserveClientHit(31, 41, 51, 10000, 20f, 8f, new object());
        acc.ObserveClientHit(31, 41, 51, 10100, 20f, 8f, new object());
        check(acc.ObserveClientHit(31, 41, 51, 10200, 20f, 8f, null),
            "shots from different volleys and a null volley accumulate into one lethal run");
        check(acc.ConfirmClientDeath(31, 41, 51, 10250, KillTier.Minor, false)
            && acc.Get(KillTier.Minor, out bool accEst) == 1 && accEst,
            "the accumulated run is credited once and stays labelled estimated");
        check(!acc.ConfirmClientDeath(31, 41, 51, 10260, KillTier.Minor, false),
            "a duplicate death notification for the same life never credits twice");
        check(!acc.ObserveClientHit(31, 41, 51, 10270, 20f, 8f, null), "a closed life accepts no further hits");
        var exp = new KillCounterTotals(); exp.EnterLevel();
        exp.ObserveClientHit(32, 42, 52, 20000, 20f, 10f, null);
        check(!exp.ObserveClientHit(32, 42, 52, 20000 + KillCounterTotals.ClientWindowMs + 1, 20f, 10f, null)
            && !exp.ConfirmClientDeath(32, 42, 52, 20010 + KillCounterTotals.ClientWindowMs, KillTier.Minor, false),
            "an expired contribution is evicted whole instead of rolling the window forward");
        var reb = new KillCounterTotals(); reb.EnterLevel();
        reb.ObserveClientHit(33, 43, 53, 30000, 20f, 12f, null);
        check(!reb.ObserveClientHit(33, 43, 53, 30100, 8f, 6f, null)
            && reb.ObserveClientHit(33, 43, 53, 30200, 8f, 2f, null),
            "a synced health drop rebases the baseline instead of counting the same damage twice");
        var pel = new KillCounterTotals(); pel.EnterLevel();
        var oneShot = new object();
        check(!pel.ObserveClientHit(34, 44, 54, 40000, 20f, 4.25f, oneShot)
            && !pel.ObserveClientHit(34, 44, 54, 40002, 20f, 4.25f, oneShot)
            && !pel.ObserveClientHit(34, 44, 54, 40004, 20f, 4.25f, oneShot)
            && !pel.ObserveClientHit(34, 44, 54, 40006, 20f, 4.25f, oneShot)
            && pel.ObserveClientHit(34, 44, 54, 40008, 20f, 4.25f, oneShot),
            "pellets of one shot are still summed one by one");
        var hold = new KillCounterTotals(); hold.EnterLevel();
        hold.ObserveClientHit(35, 45, 55, 50000, 20f, 20f, null);
        hold.ObserveClientHit(35, 45, 55, 50000 + KillCounterTotals.ClientWindowMs, 20f, 5f, null);
        check(!hold.ConfirmClientDeath(35, 45, 55, 50001 + KillCounterTotals.ClientWindowMs, KillTier.Minor, false),
            "post-lethal pellets cannot extend the confirmation window");
        var comp = new KillCounterTotals(); comp.EnterLevel();
        comp.ObserveClientHit(36, 46, 56, 60000, 20f, 25f, null);
        check(!comp.ConfirmClientDeath(36, 46, 56, 60050, KillTier.Minor, true)
            && !comp.ConfirmClientDeath(36, 46, 56, 60060, KillTier.Minor, false)
            && comp.Get(KillTier.Minor) == 0,
            "a known competing source revokes the candidate and closes that life for good");
        var swap = new KillCounterTotals(); swap.EnterLevel();
        swap.ObserveClientHit(37, 47, 57, 70000, 20f, 25f, null);
        swap.ConfirmClientDeath(37, 47, 57, 70050, KillTier.Minor, false);
        swap.Add(KillTier.Minor, 37);
        check(swap.Get(KillTier.Minor, out bool swapEst) == 1 && !swapEst,
            "the later exact credit replaces the estimate instead of stacking on it");
        var pool = new KillCounterTotals(); pool.EnterLevel();
        pool.ObserveClientHit(38, 48, 58, 80000, 20f, 25f, null);
        pool.ConfirmClientDeath(38, 48, 58, 80050, KillTier.Minor, false);
        pool.ObserveClientHit(38, 49, 58, 80100, 20f, 25f, null);
        check(!pool.ConfirmClientDeath(38, 48, 58, 80200, KillTier.Minor, false),
            "a recycled enemy can never confirm the previous generation's life");
        var level = new KillCounterTotals(); level.EnterLevel();
        level.ObserveClientHit(39, 59, 69, 90000, 20f, 25f, null);
        level.Reset(); level.EnterLevel();
        check(!level.ConfirmClientDeath(39, 59, 69, 90050, KillTier.Minor, false) && level.Get(KillTier.Minor) == 0,
            "a new expedition cannot consume the previous one's candidate");
        var bad = new KillCounterTotals(); bad.EnterLevel();
        check(!bad.ObserveClientHit(0, 61, 71, 100000, 20f, 25f, null)
            && !bad.ObserveClientHit(41, 0, 71, 100000, 20f, 25f, null)
            && !bad.ObserveClientHit(41, 61, 71, 100000, 0f, 25f, null)
            && !bad.ObserveClientHit(41, 61, 71, 100000, 20f, 0f, null)
            && !bad.ObserveClientHit(41, 61, 71, 100000, float.NaN, 25f, null),
            "zero, negative and NaN inputs can never build a candidate");
        var diag = new KillCounterTotals(); diag.EnterLevel();
        diag.ObserveClientHit(42, 62, 72, 110000, 20f, 25f, null);
        diag.ConfirmClientDeath(42, 62, 72, 110050, KillTier.Elite, false);
        diag.SnapshotTotals(out int dm, out int de, out int db, out _, out int dee, out _,
            out int obs, out int cand, out int cred, out string quietRefusals);
        check(dm == 0 && de == 1 && db == 0 && dee == 1 && obs == 1 && cand == 1 && cred == 1 && quietRefusals == "none",
            "the level summary reports totals, estimates and refusal groups in one bounded snapshot");
        var diag2 = new KillCounterTotals(); diag2.EnterLevel();
        diag2.ObserveClientHit(43, 63, 73, 120000, 20f, 25f, null);
        diag2.ConfirmClientDeath(43, 63, 73, 120050, KillTier.Minor, true);
        diag2.SnapshotTotals(out _, out _, out _, out _, out _, out _, out _, out _, out int cred2, out string refusals2);
        check(cred2 == 0 && refusals2.Contains("kill-competing:1"),
            "a revoked candidate shows up in the refusal groups instead of disappearing from the log");

        // ---- review 1.2.38: the ordering defects, each with the counter-example that found it ----
        // (1) a closed life must not lock out the next generation on the same recycled agent pointer
        var gen = new KillCounterTotals(); gen.EnterLevel();
        gen.ObserveClientHit(44, 74, 84, 130000, 20f, 25f, null);
        gen.ConfirmClientDeath(44, 74, 84, 130050, KillTier.Minor, false);
        check(gen.ObserveClientHit(44, 75, 84, 130100, 20f, 25f, null)
            && gen.ConfirmClientDeath(44, 75, 84, 130150, KillTier.Minor, false)
            && gen.Get(KillTier.Minor, out bool genEst) == 2 && genEst,
            "a closed life never locks out the next generation, and the estimate it already contributed stays");
        // (2) an expired candidate must not block a new independent lethal hit from anchoring its own kill
        var late = new KillCounterTotals(); late.EnterLevel();
        late.ObserveClientHit(45, 76, 85, 1000, 20f, 25f, new object());
        late.ObserveClientHit(45, 76, 85, 1900, 20f, 25f, new object());
        check(late.ConfirmClientDeath(45, 76, 85, 1910, KillTier.Minor, false),
            "a candidate reached at 1000 ms does not block a new lethal hit at 1900 ms from anchoring its own kill");
        var lateShort = new KillCounterTotals(); lateShort.EnterLevel();
        lateShort.ObserveClientHit(46, 77, 86, 1000, 20f, 25f, new object());
        lateShort.ObserveClientHit(46, 77, 86, 1900, 20f, 5f, new object());
        check(!lateShort.ConfirmClientDeath(46, 77, 86, 1910, KillTier.Minor, false),
            "a new hit that is not lethal on its own does not inherit the expired candidate");
        // (2b) the same shot can never re-anchor the window, not even after it expired
        var sameShotLate = new KillCounterTotals(); sameShotLate.EnterLevel();
        var repeatedShot = new object();
        sameShotLate.ObserveClientHit(47, 78, 87, 1000, 20f, 25f, repeatedShot);
        sameShotLate.ObserveClientHit(47, 78, 87, 1900, 20f, 25f, repeatedShot);
        check(!sameShotLate.ConfirmClientDeath(47, 78, 87, 1910, KillTier.Minor, false),
            "the same shot can never re-anchor its confirmation window, even after that window expired");
        // (3) a baseline change rebuilds the run before the lethal fast path, so old hits never accumulate across it
        var rebuild = new KillCounterTotals(); rebuild.EnterLevel();
        rebuild.ObserveClientHit(50, 81, 90, 6000, 20f, 15f, new object());
        check(!rebuild.ObserveClientHit(50, 81, 90, 6100, 18f, 15f, new object())
            && rebuild.ObserveClientHit(50, 81, 90, 6200, 18f, 3f, new object()),
            "a baseline change rebuilds the run instead of carrying old hits across it");
        // (4) timestamp zero is a real window start, and a backwards clock is refused rather than restarting
        var zero = new KillCounterTotals(); zero.EnterLevel();
        zero.ObserveClientHit(48, 79, 88, 0, 20f, 10f, new object());
        check(zero.ObserveClientHit(48, 79, 88, 400, 20f, 10f, new object())
            && zero.ConfirmClientDeath(48, 79, 88, 450, KillTier.Minor, false),
            "a hit at timestamp zero is a real window start, not a missing value");
        var back = new KillCounterTotals(); back.EnterLevel();
        back.ObserveClientHit(49, 80, 89, 5000, 20f, 10f, new object());
        // The backwards hit is lethal-sized on purpose: a restart would credit it, a refusal cannot.
        check(!back.ObserveClientHit(49, 80, 89, 4900, 20f, 25f, new object())
            && !back.ConfirmClientDeath(49, 80, 89, 5001 + KillCounterTotals.ClientWindowMs, KillTier.Minor, false),
            "a clock that went backwards is refused instead of silently restarting the window");
        // (5) the level summary saturates exactly like the HUD read
        var sat = new KillCounterTotals(); sat.EnterLevel();
        var satCounts = (int[])typeof(KillCounterTotals).GetField("_counts", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance).GetValue(sat);
        var satEstimates = (int[])typeof(KillCounterTotals).GetField("_estimates", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance).GetValue(sat);
        satCounts[2] = int.MaxValue; satEstimates[2] = 1;
        sat.SnapshotTotals(out _, out _, out int satBoss, out _, out _, out _, out _, out _, out _, out _);
        check(satBoss == int.MaxValue && satBoss == sat.Get(KillTier.Boss),
            "the level summary saturates exactly like the HUD read, so a full counter never reports a negative");

        // ---- review 1.2.38 (2nd batch): clock ordering, and the three-hit death that lands inside the third call ----
        // The reference is the latest ACCEPTED hit, not the first one: 1000 / 1200 / 1100 must reject the 1100.
        var delayed = new KillCounterTotals(); delayed.EnterLevel();
        delayed.ObserveClientHit(50, 90, 100, 1200, 20f, 20f, null);
        check(!delayed.ObserveClientHit(50, 89, 99, 1100, 20f, 20f, null)
            && delayed.ConfirmClientDeath(50, 90, 100, 1210, KillTier.Minor, false),
            "an older generation arriving late cannot replace a newer lethal candidate");
        var clock = new KillCounterTotals(); clock.EnterLevel();
        clock.ObserveClientHit(51, 91, 101, 1000, 20f, 8f, new object());
        clock.ObserveClientHit(51, 91, 101, 1200, 20f, 8f, new object());
        check(!clock.ObserveClientHit(51, 91, 101, 1100, 20f, 8f, new object())
            && clock.ObserveClientHit(51, 91, 101, 1300, 20f, 8f, new object())
            && clock.ConfirmClientDeath(51, 91, 101, 1350, KillTier.Minor, false),
            "a hit older than the latest accepted one is refused and changes nothing, so 1000/1200/1100 stays at 16 damage");
        // The regression check must run before the lethal fast path, so an earlier hit cannot rebuild a live candidate.
        var earlyAfterCandidate = new KillCounterTotals(); earlyAfterCandidate.EnterLevel();
        earlyAfterCandidate.ObserveClientHit(52, 92, 102, 2000, 20f, 25f, new object());
        check(!earlyAfterCandidate.ObserveClientHit(52, 92, 102, 1500, 20f, 25f, new object())
            && earlyAfterCandidate.ConfirmClientDeath(52, 92, 102, 2010, KillTier.Minor, false),
            "an earlier hit after the candidate was reached cannot rebuild or replace it");
        // ... and before the baseline rebuild.
        var earlyRebase = new KillCounterTotals(); earlyRebase.EnterLevel();
        earlyRebase.ObserveClientHit(53, 93, 103, 3000, 20f, 10f, new object());
        check(!earlyRebase.ObserveClientHit(53, 93, 103, 2900, 15f, 15f, new object())
            && !earlyRebase.ConfirmClientDeath(53, 93, 103, 3050, KillTier.Minor, false),
            "a backwards hit is refused before it can rebuild the baseline");
        // 20 HP, three 8-damage hits, the third one carrying the death: the counter only credits when the third hit is
        // published BEFORE the confirmation. A confirm against a non-lethal life closes it - which is exactly why the
        // wiring defers to the finalizer instead of confirming on the spot.
        var premature = new KillCounterTotals(); premature.EnterLevel();
        premature.ObserveClientHit(54, 94, 104, 4000, 20f, 8f, new object());
        premature.ObserveClientHit(54, 94, 104, 4100, 20f, 8f, new object());
        check(!premature.ConfirmClientDeath(54, 94, 104, 4150, KillTier.Minor, false)
            && !premature.ObserveClientHit(54, 94, 104, 4200, 20f, 8f, new object()),
            "a confirmation before the lethal hit is published closes the life, so the wiring must not confirm while a settlement is armed");
        var deferred = new KillCounterTotals(); deferred.EnterLevel();
        deferred.ObserveClientHit(55, 95, 105, 5000, 20f, 8f, new object());
        deferred.ObserveClientHit(55, 95, 105, 5100, 20f, 8f, new object());
        check(deferred.ObserveClientHit(55, 95, 105, 5150, 20f, 8f, new object())
            && deferred.ConfirmClientDeath(55, 95, 105, 5160, KillTier.Minor, false),
            "20 HP + three 8-damage hits credits when the death is confirmed after the third hit, as the finalizer does");
        // A known competing source stays refused when the second death notification arrives without it.
        var competingDouble = new KillCounterTotals(); competingDouble.EnterLevel();
        competingDouble.ObserveClientHit(56, 96, 106, 6000, 20f, 25f, new object());
        check(!competingDouble.ConfirmClientDeath(56, 96, 106, 6050, KillTier.Minor, true)
            && !competingDouble.ConfirmClientDeath(56, 96, 106, 6060, KillTier.Minor, false)
            && competingDouble.Get(KillTier.Minor) == 0,
            "a competing source stays revoked when the duplicate death notification arrives without that flag");

        DirectoryInfo root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, "GTFOKillFeed.csproj")) && !File.Exists(Path.Combine(root.FullName, "src", "GTFOKillFeed.csproj"))) root = root.Parent;
        if (root == null) throw new InvalidOperationException("counter source root missing");
        string sourceRoot = Path.Combine(root.FullName, "src", "HawChow.GTFOKillFeed");
        if (!Directory.Exists(sourceRoot)) sourceRoot = Directory.Exists(Path.Combine(root.FullName, "HawChow.GTFOKillFeed")) ? Path.Combine(root.FullName, "HawChow.GTFOKillFeed") : root.FullName;
        string tracker = File.ReadAllText(Path.Combine(sourceRoot, "KillTracker.cs"));
        int build = tracker.IndexOf("KillPresentation presentation = KillPresentationPolicy.Build", StringComparison.Ordinal);
        int add = tracker.IndexOf("Counters.Add(presentation.Tier,", StringComparison.Ordinal);
        int sound = tracker.IndexOf("HitSound.OnLocalKill", StringComparison.Ordinal);
        check(build >= 0 && add > build && sound > add && tracker.Split("Counters.Add(").Length == 2,
            "counter is wired once after presentation tier and before optional effects");
        int preview = tracker.IndexOf("internal static void AddPreview", StringComparison.Ordinal);
        check(preview > add && !tracker.Substring(preview).Contains("Counters.Add("), "F9 preview cannot change real kill totals");
        check(tracker.Contains("Counters.Reset(); KillCounterHud.Reset();"), "level-reset clears counter and native anchor");
        check(tracker.Contains("internal static void Despawned(EnemyAgent agent)")
            && tracker.Contains("KillLedger.IdentityForRelease(damage, remembered)")
            && tracker.Contains("KillLedger.ShouldReleaseIdentity(identity,")
            && tracker.Contains("Ledger.Forget(identity);")
            && tracker.Contains("_identityByAgent[agent.Pointer.ToInt64()] = identity;")
            && tracker.Contains("KillTracker.Despawned(__instance);"),
            "a pooled identity is released on despawn even when Damage is already gone, so a reused enemy can be credited again (1.2.35 counter freeze)");
        check(tracker.Contains("EnemyBar.OnDeath(agent)") && tracker.Contains("EnemyBar.OnSetup(agent)")
            && tracker.Contains("EnemyBar.OnDespawn(agent)") && tracker.Contains("private static void NotifyBar(Action action, string stage)"),
            "the bar kill-frame hooks are wired from the existing death/setup/despawn handlers through one isolation point");
        check(tracker.Contains("KillTracker.Spawned(__instance);") && !tracker.Contains("KillTracker.Spawned(__instance.Damage)")
            && tracker.Contains("_identityByAgent.Remove(agent.Pointer.ToInt64());"),
            "setup notifies the bar and clears the old life by AGENT, so a null damage component cannot skip either");
        int exactAt = tracker.IndexOf("Complete(enemy, _active);", StringComparison.Ordinal);
        int deferAt = tracker.IndexOf("if (root.Death.Armed) return;", StringComparison.Ordinal);
        check(exactAt > 0 && deferAt > exactAt,
            "a death inside an armed settlement is left to the finalizer: the exact credit runs first, then the confirmation is deferred");
        check(tracker.Contains("CompletePendingDeath(enemy, scope?.Root)") && tracker.Contains("internal PendingDeath Death;")
            && tracker.Contains("if (root == null || !root.Death.Armed) return;")
            && tracker.Contains("if (ranOriginal && error == null)"),
            "a death inside the damage call is completed by the finalizer, which is the proof that the settlement ran");
        check(tracker.Contains("pending.DamagePointer != enemy.Pointer.ToInt64()")
            && tracker.Contains("agent.Pointer.ToInt64() != pending.AgentPointer")
            && tracker.Contains("SafeNetworkId(agent) != pending.NetworkId")
            && tracker.Contains("if (!DeathObserved(agent))")
            && tracker.Contains("Time.frameCount - pending.Frame > 1")
            && tracker.Contains("if (root.Credited || root.ClientCredited) return;")
            && tracker.Contains("if (ConfirmClientDeath(agent, enemy, root, \"pending-death\")) root.ClientCredited = true;"),
            "a pending death settles only on re-proved evidence: same root, same life (agent + damage + global id), real death, fresh frame, nothing credited yet");
        check(tracker.Contains("&& !root.Processed && !root.Credited && !root.ClientHitSeen")
            && tracker.Contains("root.LimbObserved") && tracker.Contains("root.HealthBefore > 0"),
            "the client observation keeps every 1.2.36 gate, including Processed: a settled root is never estimated from");
        check(tracker.Contains("PublishClientHit(enemy, agent, root, \"hit\");")
            && tracker.IndexOf("PublishClientHit(enemy, agent, root, \"hit\");", StringComparison.Ordinal)
               < tracker.IndexOf("root.ClientHitSeen = true;", tracker.IndexOf("PublishClientHit(enemy, agent, root, \"hit\");", StringComparison.Ordinal), StringComparison.Ordinal),
            "the one-shot flag is spent only after the observation was published, so a bailed-out guard leaves the root open");
        check(tracker.Contains("LogCounterSummary(\"state:\" + state)") && tracker.Contains("SnapshotTotals(")
            && tracker.Contains("private static readonly RepeatedLogBudget CountLogBudget = new();"),
            "the counter reports totals and refusal groups once per level on its own log budget");
        string hud = File.ReadAllText(Path.Combine(sourceRoot, "KillCounterHud.cs"));
        check(hud.Contains("m_healthWidth") && hud.Contains("m_healthStartPos") && hud.Contains("m_cellUICanvas")
            && hud.Contains("KillCounterAnchorPolicy.ManualRefusal(") && !hud.Contains("Camera.main") && !hud.Contains("FindObjectsOfType"),
            "counter verifies its own manual CellUI compositor without a scene scan or main-camera guess");
        check(hud.Contains("GUI.matrix = previousMatrix * Matrix4x4.TRS") && hud.Contains("GUI.matrix = previousMatrix;")
            && hud.Contains("CalcSize(Contents[i])"), "counter scales measured glyphs and icons together and restores GUI state");
        string corpse = File.ReadAllText(Path.Combine(sourceRoot, "CorpseFeedback.cs"));
        check(corpse.Contains("if (!prepared) item.Fade.Observe(age, CorpseFadeAttempt.Finished);")
            && System.Text.RegularExpressions.Regex.IsMatch(corpse, @"if \(!item\.Fade\.Resolved\)\s*\{\s*if \(CorpseFade\.SkipBeforeSelection"), "completed fades never select a renderer again at cleanup; preparation exceptions terminate retries");
        check(corpse.Contains("bool releaseVisual = FeedbackPolicy.ShouldHideCorpse(item.LaunchApplications, item.RagdollInactive) || item.Fade.Started;"),
            "EndAt honors the successful-dissolve commitment after launch hot reload");
        ExportPreview();
    }
    private static void ExportPreview()
    {
        string fixture = Environment.GetEnvironmentVariable("KILLFEED_COUNTER_FIXTURE");
        if (string.IsNullOrEmpty(fixture)) return;
        using JsonDocument document = JsonDocument.Parse(File.ReadAllText(fixture));
        var rows = new List<object>();
        foreach (JsonElement item in document.RootElement.EnumerateArray())
        {
            float[] widths = item.GetProperty("textWidths").EnumerateArray().Select(v => KillCounterPolicy.GroupWidth(v.GetSingle() + 3)).ToArray();
            float right = item.GetProperty("right").GetSingle(), bottom = item.GetProperty("bottom").GetSingle();
            float w = item.GetProperty("w").GetSingle(), h = item.GetProperty("h").GetSingle();
            if (!KillCounterPolicy.TryLayout(right, bottom, h / 1080f, widths.Sum() + 2 * KillCounterPolicy.GroupGap, w, h, out var r))
                throw new InvalidOperationException("preview does not fit: " + item.GetProperty("name").GetString());
            rows.Add(new { input = item.Clone(), x = r.X, y = r.Y, width = r.Width, height = r.Height, scale = r.Scale,
                groupWidths = widths, icon = KillCounterPolicy.Icon, font = KillCounterPolicy.Font,
                iconGap = KillCounterPolicy.IconGap, groupGap = KillCounterPolicy.GroupGap, belowGap = KillCounterPolicy.BelowGap });
        }
        File.WriteAllText(Path.Combine(Environment.GetEnvironmentVariable("PI_SCRATCH_DIR"), "kill-counter-preview-layout.json"), JsonSerializer.Serialize(rows));
    }
}
