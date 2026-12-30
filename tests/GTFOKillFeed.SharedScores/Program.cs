using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Reflection.Emit;
using HawChow.GTFOKillFeed;

// 1.2.55 shared-score display tests. Pure C#: links the real HawCoreScores.cs and RoundScore.cs,
// builds a real dynamic HawCore assembly exposing the fixed static contracts and drives the
// two display entry points (Counter for KillCounterHud, Hint for KillHud) through the
// production delegate binding. No compile-time HawCore dependency.
internal static class Program
{
    private const ulong LookupA = 0x1122334455667788UL;
    private const ulong LookupB = 0x2233445566778899UL;
    private static int _checks;
    private static int _failures;

    private static void Check(bool condition, string name)
    {
        _checks++;
        if (condition) { Console.WriteLine("PASS " + name); return; }
        _failures++;
        Console.WriteLine("FAIL " + name);
    }

    private static int Main()
    {
        try { Run(); }
        catch (Exception error)
        {
            _failures++;
            Console.WriteLine("FAIL unexpected exception: " + error);
        }
        Console.WriteLine("SUMMARY checks=" + _checks + " failures=" + _failures);
        return _failures == 0 ? 0 : 1;
    }

    private static void Run()
    {
        FakeCore fake = BuildFakeCore();
        Assembly oldCore = BuildOldCoreAssembly();
        try
        {
            // ---- 1. Old/incompatible core (no matching TryGetPlayer) keeps local counts and estimates ----
            HawCoreScores.ProbeAssemblies = () => new[] { oldCore };
            HawCoreScores.Reset();
            RoundScore.WindowMs = 5200;
            ScoreBoard oldCounter = HawCoreScores.Counter(LookupA, 1, 1000, 5, true, 4, true, 3, true, 999, true);
            ScoreBoard oldHint = HawCoreScores.Hint(LookupA, 1, 1000, 5, true, 4, true, 3, true, 999, true);
            Check(!HawCoreScores.Attached && !oldCounter.Shared && !oldHint.Shared
                && oldCounter.Minor == 5 && oldCounter.MinorEstimated && oldCounter.Elite == 4 && oldCounter.EliteEstimated
                && oldCounter.Boss == 3 && oldCounter.BossEstimated && oldCounter.Total == 999 && oldCounter.TotalEstimated
                && oldCounter.Counter == "~999 PT" && oldHint.Total == oldCounter.Total && oldHint.Minor == oldCounter.Minor,
                "old core without the new contract falls back to existing local counts and estimates on both paths");
            Check(oldCounter.Count(0, out bool c0) == 5 && c0 && oldCounter.Count(1, out bool c1) == 4 && c1
                && oldCounter.Count(2, out bool c2) == 3 && c2, "fallback tier lookup keeps every estimated flag");
            HawCoreScores.SyncWindow(1000, null);
            Check(RoundScore.WindowMs == RoundScore.DefaultWindowMs, "old core without CombatComboTiming restores the 3000 ms baseline");

            // ---- 2. Real delegate binding to dynamic HawCore.CombatScoreSync ----
            HawCoreScores.ProbeAssemblies = () => new[] { fake.Assembly };
            HawCoreScores.Reset();
            fake.ClearCalls();
            fake.Publish(true, LookupA, 3, 2, 1, 1234, 900, 334, 7);
            ScoreBoard board = HawCoreScores.Counter(LookupA, 10, 2000, 5, true, 4, true, 3, true, 999, true);
            Check(HawCoreScores.Attached && fake.CallCount == 1, "dynamic HawCore.CombatScoreSync binds through a cached delegate and is queried with the real lookup");
            Check(board.Shared && board.Minor == 3 && board.Elite == 2 && board.Boss == 1 && board.Total == 1234
                && board.HitPoints == 900 && board.KillPoints == 334 && board.Revision == 7
                && !board.MinorEstimated && !board.EliteEstimated && !board.BossEstimated && !board.TotalEstimated
                && board.Counter == "1,234 PT",
                "trusted host cumulative replaces the local estimate outright (never added, no estimate tilde)");

            // ---- 3. Same-frame consistency across both display paths, fresh read next frame ----
            fake.Publish(true, LookupA, 9, 9, 9, 9999, 6000, 3999, 8);
            ScoreBoard hintSameFrame = HawCoreScores.Hint(LookupA, 10, 2016, 5, true, 4, true, 3, true, 999, true);
            Check(hintSameFrame.Shared && hintSameFrame.Total == 1234 && hintSameFrame.Minor == 3 && hintSameFrame.Revision == 7
                && fake.CallCount == 1,
                "both display paths read one identical snapshot within the same frame without re-querying");
            ScoreBoard nextFrame = HawCoreScores.Counter(LookupA, 11, 2032, 5, true, 4, true, 3, true, 999, true);
            Check(nextFrame.Shared && nextFrame.Total == 9999 && nextFrame.Minor == 9 && fake.CallCount == 2,
                "the next frame reads the latest authoritative values");

            // ---- 4. A legitimate all-zero authoritative row overrides non-zero local estimates ----
            fake.Publish(true, LookupA, 0, 0, 0, 0, 0, 0, 0);
            ScoreBoard zero = HawCoreScores.Counter(LookupA, 12, 2100, 5, true, 4, true, 3, true, 999, true);
            Check(zero.Shared && zero.Minor == 0 && zero.Elite == 0 && zero.Boss == 0 && zero.Total == 0
                && !zero.MinorEstimated && !zero.TotalEstimated && zero.Counter == "0 PT" && zero.Revision == 0,
                "legitimate zero authoritative totals override local estimates and render as 0 PT");

            // ---- 5. Authoritative correction in both directions, never Math.Max and never summed ----
            fake.Publish(true, LookupA, 2, 1, 0, 120, 100, 20, 5);
            ScoreBoard down = HawCoreScores.Counter(LookupA, 13, 2200, 5, true, 4, true, 3, true, 999, true);
            Check(down.Shared && down.Minor == 2 && down.Elite == 1 && down.Boss == 0 && down.Total == 120 && down.Counter == "120 PT",
                "authoritative correction below the local estimate is shown as-is");
            fake.Publish(true, LookupA, 1, 1, 0, 50, 40, 10, 6);
            ScoreBoard lower = HawCoreScores.Counter(LookupA, 14, 2300, 0, false, 0, false, 0, false, 50, false);
            Check(lower.Shared && lower.Total == 50 && lower.Minor == 1 && lower.Counter == "50 PT",
                "a downward correction is not swallowed by Math.Max against the previous authoritative value");
            fake.Publish(true, LookupA, 1, 1, 0, 150, 130, 20, 7);
            ScoreBoard up = HawCoreScores.Counter(LookupA, 15, 2400, 0, false, 0, false, 0, false, 50, false);
            Check(up.Shared && up.Total == 150 && up.Counter == "150 PT",
                "an authoritative total is never added on top of the local estimate");

            // ---- 6. Unready / wrong lookup / missing lookup fall back to local ----
            fake.Publish(false, LookupA, 9, 9, 9, 9999, 1, 1, 9);
            ScoreBoard unready = HawCoreScores.Counter(LookupA, 16, 2500, 5, true, 4, true, 3, true, 420, true);
            Check(!unready.Shared && unready.Minor == 5 && unready.MinorEstimated && unready.Total == 420
                && unready.TotalEstimated && unready.Counter == "~420 PT",
                "unready or round-changed false falls back to existing local counts and estimates");
            fake.Publish(true, LookupA, 9, 9, 9, 9999, 1, 1, 9);
            ScoreBoard wrongLookup = HawCoreScores.Counter(LookupB, 17, 2600, 5, true, 4, true, 3, true, 420, true);
            Check(!wrongLookup.Shared && wrongLookup.Total == 420 && wrongLookup.TotalEstimated,
                "an uncovered lookup keeps the local fallback");
            int callsBeforeZero = fake.CallCount;
            ScoreBoard noLookup = HawCoreScores.Counter(0, 18, 2700, 5, true, 4, true, 3, true, 420, true);
            Check(!noLookup.Shared && noLookup.Total == 420 && fake.CallCount == callsBeforeZero,
                "an unresolved local lookup never queries the shared score");

            // ---- 7. Throwing reader degrades and is re-probed after the interval ----
            fake.Publish(true, LookupA, 4, 0, 0, 88, 80, 8, 11);
            fake.SetThrow(true);
            HawCoreScores.Reset();
            ScoreBoard thrown = HawCoreScores.Counter(LookupA, 20, 3000, 3, true, 0, false, 0, false, 33, true);
            Check(!thrown.Shared && thrown.Total == 33 && thrown.TotalEstimated,
                "a throwing shared-score reader falls back to local scoring without crashing");
            fake.SetThrow(false);
            ScoreBoard tooSoon = HawCoreScores.Counter(LookupA, 21, 3500, 3, true, 0, false, 0, false, 33, true);
            Check(!tooSoon.Shared, "a failed reader is not re-probed on every frame");
            ScoreBoard reprobed = HawCoreScores.Counter(LookupA, 22, 5000, 3, true, 0, false, 0, false, 33, true);
            Check(reprobed.Shared && reprobed.Total == 88 && reprobed.Minor == 4,
                "after the probe interval the recovered reader serves the authoritative totals again");

            // ---- 8. Round switch and mid-round join never leak old values ----
            fake.Publish(true, LookupA, 5, 5, 5, 500, 300, 200, 20);
            ScoreBoard beforeRound = HawCoreScores.Counter(LookupA, 30, 6000, 0, false, 0, false, 0, false, 0, false);
            Check(beforeRound.Shared && beforeRound.Total == 500, "round before switch shows its authoritative totals");
            HawCoreScores.Reset();
            fake.Publish(false, LookupA, 9, 9, 9, 999, 1, 1, 21);
            ScoreBoard switched = HawCoreScores.Counter(LookupA, 30, 6016, 0, false, 0, false, 0, false, 0, false);
            Check(!switched.Shared && switched.Total == 0 && switched.Minor == 0 && !switched.MinorEstimated,
                "round reset drops the previous authoritative row even in the same frame number");
            fake.Publish(true, LookupA, 1, 0, 0, 40, 30, 10, 1);
            ScoreBoard newRound = HawCoreScores.Counter(LookupA, 31, 6032, 0, false, 0, false, 0, false, 0, false);
            Check(newRound.Shared && newRound.Total == 40 && newRound.Minor == 1,
                "the new round reads its own authoritative totals");
            HawCoreScores.Reset();
            fake.Publish(true, LookupA, 2, 0, 0, 60, 50, 10, 2);
            ScoreBoard joining = HawCoreScores.Counter(0, 40, 7000, 1, true, 0, false, 0, false, 10, true);
            Check(!joining.Shared && joining.Total == 10 && joining.TotalEstimated,
                "mid-round join before the local player exists stays on the local fallback");
            ScoreBoard joined = HawCoreScores.Counter(LookupA, 41, 7016, 1, true, 0, false, 0, false, 10, true);
            Check(joined.Shared && joined.Total == 60 && joined.Minor == 2,
                "the local lookup becoming available mid-round recovers the shared cumulative values");
            fake.Publish(true, LookupB, 7, 0, 0, 70, 60, 10, 3);
            ScoreBoard otherLookup = HawCoreScores.Counter(LookupB, 41, 7016, 1, true, 0, false, 0, false, 10, true);
            Check(otherLookup.Shared && otherLookup.Total == 70,
                "a lookup change inside the same frame invalidates the cached snapshot");

            // ---- 9. Dynamic combo window: HawCore.CombatComboTiming.WindowMs -> RoundScore.WindowMs ----
            HawCoreScores.Reset();
            RoundScore.WindowMs = RoundScore.DefaultWindowMs;
            fake.SetWindow(5200);
            HawCoreScores.SyncWindow(8000, null);
            Check(RoundScore.WindowMs == 5200, "cached static getter HawCore.CombatComboTiming.WindowMs feeds the local combo window");
            fake.SetWindow(4700);
            HawCoreScores.SyncWindow(8016, null);
            Check(RoundScore.WindowMs == 4700, "same-round reload changes reach RoundScore through the cached getter without rebinding");
            fake.SetWindow(2000);
            HawCoreScores.SyncWindow(8032, null);
            Check(RoundScore.WindowMs == RoundScore.DefaultWindowMs, "a core window below 3000 ms falls back to the 3000 ms baseline");
            fake.SetWindow(0);
            HawCoreScores.SyncWindow(8048, null);
            Check(RoundScore.WindowMs == RoundScore.DefaultWindowMs, "a non-positive core window falls back to the 3000 ms baseline");
            fake.SetWindow(6500);
            HawCoreScores.SyncWindow(8064, null);
            Check(RoundScore.WindowMs == 6500, "a valid dynamic window is applied again");
            HawCoreScores.Reset();
            Check(RoundScore.WindowMs == RoundScore.DefaultWindowMs, "level reset restores the 3000 ms combo baseline");
            HawCoreScores.ProbeAssemblies = () => new[] { oldCore };
            RoundScore.WindowMs = 5200;
            HawCoreScores.SyncWindow(9000, null);
            Check(RoundScore.WindowMs == RoundScore.DefaultWindowMs, "old core without CombatComboTiming resets the combo window to 3000 ms");

            // ---- 10. Production wiring: both display paths use the unified snapshot; window reads live off OnGUI ----
            string sourceRoot = SourceRoot();
            Check(sourceRoot != null, "production killfeed source root is discoverable from the test source path");
            if (sourceRoot != null)
            {
                string counterHud = File.ReadAllText(Path.Combine(sourceRoot, "KillCounterHud.cs"));
                string killHud = File.ReadAllText(Path.Combine(sourceRoot, "KillHud.cs"));
                string tracker = File.ReadAllText(Path.Combine(sourceRoot, "KillTracker.cs"));
                Check(counterHud.Contains("KillTracker.Scores()") && !counterHud.Contains("KillTracker.Counters."),
                    "KillCounterHud reads the unified shared-score board instead of local counters directly");
                Check(killHud.Contains("KillTracker.RecentScore()") && !killHud.Contains("KillTracker.Counters.Score("),
                    "KillHud transient hint reads through the unified shared-score path (local recent effects kept separate)");
                int syncAt = killHud.IndexOf("HawCoreScores.SyncWindow();", StringComparison.Ordinal);
                int onGuiAt = killHud.IndexOf("private void OnGUI()", StringComparison.Ordinal);
                Check(syncAt >= 0 && onGuiAt > syncAt, "KillHud refreshes the combo window in Update before OnGUI (works with the HUD hidden)");
                Check(tracker.Contains("HawCoreScores.Reset();") && tracker.Contains("HawCoreScores.SyncWindow();")
                    && tracker.Contains("HawCoreScores.Counter(") && tracker.Contains("HawCoreScores.Hint(")
                    && tracker.Contains("player.Owner.Lookup"),
                    "KillTracker wires reset, live window sync and both display paths to the real local lookup");
            }
        }
        finally
        {
            HawCoreScores.ProbeAssemblies = null;
            HawCoreScores.Reset();
        }
    }

