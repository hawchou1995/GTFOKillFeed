using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using HawChow.GTFOKillFeed;

// 1.2.55 candidate: behavior regressions for HawCore host-authoritative kill attribution.
// All assertions drive the real KillCounterTotals / RoundScore / KillCardQueue paths through
// reflection over production types, so the pre-fix 1.2.54 code compiles and fails on behavior
// rather than on a missing compile-time symbol.
internal static class HostKillAttributionTests
{
    private const ulong Local = 0x1122334455667788UL;
    private const ulong Other = 0x9988776655443322UL;

    internal static void Run(Action<bool, string> check)
    {
        var failures = new List<string>();
        Action<bool, string> assert = (ok, name) =>
        {
            try { check(ok, name); }
            catch (Exception) { failures.Add(name); }
        };
        Assembly asm = typeof(KillCounterTotals).Assembly;
        Type attrType = asm.GetType("HawChow.GTFOKillFeed.HostKillAttribution", false);
        Type eventType = asm.GetType("HawChow.GTFOKillFeed.HostKillEvent", false);
        Type verdictType = asm.GetType("HawChow.GTFOKillFeed.HostKillVerdict", false);
        Type linkType = asm.GetType("HawChow.GTFOKillFeed.HawCoreHostKillsLink", false);
        if (attrType == null || eventType == null || verdictType == null || linkType == null)
        {
            check(false, "1.2.55: HawCore host-kill attribution and reflection subscription exist");
            return;
        }

        ConstructorInfo attrCtor = attrType.GetConstructor(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
            null, new[] { typeof(KillCounterTotals), typeof(Func<ushort, long>), typeof(Func<long>) }, null);
        ConstructorInfo eventCtor = eventType.GetConstructor(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
            null, new[] { typeof(long), typeof(long), typeof(ushort), typeof(ulong),
                typeof(float), typeof(byte), typeof(bool), typeof(sbyte), typeof(bool) }, null);
        MethodInfo accept = attrType.GetMethod("Accept");
        MethodInfo configure = attrType.GetMethod("Configure");
        MethodInfo beginLife = attrType.GetMethod("BeginLife");
        MethodInfo endLife = attrType.GetMethod("EndLife");
        MethodInfo reset = attrType.GetMethod("Reset");
        FieldInfo outcomeField = verdictType.GetField("Outcome", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        FieldInfo replacedField = verdictType.GetField("Replaced", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        FieldInfo countedField = verdictType.GetField("Counted", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        FieldInfo cardGearField = verdictType.GetField("CardGear", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        MethodInfo addExact = typeof(KillCounterTotals).GetMethod("Add",
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null,
            new[] { typeof(KillTier), typeof(long), typeof(long), typeof(bool).MakeByRefType() }, null);
        assert(attrCtor != null && eventCtor != null && accept != null && configure != null
            && beginLife != null && endLife != null && reset != null && outcomeField != null
            && replacedField != null && countedField != null && addExact != null,
            "1.2.55: host-kill attribution exposes the fixed reflection/count contract");
        if (attrCtor == null || eventCtor == null || accept == null || configure == null
            || outcomeField == null || replacedField == null || countedField == null)
            throw new InvalidOperationException("FAILURES(" + failures.Count + "): " + string.Join(" | ", failures));

        Func<KillCounterTotals, Func<ushort, long>, object> make = (counters, keyOf) =>
            attrCtor.Invoke(new object[] { counters, keyOf, (Func<long>)(() => 1000L) });
        Func<long, long, ushort, ulong, float, byte, bool, sbyte, bool, object> ev = (token, seq, id, killer, maxHp, cause, scout, sleep, remote) =>
            eventCtor.Invoke(new object[] { token, seq, id, killer, maxHp, cause, scout, sleep, remote });
        Func<object[], object> doAccept = v => accept.Invoke(v[0], new[] { v[1] });
        Func<object, string> outcome = v => outcomeField.GetValue(v)?.ToString() ?? "";
        Func<object, KillEvidence> replaced = v => (KillEvidence)replacedField.GetValue(v);
        Func<object, bool> counted = v => (bool)countedField.GetValue(v);
        Func<object, GearCredit> cardGear = v => cardGearField == null ? default : (GearCredit)cardGearField.GetValue(v);
        Action<object, bool, ulong> cfg = (a, active, lookup) => configure.Invoke(a, new object[] { active, lookup });
        Func<KillCounterTotals, KillTier, long, long, bool> addWithDup = (c, tier, agent, now) =>
        {
            if (addExact == null) return false;
            var args = new object[] { tier, agent, now, false };
            addExact.Invoke(c, args);
            return (bool)args[3];
        };

        // ---- 1. Host authoritative event credits once even with NO local lethal candidate ----
        var solo = new KillCounterTotals(); solo.EnterLevel();
        object soloAttr = make(solo, id => (id == 301 ? 501L : 0L));
        cfg(soloAttr, true, Local);
        object v1 = doAccept(new[] { soloAttr, ev(77L, 1L, 301, Local, 20f, (byte)1, false, (sbyte)0, false) });
        assert(outcome(v1).Contains("LocalExact") && counted(v1)
            && solo.Get(KillTier.Minor, out bool soloEst) == 1 && !soloEst
            && solo.Score(1000).KillPoints == 10 && solo.Score(1000).HitPoints == 0,
            "1.2.55: a local host-authoritative kill credits exactly once with no local lethal candidate and awards kill score once");
        object v1dup = doAccept(new[] { soloAttr, ev(77L, 2L, 301, Local, 20f, (byte)1, false, (sbyte)0, false) });
        assert(!counted(v1dup) && solo.Get(KillTier.Minor) == 1 && solo.Score(1000).Total == 10,
            "1.2.55: a repeated global id in the same session never credits a second kill or score");

        // ---- 2. Estimate first, then host exact: replacement without double reward or card replay ----
        var estFirst = new KillCounterTotals(); estFirst.EnterLevel();
        object estAttr = make(estFirst, id => (id == 302 ? 502L : 0L));
        cfg(estAttr, true, Local);
        var source = new GearCredit(GearOrigin.Primary, "旧枪", 0x1111u);
        estFirst.ScoreHit(502, 602, 20f, 0f, 20f, 900, true);
        estFirst.ObserveClientHit(502, 602, 302, 900, 20f, 20f, null, source, false);
        assert(estFirst.ConfirmClientDeath(502, 602, 302, 930, KillTier.Minor, false, out KillEvidence estTicket)
            && estFirst.Get(KillTier.Minor, out bool estFlag) == 1 && estFlag
            && estFirst.Score(1000).KillPoints == 10,
            "1.2.55: baseline client estimate path still credits once before authority arrives");
        var queue = new KillCardQueue();
        bool queuedEst = queue.Enqueue(new KillCard(KillKind.Normal, KillTier.Minor, "怪", 0f, 20f, 1f,
            source: estTicket.Source, estimated: true, ticket: estTicket), 1f, 2.6f, 0.45f, 6);
        object v2 = doAccept(new[] { estAttr, ev(77L, 3L, 302, Local, 20f, (byte)1, false, (sbyte)0, false) });
        KillEvidence swap = replaced(v2);
        assert(outcome(v2).Contains("ReplacedEstimate") && counted(v2) && ReferenceEquals(swap, estTicket)
            && estFirst.Get(KillTier.Minor, out bool exactFlag) == 1 && !exactFlag
            && estFirst.Score(1000).KillPoints == 10 && estFirst.Score(1000).Total == 30,
            "1.2.55: exact authority replaces the estimate without awarding kill score or bonus twice");
        Type cardType = asm.GetType("HawChow.GTFOKillFeed.KillCard", false);
        MethodInfo withoutSource = cardType?.GetMethod("ReplaceEstimateWithoutSource",
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        assert(queuedEst && withoutSource != null, "1.2.55: exact cards can replace estimates without inheriting a lost weapon source");
        if (withoutSource != null)
        {
            var authorityCard = new KillCard(KillKind.Normal, KillTier.Minor, "怪", 0f, 20f, 2f,
                ticket: swap, authorityCard: true);
            bool queuedExact = queue.Enqueue(authorityCard, 2f, 2.6f, 0.45f, 6);
            KillCard resulting = queue.Snapshot(2f, 2.6f, 0.45f, 6)[0].Card;
            assert(resulting.Source.Origin == GearOrigin.Unknown && resulting.CreatedAt == 1f
                && queuedExact && queue.Count == 1 && !resulting.Estimated,
                "1.2.55: replacement card keeps the original time, never inherits the old weapon, and never replays a second card");
        }

        // ---- 3. Original exact callback first, then authority: no duplicate count / score ----
        var exactFirst = new KillCounterTotals(); exactFirst.EnterLevel();
        object exactAttr = make(exactFirst, id => (id == 303 ? 503L : 0L));
        cfg(exactAttr, true, Local);
        bool firstDup = addWithDup(exactFirst, KillTier.Elite, 503, 1000);
        object v3 = doAccept(new[] { exactAttr, ev(77L, 4L, 303, Local, 60f, (byte)2, false, (sbyte)0, false) });
        assert(!firstDup && !counted(v3) && outcome(v3).Contains("DuplicateExact")
            && exactFirst.Get(KillTier.Elite) == 1 && exactFirst.Score(1000).KillPoints == 10,
            "1.2.55: original exact callback first makes the later authority event a no-op (no double credit)");

        // ---- 4. Authority first, then original exact callback: duplicate guard on Counters.Add ----
        var authFirst = new KillCounterTotals(); authFirst.EnterLevel();
        object authAttr = make(authFirst, id => (id == 304 ? 504L : 0L));
        cfg(authAttr, true, Local);
        object v4 = doAccept(new[] { authAttr, ev(77L, 5L, 304, Local, 20f, (byte)1, false, (sbyte)0, false) });
        KillEvidence lateAdd = authFirst.Add(KillTier.Minor, 504, 1000);
        bool lateDup = addWithDup(authFirst, KillTier.Minor, 504, 1000);
        assert(counted(v4) && lateDup && lateAdd == null
            && authFirst.Get(KillTier.Minor) == 1 && authFirst.Score(1000).KillPoints == 10,
            "1.2.55: original exact callback after authority is refused as a duplicate without another award");

        // ---- 5. Host attributes the kill to somebody else: local estimate is corrected ----
        var other = new KillCounterTotals(); other.EnterLevel();
        object otherAttr = make(other, id => (id == 305 ? 505L : 0L));
        cfg(otherAttr, true, Local);
        other.ScoreHit(505, 605, 20f, 0f, 20f, 900, true);
        other.ObserveClientHit(505, 605, 305, 900, 20f, 20f, null, source, false);
        assert(other.ConfirmClientDeath(505, 605, 305, 930, KillTier.Minor, false, out KillEvidence otherTicket),
            "1.2.55: setup for other-attribution correction starts from a live estimate");
        var otherQueue = new KillCardQueue();
        otherQueue.Enqueue(new KillCard(KillKind.Normal, KillTier.Minor, "怪", 0f, 20f, 1f,
            source: otherTicket.Source, estimated: true, ticket: otherTicket), 1f, 2.6f, 0.45f, 6);
        object v5 = doAccept(new[] { otherAttr, ev(77L, 6L, 305, Other, 20f, (byte)1, false, (sbyte)0, false) });
        assert(outcome(v5).Contains("OtherAttribution") && ReferenceEquals(replaced(v5), otherTicket)
            && other.Get(KillTier.Minor, out bool otherEst) == 0 && !otherEst
            && other.Score(1000).KillPoints == 0 && other.Score(1000).HitPoints == 20,
            "1.2.55: host attribution to another player revokes the local estimate and its kill award while keeping hit points");
        otherQueue.RemoveEstimate(replaced(v5));
        assert(otherQueue.Count == 0, "1.2.55: revoked estimate card is removed instead of replayed");
        assert(!other.ConfirmClientDeath(505, 605, 305, 940, KillTier.Minor, false),
            "1.2.55: a late duplicate death callback cannot resurrect the revoked estimate");

        // ---- 6. Guest: verified remote host confirmation credits / upgrades, never ignored ----
        var client = new KillCounterTotals(); client.EnterLevel();
        object clientAttr = make(client, id => (id == 306 ? 506L : 0L));
        cfg(clientAttr, false, Local);
        object v6 = doAccept(new[] { clientAttr, ev(88L, 1L, 306, Local, 20f, (byte)1, false, (sbyte)1, true) });
        assert(outcome(v6).Contains("LocalExact") && counted(v6)
            && client.Get(KillTier.Minor, out bool guestExact) == 1 && !guestExact
            && client.Score(1000).KillPoints == 10,
            "1.2.55: a remote host confirmation of a local kill with no local candidate credits exactly once");
        beginLife.Invoke(clientAttr, new object[] { (ushort)306 });
        assert(counted(doAccept(new[] { clientAttr, ev(88L, 2L, 306, Local, 20f, (byte)1, false, (sbyte)0, true) }))
            && client.Get(KillTier.Minor) == 2,
            "1.2.55: BeginLife keeps a respawned GlobalID from being swallowed by _settled on the remote path");

        var guestEst = new KillCounterTotals(); guestEst.EnterLevel();
        object guestAttr = make(guestEst, id => (id == 316 ? 516L : 0L));
        cfg(guestAttr, false, Local);
        guestEst.ScoreHit(516, 616, 20f, 0f, 20f, 900, true);
        guestEst.ObserveClientHit(516, 616, 316, 900, 20f, 20f, null, source, false);
        assert(guestEst.ConfirmClientDeath(516, 616, 316, 930, KillTier.Minor, false, out KillEvidence guestTicket),
            "1.2.55: setup for guest estimate correction starts from a live estimate");
        var guestQueue = new KillCardQueue();
        guestQueue.Enqueue(new KillCard(KillKind.Normal, KillTier.Minor, "怪", 0f, 20f, 1f,
            source: guestTicket.Source, estimated: true, ticket: guestTicket), 1f, 2.6f, 0.45f, 6);
        object v6b = doAccept(new[] { guestAttr, ev(89L, 1L, 316, Local, 20f, (byte)1, false, (sbyte)1, true) });
        assert(outcome(v6b).Contains("ReplacedEstimate") && counted(v6b)
            && ReferenceEquals(replaced(v6b), guestTicket)
            && guestEst.Get(KillTier.Minor, out bool guestUpgraded) == 1 && !guestUpgraded
            && guestEst.Score(1000).KillPoints == 10 && guestEst.Score(1000).HitPoints == 20
            && guestEst.Score(1000).Total == 30,
            "1.2.55: a later remote host confirmation replaces the guest estimate in place without doubling score");
        var guestAuthority = new KillCard(KillKind.Normal, KillTier.Minor, "怪", 0f, 20f, 2f,
            ticket: replaced(v6b), authorityCard: true);
        assert(guestQueue.Enqueue(guestAuthority, 2f, 2.6f, 0.45f, 6)
            && guestQueue.Count == 1
            && guestQueue.Snapshot(2f, 2.6f, 0.45f, 6)[0].Card.Source.Origin == GearOrigin.Unknown,
            "1.2.55: the guest authority card replaces its estimate in place without replaying or inheriting the old weapon");

        var guestOther = new KillCounterTotals(); guestOther.EnterLevel();
        object guestOtherAttr = make(guestOther, id => (id == 326 ? 526L : id == 327 ? 527L : 0L));
        cfg(guestOtherAttr, false, Local);
        guestOther.ScoreHit(526, 626, 20f, 0f, 20f, 900, true);
        guestOther.ObserveClientHit(526, 626, 326, 900, 20f, 20f, null, source, false);
        guestOther.ConfirmClientDeath(526, 626, 326, 930, KillTier.Minor, false, out KillEvidence otherGuestTicket);
        guestOther.ScoreHit(527, 627, 20f, 0f, 20f, 905, true);
        guestOther.ObserveClientHit(527, 627, 327, 905, 20f, 20f, null, source, false);
        guestOther.ConfirmClientDeath(527, 627, 327, 935, KillTier.Minor, false);
        object v6c = doAccept(new[] { guestOtherAttr, ev(90L, 1L, 326, Other, 20f, (byte)1, false, (sbyte)1, true) });
        assert(outcome(v6c).Contains("OtherAttribution") && ReferenceEquals(replaced(v6c), otherGuestTicket)
            && guestOther.Get(KillTier.Minor) == 1 && guestOther.Score(1000).KillPoints == 10,
            "1.2.55: a remote attribution to another player revokes only the matching guest estimate");

        var notReady = new KillCounterTotals(); notReady.EnterLevel();
        object notReadyAttr = make(notReady, id => (id == 336 ? 536L : 0L));
        cfg(notReadyAttr, false, 0UL);
        notReady.ScoreHit(536, 636, 20f, 0f, 20f, 900, true);
        notReady.ObserveClientHit(536, 636, 336, 900, 20f, 20f, null, source, false);
        assert(notReady.ConfirmClientDeath(536, 636, 336, 930, KillTier.Minor, false),
            "1.2.55: setup for an unknown local lookup starts from a live estimate");
        object v6d = doAccept(new[] { notReadyAttr, ev(91L, 1L, 336, Other, 20f, (byte)1, false, (sbyte)1, true) });
        assert(!counted(v6d) && outcome(v6d).Contains("Ignored")
            && notReady.Get(KillTier.Minor, out bool stillEstimated) == 1 && stillEstimated
            && notReady.Score(1000).KillPoints == 10,
            "1.2.55: an unready local lookup never misattributes an unknown killer or revokes an estimate");
        // ---- 7. Session rotation, monotonic seq, GlobalID reuse, level reset, capture gate ----
        var rotate = new KillCounterTotals(); rotate.EnterLevel();
        object rotAttr = make(rotate, id => (id == 307 ? 507L : 0L));
        cfg(rotAttr, true, Local);
        assert(!counted(doAccept(new[] { rotAttr, ev(0L, 1L, 307, Local, 20f, (byte)1, false, (sbyte)0, false) }))
            && !counted(doAccept(new[] { rotAttr, ev(100L, 0L, 307, Local, 20f, (byte)1, false, (sbyte)0, false) }))
            && !counted(doAccept(new[] { rotAttr, ev(100L, -1L, 307, Local, 20f, (byte)1, false, (sbyte)0, false) })),
            "1.2.55: zero session token and non-positive seq are ignored");
        assert(counted(doAccept(new[] { rotAttr, ev(100L, 5L, 307, Local, 20f, (byte)1, false, (sbyte)0, false) }))
            && !counted(doAccept(new[] { rotAttr, ev(100L, 5L, 308, Local, 20f, (byte)1, false, (sbyte)0, false) }))
            && !counted(doAccept(new[] { rotAttr, ev(100L, 4L, 308, Local, 20f, (byte)1, false, (sbyte)0, false) })),
            "1.2.55: duplicate and non-increasing seq never credit another kill");
        assert(counted(doAccept(new[] { rotAttr, ev(200L, 1L, 307, Local, 20f, (byte)1, false, (sbyte)0, false) }))
            && rotate.Get(KillTier.Minor) == 2,
            "1.2.55: a new session token (new round or host change) accepts a reused GlobalID");
        beginLife.Invoke(rotAttr, new object[] { (ushort)307 });
        assert(counted(doAccept(new[] { rotAttr, ev(200L, 2L, 307, Local, 20f, (byte)1, false, (sbyte)0, false) }))
            && rotate.Get(KillTier.Minor) == 3,
            "1.2.55: a spawned life with a reused GlobalID is settled independently");
        endLife.Invoke(rotAttr, new object[] { (ushort)307 });
        cfg(rotAttr, false, Local);
        assert(!counted(doAccept(new[] { rotAttr, ev(200L, 3L, 309, Local, 20f, (byte)1, false, (sbyte)0, false) })),
            "1.2.55: a guest never consumes a local-only event while host capture is inactive");
        rotate.Reset(); reset.Invoke(rotAttr, null);
        rotate.EnterLevel(); cfg(rotAttr, true, Local);
        assert(counted(doAccept(new[] { rotAttr, ev(200L, 4L, 309, Local, 20f, (byte)1, false, (sbyte)0, false) }))
            && rotate.Get(KillTier.Minor) == 1 && rotate.Score(1000).KillPoints == 10,
            "1.2.55: round reset clears attribution state and score together");

        // ---- 8. Reflection subscription: interface present / absent / dispose ----
        MethodInfo discover = linkType.GetMethod("Discover", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static,
            null, new[] { typeof(IEnumerable<Assembly>) }, null);
        MethodInfo attach = linkType.GetMethod("Attach", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
        MethodInfo detach = linkType.GetMethod("Detach", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
        assert(discover != null && attach != null && detach != null,
            "1.2.55: reflection link discovers, attaches and detaches without a compile-time HawCore reference");
        if (discover != null && attach != null && detach != null)
        {
            var raw = new List<string>();
            attach.Invoke(null, new object[] { (Func<object>)(() => null), (Action<object>)(_ => { }), (Action<string>)(s => raw.Add(s)) });
            object absent = discover.Invoke(null, new object[] { new[] { asm } });
            assert(absent == null && raw.Count == 0,
                "1.2.55: missing HawCore host-kill interface keeps the original logic without errors");
            detach.Invoke(null, null);
        }

        // ---- 9. Bounded, redacted health-source diagnostics distinguish host / fallback / failure ----
        var healthLogs = new List<string>();
        HawCoreHealthLink.ResetLogBudget();
        HawCoreHealthLink.Attach(() => null, healthLogs.Add);
        healthLogs.Clear();
        for (int i = 0; i < 8; i++) HawCoreHealthLink.Read(900 + i, 40f, 100f, true, false);
        bool hasFallback = healthLogs.Exists(l => l.Contains("health-source=fallback"));
        bool bounded = healthLogs.Count <= 4;
        bool redacted = !healthLogs.Exists(l => l.Contains("40") || l.Contains("100") || l.Contains("<SID>"));
        assert(hasFallback && bounded && redacted,
            "1.2.55: health selection logs a bounded, redacted fallback receipt when HawCore is absent");
        HawCoreHealthLink.Attach(() => new ThrowingHealthCore(), healthLogs.Add);
        healthLogs.Clear();
        HawCoreHealthLink.Read(901, 40f, 100f, true, false);
        assert(healthLogs.Exists(l => l.Contains("health-source=failed")),
            "1.2.55: health selection distinguishes an invalid/failing Host read from a normal fallback");
        var hostCore = new HostHealthCore(new HealthReading(75f, 100f, HealthOrigin.Host, false));
        HawCoreHealthLink.Attach(() => hostCore, healthLogs.Add);
        healthLogs.Clear();
        HawCoreHealthLink.Read(902, 40f, 100f, true, false);
        assert(healthLogs.Exists(l => l.Contains("health-source=host")),
            "1.2.55: health selection distinguishes an applied Host snapshot from fallback");
        // ---- 10. Credible host-local GlobalID=0 deaths use token/seq deduplication; remote zero is refused ----
        var zero = new KillCounterTotals(); zero.EnterLevel();
        object zeroAttr = make(zero, _ => 0L);
        cfg(zeroAttr, true, Local);
        assert(!counted(doAccept(new[] { zeroAttr, ev(300L, 1L, 0, Local, 20f, (byte)1, false, (sbyte)0, true) }))
            && zero.Get(KillTier.Minor) == 0,
            "1.2.55: a remote callback with GlobalID=0 is refused");
        assert(counted(doAccept(new[] { zeroAttr, ev(300L, 2L, 0, Local, 20f, (byte)1, false, (sbyte)0, false) }))
            && !counted(doAccept(new[] { zeroAttr, ev(300L, 2L, 0, Local, 20f, (byte)1, false, (sbyte)0, false) }))
            && counted(doAccept(new[] { zeroAttr, ev(300L, 3L, 0, Local, 60f, (byte)2, false, (sbyte)0, false) }))
            && zero.Get(KillTier.Minor) == 2,
            "1.2.55: host-local GlobalID=0 credits distinct seq deaths once each and deduplicates by token/seq");
        cfg(zeroAttr, false, Local);
        assert(!counted(doAccept(new[] { zeroAttr, ev(300L, 4L, 0, Local, 20f, (byte)1, false, (sbyte)0, false) })),
            "1.2.55: GlobalID=0 is ignored when local host capture is inactive");
        // ---- 11. TryFindLife: closed estimates and StaleAuthorityPlaceholder stay findable by GlobalID ----
        var missingMap = new KillCounterTotals(); missingMap.EnterLevel();
        missingMap.ScoreHit(701, 801, 20f, 0f, 20f, 900, true);
        missingMap.ObserveClientHit(701, 801, 601, 900, 20f, 20f, null, source, false);
        assert(missingMap.ConfirmClientDeath(701, 801, 601, 930, KillTier.Minor, false, out KillEvidence missingTicket),
            "1.2.55: setup for an estimate whose GlobalID->agent mapping was removed");
        bool settledMissing = missingMap.SettleHostKill(KillTier.Minor, 0L, 601, 940, out KillEvidence replacedMissing);
        assert(settledMissing && ReferenceEquals(replacedMissing, missingTicket)
            && missingMap.Get(KillTier.Minor, out bool missingExact) == 1 && !missingExact
            && missingMap.Score(1000).KillPoints == 10 && missingMap.Score(1000).Total == 30,
            "1.2.55: authority finds a closed estimate by GlobalID when the agent mapping is gone and never doubles score");

        var missingRevoke = new KillCounterTotals(); missingRevoke.EnterLevel();
        missingRevoke.ScoreHit(711, 811, 20f, 0f, 20f, 900, true);
        missingRevoke.ObserveClientHit(711, 811, 611, 900, 20f, 20f, null, source, false);
        assert(missingRevoke.ConfirmClientDeath(711, 811, 611, 930, KillTier.Minor, false, out KillEvidence revokeTicket),
            "1.2.55: setup for revoking an estimate whose GlobalID->agent mapping was removed");
        bool revokedMissing = missingRevoke.RevokeHostEstimate(0L, 611, out KillEvidence actuallyRevoked);
        assert(revokedMissing && ReferenceEquals(actuallyRevoked, revokeTicket)
            && missingRevoke.Get(KillTier.Minor) == 0 && missingRevoke.Score(1000).KillPoints == 0,
            "1.2.55: other attribution finds and revokes a closed estimate by GlobalID when the agent mapping is gone");

        var placeholder = new KillCounterTotals(); placeholder.EnterLevel();
        assert(placeholder.SettleHostKill(KillTier.Minor, 702L, 602, 1000, out _),
            "1.2.55: setup for a StaleAuthorityPlaceholder from a prior life of a reused GlobalID");
        assert(placeholder.SettleHostKill(KillTier.Elite, 0L, 602, 1001, out _)
            && typeof(KillCounterTotals).GetField("_client",
                BindingFlags.NonPublic | BindingFlags.Instance).GetValue(placeholder) is System.Collections.IDictionary lives
            && lives.Count == 1,
            "1.2.55: a new life with a reused GlobalID replaces its StaleAuthorityPlaceholder instead of leaking a second entry");
        // ---- 12. Despawn must not erase a settled estimate before the host confirmation arrives ----
        var despawnEst = new KillCounterTotals(); despawnEst.EnterLevel();
        despawnEst.ScoreHit(761, 861, 20f, 0f, 20f, 900, true);
        despawnEst.ObserveClientHit(761, 861, 661, 900, 20f, 20f, null, source, false);
        assert(despawnEst.ConfirmClientDeath(761, 861, 661, 930, KillTier.Minor, false, out KillEvidence despawnTicket),
            "1.2.55: setup for an estimate followed by enemy despawn");
        despawnEst.ForgetClientLife(761);
        object despawnAttr = make(despawnEst, _ => 0L); cfg(despawnAttr, true, Local);
        object v12 = doAccept(new[] { despawnAttr, ev(400L, 1L, 661, Local, 20f, (byte)1, false, (sbyte)0, false) });
        assert(counted(v12) && ReferenceEquals(replaced(v12), despawnTicket)
            && despawnEst.Get(KillTier.Minor, out bool despawnExact) == 1 && !despawnExact
            && despawnEst.Score(1000).KillPoints == 10 && despawnEst.Score(1000).Total == 30,
            "1.2.55: an estimate whose agent despawned is replaced in place by the later host confirmation without double counting");

        // ---- 13. Estimate -> despawn -> host attributes to another player ----
        var despawnOther = new KillCounterTotals(); despawnOther.EnterLevel();
        despawnOther.ScoreHit(771, 871, 20f, 0f, 20f, 900, true);
        despawnOther.ObserveClientHit(771, 871, 662, 900, 20f, 20f, null, source, false);
        assert(despawnOther.ConfirmClientDeath(771, 871, 662, 930, KillTier.Minor, false, out KillEvidence despawnOtherTicket),
            "1.2.55: setup for an estimate revoked after enemy despawn");
        despawnOther.ForgetClientLife(771);
        object despawnOtherAttr = make(despawnOther, _ => 0L); cfg(despawnOtherAttr, true, Local);
        object v13 = doAccept(new[] { despawnOtherAttr, ev(401L, 1L, 662, Other, 20f, (byte)1, false, (sbyte)0, false) });
        assert(outcome(v13).Contains("OtherAttribution") && ReferenceEquals(replaced(v13), despawnOtherTicket)
            && despawnOther.Get(KillTier.Minor) == 0 && despawnOther.Score(1000).KillPoints == 0
            && despawnOther.Score(1000).HitPoints == 20,
            "1.2.55: a later other-player attribution revokes the estimate and its kill award even after despawn");

        // ---- 14. Exact -> despawn -> later shared confirmation cannot count twice ----
        MethodInfo addWithGlobal = typeof(KillCounterTotals).GetMethod("Add",
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null,
            new[] { typeof(KillTier), typeof(long), typeof(long), typeof(ushort), typeof(bool).MakeByRefType() }, null);
        assert(addWithGlobal != null, "1.2.55: exact credit records the life's GlobalID for despawn deduplication");
        if (addWithGlobal != null)
        {
            var exactTotals = new KillCounterTotals(); exactTotals.EnterLevel();
            var exactArgs = new object[] { KillTier.Minor, 781L, 1000L, (ushort)663, false };
            addWithGlobal.Invoke(exactTotals, exactArgs);
            exactTotals.ForgetClientLife(781);
            object despawnExactAttr = make(exactTotals, _ => 0L); cfg(despawnExactAttr, true, Local);
            object v14 = doAccept(new[] { despawnExactAttr, ev(402L, 1L, 663, Local, 20f, (byte)1, false, (sbyte)0, false) });
            assert(!counted(v14) && exactTotals.Get(KillTier.Minor) == 1 && exactTotals.Score(1000).KillPoints == 10,
                "1.2.55: a later shared confirmation never doubles an exact credit whose agent already despawned");
        }
        // ---- 15. Detached receipts are bounded and cleared at new-life / level boundaries ----
        FieldInfo detachedField = typeof(KillCounterTotals).GetField("_detached",
            BindingFlags.NonPublic | BindingFlags.Instance);
        assert(detachedField != null, "1.2.55: settled despawn receipts live in a bounded detached cache");
        if (detachedField != null)
        {
            var boundedDespawn = new KillCounterTotals(); boundedDespawn.EnterLevel();
            for (int i = 0; i < 300; i++)
            {
                long ag = 900 + i; ushort gid = (ushort)(700 + i);
                var args = new object[] { KillTier.Minor, ag, 1000L + i, gid, false };
                addWithGlobal?.Invoke(boundedDespawn, args);
                boundedDespawn.ForgetClientLife(ag);
            }
            int detachedCount = (detachedField.GetValue(boundedDespawn) as System.Collections.ICollection)?.Count ?? -1;
            assert(detachedCount > 0 && detachedCount <= 256,
                "1.2.55: detached settled receipts stay bounded across hundreds of despawns");

            var boundary = new KillCounterTotals(); boundary.EnterLevel();
            boundary.ScoreHit(791, 891, 20f, 0f, 20f, 900, true);
            boundary.ObserveClientHit(791, 891, 671, 900, 20f, 20f, null, source, false);
            boundary.ConfirmClientDeath(791, 891, 671, 930, KillTier.Minor, false, out _);
            boundary.ForgetClientLife(791);
            object boundaryAttr = make(boundary, _ => 0L); cfg(boundaryAttr, true, Local);
            beginLife.Invoke(boundaryAttr, new object[] { (ushort)671 });
            int afterBegin = (detachedField.GetValue(boundary) as System.Collections.ICollection)?.Count ?? -1;
            assert(afterBegin == 0, "1.2.55: a new life with a reused GlobalID clears only that life's detached receipt");
            object v15 = doAccept(new[] { boundaryAttr, ev(403L, 1L, 671, Local, 20f, (byte)1, false, (sbyte)0, false) });
            assert(counted(v15) && boundary.Get(KillTier.Minor) == 2,
                "1.2.55: the new life credits independently after its boundary clears the old receipt");
            boundary.Reset(); boundary.EnterLevel();
            assert(((detachedField.GetValue(boundary) as System.Collections.ICollection)?.Count ?? -1) == 0,
                "1.2.55: round reset clears all detached receipts");
        }
        // ---- 16. Refresh does not scan all assemblies on every host kill ----
        int probes = 0;
        attach.Invoke(null, new object[] { (Func<object>)(() => { probes++; return null; }),
            (Action<object>)(_ => { }), (Action<string>)(_ => { }) });
        MethodInfo refresh = linkType.GetMethod("Refresh", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static,
            null, Type.EmptyTypes, null);
        int beforeProbes = probes;
        for (int i = 0; i < 1000; i++) refresh?.Invoke(null, null);
        assert(refresh != null && probes - beforeProbes == 0,
            "1.2.55: 1000 host-kill refreshes never re-scan assemblies for an absent HawCore consumer");
        detach.Invoke(null, null);
        // ---- 17. Verified lifecycle wiring for Setup-late GlobalID and shared host accounting ----
        DirectoryInfo sourceRoot = SourceLayout.SourceDir();
        assert(sourceRoot != null, "1.2.55: production source root is available for lifecycle wiring assertions");
        if (sourceRoot != null)
        {
            string trackerSrc = File.ReadAllText(Path.Combine(sourceRoot.FullName, "KillTracker.cs"));
            int setup = trackerSrc.IndexOf("internal static class EnemySpawnPatch", StringComparison.Ordinal);
            int despawn = trackerSrc.IndexOf("internal static class EnemyDespawnPatch", StringComparison.Ordinal);
            string setupPatch = setup >= 0 && despawn > setup ? trackerSrc.Substring(setup, despawn - setup) : string.Empty;
            int spawned = trackerSrc.IndexOf("internal static void Spawned(EnemyAgent agent)", StringComparison.Ordinal);
            string spawnedBody = spawned >= 0 ? trackerSrc.Substring(spawned, Math.Min(900, trackerSrc.Length - spawned)) : string.Empty;
            int publish = trackerSrc.IndexOf("private static void PublishClientHit", StringComparison.Ordinal);
            string publishBody = publish >= 0 ? trackerSrc.Substring(publish, Math.Min(900, trackerSrc.Length - publish)) : string.Empty;
            int complete = trackerSrc.IndexOf("Counters.Add(presentation.Tier,", StringComparison.Ordinal);
            string completeBefore = complete >= 0 ? trackerSrc.Substring(Math.Max(0, complete - 500), Math.Min(500, complete)) : string.Empty;
            assert(setupPatch.Contains("[HarmonyPostfix]") && setupPatch.Contains("RegisterLife(")
                && !spawnedBody.Contains("_agentKeyByGlobalId[globalId]")
                && publishBody.Contains("RegisterLife(agent"),
                "1.2.55: Setup-late GlobalID is registered after Setup completes and on observed hits, never from the stale prefix value");
            assert(completeBefore.Contains("SharedHostCreditsActive()")
                && trackerSrc.Contains("Counters.EstimateTicket(agentKey)")
                && trackerSrc.Contains("if (!sharedHost && duplicate) return;"),
                "1.2.55: a subscribed active host lets the shared entry credit once while native presentation stays intact");
            int onHostKill = trackerSrc.IndexOf("internal static void OnHostKill(HostKillEvent e)", StringComparison.Ordinal);
            string hostBody = onHostKill >= 0 ? trackerSrc.Substring(onHostKill, Math.Min(1100, trackerSrc.Length - onHostKill)) : string.Empty;
            assert(hostBody.Contains("SharedHostCreditsActive()")
                && trackerSrc.Contains("HawCoreHostKillsLink.Refresh(true)"),
                "1.2.55: shared host honors native card source while state transitions force a bounded discovery");
        }
        // ---- 18. Other-player attribution must only revoke a truly estimated life (BLOCK 1) ----
        FieldInfo creditedField = typeof(KillCounterTotals).GetField("_credited",
            BindingFlags.NonPublic | BindingFlags.Instance);
        MethodInfo estimateTicketMethod = typeof(KillCounterTotals).GetMethod("EstimateTicket",
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        MethodInfo hasCandidateMethod = typeof(KillCounterTotals).GetMethod("HasClientCandidate",
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        assert(creditedField != null && estimateTicketMethod != null && hasCandidateMethod != null,
            "1.2.55: credited, estimate ticket and pending candidate inspection hooks exist");
        if (creditedField != null && estimateTicketMethod != null && hasCandidateMethod != null)
        {
            Func<KillCounterTotals, int> creditedOf = c => (int)creditedField.GetValue(c);
            Func<KillCounterTotals, long, KillEvidence> ticketOf = (c, ag) =>
                (KillEvidence)estimateTicketMethod.Invoke(c, new object[] { ag });
            Func<KillCounterTotals, long, bool> candidateOf = (c, ag) =>
                (bool)hasCandidateMethod.Invoke(c, new object[] { ag });

            // A already estimated; B only has an unconfirmed lethal candidate of the same tier.
            var unconfirmed = new KillCounterTotals(); unconfirmed.EnterLevel();
            unconfirmed.ScoreHit(1001, 2001, 20f, 0f, 20f, 900, true);
            unconfirmed.ObserveClientHit(1001, 2001, 901, 900, 20f, 20f, null, source, false);
            assert(unconfirmed.ConfirmClientDeath(1001, 2001, 901, 930, KillTier.Minor, false, out KillEvidence uTicketA),
                "1.2.55: setup for an existing estimate beside an unconfirmed same-tier candidate");
            var uQueue = new KillCardQueue();
            uQueue.Enqueue(new KillCard(KillKind.Normal, KillTier.Minor, "怪", 0f, 20f, 1f,
                source: uTicketA.Source, estimated: true, ticket: uTicketA), 1f, 2.6f, 0.45f, 6);
            unconfirmed.ScoreHit(1002, 2002, 20f, 0f, 20f, 935, true);
            unconfirmed.ObserveClientHit(1002, 2002, 902, 935, 20f, 20f, null, source, false);
            assert(candidateOf(unconfirmed, 1002), "1.2.55: B holds an unconfirmed lethal candidate");
            int uCredited = creditedOf(unconfirmed);
            object uAttr = make(unconfirmed, id => id == 902 ? 1002L : id == 901 ? 1001L : 0L);
            cfg(uAttr, true, Local);
            object uVerdict = doAccept(new[] { uAttr, ev(500L, 1L, 902, Other, 20f, (byte)1, false, (sbyte)0, false) });
            assert(outcome(uVerdict).Contains("OtherAttribution") && replaced(uVerdict) == null
                && unconfirmed.Get(KillTier.Minor, out bool uEst) == 1 && uEst
                && unconfirmed.Score(1000).KillPoints == 10 && unconfirmed.Score(1000).HitPoints == 40
                && creditedOf(unconfirmed) == uCredited
                && ReferenceEquals(ticketOf(unconfirmed, 1001), uTicketA)
                && uQueue.Count == 1 && uQueue.Snapshot(1f, 2.6f, 0.45f, 6)[0].Card.Estimated,
                "1.2.55: other attribution of an unconfirmed candidate leaves another enemy's count, score, credited and card ticket untouched");
            assert(!candidateOf(unconfirmed, 1002)
                && !unconfirmed.ConfirmClientDeath(1002, 2002, 902, 940, KillTier.Minor, false)
                && ticketOf(unconfirmed, 1002) == null,
                "1.2.55: the unconfirmed candidate is closed for good and cannot become a late estimate");
            object uRepeat = doAccept(new[] { uAttr, ev(500L, 2L, 902, Other, 20f, (byte)1, false, (sbyte)0, false) });
            assert(outcome(uRepeat).Contains("OtherAttribution") && replaced(uRepeat) == null
                && unconfirmed.Get(KillTier.Minor) == 1 && unconfirmed.Score(1000).KillPoints == 10
                && creditedOf(unconfirmed) == uCredited && uQueue.Count == 1,
                "1.2.55: repeated other attribution of the same candidate never deducts another estimate twice");

            // A already estimated; B was closed by a competing non-local source.
            var competing = new KillCounterTotals(); competing.EnterLevel();
            competing.ScoreHit(1003, 2003, 20f, 0f, 20f, 900, true);
            competing.ObserveClientHit(1003, 2003, 903, 900, 20f, 20f, null, source, false);
            assert(competing.ConfirmClientDeath(1003, 2003, 903, 930, KillTier.Minor, false, out KillEvidence cTicketA),
                "1.2.55: setup for an existing estimate beside a competing-source candidate");
            competing.ScoreHit(1004, 2004, 20f, 0f, 20f, 935, true);
            competing.ObserveClientHit(1004, 2004, 904, 935, 20f, 20f, null, source, false);
            assert(!competing.ConfirmClientDeath(1004, 2004, 904, 960, KillTier.Minor, true, out _),
                "1.2.55: B's candidate is closed by a competing source without an estimate");
            int cCredited = creditedOf(competing);
            object cAttr = make(competing, id => id == 904 ? 1004L : id == 903 ? 1003L : 0L);
            cfg(cAttr, true, Local);
            object cVerdict = doAccept(new[] { cAttr, ev(501L, 1L, 904, Other, 20f, (byte)1, false, (sbyte)0, false) });
            assert(outcome(cVerdict).Contains("OtherAttribution") && replaced(cVerdict) == null
                && competing.Get(KillTier.Minor, out bool cEst) == 1 && cEst
                && competing.Score(1000).KillPoints == 10 && creditedOf(competing) == cCredited
                && ReferenceEquals(ticketOf(competing, 1003), cTicketA)
                && !competing.ConfirmClientDeath(1004, 2004, 904, 970, KillTier.Minor, false),
                "1.2.55: other attribution of a competing-closed candidate never revokes an unrelated estimate");

            // Two genuinely estimated lives: only the attributed one is revoked.
            var genuine = new KillCounterTotals(); genuine.EnterLevel();
            genuine.ScoreHit(1005, 2005, 20f, 0f, 20f, 900, true);
            genuine.ObserveClientHit(1005, 2005, 905, 900, 20f, 20f, null, source, false);
            assert(genuine.ConfirmClientDeath(1005, 2005, 905, 930, KillTier.Minor, false, out KillEvidence gTicketA),
                "1.2.55: setup for revoking one of two live estimates");
            genuine.ScoreHit(1006, 2006, 20f, 0f, 20f, 935, true);
            genuine.ObserveClientHit(1006, 2006, 906, 935, 20f, 20f, null, source, false);
            assert(genuine.ConfirmClientDeath(1006, 2006, 906, 960, KillTier.Minor, false, out KillEvidence gTicketB),
                "1.2.55: B has a genuinely estimated credit before other attribution");
            int gCredited = creditedOf(genuine);
            object gAttr = make(genuine, id => id == 906 ? 1006L : id == 905 ? 1005L : 0L);
            cfg(gAttr, true, Local);
            object gVerdict = doAccept(new[] { gAttr, ev(502L, 1L, 906, Other, 20f, (byte)1, false, (sbyte)0, false) });
            assert(outcome(gVerdict).Contains("OtherAttribution") && ReferenceEquals(replaced(gVerdict), gTicketB)
                && genuine.Get(KillTier.Minor, out bool gEst) == 1 && gEst
                && genuine.Score(1000).KillPoints == 10 && genuine.Score(1000).HitPoints == 40
                && creditedOf(genuine) == gCredited - 1
                && ReferenceEquals(ticketOf(genuine, 1005), gTicketA)
                && !genuine.ConfirmClientDeath(1006, 2006, 906, 970, KillTier.Minor, false),
                "1.2.55: other attribution still revokes only the genuinely estimated life and its exact kill bonus");

            // Despawned estimated receipt must still revoke in place without touching A.
            var detachedEstimate = new KillCounterTotals(); detachedEstimate.EnterLevel();
            detachedEstimate.ScoreHit(1007, 2007, 20f, 0f, 20f, 900, true);
            detachedEstimate.ObserveClientHit(1007, 2007, 907, 900, 20f, 20f, null, source, false);
            assert(detachedEstimate.ConfirmClientDeath(1007, 2007, 907, 930, KillTier.Minor, false, out KillEvidence dTicketA),
                "1.2.55: setup for despawned estimate revocation");
            detachedEstimate.ScoreHit(1008, 2008, 20f, 0f, 20f, 935, true);
            detachedEstimate.ObserveClientHit(1008, 2008, 908, 935, 20f, 20f, null, source, false);
            assert(detachedEstimate.ConfirmClientDeath(1008, 2008, 908, 960, KillTier.Minor, false, out KillEvidence dTicketB),
                "1.2.55: B's estimate is credited before despawn");
            detachedEstimate.ForgetClientLife(1008);
            int dCredited = creditedOf(detachedEstimate);
            object dAttr = make(detachedEstimate, _ => 0L); cfg(dAttr, true, Local);
            object dVerdict = doAccept(new[] { dAttr, ev(503L, 1L, 908, Other, 20f, (byte)1, false, (sbyte)0, false) });
            assert(outcome(dVerdict).Contains("OtherAttribution") && ReferenceEquals(replaced(dVerdict), dTicketB)
                && detachedEstimate.Get(KillTier.Minor, out bool dEst) == 1 && dEst
                && detachedEstimate.Score(1000).KillPoints == 10
                && creditedOf(detachedEstimate) == dCredited - 1
                && ReferenceEquals(ticketOf(detachedEstimate, 1007), dTicketA),
                "1.2.55: other attribution still revokes a despawned estimated receipt without touching another estimate");

            // An already exact-settled life must never be downgraded or revoked.
            var exactRecord = new KillCounterTotals(); exactRecord.EnterLevel();
            exactRecord.ScoreHit(1009, 2009, 20f, 0f, 20f, 900, true);
            exactRecord.ObserveClientHit(1009, 2009, 909, 900, 20f, 20f, null, source, false);
            assert(exactRecord.ConfirmClientDeath(1009, 2009, 909, 930, KillTier.Minor, false, out KillEvidence eTicketA),
                "1.2.55: setup for an existing estimate beside an exact-settled life");
            exactRecord.ScoreHit(1010, 2010, 20f, 0f, 20f, 935, true);
            exactRecord.ObserveClientHit(1010, 2010, 910, 935, 20f, 20f, null, source, false);
            var exactArgs = new object[] { KillTier.Minor, 1010L, 1000L, (ushort)910, false };
            addWithGlobal?.Invoke(exactRecord, exactArgs);
            int eCredited = creditedOf(exactRecord);
            object eAttr = make(exactRecord, id => id == 910 ? 1010L : id == 909 ? 1009L : 0L);
            cfg(eAttr, true, Local);
            object eVerdict = doAccept(new[] { eAttr, ev(504L, 1L, 910, Other, 20f, (byte)1, false, (sbyte)0, false) });
            assert(replaced(eVerdict) == null
                && exactRecord.Get(KillTier.Minor, out bool eEst) == 2 && eEst
                && exactRecord.Score(1000).KillPoints == 30
                && creditedOf(exactRecord) == eCredited
                && ReferenceEquals(ticketOf(exactRecord, 1009), eTicketA),
                "1.2.55: an exact settled life is never downgraded or revoked by another-player attribution");

            // Ring-hole audit: consumed detached receipts leave stale slots; the cache must stay <= 256.
            var ringHoles = new KillCounterTotals(); ringHoles.EnterLevel();
            for (int i = 0; i < 256; i++)
            {
                long ag = 4000 + i; ushort gid = (ushort)(1600 + i);
                var args = new object[] { KillTier.Minor, ag, 1000L + i, gid, false };
                addWithGlobal?.Invoke(ringHoles, args);
                ringHoles.ForgetClientLife(ag);
            }
            for (int i = 99; i < 110; i++)
                ringHoles.RevokeHostEstimate(0L, (ushort)(1600 + i), out _);
            for (int i = 0; i < 100; i++)
            {
                long ag = 5000 + i; ushort gid = (ushort)(1900 + i);
                var args = new object[] { KillTier.Minor, ag, 3000L + i, gid, false };
                addWithGlobal?.Invoke(ringHoles, args);
                ringHoles.ForgetClientLife(ag);
            }
            int holeCount = (detachedField.GetValue(ringHoles) as System.Collections.ICollection)?.Count ?? -1;
            assert(holeCount <= 256,
                "1.2.55: detached receipts stay bounded at 256 even when consumed entries leave holes in the ring");
        }
        // ---- 1.2.61 TOA host-confirmed bullet: preserve the locally observed card weapon ----
        assert(cardGearField != null,
            "1.2.61: HostKillVerdict exposes CardGear for non-host host-confirmed cards");
        if (cardGearField != null)
        {
            Func<KillCounterTotals, Func<ushort, long>, long, object> makeAt = (counters, keyOf, now) =>
                attrCtor.Invoke(new object[] { counters, keyOf, (Func<long>)(() => now) });
            var primary = new GearCredit(GearOrigin.Primary, "TOA 突击步枪 [TR]", 0x1234ABCDu, @"C:\icons\toa-rifle.png");
            var special = new GearCredit(GearOrigin.Special, "TOA 特种武器 [TR]", 0x00C0FFEEu, @"C:\icons\toa-special.png");
            Func<GearCredit, GearCredit, bool> sameGear = (a, b) =>
                a.Origin == b.Origin && a.Name == b.Name && a.GearChecksum == b.GearChecksum
                && a.IconKey == b.IconKey && a.IconPath == b.IconPath;

            // Observed lethal hit (health 3.96, dealt 4.01) without any local ConfirmClientDeath.
            var toa = new KillCounterTotals(); toa.EnterLevel();
            object toaAttr = makeAt(toa, id => id == 32781 ? 32781L : 0L, 1000);
            cfg(toaAttr, false, Local);
            assert(toa.ObserveClientHit(32781L, 32781L, 32781, 1000, 3.96f, 4.01f, new object(), primary),
                "1.2.61: TOA client hit on the same life (32781, health 3.96, dealt 4.01) becomes a lethal candidate");
            object toaVerdict = doAccept(new[] { toaAttr, ev(1261L, 1L, 32781, Local, 20f, (byte)1, false, (sbyte)0, true) });
            GearCredit toaGear = cardGear(toaVerdict);
            assert(outcome(toaVerdict).Contains("LocalExact") && counted(toaVerdict) && replaced(toaVerdict) == null
                && sameGear(toaGear, primary)
                && toa.Get(KillTier.Minor) == 1 && toa.Score(1000).KillPoints == 10 && toa.Score(1000).Total == 10,
                "1.2.61: non-host host-confirmed bullet keeps the observed primary weapon name/icon key, Replaced=null, and credits/score once before ConfirmClientDeath");
            bool toaLate = toa.ConfirmClientDeath(32781L, 32781L, 32781, 1100, KillTier.Minor, false);
            assert(!toaLate && toa.Get(KillTier.Minor) == 1 && toa.Score(1000).KillPoints == 10,
                "1.2.61: a late ConfirmClientDeath after the host confirmation cannot credit the same life again");

            // Special origin observed gear also survives host confirmation.
            var specialCase = new KillCounterTotals(); specialCase.EnterLevel();
            object specialAttr = makeAt(specialCase, id => id == 32782 ? 32782L : 0L, 1000);
            cfg(specialAttr, false, Local);
            specialCase.ObserveClientHit(32782L, 32782L, 32782, 1000, 3.96f, 4.01f, new object(), special);
            object specialVerdict = doAccept(new[] { specialAttr, ev(1262L, 1L, 32782, Local, 20f, (byte)1, false, (sbyte)0, true) });
            assert(outcome(specialVerdict).Contains("LocalExact") && counted(specialVerdict)
                && sameGear(cardGear(specialVerdict), special),
                "1.2.61: a locally observed Special weapon is preserved on the host-confirmed bullet card too");

            // Existing estimate upgraded in place: replaced evidence and its weapon carry, score stays single.
            var upgraded = new KillCounterTotals(); upgraded.EnterLevel();
            object upgradedAttr = makeAt(upgraded, id => id == 32783 ? 32783L : 0L, 1040);
            cfg(upgradedAttr, false, Local);
            upgraded.ObserveClientHit(32783L, 32783L, 32783, 1000, 3.96f, 4.01f, new object(), primary);
            assert(upgraded.ConfirmClientDeath(32783L, 32783L, 32783, 1030, KillTier.Minor, false, out KillEvidence upgradeTicket),
                "1.2.61: setup for upgrading an existing local estimate");
            int beforeUpgrade = upgraded.Score(1030).KillPoints;
            object upgradedVerdict = doAccept(new[] { upgradedAttr, ev(1263L, 1L, 32783, Local, 20f, (byte)1, false, (sbyte)0, true) });
            assert(outcome(upgradedVerdict).Contains("ReplacedEstimate") && counted(upgradedVerdict)
                && ReferenceEquals(replaced(upgradedVerdict), upgradeTicket)
                && sameGear(cardGear(upgradedVerdict), primary)
                && beforeUpgrade == 10 && upgraded.Score(1040).KillPoints == beforeUpgrade,
                "1.2.61: an existing estimate is upgraded with its original weapon gear and never scored twice");

            // Expired lethal anchor (>750 ms) carries no stale gear onto the authority card.
            var expired = new KillCounterTotals(); expired.EnterLevel();
            object expiredAttr = makeAt(expired, id => id == 32784 ? 32784L : 0L, 1751);
            cfg(expiredAttr, false, Local);
            expired.ObserveClientHit(32784L, 32784L, 32784, 1000, 3.96f, 4.01f, new object(), primary);
            object expiredVerdict = doAccept(new[] { expiredAttr, ev(1264L, 1L, 32784, Local, 20f, (byte)1, false, (sbyte)0, true) });
            GearCredit expiredGear = cardGear(expiredVerdict);
            assert(counted(expiredVerdict) && expiredGear.Origin == GearOrigin.Unknown
                && string.IsNullOrEmpty(expiredGear.Name) && expiredGear.GearChecksum == 0u && expiredGear.IconKey == null,
                "1.2.61: an observed weapon older than 750 ms is not reused for the host-confirmed card");

            // Other causes never cross-use the observed bullet gear. 1.2.63: a broad cause=3 kill
            // now carries only the generic Explosion fallback (no name, checksum or icon key) so the
            // card is not blank, while cause=4 stays Unknown.
            for (int ci = 0; ci < 2; ci++)
            {
                byte cause = (byte)(ci == 0 ? 3 : 4);
                var otherCause = new KillCounterTotals(); otherCause.EnterLevel();
                object causeAttr = makeAt(otherCause, id => id == 32785 ? 32785L : 0L, 1000);
                cfg(causeAttr, false, Local);
                otherCause.ObserveClientHit(32785L, 32785L, 32785, 1000, 3.96f, 4.01f, new object(), primary);
                object causeVerdict = doAccept(new[] { causeAttr, ev(1265L, 1L, 32785, Local, 20f, cause, false, (sbyte)0, true) });
                GearCredit causeGear = cardGear(causeVerdict);
                GearOrigin expectedOrigin = cause == 3 ? GearOrigin.Explosion : GearOrigin.Unknown;
                assert(counted(causeVerdict) && causeGear.Origin == expectedOrigin && string.IsNullOrEmpty(causeGear.Name)
                    && causeGear.GearChecksum == 0u && causeGear.IconKey == null,
                    "1.2.61: host cause=" + cause + " never reuses the observed bullet weapon (cause=3 carries only the generic Explosion fallback)");
            }

            // Teammate attribution never carries or credits the local observed gear.
            var mate = new KillCounterTotals(); mate.EnterLevel();
            object mateAttr = makeAt(mate, id => id == 32786 ? 32786L : 0L, 1000);
            cfg(mateAttr, false, Local);
            mate.ObserveClientHit(32786L, 32786L, 32786, 1000, 3.96f, 4.01f, new object(), primary);
            object mateVerdict = doAccept(new[] { mateAttr, ev(1266L, 1L, 32786, Other, 20f, (byte)1, false, (sbyte)0, true) });
            GearCredit mateGear = cardGear(mateVerdict);
            assert(outcome(mateVerdict).Contains("OtherAttribution") && !counted(mateVerdict)
                && mateGear.Origin == GearOrigin.Unknown && mateGear.GearChecksum == 0u
                && mate.Get(KillTier.Minor) == 0 && mate.Score(1000).KillPoints == 0,
                "1.2.61: a teammate's attribution never carries the local observed weapon or credits it");

            // Duplicate host attribution never reuses the gear or credits again.
            object duplicateVerdict = doAccept(new[] { toaAttr, ev(1261L, 2L, 32781, Local, 20f, (byte)1, false, (sbyte)0, true) });
            GearCredit duplicateGear = cardGear(duplicateVerdict);
            assert(!counted(duplicateVerdict) && duplicateGear.Origin == GearOrigin.Unknown
                && duplicateGear.GearChecksum == 0u && toa.Get(KillTier.Minor) == 1 && toa.Score(1000).KillPoints == 10,
                "1.2.61: a duplicate host attribution for the same life does not reuse gear or credit again");

            // Exact-card queueing must pass verdict.CardGear into the KillCard.
            DirectoryInfo feedRoot = SourceLayout.SourceDir();
            if (feedRoot == null) throw new InvalidOperationException("killfeed source root missing");
            string trackerSource = File.ReadAllText(Path.Combine(feedRoot.FullName, "KillTracker.cs"));
            int exactStart = trackerSource.IndexOf("private static void QueueHostExactCard", StringComparison.Ordinal);
            int exactEnd = exactStart >= 0 ? trackerSource.IndexOf("private static void QueueCard", exactStart, StringComparison.Ordinal) : -1;
            string exactBody = exactStart >= 0 && exactEnd > exactStart ? trackerSource.Substring(exactStart, exactEnd - exactStart) : string.Empty;
            assert(exactBody.Contains("verdict.CardGear"),
                "1.2.61: KillTracker.QueueHostExactCard feeds verdict.CardGear into the exact card source");
        }
        HawCoreHealthLink.Detach();
        if (failures.Count > 0)
            throw new InvalidOperationException("FAILURES(" + failures.Count + "): " + string.Join(" | ", failures));
    }

    private sealed class ThrowingHealthCore : IHawCoreHealthLink
    {
        public string Version => "test";
        public bool TryGetHostHealth(long enemyId, out HealthReading reading) => throw new InvalidOperationException("redacted");
    }

    private sealed class HostHealthCore : IHawCoreHealthLink
    {
        private readonly HealthReading _reading;
        internal HostHealthCore(HealthReading reading) { _reading = reading; }
        public string Version => "test";
        public bool TryGetHostHealth(long enemyId, out HealthReading reading) { reading = _reading; return true; }
    }
}
