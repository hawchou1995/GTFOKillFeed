using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;

namespace HawChow.GTFOKillFeed;

// 1.2.55: runtime-only soft link to HawCore's shared cumulative combat score and shared combo window.
// Fixed contract published by HawCore's network proxy (never referenced at compile time):
//   namespace HawCore { public static class CombatScoreSync {
//       public static bool TryGetPlayer(ulong lookup, out int minor, out int elite, out int boss,
//           out int totalPoints, out int hitPoints, out int killPoints, out long revision); } }
//   namespace HawCore { public static class CombatComboTiming { public static int WindowMs { get; } } }
// The score values are global cumulative totals for the local player's lookup. TryGetPlayer returns
// false while not ready, after a round change, when stale or for an uncovered lookup; any of those, a
// missing/broken HawCore build or a resolved-invalid row keeps KillFeed's original local counts,
// estimates and 3000 ms combo window. The members are bound once to typed delegates, so the steady
// state performs no reflection and allocates nothing.

// One authoritative cumulative row as returned by HawCore.CombatScoreSync.TryGetPlayer.
internal readonly struct SharedScore
{
    internal readonly int Minor, Elite, Boss, Total, HitPoints, KillPoints;
    internal readonly long Revision;

    internal SharedScore(int minor, int elite, int boss, int total, int hitPoints, int killPoints, long revision)
    {
        Minor = minor; Elite = elite; Boss = boss; Total = total;
        HitPoints = hitPoints; KillPoints = killPoints; Revision = revision;
    }

    // A legitimate all-zero row is valid; only negative values mark a malformed answer.
    internal bool Valid => Minor >= 0 && Elite >= 0 && Boss >= 0 && Total >= 0 && HitPoints >= 0 && KillPoints >= 0;
}

// The resolved cumulative board for one frame, shared by both display paths.
internal readonly struct ScoreBoard
{
    internal readonly bool Shared;
    internal readonly int Minor, Elite, Boss, Total, HitPoints, KillPoints;
    internal readonly bool MinorEstimated, EliteEstimated, BossEstimated, TotalEstimated;
    internal readonly long Revision;

    internal ScoreBoard(int minor, bool minorEstimated, int elite, bool eliteEstimated, int boss, bool bossEstimated,
        int total, bool totalEstimated, bool shared, long revision, int hitPoints = 0, int killPoints = 0)
    {
        Minor = minor; MinorEstimated = minorEstimated; Elite = elite; EliteEstimated = eliteEstimated;
        Boss = boss; BossEstimated = bossEstimated; Total = total; TotalEstimated = totalEstimated;
        Shared = shared; Revision = revision; HitPoints = hitPoints; KillPoints = killPoints;
    }

    // Same text contract as ScoreView.Counter: the estimate tilde only for local estimates.
    internal string Counter => (TotalEstimated ? "~" : "") + Total.ToString("N0", CultureInfo.InvariantCulture) + " PT";

    internal int Count(int tier, out bool estimated)
    {
        if (tier == 0) { estimated = MinorEstimated; return Minor; }
        if (tier == 1) { estimated = EliteEstimated; return Elite; }
        if (tier == 2) { estimated = BossEstimated; return Boss; }
        estimated = false;
        return 0;
    }
}

internal static class HawCoreScores
{
    private const string ScoreTypeName = "HawCore.CombatScoreSync";
    private const string ScoreMethodName = "TryGetPlayer";
    private const string TimingTypeName = "HawCore.CombatComboTiming";
    private const string WindowPropertyName = "WindowMs";
    private const long ProbeIntervalMs = 1000L;

    private delegate bool TryGetPlayerReader(ulong lookup, out int minor, out int elite, out int boss,
        out int totalPoints, out int hitPoints, out int killPoints, out long revision);
    private delegate int WindowReader();

    private static readonly Type[] ScoreSignature =
    {
        typeof(ulong), typeof(int).MakeByRefType(), typeof(int).MakeByRefType(), typeof(int).MakeByRefType(),
        typeof(int).MakeByRefType(), typeof(int).MakeByRefType(), typeof(int).MakeByRefType(), typeof(long).MakeByRefType(),
    };

    // Test seam only: when set, discovery scans these assemblies instead of the live AppDomain.
    internal static Func<IEnumerable<Assembly>> ProbeAssemblies { get; set; }

    private static TryGetPlayerReader _scoreReader;
    private static WindowReader _windowReader;
    private static long _nextProbeMs;
    private static int _frame = int.MinValue;
    private static ulong _lookup;
    private static ScoreBoard _board;
    private static bool _cached;

    internal static bool Attached => _scoreReader != null;

    // Round/level/plugin boundary: drop every cached authoritative value and the stale binding so the
    // next round can never show the previous one; the combo window returns to the baseline until resynced.
    internal static void Reset()
    {
        _cached = false;
        _frame = int.MinValue;
        _lookup = 0UL;
        _board = default;
        _scoreReader = null;
        _windowReader = null;
        _nextProbeMs = 0L;
        RoundScore.WindowMs = RoundScore.DefaultWindowMs;
    }

    // Persistent native counter row (KillCounterHud): authoritative cumulative counts and total when
    // HawCore serves this lookup, otherwise the existing local counts and estimates.
    internal static ScoreBoard Counter(ulong lookup, int frame, long nowMs,
        int minor, bool minorEst, int elite, bool eliteEst, int boss, bool bossEst, int total, bool totalEst)
        => Resolve(lookup, frame, nowMs, minor, minorEst, elite, eliteEst, boss, bossEst, total, totalEst);

