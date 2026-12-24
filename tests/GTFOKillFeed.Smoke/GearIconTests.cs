using System;
using System.IO;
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
        DirectoryInfo root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, "GTFOKillFeed.csproj")) && !File.Exists(Path.Combine(root.FullName, "src", "GTFOKillFeed.csproj"))) root = root.Parent;
        if (root == null) throw new InvalidOperationException("gear icon source root missing");
        string sourceRoot = Path.Combine(root.FullName, "src", "HawChow.GTFOKillFeed");
        if (!Directory.Exists(sourceRoot)) sourceRoot = Directory.Exists(Path.Combine(root.FullName, "HawChow.GTFOKillFeed")) ? Path.Combine(root.FullName, "HawChow.GTFOKillFeed") : root.FullName;
        string tracker = File.ReadAllText(Path.Combine(sourceRoot, "KillTracker.cs"));
        int addStart = tracker.IndexOf("internal static void AddPreview", StringComparison.Ordinal);
        int addEnd = tracker.IndexOf("// The head point uses exactly the helper", addStart, StringComparison.Ordinal);
        string addPreview = addStart >= 0 && addEnd > addStart ? tracker.Substring(addStart, addEnd - addStart) : string.Empty;
        check(addPreview.Contains("CardAttribution.Preview(") && !addPreview.Contains("new GearCredit("),
            "f9 preview: preview cards must take equipped gear identity/icon from the shared attribution path, not a zero-checksum GearCredit");
        string attribution = File.ReadAllText(Path.Combine(sourceRoot, "CardAttribution.cs"));
        int previewStart = attribution.IndexOf("internal static GearCredit Preview(", StringComparison.Ordinal);
        int previewEnd = attribution.IndexOf("internal static GearCredit Capture", previewStart, StringComparison.Ordinal);
        string previewBody = previewStart >= 0 && previewEnd > previewStart ? attribution.Substring(previewStart, previewEnd - previewStart) : string.Empty;
        check(previewBody.Contains("Credit(origin, item)") && previewBody.Contains("GearIconApi.RequestIcon(range)")
            && previewBody.Contains("new GearCredit(origin, fallbackName, checksum, path)"),
            "f9 preview: preview attribution shares the combat credit/request path and keeps a labelled placeholder when no gear resolves");
        string hud = File.ReadAllText(Path.Combine(sourceRoot, "KillHud.cs"));
        int tickStart = hud.IndexOf("private void TickCardIcons", StringComparison.Ordinal);
        string tick = tickStart >= 0 ? hud.Substring(tickStart) : string.Empty;
        check(tick.Contains("GearIconPolicy.ShouldRequestGeneration(source.GearChecksum, path)")
            && tick.Contains("GearIconApi.Path(source.GearChecksum)")
            && tick.Contains("_icons.Tick(source.IconKey, path, now)")
            && !tick.Contains("IconToken"),
            "f9 preview: the card icon tick retries every queued card (including F9 previews) by gear checksum and loads its texture");
    }
}
