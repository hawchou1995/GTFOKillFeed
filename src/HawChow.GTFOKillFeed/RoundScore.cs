using System;
using System.Collections.Generic;
using System.Globalization;

namespace HawChow.GTFOKillFeed;

internal readonly struct ScoreView
{
    internal readonly int Total, HitPoints, KillPoints, Streak;
    internal readonly float Alpha;
    internal readonly bool Estimated;
    internal ScoreView(int total, int hits, int kills, int streak, float alpha, bool estimated)
    { Total = total; HitPoints = hits; KillPoints = kills; Streak = streak; Alpha = alpha; Estimated = estimated; }

    internal string Counter => (Estimated ? "~" : "") + Total.ToString("N0", CultureInfo.InvariantCulture) + " PT";
    internal string Breakdown(bool zh)
    {
        string hit = HitPoints > 0 ? (zh ? "命中 +" : "HIT +") + HitPoints : "";
        if (Streak == 0) return hit;
        string kill = zh ? Streak switch { 1 => "击杀", 2 => "双杀", 3 => "三杀", 4 => "四杀", _ => Streak + " 连杀" }
            : Streak == 1 ? "KILL" : "KILL ×" + Streak;
        return hit + (hit.Length > 0 ? "    " : "") + kill + " +" + RoundScore.Bonus(Streak);
    }
}

// One local score per expedition. A burst spans consecutive events less than the shared window apart.
// The window is injectable at runtime (HawCore combo timing) and defaults to the 3000 ms baseline; hits,
// the kill chain and the View fade all read this one value.
internal sealed class RoundScore
{
    private struct Budget { internal long Damage; internal float Before, Remaining; }
    private readonly Dictionary<long, Budget> _health = new();
    private int _total, _hits, _kills, _chain;
    private double _fraction;
    private long _last = -1, _lastKill = -1;
    internal const int DefaultWindowMs = 3000;
    private static int _windowMs = DefaultWindowMs;
    internal static int WindowMs
    {
        get => _windowMs;
        set => _windowMs = value > 0 ? value : DefaultWindowMs;
    }

    internal void Reset()
    {
        _health.Clear(); _total = _hits = _kills = _chain = 0;
        _fraction = 0; _last = _lastKill = -1;
    }
    internal void Forget(long agent) => _health.Remove(agent);
    internal bool HasPoints => _total > 0;
    internal static int Bonus(int streak) => Math.Min(streak, 5) * 10;

    private void Start(long now)
    {
        int window = WindowMs;
        if (_last < 0 || now < _last || now - _last >= window) _hits = _kills = 0;
        if (_lastKill >= 0 && (now < _lastKill || now - _lastKill >= window)) _kills = 0;
        _last = now;
    }

    internal void Hit(long agent, long damage, float before, float after, float hit, long now, bool predicted)
    {
        if (agent == 0 || damage == 0 || !float.IsFinite(before) || before <= 0f || !float.IsFinite(after)
            || !float.IsFinite(hit) || hit <= 0f || after > before || (!predicted && after == before)) return;
        if (!_health.TryGetValue(agent, out Budget balance) || balance.Damage != damage || before > balance.Before)
            balance = new Budget { Damage = damage, Remaining = before };
        balance.Before = before;
        float remaining = Math.Min(before, balance.Remaining);
        // A delayed authoritative loss may cover damage already shown on a client. Only count the new portion.
        float lower = after < before ? Math.Max(0f, after) : Math.Max(0f, remaining - hit);
        float earned = Math.Max(0f, Math.Min(hit, remaining - lower));
        balance.Remaining = Math.Min(remaining, lower);
        _health[agent] = balance;
        _fraction += earned;
        int points = (int)Math.Min(int.MaxValue, Math.Floor(_fraction));
        if (points == 0) return;
        _fraction -= points;
        Start(now);
        _hits = KillCounterTotals.Saturate(_hits, points);
        _total = KillCounterTotals.Saturate(_total, points);
    }

    internal int Kill(long now)
    {
        Start(now);
        if (_lastKill < 0 || now < _lastKill || now - _lastKill >= WindowMs) _chain = 0;
        _lastKill = now;
        _chain = KillCounterTotals.Saturate(_chain, 1);
        int award = Bonus(_chain);
        _kills = KillCounterTotals.Saturate(_kills, award);
        _total = KillCounterTotals.Saturate(_total, award);
        return award;
    }

    // Undo the kill bonus an estimate received when the host attributes that death to another player.
    internal void RevertKill(int award)
    {
        if (award <= 0) return;
        _kills = Math.Max(0, _kills - award);
        _total = Math.Max(0, _total - award);
        if (_chain > 0) _chain--;
    }

    internal ScoreView View(long now, bool estimated)
    {
        int window = WindowMs;
        long age = now - _last;
        float alpha = _last < 0 || age < 0 || age >= window ? 0f : Math.Min(1f, (window - age) / 400f);
        bool recentKill = _lastKill >= 0 && now >= _lastKill && now - _lastKill < window;
        return new ScoreView(_total, _hits, recentKill ? _kills : 0, recentKill ? _chain : 0, alpha, estimated);
    }
}
