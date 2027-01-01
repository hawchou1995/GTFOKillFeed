using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using HawChow.GTFOKillFeed;

// 1.2.63: host-confirmed sentry (cause 6) and mine explosion (cause 3) kills on a guest had no
// local hit-gear evidence, so the exact card drew an empty gear slot. Coverage now also includes
// picked consumable mines (no GearIDRange, tool slot mismatch), one mine killing several enemies,
// generic explosions that cannot be proven to be a mine, zero/ambiguous checksums and unauthorized
// or another player's events. Reflection keeps the pre-fix build compiling and failing on behavior.
internal static class HostToolGearTests
{
    private const ulong Local = 0x1122334455667788UL;
    private const ulong Other = 0x9988776655443322UL;
    private const GearOrigin ExplosionOrigin = GearOrigin.Explosion;
    internal static void Run(Action<bool, string> check)
    {
        var failures = new List<string>();
        Action<bool, string> assert = (ok, name) =>
        {
            try { check(ok, name); }
            catch (Exception) { failures.Add(name); }
        };

        Type tool = typeof(HostKillAttribution).Assembly.GetType("HawChow.GTFOKillFeed.HostToolGear", false);
        Action resetTool = () => Invoke(tool, "Reset");
        Action<GearCredit> observeSentry = credit => Invoke(tool, "ObserveSentry", credit);
        Action<uint, GearCredit> observeMine = (category, credit) => Invoke(tool, "ObserveMine", category, credit);
        Func<long, ushort, uint, GearCredit, long, bool> tryNote = (agent, gid, category, credit, now) =>
            InvokeResult(tool, "NoteEnemyExplosion", agent, gid, category, credit, now) is bool ok && ok;
        Action<long, ushort, uint, GearCredit, long> noteExplosion = (agent, gid, category, credit, now) =>
            Invoke(tool, "NoteEnemyExplosion", agent, gid, category, credit, now);
        Func<long, ushort, long, GearCredit> takeExplosion = (agent, gid, now) =>
            ReadCredit(InvokeResult(tool, "TakeEnemyExplosion", agent, gid, now));
        Func<GearOrigin, uint, GearCredit> resolve = (origin, category) =>
            ReadCredit(InvokeResult(tool, "ResolveTool", origin, category));

        var sentry = new GearCredit(GearOrigin.Sentry, "自动炮台", 0x00C0FFEEu, @"C:\icons\sentry.png");
        var sentryB = new GearCredit(GearOrigin.Sentry, "自动炮台", 0x00C0FFEFu, @"C:\icons\sentry2.png");
        var sentryNoKey = new GearCredit(GearOrigin.Sentry, "自动炮台", 0u, null);
        var mine = new GearCredit(GearOrigin.Mine, "爆破地雷", 0xABCD1234u, @"C:\icons\mine.png");
        var mineB = new GearCredit(GearOrigin.Mine, "爆破地雷", 0xABCD1235u, @"C:\icons\mine2.png");
        var pickedMine = new GearCredit(GearOrigin.Mine, "爆破地雷", 0u, null);
        var primary = new GearCredit(GearOrigin.Primary, "短管霰弹枪", 0x4BE12D00u, @"C:\icons\shorty.png");

        HostKillAttribution Attr(KillCounterTotals counters, long now, params (ushort Id, long Key)[] map)
            => new HostKillAttribution(counters, id =>
            {
                for (int i = 0; i < map.Length; i++) if (map[i].Id == id) return map[i].Key;
                return 0L;
            }, () => now);
        HostKillEvent Ev(long seq, ushort gid, ulong killer, byte cause, float maxHealth = 30f, bool remote = true)
            => new HostKillEvent(1263L, seq, gid, killer, maxHealth, cause, false, (sbyte)0, remote);

        // ---- 1. sentry with real identity: old gun hit gear is never reused; real icon wins --------
        resetTool();
        var c1 = new KillCounterTotals(); c1.EnterLevel();
        var a1 = Attr(c1, 1000, (32781, 32781)); a1.Configure(false, Local);
        c1.ObserveClientHit(32781L, 32781L, 32781, 1000, 30f, 8f, new object(), primary, false);
        observeSentry(sentry);
        HostKillVerdict v1 = a1.Accept(Ev(1, 32781, Local, 6, 40f));
        assert(v1.Counted && v1.CardGear.Origin == GearOrigin.Sentry
            && v1.CardGear.GearChecksum == 0x00C0FFEEu && v1.CardGear.IconKey == "gear-00C0FFEE"
            && v1.CardGear.IconPath == sentry.IconPath && v1.CardGear.Name == "自动炮台"
            && c1.Get(v1.Tier) == 1,
            "1.2.63: a host-confirmed sentry kill (cause=6) with only old gun hit gear takes the real observed sentry gear icon without changing the count");

        resetTool();
        var c1b = new KillCounterTotals(); c1b.EnterLevel();
        var a1b = Attr(c1b, 1000, (32782, 32782)); a1b.Configure(false, Local);
        c1b.ObserveClientHit(32782L, 32782L, 32782, 1000, 20f, 20f, null, primary, false);
        bool est1b = c1b.ConfirmClientDeath(32782L, 32782L, 32782, 1050, KillTier.Minor, false, out _);
        observeSentry(sentry);
        HostKillVerdict v1b = a1b.Accept(Ev(1, 32782, Local, 6, 20f));
        assert(est1b && v1b.Counted && v1b.Outcome == HostKillOutcome.ReplacedEstimate
            && v1b.CardGear.Origin == GearOrigin.Sentry && v1b.CardGear.IconKey == "gear-00C0FFEE",
            "1.2.63: replacing an old-gun estimate with a host sentry kill keeps its identity and shows the sentry gear, not the old gun");

        // ---- 2. sentry without checksum / ambiguous checksum still gets a sentry silhouette --------
        resetTool();
        observeSentry(sentryNoKey);
        var c2 = new KillCounterTotals(); c2.EnterLevel();
        var a2 = Attr(c2, 1000, (32783, 32783)); a2.Configure(false, Local);
        HostKillVerdict v2 = a2.Accept(Ev(1, 32783, Local, 6));
        assert(v2.Counted && v2.CardGear.Origin == GearOrigin.Sentry && v2.CardGear.IconKey == null
            && v2.CardGear.GearChecksum == 0u && v2.CardGear.Name == "自动炮台",
            "1.2.63: a zero-checksum sentry observation fabricates no icon key yet keeps the Sentry origin for the silhouette fallback");

        resetTool();
        var c2b = new KillCounterTotals(); c2b.EnterLevel();
        var a2b = Attr(c2b, 1000, (32784, 32784)); a2b.Configure(false, Local);
        HostKillVerdict v2b = a2b.Accept(Ev(1, 32784, Local, 6));
        assert(v2b.Counted && v2b.CardGear.Origin == GearOrigin.Sentry && v2b.CardGear.IconKey == null
            && v2b.CardGear.GearChecksum == 0u,
            "1.2.63: a sentry kill with no observed gear identity still falls back to the explicit sentry silhouette instead of blank");

        resetTool();
        observeSentry(sentry); observeSentry(sentryB);
        var c2c = new KillCounterTotals(); c2c.EnterLevel();
        var a2c = Attr(c2c, 1000, (32785, 32785)); a2c.Configure(false, Local);
        HostKillVerdict v2c = a2c.Accept(Ev(1, 32785, Local, 6));
        assert(v2c.Counted && v2c.CardGear.Origin == GearOrigin.Sentry && v2c.CardGear.IconKey == null
            && v2c.CardGear.GearChecksum == 0u,
            "1.2.63: two different sentry checksums never pick one gear key but still show the sentry silhouette");

        // ---- 3. picked consumable mine (no GearIDRange, tool mismatch) with same-target evidence ---
        resetTool();
        observeSentry(sentry); // a tool checksum exists; it must never be borrowed by the mine
        observeMine(13u, pickedMine);
        bool pickedNote = tryNote(32790L, 32790, 13u, pickedMine, 1000);
        var c3 = new KillCounterTotals(); c3.EnterLevel();
        var a3 = Attr(c3, 1000, (32790, 32790)); a3.Configure(false, Local);
        HostKillVerdict v3 = a3.Accept(Ev(1, 32790, Local, 3));
        assert(pickedNote && v3.Counted && v3.CardGear.Origin == GearOrigin.Mine
            && v3.CardGear.GearChecksum == 0u && v3.CardGear.IconKey == null && v3.CardGear.Name == "爆破地雷"
            && v3.CardGear.GearChecksum != sentry.GearChecksum,
            "1.2.63: a picked consumable mine without GearIDRange gets the Mine origin and no fabricated key or borrowed sentry checksum");

        // ---- 4. real mine with checksum still uses its real gear icon -----------------------------
        resetTool();
        observeMine(13u, mine);
        noteExplosion(32791L, 32791, 13u, mine, 1000);
        var c4 = new KillCounterTotals(); c4.EnterLevel();
        var a4 = Attr(c4, 1000, (32791, 32791)); a4.Configure(false, Local);
        HostKillVerdict v4 = a4.Accept(Ev(1, 32791, Local, 3));
        ScoreView mineScore = c4.Score(1000);
        assert(v4.Counted && v4.CardGear.Origin == GearOrigin.Mine && v4.CardGear.GearChecksum == 0xABCD1234u
            && v4.CardGear.IconKey == "gear-ABCD1234" && v4.CardGear.IconPath == mine.IconPath
            && v4.CardGear.Name == "爆破地雷" && c4.Get(v4.Tier) == 1 && mineScore.HitPoints == 0,
            "1.2.63: a category-matched real mine keeps its real gear icon and does not change count or hit score");

        // ---- 5. one mine multi-kill keeps mine identity for every enemy life ----------------------
        resetTool();
        observeMine(13u, pickedMine);
        bool multiNoteA = tryNote(32792L, 32792, 13u, pickedMine, 1000);
        bool multiNoteB = tryNote(32793L, 32793, 13u, pickedMine, 1000);
        var c5 = new KillCounterTotals(); c5.EnterLevel();
        var a5 = Attr(c5, 1000, (32792, 32792), (32793, 32793)); a5.Configure(false, Local);
        HostKillVerdict v5a = a5.Accept(Ev(1, 32792, Local, 3));
        HostKillVerdict v5b = a5.Accept(Ev(2, 32793, Local, 3));
        assert(multiNoteA && multiNoteB && v5a.Counted && v5b.Counted
            && v5a.CardGear.Origin == GearOrigin.Mine && v5b.CardGear.Origin == GearOrigin.Mine
            && v5a.CardGear.IconKey == null && v5b.CardGear.IconKey == null,
            "1.2.63: one mine explosion recorded for two enemy lives keeps the Mine fallback on both kills, not only the first");

        // ---- 6. generic explosion: never claims Mine, gets the generic explosion fallback ---------
        resetTool();
        observeMine(13u, mine);
        var c6 = new KillCounterTotals(); c6.EnterLevel();
        var a6 = Attr(c6, 1000, (32794, 32794)); a6.Configure(false, Local);
        HostKillVerdict v6 = a6.Accept(Ev(1, 32794, Local, 3));
        assert(v6.Counted && v6.CardGear.Origin == ExplosionOrigin && v6.CardGear.IconKey == null
            && v6.CardGear.GearChecksum == 0u
            && !string.Equals(v6.CardGear.Name, "绊雷", StringComparison.Ordinal),
            "1.2.63: a broad cause=3 kill without same-enemy explosion proof uses the generic Explosion fallback, never the Mine origin or a mine label");

        resetTool();
        observeMine(13u, mine);
        noteExplosion(32795L, 32795, 14u, mine, 1000); // mismatched category
        var c6b = new KillCounterTotals(); c6b.EnterLevel();
        var a6b = Attr(c6b, 1000, (32795, 32795)); a6b.Configure(false, Local);
        HostKillVerdict v6b = a6b.Accept(Ev(1, 32795, Local, 3));
        assert(v6b.Counted && v6b.CardGear.Origin == ExplosionOrigin && v6b.CardGear.IconKey == null,
            "1.2.63: an explosion event whose gearCategoryId does not match the observed mine category falls back to generic Explosion");

        resetTool();
        observeMine(13u, mine);
        noteExplosion(32796L, 32796, 13u, mine, 1000);
        var c6c = new KillCounterTotals(); c6c.EnterLevel();
        var a6c = Attr(c6c, 1000, (32797, 32797)); a6c.Configure(false, Local);
        HostKillVerdict v6c = a6c.Accept(Ev(1, 32797, Local, 3));
        assert(v6c.Counted && v6c.CardGear.Origin == ExplosionOrigin,
            "1.2.63: mine explosion evidence recorded for another enemy life does not turn this kill into a mine");

        resetTool();
        observeMine(13u, mine);
        noteExplosion(32798L, 32798, 13u, mine, 1000);
        var c6d = new KillCounterTotals(); c6d.EnterLevel();
        var a6d = Attr(c6d, 1751, (32798, 32798)); a6d.Configure(false, Local);
        HostKillVerdict v6d = a6d.Accept(Ev(1, 32798, Local, 3));
        assert(v6d.Counted && v6d.CardGear.Origin == ExplosionOrigin,
            "1.2.63: expired mine explosion evidence falls back to generic Explosion, not Mine and not blank");

        resetTool();
        observeMine(13u, mine);
        observeMine(13u, mineB);
        noteExplosion(32800L, 32800, 13u, mine, 1000);
        var c6e = new KillCounterTotals(); c6e.EnterLevel();
        var a6e = Attr(c6e, 1000, (32800, 32800)); a6e.Configure(false, Local);
        HostKillVerdict v6e = a6e.Accept(Ev(1, 32800, Local, 3));
        assert(v6e.Counted && v6e.CardGear.Origin == GearOrigin.Mine && v6e.CardGear.IconKey == null
            && v6e.CardGear.GearChecksum == 0u,
            "1.2.63: two different mine checksums on one category stay proven Mine but fabricate no key and pick no specific icon");

        resetTool();
        observeMine(13u, pickedMine);
        noteExplosion(32801L, 32801, 13u, pickedMine, 1000);
        GearCredit consumed = takeExplosion(32801L, 32801, 1000);
        GearCredit second = takeExplosion(32801L, 32801, 1000);
        bool rejectedNotMine = tryNote(32802L, 32802, 13u, primary, 1000);
        assert(consumed.Origin == GearOrigin.Mine && second.Origin == GearOrigin.Unknown && !rejectedNotMine,
            "1.2.63: enemy explosion evidence is consumed once per enemy life and rejects non-mine gear");

        // ---- 7. authorization and other players never get any fallback -----------------------------
        resetTool();
        observeSentry(sentry);
        var c7 = new KillCounterTotals(); c7.EnterLevel();
        var a7 = Attr(c7, 1000, (32803, 32803)); a7.Configure(false, Local);
        HostKillVerdict otherSentry = a7.Accept(Ev(1, 32803, Other, 6));
        HostKillVerdict otherExplosion = a7.Accept(Ev(2, 32804, Other, 3));
        HostKillVerdict unauthorizedLocal = a7.Accept(Ev(3, 32805, Local, 6, 30f, remote: false));
        assert(otherSentry.Outcome == HostKillOutcome.OtherAttribution && !otherSentry.Counted
            && otherSentry.CardGear.Origin == GearOrigin.Unknown
            && otherExplosion.Outcome == HostKillOutcome.OtherAttribution && !otherExplosion.Counted
            && otherExplosion.CardGear.Origin == GearOrigin.Unknown
            && unauthorizedLocal.CardGear.Origin == GearOrigin.Unknown,
            "1.2.63: another player's sentry/explosion kill and an unauthorized local event never receive a fallback icon");

        // ---- 8. guns/melee keep their existing behavior -------------------------------------------
        resetTool();
        observeSentry(sentry);
        var c8 = new KillCounterTotals(); c8.EnterLevel();
        var a8 = Attr(c8, 1000, (32806, 32806)); a8.Configure(false, Local);
        c8.ObserveClientHit(32806L, 32806L, 32806, 1000, 30f, 8f, new object(), primary, false);
        HostKillVerdict gun = a8.Accept(Ev(1, 32806, Local, 1));
        HostKillVerdict melee = a8.Accept(Ev(2, 32807, Local, 2));
        assert(gun.Counted && gun.CardGear.Origin == GearOrigin.Primary && gun.CardGear.IconKey == "gear-4BE12D00"
            && melee.CardGear.Origin == GearOrigin.Unknown,
            "1.2.63: gun kills keep their captured weapon icon and melee cause is not turned into a tool/explosion fallback");

        // ---- 9. fallback glyph policy: explicit distinct scaled silhouettes, no fake mine label ---
        MethodInfo rectsMethod = typeof(GearIconPolicy).GetMethod("FallbackRects", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
        MethodInfo labelMethod = typeof(GearIconPolicy).GetMethod("FallbackLabel", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
        MethodInfo toneMethod = typeof(GearIconPolicy).GetMethod("GlyphTone", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
        GearIconBox[] sentryRects = rectsMethod != null ? rectsMethod.Invoke(null, new object[] { GearOrigin.Sentry }) as GearIconBox[] : null;
        GearIconBox[] mineRects = rectsMethod != null ? rectsMethod.Invoke(null, new object[] { GearOrigin.Mine }) as GearIconBox[] : null;
        GearIconBox[] explosionRects = rectsMethod != null ? rectsMethod.Invoke(null, new object[] { ExplosionOrigin }) as GearIconBox[] : null;
        bool shapesOk = sentryRects != null && mineRects != null && explosionRects != null
            && sentryRects.Length > 0 && mineRects.Length > 0 && explosionRects.Length > 0
            && sentryRects.Length != mineRects.Length && mineRects.Length != explosionRects.Length
            && !SameRects(mineRects, explosionRects) && !SameRects(sentryRects, mineRects);
        bool normalized = shapesOk && InsideUnit(sentryRects) && InsideUnit(mineRects) && InsideUnit(explosionRects);
        string mineLabelZh = labelMethod != null ? labelMethod.Invoke(null, new object[] { GearOrigin.Mine, true }) as string : null;
        string explosionLabelZh = labelMethod != null ? labelMethod.Invoke(null, new object[] { ExplosionOrigin, true }) as string : null;
        string mineLabelEn = labelMethod != null ? labelMethod.Invoke(null, new object[] { GearOrigin.Mine, false }) as string : null;
        string explosionLabelEn = labelMethod != null ? labelMethod.Invoke(null, new object[] { ExplosionOrigin, false }) as string : null;
        uint sentryTone = toneMethod != null ? (uint)toneMethod.Invoke(null, new object[] { GearOrigin.Sentry }) : 0u;
        uint mineTone = toneMethod != null ? (uint)toneMethod.Invoke(null, new object[] { GearOrigin.Mine }) : 0u;
        uint explosionTone = toneMethod != null ? (uint)toneMethod.Invoke(null, new object[] { ExplosionOrigin }) : 0u;
        bool labelsOk = !string.IsNullOrEmpty(mineLabelZh) && !string.IsNullOrEmpty(explosionLabelZh)
            && !string.IsNullOrEmpty(mineLabelEn) && !string.IsNullOrEmpty(explosionLabelEn)
            && !explosionLabelZh.Contains("雷") && !explosionLabelEn.ToUpperInvariant().Contains("MINE")
            && mineLabelZh != explosionLabelZh && mineLabelEn != explosionLabelEn;
        assert(normalized && labelsOk && sentryTone != 0u && mineTone != 0u && explosionTone != 0u
            && sentryTone != mineTone && mineTone != explosionTone,
            "1.2.63: sentry, mine and generic explosion each get a distinct normalized silhouette, tone and non-mine generic explosion label");

        // ---- 10. production wiring: real texture first, silhouette fallback, no blank slot --------
        DirectoryInfo sourceDir = SourceLayout.SourceDir();
        assert(sourceDir != null, "1.2.63: production source directory is available for wiring assertions");
        if (sourceDir != null)
        {
            string card = File.ReadAllText(Path.Combine(sourceDir.FullName, "CardAttribution.cs"));
            int turretStart = card.IndexOf("internal static void Turret", StringComparison.Ordinal);
            int mineStart = card.IndexOf("internal static void Mine(", StringComparison.Ordinal);
            int previewStart = card.IndexOf("internal static GearCredit Preview", StringComparison.Ordinal);
            string turret = turretStart >= 0 && mineStart > turretStart ? card.Substring(turretStart, mineStart - turretStart) : string.Empty;
            string mineBody = mineStart >= 0 && previewStart > mineStart ? card.Substring(mineStart, previewStart - mineStart) : string.Empty;
            assert(turret.Contains("IsLocal") && turret.Contains("HostToolGear.ObserveSentry(")
                && mineBody.Contains("IsLocal") && mineBody.Contains("HostToolGear.ObserveMine(")
                && !mineBody.Contains("InventorySlot") && !mineBody.Contains("GearClass"),
                "1.2.63: sentry/mine identity comes only from owner-local tool events; the picked-mine path never reads a tool/backpack slot");

            string tracker = File.ReadAllText(Path.Combine(sourceDir.FullName, "KillTracker.cs"));
            int beginMineStart = tracker.IndexOf("internal static DamageScope BeginMine", StringComparison.Ordinal);
            int beginStart = tracker.IndexOf("private static DamageScope Begin(", StringComparison.Ordinal);
            string beginMine = beginMineStart >= 0 && beginStart > beginMineStart ? tracker.Substring(beginMineStart, beginStart - beginMineStart) : string.Empty;
            assert(beginMine.Contains("HostToolGear.ResolveMine(") && beginMine.Contains("HostToolGear.NoteEnemyExplosion(")
                && tracker.Contains("HostToolGear.Reset()") && tracker.Contains("HostToolGear.ForgetEnemy("),
                "1.2.63: async explosion damage records only a category-matched local mine identity for that enemy and clears it on spawn/despawn/reset");

            string host = File.ReadAllText(Path.Combine(sourceDir.FullName, "HostKillAttribution.cs"));
            int hostCardStart = host.IndexOf("private static GearCredit HostToolCardGear", StringComparison.Ordinal);
            string hostCard = hostCardStart >= 0 ? host.Substring(hostCardStart, Math.Min(900, host.Length - hostCardStart)) : string.Empty;
            assert(hostCard.Contains("HostToolGear.ResolveSentry()") && hostCard.Contains("HostToolGear.TakeEnemyExplosion(")
                && hostCard.Contains("cause == 6") && hostCard.Contains("cause == 3")
                && hostCard.Contains("GearOrigin.Explosion")
                && !host.Contains("InventorySlot") && !host.Contains("GearClass"),
                "1.2.63: host card fallback uses sentry silhouette/origin for cause 6, same-enemy mine evidence for cause 3, otherwise the generic Explosion origin, never a backpack/tool slot");

            string hud = File.ReadAllText(Path.Combine(sourceDir.FullName, "KillHud.cs"));
            int drawGearStart = hud.IndexOf("private void DrawGear", StringComparison.Ordinal);
            int drawGearEnd = drawGearStart >= 0 ? hud.IndexOf("private float TextWidth", drawGearStart, StringComparison.Ordinal) : -1;
            string drawGear = drawGearStart >= 0 && drawGearEnd > drawGearStart ? hud.Substring(drawGearStart, drawGearEnd - drawGearStart) : string.Empty;
            int textureAt = drawGear.IndexOf("if (texture != null)", StringComparison.Ordinal);
            int glyphAt = drawGear.IndexOf("GearGlyphPainter.Paint(", StringComparison.Ordinal);
            assert(textureAt >= 0 && glyphAt > textureAt && drawGear.Contains("GearIconPolicy.FallbackRects(")
                && drawGear.Contains("GearGlyphPainter.Paint(slotRect, card.Source.Origin, alpha, scale)")
                && hud.Contains("GearIconPolicy.FallbackLabel("),
                "1.2.63: HUD gear slot draws the real texture first and falls back to the explicit silhouette painter instead of an empty slot, with a matching fallback label");

            string painterPath = Path.Combine(sourceDir.FullName, "GearGlyphPainter.cs");
            string painter = File.Exists(painterPath) ? File.ReadAllText(painterPath) : string.Empty;
            assert(painter.Contains("GearIconPolicy.FallbackRects(") && painter.Contains("GUI.DrawTexture(")
                && painter.Contains("Texture2D.whiteTexture") && !painter.Contains("http") && !painter.Contains("Font")
                && !painter.Contains("Download") && !painter.Contains("AssetBundle"),
                "1.2.63: fallback silhouettes use native IMGUI rectangles only, with no downloaded asset or font glyphs");
        }

        if (failures.Count > 0)
            throw new InvalidOperationException("FAILURES(" + failures.Count + "): " + string.Join(" | ", failures));
    }

    private static bool SameRects(GearIconBox[] left, GearIconBox[] right)
    {
        if (left == null || right == null || left.Length != right.Length) return false;
        for (int i = 0; i < left.Length; i++)
            if (left[i].X != right[i].X || left[i].Y != right[i].Y || left[i].Width != right[i].Width || left[i].Height != right[i].Height)
                return false;
        return true;
    }

    private static bool InsideUnit(GearIconBox[] rects)
    {
        if (rects == null || rects.Length == 0) return false;
        for (int i = 0; i < rects.Length; i++)
        {
            GearIconBox box = rects[i];
            if (box.Width <= 0f || box.Height <= 0f || box.X < 0f || box.Y < 0f
                || box.X + box.Width > 1.0001f || box.Y + box.Height > 1.0001f) return false;
        }
        return true;
    }

    private static void Invoke(Type type, string method, params object[] args)
    {
        if (type == null) return;
        try
        {
            MethodInfo info = Find(type, method, args.Length);
            if (info != null) info.Invoke(null, args);
        }
        catch { }
    }

    private static object InvokeResult(Type type, string method, params object[] args)
    {
        if (type == null) return null;
        try
        {
            MethodInfo info = Find(type, method, args.Length);
            return info?.Invoke(null, args);
        }
        catch { return null; }
    }

    private static MethodInfo Find(Type type, string name, int arity)
    {
        foreach (MethodInfo method in type.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic))
            if (method.Name == name && method.GetParameters().Length == arity) return method;
        return null;
    }

    private static GearCredit ReadCredit(object value) => value is GearCredit credit ? credit : default;
}
