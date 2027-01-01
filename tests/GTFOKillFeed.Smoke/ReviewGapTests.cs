using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using HawChow.GTFOKillFeed;

// 1.2.63 review gaps:
// 1) A guest sentry can fire with doDamage=false (normal FireBullet) or without host authority
//    (UpdateFireShotgunSemi(isMaster,...)); owner-local identity must still be observed for a
//    host-confirmed cause=6 card without activating a damage context, and without a per-bullet
//    icon request/disk probe.
// 2) A level-long mine category must never lend its icon to a source-less same-category
//    explosion (another player's or a later non-mine explosion). Only a real local mine scope
//    may record same-enemy-life evidence; a conflicting explosion clears that life's evidence
//    and cause=3 keeps the generic Explosion fallback.
internal static class ReviewGapTests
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
        Action<long, ushort, uint, GearCredit, long> noteExplosion = (agent, gid, category, credit, now) =>
            Invoke(tool, "NoteEnemyExplosion", agent, gid, category, credit, now);
        Func<long, ushort, object> clearExplosion = (agent, gid) =>
            InvokeResult(tool, "ClearEnemyExplosion", agent, gid);
        Func<long, ushort, uint, GearCredit, long, bool, object> noteScoped = (agent, gid, category, credit, now, local) =>
            InvokeResult(tool, "NoteEnemyExplosion", agent, gid, category, credit, now, local);

        var sentry = new GearCredit(GearOrigin.Sentry, "自动炮台", 0x00C0FFEEu, @"C:\icons\sentry.png");
        var sentryB = new GearCredit(GearOrigin.Sentry, "自动炮台", 0x00C0FFEFu, @"C:\icons\sentry2.png");
        var sentryNoKey = new GearCredit(GearOrigin.Sentry, "自动炮台", 0u, null);
        var mine = new GearCredit(GearOrigin.Mine, "爆破地雷", 0xABCD1234u, @"C:\icons\mine.png");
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

        // ---- 1. sentry fire policy: owner-local observation is independent of damaging ----------
        Type policy = typeof(GearIconPolicy);
        MethodInfo observePolicy = policy.GetMethod("SentryObserve", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
        MethodInfo activatePolicy = policy.GetMethod("SentryActivate", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
        Func<MethodInfo, object[], bool?> eval = (method, args) =>
        {
            if (method == null) return null;
            try { return method.Invoke(null, args) as bool?; }
            catch { return null; }
        };
        bool policyOk = eval(observePolicy, new object[] { true, true }) == true
            && eval(observePolicy, new object[] { true, false }) == false
            && eval(observePolicy, new object[] { false, true }) == false
            && eval(activatePolicy, new object[] { true, true, true }) == true
            && eval(activatePolicy, new object[] { true, true, false }) == false
            && eval(activatePolicy, new object[] { true, false, true }) == false
            && eval(activatePolicy, new object[] { false, true, true }) == false;
        assert(policyOk,
            "1.2.63-review: owner-local sentry fire observes identity even when non-damaging, while Active/damage stays damaging-only and remote/disabled sentries observe nothing");

        // ---- 2. sentry identity de-duplication (no per-bullet request/disk probe) ----------------
        resetTool();
        observeSentry(sentry);
        bool known = InvokeResult(tool, "SentryKnown", 0x00C0FFEEu) is bool k && k;
        bool unknown = InvokeResult(tool, "SentryKnown", 0x00C0FFEFu) is bool k2 && k2;
        observeSentry(sentryB);
        bool knownB = InvokeResult(tool, "SentryKnown", 0x00C0FFEFu) is bool k3 && k3;
        resetTool();
        observeSentry(sentryNoKey);
        bool knownZero = InvokeResult(tool, "SentryKnown", 0u) is bool k4 && k4;
        assert(known && !unknown && knownB && knownZero,
            "1.2.63-review: a recorded sentry checksum is reported as known to skip repeated icon requests and disk probes for the same piece");

        // ---- 3. sentry wiring: both real sentry entry points, observe before Activate, guarded probe --
        DirectoryInfo sourceDir = SourceLayout.SourceDir();
        assert(sourceDir != null, "1.2.63-review: production source directory is available for review-gap wiring assertions");
        if (sourceDir != null)
        {
            string card = File.ReadAllText(Path.Combine(sourceDir.FullName, "CardAttribution.cs"));
            string turret = Slice(card, "internal static void Turret", "internal static void Mine(");
            int observeAt = turret.IndexOf("GearIconPolicy.SentryObserve(", StringComparison.Ordinal);
            int knownAt = turret.IndexOf("HostToolGear.SentryKnown(", StringComparison.Ordinal);
            int pathAt = turret.IndexOf("GearIconApi.Path(", StringComparison.Ordinal);
            int requestAt = turret.IndexOf("GearIconApi.RequestIcon(", StringComparison.Ordinal);
            int activateAt = turret.IndexOf("GearIconPolicy.SentryActivate(", StringComparison.Ordinal);
            assert(observeAt >= 0 && knownAt > observeAt && pathAt > knownAt && requestAt > pathAt
                && activateAt > requestAt && !turret.Contains("!damaging ||"),
                "1.2.63-review: Turret records an owner-local sentry regardless of damaging, probes/requests only when the piece is not yet known, and only then activates Active");

            int firePatch = card.IndexOf("[HarmonyPatch(typeof(SentryGunInstance_Firing_Bullets), \"FireBullet\"", StringComparison.Ordinal);
            int shotgunPatch = card.IndexOf("[HarmonyPatch(typeof(SentryGunInstance_Firing_Bullets), \"UpdateFireShotgunSemi\"", StringComparison.Ordinal);
            string shotgunClass = shotgunPatch >= 0 ? card.Substring(shotgunPatch, Math.Min(500, card.Length - shotgunPatch)) : string.Empty;
            assert(firePatch >= 0 && shotgunPatch > firePatch
                && shotgunClass.Contains("bool isMaster") && shotgunClass.Contains("CardAttribution.Turret(__instance, isMaster)"),
                "1.2.63-review: both verified sentry fire entry points (FireBullet and UpdateFireShotgunSemi) feed owner-local identity, and shotgun passes isMaster rather than treating it as ownership");

            string tracker = File.ReadAllText(Path.Combine(sourceDir.FullName, "KillTracker.cs"));
            string beginMine = Slice(tracker, "internal static DamageScope BeginMine", "private static DamageScope Begin(");
            int noLocalAt = beginMine.IndexOf("if (mine.Origin != GearOrigin.Mine", StringComparison.Ordinal);
            int scopeAt = beginMine.IndexOf("var scope = Begin(", StringComparison.Ordinal);
            string noLocal = noLocalAt >= 0 && scopeAt > noLocalAt ? beginMine.Substring(noLocalAt, scopeAt - noLocalAt) : string.Empty;
            string sync = scopeAt >= 0 ? beginMine.Substring(scopeAt) : string.Empty;
            assert(noLocal.Contains("ClearExplosionEvidence(")
                && !noLocal.Contains("HostToolGear.ResolveMine(")
                && !noLocal.Contains("HostToolGear.NoteEnemyExplosion(")
                && tracker.Contains("HostToolGear.ClearEnemyExplosion(")
                && sync.Contains("HostToolGear.ResolveMine(")
                && sync.Contains("HostToolGear.NoteEnemyExplosion("),
                "1.2.63-review: a source-less explosion only clears conflicting evidence and falls back to generic Explosion; a real local mine scope records the same enemy life instead of dropping it");
        }

        // ---- 4. historical mine category never proves a source-less same-category explosion -----
        resetTool();
        observeMine(13u, mine);
        var c1 = new KillCounterTotals(); c1.EnterLevel();
        var a1 = Attr(c1, 1000, (32820, 32820)); a1.Configure(false, Local);
        object rejected = noteScoped(32820L, 32820, 13u, mine, 1000L, false);
        HostKillVerdict v1 = a1.Accept(Ev(1, 32820, Local, 3));
        assert(rejected is bool rb && !rb && v1.Counted && v1.CardGear.Origin == ExplosionOrigin
            && v1.CardGear.IconKey == null && v1.CardGear.GearChecksum == 0u,
            "1.2.63-review: an unproven same-category explosion after a historical local mine records no Mine evidence and stays generic Explosion");

        // ---- 5. proven local mine scope records the same enemy life (host-confirmed cause=3) -----
        resetTool();
        observeMine(13u, mine);
        object recorded = noteScoped(32821L, 32821, 13u, mine, 1000L, true);
        var c2 = new KillCounterTotals(); c2.EnterLevel();
        var a2 = Attr(c2, 1000, (32821, 32821)); a2.Configure(false, Local);
        HostKillVerdict v2 = a2.Accept(Ev(1, 32821, Local, 3));
        assert(recorded is bool rec && rec && v2.Counted && v2.CardGear.Origin == GearOrigin.Mine
            && v2.CardGear.GearChecksum == 0xABCD1234u && v2.CardGear.IconKey == "gear-ABCD1234",
            "1.2.63-review: a local mine scope records the matched enemy life so its later host-confirmed cause=3 card still gets the real mine icon");

        resetTool();
        observeMine(13u, pickedMine);
        object multiA = noteScoped(32822L, 32822, 13u, pickedMine, 1000L, true);
        object multiB = noteScoped(32823L, 32823, 13u, pickedMine, 1000L, true);
        var c3 = new KillCounterTotals(); c3.EnterLevel();
        var a3 = Attr(c3, 1000, (32822, 32822), (32823, 32823)); a3.Configure(false, Local);
        HostKillVerdict v3a = a3.Accept(Ev(1, 32822, Local, 3));
        HostKillVerdict v3b = a3.Accept(Ev(2, 32823, Local, 3));
        assert(multiA is bool ma && ma && multiB is bool mb && mb
            && v3a.CardGear.Origin == GearOrigin.Mine && v3b.CardGear.Origin == GearOrigin.Mine
            && v3a.CardGear.IconKey == null && v3b.CardGear.IconKey == null,
            "1.2.63-review: one proven local mine scope records every enemy life it hits with the no-key Mine fallback");

        // ---- 6. a conflicting non-mine explosion clears that enemy life's Mine evidence ----------
        resetTool();
        observeMine(13u, mine);
        noteExplosion(32824L, 32824, 13u, mine, 1000L);
        clearExplosion(32824L, 32824);
        var c4 = new KillCounterTotals(); c4.EnterLevel();
        var a4 = Attr(c4, 1000, (32824, 32824)); a4.Configure(false, Local);
        HostKillVerdict v4 = a4.Accept(Ev(1, 32824, Local, 3));
        assert(v4.Counted && v4.CardGear.Origin == ExplosionOrigin && v4.CardGear.IconKey == null,
            "1.2.63-review: a later non-mine explosion on the same enemy life clears earlier mine evidence and falls back to generic Explosion");

        resetTool();
        observeMine(13u, mine);
        object first = noteScoped(32825L, 32825, 13u, mine, 1000L, true);
        object conflict = noteScoped(32825L, 32825, 13u, primary, 1010L, false);
        var c5 = new KillCounterTotals(); c5.EnterLevel();
        var a5 = Attr(c5, 1000, (32825, 32825)); a5.Configure(false, Local);
        HostKillVerdict v5 = a5.Accept(Ev(1, 32825, Local, 3));
        assert(first is bool f && f && conflict is bool co && !co
            && v5.Counted && v5.CardGear.Origin == ExplosionOrigin && v5.CardGear.IconKey == null,
            "1.2.63-review: a source-less same-category explosion after proven local mine evidence conflicts and clears it rather than keeping the mine icon");

        if (failures.Count > 0)
            throw new InvalidOperationException("FAILURES(" + failures.Count + "): " + string.Join(" | ", failures));
    }

    private static string Slice(string text, string start, string end)
    {
        int a = text.IndexOf(start, StringComparison.Ordinal);
        if (a < 0) return string.Empty;
        int b = text.IndexOf(end, a + start.Length, StringComparison.Ordinal);
        return b > a ? text.Substring(a, b - a) : text.Substring(a);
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
}
