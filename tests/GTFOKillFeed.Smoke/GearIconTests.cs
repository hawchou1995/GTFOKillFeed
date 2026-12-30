using System;
using System.IO;
using System.Reflection;
using HawChow.GTFOKillFeed;

// TDD coverage for lethal gear attribution + weapon icon identity/loading policy.
internal static class GearIconTests
{
    internal static void Run(Action<bool, string> check)
    {
        const string iconPath = @"C:\Users\test\AppData\LocalLow\10 Chambers Collective\GTFO\GeneratedIcons\305419896.png";
        var rifle = new GearCredit(GearOrigin.Primary, "突击步枪 [TR]", 0x12345678u, iconPath);
        check(rifle.Name == "突击步枪 [TR]" && rifle.GearChecksum == 0x12345678u
            && rifle.IconKey == "gear-12345678" && rifle.IconPath == iconPath,
            "gear: known lethal equipment keeps display name, gear identity, icon key and icon path");

        var unknown = default(GearCredit);
        check(string.IsNullOrEmpty(unknown.Name) && unknown.GearChecksum == 0u
            && unknown.IconKey == null && unknown.IconPath == null,
            "gear: unknown equipment has no invented name, identity or icon");
        check(GearIconPolicy.SlotWidth(1f) > 0f && GearIconPolicy.IconSize(1f) == GearIconPolicy.IconSize(1f)
            && GearIconPolicy.IconKey(0u) == null,
            "gear: missing equipment still reserves one fixed square icon slot");

        check(GearIconPolicy.ResolvePath(0x12345678u, _ => throw new InvalidOperationException("game API unavailable")) == null,
            "gear: an icon API exception falls back to no icon without throwing");
        check(GearIconPolicy.ResolvePath(0x12345678u, _ => "   ") == null
            && GearIconPolicy.ResolvePath(0u, _ => iconPath) == null
            && GearIconPolicy.ResolvePath(0x12345678u, null) == null,
            "gear: blank path, zero identity and missing resolver safely resolve to no icon");
        check(GearIconPolicy.ResolvePath(0x12345678u, _ => " " + iconPath + " ") == iconPath,
            "gear: a valid game icon path is trimmed and kept");

        var square = GearIconPolicy.Square(10f, 20f, GearIconPolicy.IconSize(1f));
        check(square.Width == square.Height && square.Width == GearIconPolicy.IconSize(1f)
            && GearIconPolicy.IconSize(float.NaN) > 0f,
            "gear: icon box stays square at every scale (no stretch)");
        check(GearIconPolicy.MetricsWidth(220f, 70f, 1f) == 66f
            && GearIconPolicy.MetricsWidth(500f, 70f, 1f) == 70f
            && GearIconPolicy.MetricsWidth(300f, 200f, 1f) <= 90.001f,
            "layout: distance/health column is always reserved and bounded instead of hidden");
        float s1440 = 1440f / 1080f;
        check(GearIconPolicy.IconSize(1f) >= 32f && GearIconPolicy.IconSize(s1440) >= 42f
            && GearIconPolicy.RowHeight(s1440) >= GearIconPolicy.IconSize(s1440),
            "gear: lethal-gear icon is large enough to recognize and the row grows to contain it");
        float available1440 = 344f - (8f * s1440 + 46f * s1440 + 10f * s1440) - 12f * s1440;
        check(GearIconPolicy.MetricsWidth(available1440, 64f, s1440) > 0f
            && GearIconPolicy.MetricsWidth(available1440, 64f, s1440) <= available1440 * 0.30f + 0.001f,
            "layout: 1440p card keeps a non-zero distance/health column beside the primary rows");
        float card1440 = GearIconPolicy.BaseCardHeight(46f * s1440, s1440);
        float step1440 = card1440 + 5f * s1440;
        check(card1440 >= GearIconPolicy.ContentHeight(s1440) + 10f * s1440
            && step1440 > card1440 && 3f * card1440 + 2f * (step1440 - card1440) <= 1440f,
            "layout: three-card stack fits with stable spacing after the icon enlarges");
        int resolverCalls = 0;
        Func<uint, string> notYet = _ => { resolverCalls++; return null; };
        string delayed = GearIconPolicy.PathForTick(null, 0x12345678u, notYet);
        check(delayed == null && resolverCalls == 1 && GearIconPolicy.ShouldRequestGeneration(0x12345678u, delayed)
            && !GearIconPolicy.ShouldRequestGeneration(0x12345678u, iconPath)
            && !GearIconPolicy.ShouldRequestGeneration(0u, null),
            "gear: missing generated icon requests the game job and keeps its placeholder");
        Func<uint, string> nowReady = _ => iconPath;
        string resolvedLater = GearIconPolicy.PathForTick(delayed, 0x12345678u, nowReady);
        check(resolvedLater == iconPath
            && GearIconPolicy.PathForTick(resolvedLater, 0x12345678u, _ => throw new InvalidOperationException("resolver must not run")) == iconPath
            && GearIconPolicy.PathForTick(null, 0x12345678u, _ => throw new InvalidOperationException("game API unavailable")) == null,
            "gear: delayed icon generation is picked up on later ticks and failures keep the placeholder");

        var longName = GearNameText.DisplayName(new string('外', 80) + " [TR]", null, "Malatack LX [TR]");
        var longGear = new GearCredit(GearOrigin.Primary, longName, 0x12345678u, iconPath);
        check(longGear.Name.Length <= 128 && longGear.Name.EndsWith("[TR]", StringComparison.Ordinal)
            && longGear.IconKey == "gear-12345678",
            "gear: a long equipment name is truncated while its icon identity survives");

        var lethal = new GearCredit(GearOrigin.Melee, "矛", 0xAAAABBBBu, @"C:\icons\spear.png");
        var laterHeld = new GearCredit(GearOrigin.Primary, "机关枪", 0xCCCCDDDDu, @"C:\icons\mg.png");
        var card = new KillCard(KillKind.Normal, KillTier.Minor, "小白", 10f, 20f, 1f, source: lethal);
        var repainted = CardPresentation.Resolve(card, null, 100f);
        check(repainted.Source.Name == "矛" && repainted.Source.GearChecksum == 0xAAAABBBBu
            && repainted.Source.IconKey == "gear-AAAABBBB" && repainted.Source.IconPath == @"C:\icons\spear.png"
            && laterHeld.GearChecksum != repainted.Source.GearChecksum,
            "card: lethal gear identity/icon survives repaint even when a different gear is held later");

        var totals = new KillCounterTotals();
        totals.EnterLevel();
        totals.ScoreHit(1, 2, 20, 20, 8, 0, true);
        totals.ObserveClientHit(1, 2, 3, 0, 20, 8, null, lethal);
        totals.ScoreHit(1, 2, 20, 20, 8, 80, true);
        totals.ObserveClientHit(1, 2, 3, 80, 20, 8, null, lethal);
        totals.ScoreHit(1, 2, 20, 20, 8, 160, true);
        totals.ObserveClientHit(1, 2, 3, 160, 20, 8, null, lethal, true);
        check(totals.ConfirmClientDeath(1, 2, 3, 170, KillTier.Minor, false, out var ticket)
            && ticket.Source.GearChecksum == 0xAAAABBBBu && ticket.Source.IconKey == "gear-AAAABBBB"
            && ticket.Source.IconPath == @"C:\icons\spear.png",
            "client estimate: the saved lethal evidence keeps gear identity, name and icon path");

        // F9 preview cards have no lethal event, so their gear identity must come from the same
        // equipped-gear attribution path as combat cards (checksum, icon path, delayed generation).
        DirectoryInfo root = SourceLayout.SourceDir();
        if (root == null) throw new InvalidOperationException("gear icon source root missing");
        string tracker = File.ReadAllText(Path.Combine(root.FullName, "KillTracker.cs"));
        int addStart = tracker.IndexOf("internal static void AddPreview", StringComparison.Ordinal);
        int addEnd = tracker.IndexOf("// The head point uses exactly the helper", addStart, StringComparison.Ordinal);
        string addPreview = addStart >= 0 && addEnd > addStart ? tracker.Substring(addStart, addEnd - addStart) : string.Empty;
        check(addPreview.Contains("CardAttribution.Preview(") && !addPreview.Contains("new GearCredit("),
            "f9 preview: preview cards must take equipped gear identity/icon from the shared attribution path, not a zero-checksum GearCredit");
        string attribution = File.ReadAllText(Path.Combine(root.FullName, "CardAttribution.cs"));
        int previewStart = attribution.IndexOf("internal static GearCredit Preview(", StringComparison.Ordinal);
        int previewEnd = attribution.IndexOf("internal static GearCredit Capture", previewStart, StringComparison.Ordinal);
        string previewBody = previewStart >= 0 && previewEnd > previewStart ? attribution.Substring(previewStart, previewEnd - previewStart) : string.Empty;
        check(previewBody.Contains("Credit(origin, item)") && previewBody.Contains("GearIconApi.RequestIcon(range)")
            && previewBody.Contains("new GearCredit(origin, fallbackName, checksum, path)"),
            "f9 preview: preview attribution shares the combat credit/request path and keeps a labelled placeholder when no gear resolves");
        string hud = File.ReadAllText(Path.Combine(root.FullName, "KillHud.cs"));
        int tickStart = hud.IndexOf("private void TickCardIcons", StringComparison.Ordinal);
        string tick = tickStart >= 0 ? hud.Substring(tickStart) : string.Empty;
        check(tick.Contains("GearIconPolicy.ShouldRequestGeneration(source.GearChecksum, path)")
            && tick.Contains("GearIconApi.Path(source.GearChecksum)")
            && tick.Contains("_icons.Tick(source.IconKey, path, now)")
            && !tick.Contains("IconToken"),
            "f9 preview: the card icon tick retries every queued card (including F9 previews) by gear checksum and loads its texture");

        // Melee host-authoritative exact cards: the host event carries cause=Melee but no weapon identity.
        // A local melee kill must use the player's own GearMelee slot / checksum (or the hit snapshot the
        // estimate already captured), never the currently held weapon, and other players or causes must not
        // be backfilled. Old 1.2.55/1.2.56 exact-card path wrote source: default, so the card had no weapon icon.
        int exactStart = tracker.IndexOf("private static void QueueHostExactCard", StringComparison.Ordinal);
        int exactEnd = exactStart >= 0 ? tracker.IndexOf("private static void QueueCard", exactStart, StringComparison.Ordinal) : -1;
        string exactBody = exactStart >= 0 && exactEnd > exactStart ? tracker.Substring(exactStart, exactEnd - exactStart) : string.Empty;
        check(exactBody.Contains("HostKillMeleeSource.ShouldResolve(")
            && exactBody.Contains("HostKillMeleeSource.Choose(")
            && exactBody.Contains("CardAttribution.Melee(")
            && !exactBody.Contains("source: default"),
            "melee exact card: QueueHostExactCard resolves a local melee kill from the GearMelee slot instead of writing source: default");
        int hostStart = tracker.IndexOf("internal static void OnHostKill(HostKillEvent e)", StringComparison.Ordinal);
        int hostEnd = hostStart >= 0 ? tracker.IndexOf("private static void QueueHostExactCard", hostStart, StringComparison.Ordinal) : -1;
        string hostBody = hostStart >= 0 && hostEnd > hostStart ? tracker.Substring(hostStart, hostEnd - hostStart) : string.Empty;
        check(hostBody.Contains("HostKillOutcome.OtherAttribution") && hostBody.Contains("if (!verdict.Counted) return;")
            && hostBody.Contains("else QueueHostExactCard(e, verdict);"),
            "melee exact card: another player's attribution and uncounted events never reach the melee exact-card path");
        int meleeStart = attribution.IndexOf("internal static GearCredit Melee(", StringComparison.Ordinal);
        int meleeEnd = meleeStart >= 0 ? attribution.IndexOf("internal static GearCredit Capture", meleeStart, StringComparison.Ordinal) : -1;
        string meleeBody = meleeStart >= 0 && meleeEnd > meleeStart ? attribution.Substring(meleeStart, meleeEnd - meleeStart) : string.Empty;
        check(meleeBody.Contains("InventorySlot.GearMelee") && meleeBody.Contains("Credit(GearOrigin.Melee, item)")
            && !meleeBody.Contains("Active"),
            "melee exact card: CardAttribution.Melee reads only the local player's GearMelee slot and its checksum, never the held weapon");

        Type meleePolicyType = typeof(GearIconTests).Assembly.GetType("HawChow.GTFOKillFeed.HostKillMeleeSource", false);
        MethodInfo shouldResolve = meleePolicyType?.GetMethod("ShouldResolve", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
        MethodInfo chooseSource = meleePolicyType?.GetMethod("Choose", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
        check(meleePolicyType != null && shouldResolve != null && chooseSource != null,
            "melee exact card: host-authoritative melee source policy exists for the exact-card path");
        if (shouldResolve != null && chooseSource != null)
        {
            Func<byte, bool, GearOrigin, bool> resolve = (cause, local, origin) =>
                (bool)shouldResolve.Invoke(null, new object[] { cause, local, origin });
            Func<GearCredit, GearCredit, GearCredit> pick = (replacedSource, slotSource) =>
                (GearCredit)chooseSource.Invoke(null, new object[] { replacedSource, slotSource });
            var hitMelee = new GearCredit(GearOrigin.Melee, "矛", 0xAAAABBBBu, @"C:\icons\spear.png");
            var heldGun = new GearCredit(GearOrigin.Primary, "突击步枪", 0xCCCCDDDDu, @"C:\icons\rifle.png");
            var slotMelee = new GearCredit(GearOrigin.Melee, "矛", 0xAAAABBBBu, @"C:\icons\spear.png");
            check(resolve(2, true, GearOrigin.Unknown) && resolve(2, true, GearOrigin.Melee)
                && !resolve(1, true, GearOrigin.Unknown) && !resolve(3, true, GearOrigin.Unknown)
                && !resolve(2, false, GearOrigin.Unknown) && !resolve(2, true, GearOrigin.Primary),
                "melee exact card: only a local cause=Melee kill with no conflicting weapon evidence resolves the GearMelee slot");
            GearCredit keptSnapshot = pick(hitMelee, heldGun);
            GearCredit readSlot = pick(default, slotMelee);
            GearCredit unknownSource = pick(default, default);
            GearCredit gunAsMelee = pick(default, heldGun);
            check(keptSnapshot.GearChecksum == 0xAAAABBBBu && keptSnapshot.Name == "矛" && keptSnapshot.IconPath == @"C:\icons\spear.png"
                && readSlot.GearChecksum == 0xAAAABBBBu && readSlot.Name == "矛" && readSlot.IconKey == "gear-AAAABBBB"
                && unknownSource.Origin == GearOrigin.Unknown && unknownSource.IconKey == null
                && gunAsMelee.Origin == GearOrigin.Unknown && gunAsMelee.GearChecksum == 0u,
                "melee exact card: a captured hit snapshot wins, a missing GearMelee read stays Unknown, and the held gun can never stand in for melee");
            var categoryOnly = new GearCredit(GearOrigin.Melee);
            var styledNoKey = new GearCredit(GearOrigin.Melee, "矛 <color=#FF4005>[TR]</color>");
            var slotStyledMelee = new GearCredit(GearOrigin.Melee, "矛 <color=#00A555>[TR]</color>", 0xAAAABBBBu, @"C:\icons\spear.png");
            var otherMelee = new GearCredit(GearOrigin.Melee, "锤", 0xBBBBCCCCu, @"C:\icons\hammer.png");
            var replacedGun = new GearCredit(GearOrigin.Primary, "突击步枪", 0xCCCCDDDDu, @"C:\icons\rifle.png");
            GearCredit filledCategory = pick(categoryOnly, slotMelee);
            GearCredit filledStyled = pick(styledNoKey, slotStyledMelee);
            GearCredit keptKeyed = pick(hitMelee, otherMelee);
            GearCredit blockedDifferent = pick(styledNoKey, otherMelee);
            GearCredit blockedGun = pick(categoryOnly, heldGun);
            GearCredit preservedWrongType = pick(replacedGun, slotMelee);
            check(filledCategory.GearChecksum == 0xAAAABBBBu && filledCategory.IconKey == "gear-AAAABBBB" && filledCategory.Name == "矛"
                && filledStyled.GearChecksum == 0xAAAABBBBu && filledStyled.IconKey == "gear-AAAABBBB"
                && filledStyled.Name == "矛 [TR]" && filledStyled.StyledName != null
                && filledStyled.StyledName.Runs.Length == 2 && filledStyled.StyledName.Runs[1].Rgba == 0xFF4005FFu
                && keptKeyed.GearChecksum == 0xAAAABBBBu && keptKeyed.Name == "矛" && keptKeyed.IconPath == @"C:\icons\spear.png"
                && blockedDifferent.Name == "矛 [TR]" && blockedDifferent.GearChecksum == 0u && blockedDifferent.IconKey == null
                && blockedGun.Origin == GearOrigin.Melee && blockedGun.IconKey == null
                && preservedWrongType.Origin == GearOrigin.Primary && preservedWrongType.GearChecksum == 0xCCCCDDDDu
                && preservedWrongType.Name == "突击步枪",
                "melee exact card: a category-only or same-name keyless snapshot is completed from the reliable GearMelee slot, preserving its name/style, while a keyed identity or different/wrong-type/held weapon is never overwritten");
        }
        MethodInfo preferChecksum = meleePolicyType?.GetMethod("PreferChecksum", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
        check(preferChecksum != null,
            "melee exact card: same-backpack GearIDRange checksum preference exists for the melee slot");
        if (preferChecksum != null)
        {
            Func<uint, uint, uint> prefer = (itemChecksum, rangeChecksum) =>
                (uint)preferChecksum.Invoke(null, new object[] { itemChecksum, rangeChecksum });
            check(prefer(0x1111u, 0x2222u) == 0x1111u && prefer(0u, 0x2222u) == 0x2222u
                && prefer(0x1111u, 0u) == 0x1111u && prefer(0u, 0u) == 0u,
                "melee exact card: item checksum wins when readable, zero item checksum falls back to the same backpack range checksum");
        }
        check(meleeBody.Contains("GearIconApi.Checksum(item)") && meleeBody.Contains("bp?.GearIDRange")
            && meleeBody.Contains("GearIconApi.Checksum(range)") && meleeBody.Contains("HostKillMeleeSource.PreferChecksum(")
            && meleeBody.Contains("GearIconApi.RequestIcon(range)")
            && !meleeBody.Contains("if (item != null) return Credit(GearOrigin.Melee, item);"),
            "melee exact card: CardAttribution.Melee keeps the item name/style but falls back to the same backpack GearIDRange checksum when the item checksum is zero");

        var meleeEvidence = new KillEvidence(new GearCredit(GearOrigin.Melee, "矛", 0xAAAABBBBu, @"C:\icons\spear.png"), false);
        var meleeQueue = new KillCardQueue();
        bool meleeEstQueued = meleeQueue.Enqueue(new KillCard(KillKind.Normal, KillTier.Minor, "小白", 10f, 20f, 1f,
            source: meleeEvidence.Source, estimated: true, ticket: meleeEvidence), 1f, 2.6f, 0.45f, 6);
        var meleeExact = new GearCredit(GearOrigin.Melee, "矛", 0xAAAABBBBu, @"C:\icons\spear.png");
        bool meleeExactQueued = meleeQueue.Enqueue(new KillCard(KillKind.Normal, KillTier.Minor, "小白", 10f, 20f, 2f,
            source: meleeExact, ticket: meleeEvidence, authorityCard: true), 2f, 2.6f, 0.45f, 6);
        VisibleKillCard[] meleeReplaced = meleeQueue.Snapshot(2f, 2.6f, 0.45f, 6);
        check(meleeEstQueued && meleeExactQueued && meleeReplaced.Length == 1 && !meleeReplaced[0].Card.Estimated
            && meleeReplaced[0].Card.CreatedAt == 1f
            && meleeReplaced[0].Card.Source.Origin == GearOrigin.Melee
            && meleeReplaced[0].Card.Source.Name == "矛"
            && meleeReplaced[0].Card.Source.GearChecksum == 0xAAAABBBBu
            && meleeReplaced[0].Card.Source.IconKey == "gear-AAAABBBB"
            && meleeReplaced[0].Card.Source.IconPath == @"C:\icons\spear.png",
            "melee exact card: in-place estimate replacement keeps the determined melee gear name/checksum/icon and original time");

        var unknownEvidence = new KillEvidence(new GearCredit(GearOrigin.Melee, "矛", 0xAAAABBBBu, @"C:\icons\spear.png"), false);
        var unknownQueue = new KillCardQueue();
        unknownQueue.Enqueue(new KillCard(KillKind.Normal, KillTier.Minor, "小白", 10f, 20f, 1f,
            source: unknownEvidence.Source, estimated: true, ticket: unknownEvidence), 1f, 2.6f, 0.45f, 6);
        unknownQueue.Enqueue(new KillCard(KillKind.Normal, KillTier.Minor, "小白", 10f, 20f, 2f,
            ticket: unknownEvidence, authorityCard: true), 2f, 2.6f, 0.45f, 6);
        check(unknownQueue.Snapshot(2f, 2.6f, 0.45f, 6)[0].Card.Source.Origin == GearOrigin.Unknown,
            "melee exact card: an authority card with no proven source still stays Unknown instead of copying an estimate weapon");
    }
}
