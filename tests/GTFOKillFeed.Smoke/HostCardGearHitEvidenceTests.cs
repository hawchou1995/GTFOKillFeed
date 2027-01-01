using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using HawChow.GTFOKillFeed;

// 1.2.62: a host-confirmed exact card keeps the weapon identity this client actually observed
// on that life's own local hit, even when this client's damage accounting never crossed its own
// lethal threshold (host-authoritative health / damage prediction drift). The weapon is the one
// captured at the hit; the currently held weapon is never consulted. Mine gear survives the
// host's explosion cause (3), and every unrelated cause/player/life keeps Unknown.
internal static class HostCardGearHitEvidenceTests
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

        var primary = new GearCredit(GearOrigin.Primary, "短管霰弹枪", 0x4BE12D00u, @"C:\icons\shorty.png");
        var special = new GearCredit(GearOrigin.Special, "收束器霰弹枪", 0xB4783CC3u, @"C:\icons\choke.png");
        var mine = new GearCredit(GearOrigin.Mine, "爆破地雷", 0xABCD1234u, @"C:\icons\mine.png");
        var sentry = new GearCredit(GearOrigin.Sentry, "自动炮台", 0x00C0FFEEu, @"C:\icons\sentry.png");

        // 1.2.62 call-order regression helpers: the production PublishClientHit order is
        // NeedsSource captured source -> NeedsHitGear precheck/capture/reuse -> ObserveClientHit with the
        // resolved gear. CaptureFor is the only thing stubbed (the game/interop read).
        GearCredit CaptureFor(GearOrigin origin, uint checksum, bool ok)
        {
            if (!ok) return default;
            if (origin == GearOrigin.Primary && checksum == 0x4BE12D00u) return primary;
            if (origin == GearOrigin.Special && checksum == 0xB4783CC3u) return special;
            if (origin == GearOrigin.Mine && checksum == 0xABCD1234u) return mine;
            if (origin == GearOrigin.Sentry && checksum == 0x00C0FFEEu) return sentry;
            return default;
        }
        bool PublishHit(KillCounterTotals c, long agent, long damage, ushort gid, long now, float health, float dealt,
            object volley, GearOrigin origin, uint checksum, bool category, bool captureOk)
        {
            GearCredit gear = default;
            if (c.NeedsSource(agent, damage, gid, now, health, dealt, volley))
                gear = CaptureFor(origin, checksum, captureOk);
            if (gear.Origin == GearOrigin.Unknown)
            {
                if (c.NeedsHitGear(agent, damage, gid, now, origin, checksum, category))
                {
                    gear = CaptureFor(origin, checksum, captureOk);
                    if (gear.Origin == GearOrigin.Unknown)
                        c.DropMismatchedHitGear(agent, damage, gid, origin, checksum);
                }
                else if (!c.TryReuseHitGear(agent, damage, gid, now, origin, checksum, out gear))
                    gear = default;
            }
            bool unproven = gear.Origin == GearOrigin.Unknown && gear.GearChecksum == 0u;
            return c.ObserveClientHit(agent, damage, gid, now, health, dealt, volley, gear, false, unproven);
        }
        HostKillAttribution Attr(KillCounterTotals counters, long now, params (ushort Id, long Key)[] map)
            => new HostKillAttribution(counters, id =>
            {
                for (int i = 0; i < map.Length; i++) if (map[i].Id == id) return map[i].Key;
                return 0L;
            }, () => now);
        HostKillEvent Ev(long seq, ushort gid, ulong killer, byte cause, float maxHealth = 30f, bool remote = true)
            => new HostKillEvent(1262L, seq, gid, killer, maxHealth, cause, false, (sbyte)0, remote);

        // ---- 1. non-lethal local hit keeps its weapon on the host-confirmed bullet card -------
        var nonLethal = new KillCounterTotals(); nonLethal.EnterLevel();
        var a1 = Attr(nonLethal, 1000, (32781, 32781));
        a1.Configure(false, Local);
        bool crossed = nonLethal.ObserveClientHit(32781L, 32781L, 32781, 1000, 30f, 8f, new object(), primary, false);
        HostKillVerdict v1 = a1.Accept(Ev(1, 32781, Local, 1));
        assert(!crossed && v1.Counted && v1.CardGear.Origin == GearOrigin.Primary
            && v1.CardGear.GearChecksum == 0x4BE12D00u && v1.CardGear.IconKey == "gear-4BE12D00"
            && v1.CardGear.IconPath == primary.IconPath && v1.CardGear.Name == "短管霰弹枪",
            "1.2.62: a local hit that never crossed this client's lethal threshold still supplies the host-confirmed bullet card's weapon (name, checksum, icon key/path)");

        // ---- 2. lethal local hit inside the window still wins (1.2.61 behaviour kept) ---------
        var lethal = new KillCounterTotals(); lethal.EnterLevel();
        var a2 = Attr(lethal, 1000, (32782, 32782));
        a2.Configure(false, Local);
        bool lethalCrossed = lethal.ObserveClientHit(32782L, 32782L, 32782, 1000, 20f, 20f, null, special, false);
        HostKillVerdict v2 = a2.Accept(Ev(1, 32782, Local, 1));
        assert(lethalCrossed && v2.Counted && v2.CardGear.Origin == GearOrigin.Special
            && v2.CardGear.GearChecksum == 0xB4783CC3u && v2.CardGear.IconKey == "gear-B4783CC3",
            "1.2.62: a lethal local hit inside the 750 ms window still supplies its own weapon to the host-confirmed bullet card");

        // ---- 3. lethal hit with no captured gear falls back to this life's local hit gear ----
        var missingAtLethal = new KillCounterTotals(); missingAtLethal.EnterLevel();
        var a3 = Attr(missingAtLethal, 1060, (32783, 32783));
        a3.Configure(false, Local);
        missingAtLethal.ObserveClientHit(32783L, 32783L, 32783, 1000, 30f, 8f, null, special, false);
        bool lethal3 = missingAtLethal.ObserveClientHit(32783L, 32783L, 32783, 1050, 30f, 22f, null, default(GearCredit), false);
        HostKillVerdict v3 = a3.Accept(Ev(1, 32783, Local, 1));
        assert(lethal3 && v3.Counted && v3.CardGear.Origin == GearOrigin.Special
            && v3.CardGear.IconKey == "gear-B4783CC3" && v3.CardGear.IconPath == special.IconPath,
            "1.2.62: when the lethal hit itself carried no captured gear, the same life's earlier local hit weapon fills the host-confirmed card");

        // ---- 4. stale local hit gear is never reused ------------------------------------------
        var stale = new KillCounterTotals(); stale.EnterLevel();
        var a4 = Attr(stale, 1751, (32784, 32784));
        a4.Configure(false, Local);
        stale.ObserveClientHit(32784L, 32784L, 32784, 1000, 30f, 8f, null, primary, false);
        HostKillVerdict v4 = a4.Accept(Ev(1, 32784, Local, 1));
        assert(v4.Counted && v4.CardGear.Origin == GearOrigin.Unknown && string.IsNullOrEmpty(v4.CardGear.Name)
            && v4.CardGear.GearChecksum == 0u && v4.CardGear.IconKey == null,
            "1.2.62: a local hit older than the 750 ms window never supplies stale gear to the host-confirmed card");

        // ---- 5. another life / another player / duplicate / cause mismatch never borrow gear --
        var otherLife = new KillCounterTotals(); otherLife.EnterLevel();
        var a5 = Attr(otherLife, 1000, (32785, 32785));
        a5.Configure(false, Local);
        otherLife.ObserveClientHit(32785L, 32785L, 32785, 1000, 30f, 8f, null, primary, false);
        HostKillVerdict v5 = a5.Accept(Ev(1, 32786, Local, 1));
        assert(v5.Counted && v5.CardGear.Origin == GearOrigin.Unknown && v5.CardGear.IconKey == null,
            "1.2.62: another life's local hit gear is never used for a host-confirmed card");

        var otherPlayer = new KillCounterTotals(); otherPlayer.EnterLevel();
        var a6 = Attr(otherPlayer, 1000, (32787, 32787));
        a6.Configure(false, Local);
        otherPlayer.ObserveClientHit(32787L, 32787L, 32787, 1000, 30f, 8f, null, primary, false);
        HostKillVerdict v6 = a6.Accept(Ev(1, 32787, Other, 1));
        assert(v6.Outcome == HostKillOutcome.OtherAttribution && !v6.Counted
            && v6.CardGear.Origin == GearOrigin.Unknown && v6.CardGear.GearChecksum == 0u,
            "1.2.62: another player's attribution never carries this client's local hit gear");

        var duplicate = new KillCounterTotals(); duplicate.EnterLevel();
        var a7 = Attr(duplicate, 1000, (32788, 32788));
        a7.Configure(false, Local);
        duplicate.ObserveClientHit(32788L, 32788L, 32788, 1000, 30f, 8f, null, primary, false);
        HostKillVerdict v7a = a7.Accept(Ev(1, 32788, Local, 1));
        HostKillVerdict v7b = a7.Accept(Ev(2, 32788, Local, 1));
        assert(v7a.Counted && v7a.CardGear.Origin == GearOrigin.Primary && !v7b.Counted
            && v7b.CardGear.Origin == GearOrigin.Unknown && v7b.CardGear.IconKey == null,
            "1.2.62: a duplicate host attribution for the same life never reuses the local hit gear");

        var meleeCause = new KillCounterTotals(); meleeCause.EnterLevel();
        var a8 = Attr(meleeCause, 1000, (32789, 32789));
        a8.Configure(false, Local);
        meleeCause.ObserveClientHit(32789L, 32789L, 32789, 1000, 30f, 8f, null, primary, false);
        HostKillVerdict v8 = a8.Accept(Ev(1, 32789, Local, 2));
        assert(v8.Counted && v8.CardGear.Origin == GearOrigin.Unknown && v8.CardGear.IconKey == null,
            "1.2.62: a host melee cause never borrows the local bullet hit gear");

        // ---- 6. mine gear survives the host explosion cause (3), unrelated causes stay Unknown -
        var mineCase = new KillCounterTotals(); mineCase.EnterLevel();
        var a9 = Attr(mineCase, 1000, (32790, 32790));
        a9.Configure(false, Local);
        mineCase.ObserveClientHit(32790L, 32790L, 32790, 1000, 20f, 20f, null, mine, false);
        HostKillVerdict v9 = a9.Accept(Ev(1, 32790, Local, 3));
        assert(v9.Counted && v9.CardGear.Origin == GearOrigin.Mine && v9.CardGear.GearChecksum == 0xABCD1234u
            && v9.CardGear.IconKey == "gear-ABCD1234" && v9.CardGear.IconPath == mine.IconPath,
            "1.2.62: a host-confirmed explosion (cause=3) keeps the local mine's gear identity and icon");

        var mineAsBullet = new KillCounterTotals(); mineAsBullet.EnterLevel();
        var a10 = Attr(mineAsBullet, 1000, (32791, 32791));
        a10.Configure(false, Local);
        mineAsBullet.ObserveClientHit(32791L, 32791L, 32791, 1000, 20f, 20f, null, mine, false);
        HostKillVerdict v10 = a10.Accept(Ev(1, 32791, Local, 1));
        assert(v10.Counted && v10.CardGear.Origin == GearOrigin.Unknown && v10.CardGear.IconKey == null,
            "1.2.62: a mine's gear is never shown for a host bullet cause (1)");

        var primaryAsExplosion = new KillCounterTotals(); primaryAsExplosion.EnterLevel();
        var a11 = Attr(primaryAsExplosion, 1000, (32792, 32792));
        a11.Configure(false, Local);
        primaryAsExplosion.ObserveClientHit(32792L, 32792L, 32792, 1000, 20f, 20f, null, primary, false);
        HostKillVerdict v11 = a11.Accept(Ev(1, 32792, Local, 3));
        assert(v11.Counted && v11.CardGear.Origin == GearOrigin.Explosion && v11.CardGear.IconKey == null
            && v11.CardGear.GearChecksum == 0u && string.IsNullOrEmpty(v11.CardGear.Name),
            "1.2.62: a gun's gear is never shown for a host explosion cause (3); 1.2.63 carries only the keyless generic Explosion fallback");

        var sentryCase = new KillCounterTotals(); sentryCase.EnterLevel();
        var a12 = Attr(sentryCase, 1000, (32793, 32793));
        a12.Configure(false, Local);
        sentryCase.ObserveClientHit(32793L, 32793L, 32793, 1000, 20f, 20f, null, sentry, false);
        HostKillVerdict v12 = a12.Accept(Ev(1, 32793, Local, 6));
        HostKillVerdict v12b = a12.Accept(Ev(2, 32793, Local, 3));
        assert(v12.Counted && v12.CardGear.Origin == GearOrigin.Sentry && v12.CardGear.IconKey == "gear-00C0FFEE"
            && !v12b.Counted && v12b.CardGear.Origin == GearOrigin.Unknown,
            "1.2.62: sentry gear stays on the sentry cause (6) and is never shown for an explosion cause");

        // ---- 7. replaced estimate and detached receipt keep this life's local hit gear ---------
        var replacedCase = new KillCounterTotals(); replacedCase.EnterLevel();
        var a13 = Attr(replacedCase, 1100, (32794, 32794));
        a13.Configure(false, Local);
        replacedCase.ObserveClientHit(32794L, 32794L, 32794, 1000, 30f, 8f, null, primary, false);
        replacedCase.ObserveClientHit(32794L, 32794L, 32794, 1050, 30f, 22f, null, default(GearCredit), false);
        bool estimated13 = replacedCase.ConfirmClientDeath(32794L, 32794L, 32794, 1060, KillTier.Minor, false, out KillEvidence ticket13);
        HostKillVerdict v13 = a13.Accept(Ev(1, 32794, Local, 1));
        assert(estimated13 && ReferenceEquals(v13.Replaced, ticket13) && v13.Counted
            && v13.CardGear.Origin == GearOrigin.Primary && v13.CardGear.IconKey == "gear-4BE12D00"
            && v13.CardGear.IconPath == primary.IconPath,
            "1.2.62: upgrading an estimate whose ticket carried no gear uses this life's local hit gear and keeps the replacement identity");

        var detachedCase = new KillCounterTotals(); detachedCase.EnterLevel();
        var a14 = Attr(detachedCase, 1100, (32795, 32795));
        a14.Configure(false, Local);
        detachedCase.ObserveClientHit(32795L, 32795L, 32795, 1000, 30f, 8f, null, primary, false);
        detachedCase.ObserveClientHit(32795L, 32795L, 32795, 1050, 30f, 22f, null, default(GearCredit), false);
        detachedCase.ConfirmClientDeath(32795L, 32795L, 32795, 1060, KillTier.Minor, false, out _);
        detachedCase.ForgetClientLife(32795L);
        HostKillVerdict v14 = a14.Accept(Ev(1, 32795, Local, 1));
        assert(v14.Outcome == HostKillOutcome.ReplacedEstimate && v14.Counted
            && v14.CardGear.Origin == GearOrigin.Primary && v14.CardGear.IconKey == "gear-4BE12D00",
            "1.2.62: a despawned estimate receipt keeps this life's local hit gear for the late host confirmation");

        // ---- 8. bounded capture precheck: no per-pellet re-capture -----------------------------
        MethodInfo needsHitGear = typeof(KillCounterTotals).GetMethod("NeedsHitGear",
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null,
            new[] { typeof(long), typeof(long), typeof(ushort), typeof(long), typeof(GearOrigin), typeof(uint), typeof(bool) }, null);
        assert(needsHitGear != null,
            "1.2.62: KillCounterTotals exposes a bounded precheck for non-lethal local-hit gear capture");
        if (needsHitGear != null)
        {
            Func<KillCounterTotals, long, long, ushort, long, GearOrigin, uint, bool, bool> needs =
                (c, agent, damage, gid, now, origin, checksum, category) =>
                    (bool)needsHitGear.Invoke(c, new object[] { agent, damage, gid, now, origin, checksum, category });
            var pre = new KillCounterTotals(); pre.EnterLevel();
            assert(!needs(pre, 500, 600, 700, 1000, GearOrigin.Unknown, 0u, false),
                "1.2.62: no fire context and no gear category never schedules a capture");
            assert(needs(pre, 500, 600, 700, 1000, GearOrigin.Primary, 0x4BE12D00u, false),
                "1.2.62: the first local hit of a new life schedules one gear capture");
            pre.ObserveClientHit(500, 600, 700, 1000, 30f, 8f, null, primary, false);
            assert(!needs(pre, 500, 600, 700, 1010, GearOrigin.Primary, 0x4BE12D00u, false)
                && !needs(pre, 500, 600, 700, 1020, GearOrigin.Primary, 0x4BE12D00u, false),
                "1.2.62: repeated pellets of the same weapon on the same life never capture again");
            assert(needs(pre, 500, 600, 700, 1030, GearOrigin.Special, 0xB4783CC3u, false),
                "1.2.62: a different weapon context on the same life refreshes the captured gear");
            assert(needs(pre, 500, 600, 700, 1800, GearOrigin.Primary, 0x4BE12D00u, false),
                "1.2.62: local hit gear older than the window is refreshed by the next local hit");
            assert(needs(pre, 500, 600, 700, 1040, GearOrigin.Unknown, 0u, true),
                "1.2.62: a known gear category without a fire context still schedules the category capture");
            var closed = new KillCounterTotals(); closed.EnterLevel();
            closed.ObserveClientHit(501, 601, 701, 1000, 20f, 20f, null, primary, false);
            closed.ConfirmClientDeath(501, 601, 701, 1010, KillTier.Minor, false, out _);
            assert(!needs(closed, 501, 601, 701, 1020, GearOrigin.Primary, 0x4BE12D00u, false),
                "1.2.62: a closed life never schedules another gear capture");
            assert(needs(pre, 502, 602, 702, 1000, GearOrigin.Primary, 0x4BE12D00u, false),
                "1.2.62: a new life schedules its own capture even when another life already holds gear");
        }

        // ---- 9. production path: real gear texture vs placeholder, recovery, no duplicate IO ---
        var chain = new KillCounterTotals(); chain.EnterLevel();
        var a15 = Attr(chain, 1000, (32801, 32801));
        a15.Configure(false, Local);
        chain.ObserveClientHit(32801L, 32801L, 32801, 1000, 30f, 8f, null, primary, false);
        HostKillVerdict v15 = a15.Accept(Ev(1, 32801, Local, 1));
        var queue = new KillCardQueue();
        bool queued15 = queue.Enqueue(new KillCard(KillKind.Normal, KillTier.Minor, "黑刺", 10f, 30f, 1f,
            source: v15.CardGear, estimated: false, authorityCard: true), 1f, 2.6f, 0.45f, 6);
        KillCard shown = queue.Snapshot(1f, 2.6f, 0.45f, 6)[0].Card;
        assert(queued15 && shown.Source.IconKey == "gear-4BE12D00" && shown.Source.IconPath == primary.IconPath,
            "1.2.62: the host-confirmed card queued from local hit evidence carries a real gear icon key and path");

        var io = new IconPipelineTests.FakeIo();
        var sink = new IconPipelineTests.FakeSink();
        var pipeline = new IconPipeline(io, sink, new IconPipelineTests.InlineRunner(), _ => { });
        io.Put(shown.Source.IconPath, new DateTime(2026, 2, 3, 4, 5, 6, DateTimeKind.Utc), new byte[] { 1, 2, 3, 4 });
        pipeline.Tick(shown.Source.IconKey, shown.Source.IconPath, 0f);
        pipeline.Tick(shown.Source.IconKey, shown.Source.IconPath, 0f);
        object texture = pipeline.Texture(shown.Source.IconKey);
        assert(texture != null && sink.Created == 1 && sink.Live == 1 && io.Reads == 1
            && pipeline.LoadedPath(shown.Source.IconKey) == shown.Source.IconPath,
            "1.2.62: the card's gear icon resolves to a real texture through the production IconPipeline, never the placeholder square");
        int probesAfterLoad = io.Probes;
        pipeline.Tick(shown.Source.IconKey, shown.Source.IconPath, 0.10f);
        pipeline.Tick(shown.Source.IconKey, shown.Source.IconPath, 0.20f);
        assert(io.Probes == probesAfterLoad && io.Reads == 1 && sink.Created == 1,
            "1.2.62: repeated HUD ticks of the same gear icon inside the probe window cost no extra probe, read or texture");

        var unknownQueue = new KillCardQueue();
        unknownQueue.Enqueue(new KillCard(KillKind.Normal, KillTier.Minor, "黑刺", 10f, 30f, 1f,
            source: default(GearCredit), estimated: false, authorityCard: true), 1f, 2.6f, 0.45f, 6);
        KillCard placeholderCard = unknownQueue.Snapshot(1f, 2.6f, 0.45f, 6)[0].Card;
        assert(string.IsNullOrEmpty(placeholderCard.Source.IconKey)
            && ReferenceEquals(pipeline.Texture("gear-4BE12D00"), texture),
            "1.2.62: an Unknown gear card keeps the placeholder slot (no icon key) and never borrows another card's texture");

        var recoverIo = new IconPipelineTests.FakeIo();
        var recoverSink = new IconPipelineTests.FakeSink();
        var recover = new IconPipeline(recoverIo, recoverSink, new IconPipelineTests.InlineRunner(), _ => { });
        float clock = 0f;
        for (int i = 0; i < 12; i++)
        {
            recover.Tick(shown.Source.IconKey, shown.Source.IconPath, clock);
            clock += 0.5f;
        }
        bool placeholderWhileMissing = recover.Texture(shown.Source.IconKey) == null && recoverSink.Created == 0;
        recoverIo.Put(shown.Source.IconPath, new DateTime(2026, 2, 3, 4, 5, 6, DateTimeKind.Utc), new byte[] { 5, 6, 7, 8 });
        for (int i = 0; i < 40 && recover.Texture(shown.Source.IconKey) == null; i++)
        {
            recover.Tick(shown.Source.IconKey, shown.Source.IconPath, clock);
            recover.Tick(shown.Source.IconKey, shown.Source.IconPath, clock);
            clock += 0.5f;
        }
        assert(placeholderWhileMissing && recover.Texture(shown.Source.IconKey) != null
            && recoverSink.Created == 1 && recover.FailureCount(shown.Source.IconKey) == 0,
            "1.2.62: a gear icon generated after the first probes recovers from the placeholder to one real texture without duplicates");

        // ---- 10. production wiring: KillTracker captures non-lethal local hit gear -------------
        DirectoryInfo sourceDir = SourceLayout.SourceDir();
        assert(sourceDir != null, "1.2.62: production source directory is available for wiring assertions");
        if (sourceDir != null)
        {
            string tracker = File.ReadAllText(Path.Combine(sourceDir.FullName, "KillTracker.cs"));
            int publishStart = tracker.IndexOf("private static void PublishClientHit", StringComparison.Ordinal);
            int publishEnd = publishStart >= 0 ? tracker.IndexOf("// 1.2.38: a death callback fired", publishStart, StringComparison.Ordinal) : -1;
            string publish = publishStart >= 0 && publishEnd > publishStart ? tracker.Substring(publishStart, publishEnd - publishStart) : string.Empty;
            assert(publish.Contains("Counters.NeedsHitGear(") && publish.Contains("CardAttribution.Active.Origin")
                && publish.Contains("CardAttribution.Active.Checksum") && publish.Contains("Counters.NeedsSource("),
                "1.2.62: PublishClientHit captures the gear of a non-lethal local hit through the bounded NeedsHitGear precheck next to the existing lethal NeedsSource check");
            assert(publish.Contains("Counters.TryReuseHitGear(") && publish.Contains("Counters.DropMismatchedHitGear(")
                && tracker.Contains("Counters.RecordHitGear(") && tracker.Contains("KillCounterPolicy.ProcessedGearOnly("),
                "1.2.62: production hit wiring reuses same-gun cached gear, drops disproved gear and records processed-hit gear only");
            int hostStart = tracker.IndexOf("internal static void OnHostKill", StringComparison.Ordinal);
            int hostEnd = hostStart >= 0 ? tracker.IndexOf("private static void QueueHostExactCard", hostStart, StringComparison.Ordinal) : -1;
            string host = hostStart >= 0 && hostEnd > hostStart ? tracker.Substring(hostStart, hostEnd - hostStart) : string.Empty;
            assert(host.Contains("CardGearTrace") && host.Contains("CardGearLogBudget.TryLog"),
                "1.2.62: the exact-card gear decision is traceable through one bounded, anonymous log line");
            string hostAttr = File.ReadAllText(Path.Combine(sourceDir.FullName, "HostKillAttribution.cs"));
            int causeStart = hostAttr.IndexOf("private static GearCredit HostCardGear", StringComparison.Ordinal);
            string causeBody = causeStart >= 0 ? hostAttr.Substring(causeStart, Math.Min(900, hostAttr.Length - causeStart)) : string.Empty;
            assert(causeBody.Contains("cause == 3") && causeBody.Contains("GearOrigin.Mine"),
                "1.2.62: HostCardGear accepts mine gear for the host explosion cause (3) and nothing else");
        }

        // ---- 11. actual PublishClientHit call order: same-gun cache reuse, freshness, no backfill ----------
        var reuse = new KillCounterTotals(); reuse.EnterLevel();
        var a16 = Attr(reuse, 500, (32901, 32901));
        a16.Configure(false, Local);
        bool reuseFirst = PublishHit(reuse, 32901, 32901, 32901, 0, 50f, 5f, new object(),
            GearOrigin.Primary, 0x4BE12D00u, true, true);
        bool cheapNeedsNothing = !reuse.NeedsSource(32901, 32901, 32901, 400, 45f, 5f, new object())
            && !reuse.NeedsHitGear(32901, 32901, 32901, 400, GearOrigin.Primary, 0x4BE12D00u, true);
        bool reuseSecond = PublishHit(reuse, 32901, 32901, 32901, 400, 45f, 5f, new object(),
            GearOrigin.Primary, 0x4BE12D00u, true, true);
        bool noCarry = !reuse.NeedsSource(32901, 32901, 32901, 450, 45f, 39f, new object());
        HostKillVerdict v16 = a16.Accept(Ev(1, 32901, Local, 1));
        assert(!reuseFirst && cheapNeedsNothing && !reuseSecond && noCarry && v16.Counted
            && v16.CardGear.Origin == GearOrigin.Primary && v16.CardGear.IconKey == "gear-4BE12D00"
            && v16.CardGear.IconPath == primary.IconPath,
            "1.2.62 regression: a same-gun cheap hit reuses the cached gear through a baseline rebuild (no damage carried) so the host-confirmed bullet card keeps its weapon");

        var refresh = new KillCounterTotals(); refresh.EnterLevel();
        var a17 = Attr(refresh, 800, (32902, 32902));
        a17.Configure(false, Local);
        PublishHit(refresh, 32902, 32902, 32902, 0, 30f, 8f, null, GearOrigin.Primary, 0x4BE12D00u, true, true);
        bool refreshSecond = PublishHit(refresh, 32902, 32902, 32902, 700, 30f, 8f, null,
            GearOrigin.Primary, 0x4BE12D00u, true, true);
        HostKillVerdict v17 = a17.Accept(Ev(1, 32902, Local, 1));
        assert(!refreshSecond && v17.Counted && v17.CardGear.Origin == GearOrigin.Primary
            && v17.CardGear.IconKey == "gear-4BE12D00",
            "1.2.62 regression: every real same-gun hit refreshes the cached gear timestamp, so a host confirm after a 700 ms burst is not expired");

        var edgeIn = new KillCounterTotals(); edgeIn.EnterLevel();
        var a17b = Attr(edgeIn, 1450, (32903, 32903));
        a17b.Configure(false, Local);
        PublishHit(edgeIn, 32903, 32903, 32903, 0, 30f, 8f, null, GearOrigin.Primary, 0x4BE12D00u, true, true);
        PublishHit(edgeIn, 32903, 32903, 32903, 700, 30f, 8f, null, GearOrigin.Primary, 0x4BE12D00u, true, true);
        HostKillVerdict v17b = a17b.Accept(Ev(1, 32903, Local, 1));
        assert(v17b.Counted && v17b.CardGear.Origin == GearOrigin.Primary && v17b.CardGear.IconKey == "gear-4BE12D00",
            "1.2.62: gear freshness measured from the last same-gun hit is still valid exactly 750 ms later");

        var edgeOut = new KillCounterTotals(); edgeOut.EnterLevel();
        var a17c = Attr(edgeOut, 1451, (32904, 32904));
        a17c.Configure(false, Local);
        PublishHit(edgeOut, 32904, 32904, 32904, 0, 30f, 8f, null, GearOrigin.Primary, 0x4BE12D00u, true, true);
        PublishHit(edgeOut, 32904, 32904, 32904, 700, 30f, 8f, null, GearOrigin.Primary, 0x4BE12D00u, true, true);
        HostKillVerdict v17c = a17c.Accept(Ev(1, 32904, Local, 1));
        assert(v17c.Counted && v17c.CardGear.Origin == GearOrigin.Unknown && string.IsNullOrEmpty(v17c.CardGear.Name),
            "1.2.62: gear freshness refreshed by a same-gun hit expires after 750 ms (751 ms is Unknown)");

        var noContext = new KillCounterTotals(); noContext.EnterLevel();
        var a18 = Attr(noContext, 800, (32905, 32905));
        a18.Configure(false, Local);
        PublishHit(noContext, 32905, 32905, 32905, 0, 30f, 8f, null, GearOrigin.Primary, 0x4BE12D00u, true, true);
        PublishHit(noContext, 32905, 32905, 32905, 700, 30f, 8f, null, GearOrigin.Unknown, 0u, false, true);
        HostKillVerdict v18 = a18.Accept(Ev(1, 32905, Local, 1));
        assert(v18.Counted && v18.CardGear.Origin == GearOrigin.Unknown && string.IsNullOrEmpty(v18.CardGear.Name),
            "1.2.62 regression: a hit with no firing context never borrows the same life's cached gear nor refreshes its freshness");

        var switchFail = new KillCounterTotals(); switchFail.EnterLevel();
        var a19 = Attr(switchFail, 500, (32906, 32906));
        a19.Configure(false, Local);
        PublishHit(switchFail, 32906, 32906, 32906, 0, 50f, 5f, new object(), GearOrigin.Primary, 0x4BE12D00u, true, true);
        bool switchCrossed = PublishHit(switchFail, 32906, 32906, 32906, 400, 50f, 50f, new object(),
            GearOrigin.Special, 0xB4783CC3u, true, false);
        HostKillVerdict v19 = a19.Accept(Ev(1, 32906, Local, 1));
        assert(switchCrossed && v19.Counted && v19.CardGear.Origin == GearOrigin.Unknown
            && string.IsNullOrEmpty(v19.CardGear.Name) && v19.CardGear.GearChecksum == 0u,
            "1.2.62 regression: same life, weapon switch with an explicitly different context whose capture fails never backfills the previous gun's gear");

        var switchOk = new KillCounterTotals(); switchOk.EnterLevel();
        var a19b = Attr(switchOk, 500, (32907, 32907));
        a19b.Configure(false, Local);
        PublishHit(switchOk, 32907, 32907, 32907, 0, 50f, 5f, new object(), GearOrigin.Primary, 0x4BE12D00u, true, true);
        PublishHit(switchOk, 32907, 32907, 32907, 400, 50f, 50f, new object(), GearOrigin.Special, 0xB4783CC3u, true, true);
        HostKillVerdict v19b = a19b.Accept(Ev(1, 32907, Local, 1));
        assert(v19b.Counted && v19b.CardGear.Origin == GearOrigin.Special && v19b.CardGear.IconKey == "gear-B4783CC3",
            "1.2.62: a weapon switch with its own successful capture uses the new gun's gear, never the previous one");

        var volleyGear = new KillCounterTotals(); volleyGear.EnterLevel();
        var shot = new object();
        bool volleyFirst = volleyGear.ObserveClientHit(32910, 32910, 32910, 0, 10f, 10f, shot);
        volleyGear.ObserveClientHit(32910, 32910, 32910, 50, 10f, 5f, shot, primary, false);
        bool volleyEstimated = volleyGear.ConfirmClientDeath(32910, 32910, 32910, 60, KillTier.Minor, false, out KillEvidence volleyTicket);
        assert(volleyFirst && volleyEstimated && volleyTicket != null
            && volleyTicket.Source.Origin == GearOrigin.Primary && volleyTicket.Source.IconKey == "gear-4BE12D00"
            && volleyGear.Get(KillTier.Minor, out bool volleyEst) == 1 && volleyEst
            && volleyGear.Score(60).KillPoints == 10
            && !volleyGear.ConfirmClientDeath(32910, 32910, 32910, 70, KillTier.Minor, false),
            "1.2.62 regression: a later pellet of the same volley fills a gear-less lethal ticket without re-settling the kill");

        // ---- 12. same life: a lethal hit whose own capture is default never backfills the earlier gear ------
        var noBackfill = new KillCounterTotals(); noBackfill.EnterLevel();
        PublishHit(noBackfill, 32912, 32912, 32912, 0, 50f, 5f, new object(), GearOrigin.Primary, 0x4BE12D00u, true, true);
        bool noBackfillCrossed = PublishHit(noBackfill, 32912, 32912, 32912, 400, 50f, 50f, new object(),
            GearOrigin.Unknown, 0u, false, true);
        bool noBackfillEstimated = noBackfill.ConfirmClientDeath(32912, 32912, 32912, 420, KillTier.Minor, false, out KillEvidence noBackfillTicket);
        assert(noBackfillCrossed && noBackfillEstimated && noBackfillTicket != null
            && noBackfillTicket.Source.Origin == GearOrigin.Unknown && string.IsNullOrEmpty(noBackfillTicket.Source.Name),
            "1.2.62 regression: a lethal hit with no proven gear context never backfills the life's earlier cached weapon into its ticket");

        var noBackfillHost = new KillCounterTotals(); noBackfillHost.EnterLevel();
        var a23 = Attr(noBackfillHost, 500, (32913, 32913)); a23.Configure(false, Local);
        PublishHit(noBackfillHost, 32913, 32913, 32913, 0, 50f, 5f, new object(), GearOrigin.Primary, 0x4BE12D00u, true, true);
        PublishHit(noBackfillHost, 32913, 32913, 32913, 400, 50f, 50f, null, GearOrigin.Unknown, 0u, false, true);
        HostKillVerdict v23 = a23.Accept(Ev(1, 32913, Local, 1));
        assert(v23.Counted && v23.CardGear.Origin == GearOrigin.Unknown && string.IsNullOrEmpty(v23.CardGear.Name),
            "1.2.62 regression: a lethal hit with no proven gear context never backfills the earlier cached weapon onto the host-confirmed card");

        // ---- 13. same volley ticket upgrade refuses a conflicting source; processed settlement keeps gear only
        var volleyConflict = new KillCounterTotals(); volleyConflict.EnterLevel();
        var shotConflict = new object();
        PublishHit(volleyConflict, 32914, 32914, 32914, 0, 30f, 5f, null, GearOrigin.Primary, 0x4BE12D00u, true, true);
        PublishHit(volleyConflict, 32914, 32914, 32914, 100, 30f, 25f, shotConflict, GearOrigin.Unknown, 0u, false, true);
        PublishHit(volleyConflict, 32914, 32914, 32914, 150, 30f, 5f, shotConflict, GearOrigin.Special, 0xB4783CC3u, true, true);
        bool conflictEstimated = volleyConflict.ConfirmClientDeath(32914, 32914, 32914, 160, KillTier.Minor, false, out KillEvidence conflictTicket);
        assert(conflictEstimated && conflictTicket != null && conflictTicket.Source.Origin == GearOrigin.Unknown
            && string.IsNullOrEmpty(conflictTicket.Source.Name),
            "1.2.62 regression: a later pellet of the same volley never overwrites a gear-less ticket when this life's gear contradicts it");

        bool tableOk = true, anyGearOnly = false;
        for (int bits = 0; bits < 2048; bits++)
        {
            bool hasRoot = (bits & 1) != 0, invalidated = (bits & 2) != 0, localSource = (bits & 4) != 0;
            ulong lookup = (bits & 8) != 0 ? Local : 0UL;
            bool hasValue = (bits & 16) != 0, limbObserved = (bits & 32) != 0, processed = (bits & 64) != 0;
            bool credited = (bits & 128) != 0, seen = (bits & 256) != 0;
            float health = (bits & 512) != 0 ? 30f : 0f;
            float damage = (bits & 1024) != 0 ? 8f : 0f;
            bool expected = hasRoot && !invalidated && localSource && lookup != 0 && hasValue && limbObserved && processed
                && !credited && !seen && health > 0 && damage > 0;
            bool actual = KillCounterPolicy.ProcessedGearOnly(hasRoot, invalidated, localSource, lookup, hasValue,
                limbObserved, processed, credited, seen, health, damage);
            if (actual != expected) tableOk = false;
            if (actual) anyGearOnly = true;
        }
        assert(tableOk && anyGearOnly,
            "1.2.62: processed gear-only route accepts exactly a processed uncredited local settlement with readable health/damage/limb and never an estimate gate");

        var processedOnly = new KillCounterTotals(); processedOnly.EnterLevel();
        processedOnly.RecordHitGear(32921, 32921, 32921, 1000, primary);
        processedOnly.SnapshotTotals(out int pMinor, out _, out _, out _, out _, out _, out int pObserved,
            out int pCandidates, out int pCredited, out _);
        assert(!processedOnly.HasClientCandidate(32921)
            && !processedOnly.ConfirmClientDeath(32921, 32921, 32921, 1000, KillTier.Minor, false)
            && processedOnly.Get(KillTier.Minor) == 0 && processedOnly.Score(1000).KillPoints == 0
            && pMinor == 0 && pObserved == 0 && pCandidates == 0 && pCredited == 0,
            "1.2.62 regression: a processed local hit records only gear evidence and creates no candidate, count, kill or refusals");

        var processedHost = new KillCounterTotals(); processedHost.EnterLevel();
        var a21 = Attr(processedHost, 1010, (32922, 32922)); a21.Configure(false, Local);
        processedHost.RecordHitGear(32922, 32922, 32922, 1000, primary);
        HostKillVerdict v21 = a21.Accept(Ev(1, 32922, Local, 1));
        ScoreView processedScore = processedHost.Score(1010);
        assert(v21.Counted && v21.CardGear.Origin == GearOrigin.Primary && v21.CardGear.IconKey == "gear-4BE12D00"
            && processedHost.Get(KillTier.Minor) == 1 && processedScore.HitPoints == 0 && processedScore.KillPoints == 10,
            "1.2.62 regression: a processed local hit keeps its own gear for the host-confirmed card without changing hit score or kill settlement");

        // ---- 14. expired estimate detached receipt survives despawn and is replaced by a late host event -----
        var detachedLate = new KillCounterTotals(); detachedLate.EnterLevel();
        var a22 = Attr(detachedLate, 5000, (32931, 32931)); a22.Configure(false, Local);
        detachedLate.ObserveClientHit(32931, 32931, 32931, 1000, 20f, 20f, null, primary, false);
        bool lateEstimate = detachedLate.ConfirmClientDeath(32931, 32931, 32931, 1010, KillTier.Minor, false, out KillEvidence lateTicket);
        detachedLate.ForgetClientLife(32931);
        HostKillVerdict v22 = a22.Accept(Ev(1, 32931, Local, 1));
        assert(lateEstimate && v22.Outcome == HostKillOutcome.ReplacedEstimate && v22.Counted && ReferenceEquals(v22.Replaced, lateTicket)
            && v22.CardGear.Origin == GearOrigin.Primary && v22.CardGear.IconKey == "gear-4BE12D00",
            "1.2.62: an expired estimate's detached receipt is still replaced once by a late host confirmation and keeps this life's own gear");

        if (failures.Count > 0)
            throw new InvalidOperationException("FAILURES(" + failures.Count + "): " + string.Join(" | ", failures));
    }
}