    // Short-lived score hint (KillHud): reads the same per-frame board so both display paths agree,
    // while the hint itself keeps rendering only the local recent hit/streak effect.
    internal static ScoreBoard Hint(ulong lookup, int frame, long nowMs,
        int minor, bool minorEst, int elite, bool eliteEst, int boss, bool bossEst, int total, bool totalEst)
        => Resolve(lookup, frame, nowMs, minor, minorEst, elite, eliteEst, boss, bossEst, total, totalEst);

    private static ScoreBoard Resolve(ulong lookup, int frame, long nowMs,
        int minor, bool minorEst, int elite, bool eliteEst, int boss, bool bossEst, int total, bool totalEst)
    {
        // One live read per frame and lookup: both display paths (and every tier/score field) see the
        // exact same snapshot for that frame; the next frame and a lookup change read fresh values.
        if (_cached && frame == _frame && lookup == _lookup) return _board;
        ScoreBoard board;
        if (lookup != 0UL && TryReadLive(lookup, nowMs, out SharedScore shared))
        {
            // The trusted host cumulative replaces the local estimate outright: never added to it and
            // never clamped with Math.Max, so a downward correction and a legitimate zero are shown as-is.
            board = new ScoreBoard(shared.Minor, false, shared.Elite, false, shared.Boss, false,
                shared.Total, false, true, shared.Revision, shared.HitPoints, shared.KillPoints);
        }
        else
        {
            board = new ScoreBoard(minor, minorEst, elite, eliteEst, boss, bossEst, total, totalEst, false, 0L);
        }
        _frame = frame;
        _lookup = lookup;
        _board = board;
        _cached = true;
        return board;
    }

    private static bool TryReadLive(ulong lookup, long nowMs, out SharedScore score)
    {
        score = default;
        if (lookup == 0UL) return false;
        TryGetPlayerReader reader = _scoreReader;
        if (reader == null)
        {
            Probe(nowMs, null);
            reader = _scoreReader;
            if (reader == null) return false;
        }
        int minor, elite, boss, total, hitPoints, killPoints;
        long revision;
        bool found;
        try
        {
            found = reader(lookup, out minor, out elite, out boss, out total, out hitPoints, out killPoints, out revision);
        }
        catch
        {
            // A dead/gone reader is dropped and re-probed only after the bounded interval.
            _scoreReader = null;
            _nextProbeMs = nowMs + ProbeIntervalMs;
            return false;
        }
        if (!found) return false;
        var candidate = new SharedScore(minor, elite, boss, total, hitPoints, killPoints, revision);
        if (!candidate.Valid) return false;
        score = candidate;
        return true;
    }

    // Pushes the latest shared combo window (max full primary/secondary reload + 500 ms, minimum
    // 3000 ms, computed by HawCore) into the local scoring window. A missing/old core restores 3000 ms.
    internal static void SyncWindow() => SyncWindow(Environment.TickCount64, null);

    internal static void SyncWindow(long nowMs, IEnumerable<Assembly> assemblies)
    {
        WindowReader reader = _windowReader;
        if (reader == null)
        {
            Probe(nowMs, assemblies);
            reader = _windowReader;
        }
        int window = RoundScore.DefaultWindowMs;
        if (reader != null)
        {
            try
            {
                int reported = reader();
                if (reported > window) window = reported;
            }
            catch
            {
                _windowReader = null;
                _nextProbeMs = nowMs + ProbeIntervalMs;
            }
        }
        RoundScore.WindowMs = window;
    }

    private static void Probe(long nowMs, IEnumerable<Assembly> assemblies)
    {
        if (nowMs < _nextProbeMs) return;
        _nextProbeMs = nowMs + ProbeIntervalMs;
        IEnumerable<Assembly> source = assemblies
            ?? (ProbeAssemblies != null ? ProbeAssemblies() : AppDomain.CurrentDomain.GetAssemblies());
        if (source == null) return;
        foreach (Assembly assembly in source)
        {
            if (assembly == null) continue;
            if (_scoreReader == null)
            {
                Type scoreType = null;
                try { scoreType = assembly.GetType(ScoreTypeName, false); } catch { }
                if (scoreType != null && TryBindScore(scoreType, out TryGetPlayerReader scoreReader)) _scoreReader = scoreReader;
            }
            if (_windowReader == null)
            {
                Type timingType = null;
                try { timingType = assembly.GetType(TimingTypeName, false); } catch { }
                if (timingType != null && TryBindWindow(timingType, out WindowReader windowReader)) _windowReader = windowReader;
            }
            if (_scoreReader != null && _windowReader != null) return;
        }
    }

    // Type-matched binding: named type + exact public static signature, then a typed delegate.
    private static bool TryBindScore(Type type, out TryGetPlayerReader reader)
    {
        reader = null;
        MethodInfo method;
        try { method = type.GetMethod(ScoreMethodName, BindingFlags.Public | BindingFlags.Static, null, ScoreSignature, null); }
        catch { method = null; }
        if (method == null || method.ReturnType != typeof(bool) || method.ContainsGenericParameters) return false;
        try { reader = Delegate.CreateDelegate(typeof(TryGetPlayerReader), method) as TryGetPlayerReader; }
        catch { reader = null; }
        return reader != null;
    }

    private static bool TryBindWindow(Type type, out WindowReader reader)
    {
        reader = null;
        MethodInfo getter;
        try
        {
            PropertyInfo property = type.GetProperty(WindowPropertyName, BindingFlags.Public | BindingFlags.Static);
            getter = property != null && property.PropertyType == typeof(int) ? property.GetGetMethod(false) : null;
        }
        catch { getter = null; }
        if (getter == null || !getter.IsStatic || getter.ReturnType != typeof(int) || getter.GetParameters().Length != 0) return false;
        try { reader = Delegate.CreateDelegate(typeof(WindowReader), getter) as WindowReader; }
        catch { reader = null; }
        return reader != null;
    }
}