    private static string SourceRoot([System.Runtime.CompilerServices.CallerFilePath] string path = null)
    {
        DirectoryInfo dir = new DirectoryInfo(Path.GetDirectoryName(path ?? string.Empty));
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "GTFOKillFeed.csproj")))
            {
                string nested = Path.Combine(dir.FullName, "HawChow.GTFOKillFeed");
                return Directory.Exists(nested) ? nested : dir.FullName;
            }
            if (File.Exists(Path.Combine(dir.FullName, "src", "GTFOKillFeed.csproj")))
                return Path.Combine(dir.FullName, "src", "HawChow.GTFOKillFeed");
            dir = dir.Parent;
        }
        return null;
    }

    private sealed class FakeCore
    {
        internal Assembly Assembly;
        internal FieldInfo Ready, Lookup, Minor, Elite, Boss, Total, Hits, Kills, Revision, Throw, Calls, Window;

        internal void Publish(bool ready, ulong lookup, int minor, int elite, int boss, int total, int hits, int kills, long revision)
        {
            Ready.SetValue(null, ready);
            Lookup.SetValue(null, lookup);
            Minor.SetValue(null, minor);
            Elite.SetValue(null, elite);
            Boss.SetValue(null, boss);
            Total.SetValue(null, total);
            Hits.SetValue(null, hits);
            Kills.SetValue(null, kills);
            Revision.SetValue(null, revision);
        }

        internal void SetThrow(bool value) => Throw.SetValue(null, value);
        internal void SetWindow(int value) => Window.SetValue(null, value);
        internal int CallCount => (int)Calls.GetValue(null);
        internal void ClearCalls() => Calls.SetValue(null, 0);
    }

    private static FakeCore BuildFakeCore()
    {
        var assembly = AssemblyBuilder.DefineDynamicAssembly(
            new AssemblyName("HawCoreFake" + Guid.NewGuid().ToString("N")), AssemblyBuilderAccess.Run);
        var module = assembly.DefineDynamicModule("main");

        var score = module.DefineType("HawCore.CombatScoreSync",
            TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed | TypeAttributes.Class);
        var fake = new FakeCore
        {
            Assembly = assembly,
            Ready = score.DefineField("FeedReady", typeof(bool), FieldAttributes.Public | FieldAttributes.Static),
            Lookup = score.DefineField("FeedLookup", typeof(ulong), FieldAttributes.Public | FieldAttributes.Static),
            Minor = score.DefineField("FeedMinor", typeof(int), FieldAttributes.Public | FieldAttributes.Static),
            Elite = score.DefineField("FeedElite", typeof(int), FieldAttributes.Public | FieldAttributes.Static),
            Boss = score.DefineField("FeedBoss", typeof(int), FieldAttributes.Public | FieldAttributes.Static),
            Total = score.DefineField("FeedTotal", typeof(int), FieldAttributes.Public | FieldAttributes.Static),
            Hits = score.DefineField("FeedHits", typeof(int), FieldAttributes.Public | FieldAttributes.Static),
            Kills = score.DefineField("FeedKills", typeof(int), FieldAttributes.Public | FieldAttributes.Static),
            Revision = score.DefineField("FeedRevision", typeof(long), FieldAttributes.Public | FieldAttributes.Static),
            Throw = score.DefineField("FeedThrow", typeof(bool), FieldAttributes.Public | FieldAttributes.Static),
            Calls = score.DefineField("FeedCalls", typeof(int), FieldAttributes.Public | FieldAttributes.Static),
        };
        Type[] parameters =
        {
            typeof(ulong), typeof(int).MakeByRefType(), typeof(int).MakeByRefType(), typeof(int).MakeByRefType(),
            typeof(int).MakeByRefType(), typeof(int).MakeByRefType(), typeof(int).MakeByRefType(), typeof(long).MakeByRefType(),
        };
        var tryGet = score.DefineMethod("TryGetPlayer",
            MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig, typeof(bool), parameters);
        ILGenerator il = tryGet.GetILGenerator();
        Label noThrow = il.DefineLabel(), notFound = il.DefineLabel();
        il.Emit(OpCodes.Ldsfld, fake.Throw);
        il.Emit(OpCodes.Brfalse, noThrow);
        il.Emit(OpCodes.Newobj, typeof(InvalidOperationException).GetConstructor(Type.EmptyTypes));
        il.Emit(OpCodes.Throw);
        il.MarkLabel(noThrow);
        il.Emit(OpCodes.Ldsfld, fake.Ready);
        il.Emit(OpCodes.Brfalse, notFound);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldsfld, fake.Lookup);
        il.Emit(OpCodes.Bne_Un, notFound);
        il.Emit(OpCodes.Ldsfld, fake.Calls);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stsfld, fake.Calls);
        FieldInfo[] values = { fake.Minor, fake.Elite, fake.Boss, fake.Total, fake.Hits, fake.Kills };
        for (int i = 0; i < values.Length; i++)
        {
            il.Emit(OpCodes.Ldarg, (short)(i + 1));
            il.Emit(OpCodes.Ldsfld, values[i]);
            il.Emit(OpCodes.Stind_I4);
        }
        il.Emit(OpCodes.Ldarg, (short)7);
        il.Emit(OpCodes.Ldsfld, fake.Revision);
        il.Emit(OpCodes.Stind_I8);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(notFound);
        for (int i = 0; i < values.Length; i++)
        {
            il.Emit(OpCodes.Ldarg, (short)(i + 1));
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Stind_I4);
        }
        il.Emit(OpCodes.Ldarg, (short)7);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Conv_I8);
        il.Emit(OpCodes.Stind_I8);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ret);
        Type scoreType = score.CreateType();
        fake.Ready = scoreType.GetField("FeedReady");
        fake.Lookup = scoreType.GetField("FeedLookup");
        fake.Minor = scoreType.GetField("FeedMinor");
        fake.Elite = scoreType.GetField("FeedElite");
        fake.Boss = scoreType.GetField("FeedBoss");
        fake.Total = scoreType.GetField("FeedTotal");
        fake.Hits = scoreType.GetField("FeedHits");
        fake.Kills = scoreType.GetField("FeedKills");
        fake.Revision = scoreType.GetField("FeedRevision");
        fake.Throw = scoreType.GetField("FeedThrow");
        fake.Calls = scoreType.GetField("FeedCalls");

        var timing = module.DefineType("HawCore.CombatComboTiming",
            TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed | TypeAttributes.Class);
        FieldBuilder window = timing.DefineField("WindowValue", typeof(int), FieldAttributes.Public | FieldAttributes.Static);
        var getter = timing.DefineMethod("get_WindowMs",
            MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.SpecialName | MethodAttributes.HideBySig,
            typeof(int), Type.EmptyTypes);
        ILGenerator windowIl = getter.GetILGenerator();
        windowIl.Emit(OpCodes.Ldsfld, window);
        windowIl.Emit(OpCodes.Ret);
        timing.DefineProperty("WindowMs", PropertyAttributes.None, typeof(int), Type.EmptyTypes).SetGetMethod(getter);
        fake.Window = timing.CreateType().GetField("WindowValue");
        return fake;
    }

    // An older HawCore shape: CombatScoreSync exists but TryGetPlayer has a different signature,
    // and CombatComboTiming does not exist at all.
    private static Assembly BuildOldCoreAssembly()
    {
        var assembly = AssemblyBuilder.DefineDynamicAssembly(
            new AssemblyName("HawCoreOld" + Guid.NewGuid().ToString("N")), AssemblyBuilderAccess.Run);
        var module = assembly.DefineDynamicModule("main");
        var score = module.DefineType("HawCore.CombatScoreSync",
            TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed | TypeAttributes.Class);
        var legacy = score.DefineMethod("TryGetPlayer",
            MethodAttributes.Public | MethodAttributes.Static, typeof(bool),
            new[] { typeof(ulong), typeof(int).MakeByRefType() });
        ILGenerator il = legacy.GetILGenerator();
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Stind_I4);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ret);
        score.CreateType();
        return assembly;
    }
}
