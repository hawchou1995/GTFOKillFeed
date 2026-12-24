using System;
using System.Globalization;
using System.Text;

namespace HawChow.GTFOKillFeed;

// Why one client hit did not become a count, plus the two decisions that silently replace a run. The set is closed on
// purpose: the HUD never prints one line per event, and the level-end summary prints these group totals once (see
// SnapshotTotals), so a systematic refusal can never hide behind a quiet log.
internal enum ClientRefusal
{
    InvalidInput = 0,
    NotInLevel,
    ClosedLife,
    OtherGeneration,
    AccumulationExpired,
    TimeRegressed,
    BaselineRebuilt,
    StaleCandidateReplaced,
    ConfirmNotInLevel,
    ConfirmBadTier,
    ConfirmNoLife,
    ConfirmClosed,
    ConfirmIdentityMismatch,
    ConfirmCompetingSource,
    ConfirmNoLethal,
    ConfirmWindowExpired,
    Count,
}

// The host's lethal credit stays exact. Client estimates only affect these HUD totals.
//
// 1.2.38 accumulation contract (replaces the single-volley rule that made every multi-hit client kill uncountable):
//   * one life = one (agent, damage component, network id) generation with a positive health BASELINE;
//   * every local positive-damage hit against that same baseline accumulates, whatever volley it came from - a
//     different non-null volley and a null volley both accumulate, pellets of one shot are still summed one by one;
//   * the run is bounded: from the FIRST hit to the latest one at most ClientWindowMs, so the window cannot roll
//     forward forever. An expired run is evicted entirely, never merged into the next one;
//   * a positive-baseline change REBUILDS the run outright instead of adjusting it. Whatever we accumulated was
//     measured against a value that no longer exists; rebuilding can neither double-count damage the sync already
//     applied nor accumulate old hits across a heal;
//   * once the accumulated damage first reaches the baseline, that moment is frozen as LethalAt. A later pellet of the
//     SAME shot can never move it, and nothing moves it while that anchor is still live;
//   * when the anchor has expired and the enemy is demonstrably still alive (another hit just arrived), the stale
//     candidate is dropped and the new hit starts its own run. If that hit is not lethal on its own, nothing is
//     credited for it - a dead candidate is never resurrected and never blocks the next one.
// A credit is still granted at most once per life, and any exact settlement replaces the estimate.
internal sealed class KillCounterTotals
{
    internal const long ClientWindowMs = 750;

    private readonly object _gate = new();
    private readonly int[] _counts = new int[3], _estimates = new int[3];
    private readonly System.Collections.Generic.Dictionary<long, ClientLife> _client = new();
    private readonly int[] _refusals = new int[(int)ClientRefusal.Count];
    private int _observed, _candidates, _credited;
    private bool _inLevel;
    private readonly RoundScore _score = new();

    internal ScoreView Score(long now)
    {
        lock (_gate) return _score.View(now, _estimates[0] != 0 || _estimates[1] != 0 || _estimates[2] != 0);
    }

    internal void ScoreHit(long agent, long damage, float before, float after, float hit, long now, bool predicted)
    {
        lock (_gate) if (_inLevel) _score.Hit(agent, damage, before, after, hit, now, predicted);
    }

    // Cheap precheck for the costlier interop read. ObserveClientHit remains the only writer.
    internal bool NeedsSource(long agent, long damage, ushort networkId, long now, float health, float dealt)
    {
        lock (_gate)
        {
            if (!_inLevel || agent == 0 || damage == 0) return false;
            if (!_client.TryGetValue(agent, out var life)) return dealt >= health;
            if (now < life.LastAt) return false;
            if (life.Damage != damage || life.NetworkId != networkId) return dealt >= health;
            if (life.Closed) return false;
            if (life.Baseline != health || now - life.FirstAt > ClientWindowMs) return dealt >= health;
            return !life.Lethal && (float)((double)life.Dealt + dealt) >= health;
        }
    }

    private struct ClientLife
    {
        internal long Damage;
        internal ushort NetworkId;
        internal float Baseline;   // positive health this run is measured against
        internal float Dealt;      // accumulated damage since the baseline, never above it
        internal long FirstAt;     // first hit of this run (window start); 0 is a real timestamp
        internal long LethalAt;    // moment the accumulator first reached the baseline (frozen)
        internal long LastAt;      // latest ACCEPTED hit of this run; a hit older than this is a clock regression
        internal object Volley;    // the shot this hit belonged to, so one trigger cannot re-anchor another
        internal KillTier Tier;
        internal bool Lethal, Closed, Estimated;
        internal KillEvidence Ticket;
    }

    // ---- exact credit -----------------------------------------------------------------------------
    internal KillEvidence Add(KillTier tier, long agent = 0, long now = -1)
    {
        int i = (int)tier;
        if ((uint)i >= 3) return null;
        KillEvidence replace = null;
        lock (_gate)
        {
            // An exact settlement of the same life retires its estimate, whatever tier it lands in.
            if (agent != 0 && _client.TryGetValue(agent, out var life))
            {
                if (life.Estimated) { _estimates[(int)life.Tier]--; replace = life.Ticket; }
                life.Estimated = false; life.Closed = true; life.Lethal = false;
                _client[agent] = life;
            }
            if (_counts[i] < int.MaxValue) _counts[i]++;
            if (_inLevel && replace == null) _score.Kill(now < 0 ? Environment.TickCount64 : now);
            return replace;
        }
    }

    // ---- client observation -----------------------------------------------------------------------
    // Returns true when this hit made (or had already made) the accumulated damage reach the baseline, i.e. when a
    // later death may be credited. It never credits anything by itself.
    internal bool ObserveClientHit(long agent, long damage, ushort networkId, long now, float health, float dealt,
        object volley, GearCredit source = default, bool weak = false)
    {
        if (agent == 0 || damage == 0 || !float.IsFinite(health) || health <= 0 || !float.IsFinite(dealt) || dealt <= 0)
        {
            Refuse(ClientRefusal.InvalidInput);
            return false;
        }
        lock (_gate)
        {
            if (!_inLevel) { Refuse(ClientRefusal.NotInLevel); return false; }
            bool known = _client.TryGetValue(agent, out var life);

            // Reject an older observation before it can replace a newer life on a recycled pointer.
            if (known && now < life.LastAt) { Refuse(ClientRefusal.TimeRegressed); return false; }
            if (!known || life.Damage != damage || life.NetworkId != networkId)
            {
                // A genuinely new life is independent of Closed and keeps the old estimate in totals.
                if (known) Refuse(ClientRefusal.OtherGeneration);
            }
            else if (life.Closed) { Refuse(ClientRefusal.ClosedLife); return false; }
            else if (life.Baseline != health) Refuse(ClientRefusal.BaselineRebuilt);
            else if (life.Lethal)
            {
                bool sameShot = volley != null && ReferenceEquals(volley, life.Volley);
                bool anchorLive = life.LethalAt <= now && now - life.LethalAt <= ClientWindowMs;
                if (sameShot || anchorLive)
                {
                    // A pellet may advance the observation clock, never the lethal anchor.
                    life.LastAt = now;
                    _client[agent] = life;
                    return true;
                }
                Refuse(ClientRefusal.StaleCandidateReplaced);
            }
            else if (now - life.FirstAt > ClientWindowMs) Refuse(ClientRefusal.AccumulationExpired);
            else
            {
                life.Dealt = (float)Math.Min((double)life.Baseline, (double)life.Dealt + dealt);
                life.Volley = volley;
                life.LastAt = now;
                life.Lethal = life.Dealt >= life.Baseline;
                if (life.Lethal) life.LethalAt = now;
                return Store(agent, life, life.Lethal, source, weak);
            }
            // First observation, changed baseline/identity, or expired window: carry no damage over.
            life = NewRun(damage, networkId, health, dealt, now, volley);
            return Store(agent, life, life.Lethal, source, weak);
        }
    }

    // One fresh run measured against `health`. `now` is stored verbatim: 0 is a valid timestamp.
    private static ClientLife NewRun(long damage, ushort networkId, float health, float dealt, long now, object volley)
    {
        var run = new ClientLife
        {
            Damage = damage, NetworkId = networkId, Baseline = health, FirstAt = now, LastAt = now, Volley = volley,
        };
        run.Dealt = (float)Math.Min((double)health, (double)dealt);
        run.Lethal = run.Dealt >= health;
        if (run.Lethal) run.LethalAt = now;
        return run;
    }

    private bool Store(long agent, ClientLife life, bool becameCandidate, GearCredit source, bool weak)
    {
        _observed++;
        if (becameCandidate) { _candidates++; life.Ticket = new KillEvidence(source, weak); }
        _client[agent] = life;
        return life.Lethal;
    }

    // The death confirmation. `competingSource` is the caller's proof that a KNOWN non-local source owns this
    // lethal hit: the candidate is revoked (the life is closed for good) and nothing is credited.
    internal bool ConfirmClientDeath(long agent, long damage, ushort networkId, long now, KillTier tier, bool competingSource)
        => ConfirmClientDeath(agent, damage, networkId, now, tier, competingSource, out _);

    internal bool ConfirmClientDeath(long agent, long damage, ushort networkId, long now, KillTier tier,
        bool competingSource, out KillEvidence ticket)
    {
        ticket = null;
        int i = (int)tier;
        lock (_gate)
        {
            if (!_inLevel) { Refuse(ClientRefusal.ConfirmNotInLevel); return false; }
            if ((uint)i >= 3) { Refuse(ClientRefusal.ConfirmBadTier); return false; }
            if (!_client.TryGetValue(agent, out var life)) { Refuse(ClientRefusal.ConfirmNoLife); return false; }
            if (life.Closed) { Refuse(ClientRefusal.ConfirmClosed); return false; }
            if (life.Damage != damage || life.NetworkId != networkId)
            {
                Refuse(ClientRefusal.ConfirmIdentityMismatch);
                return false;
            }
            // The confirmation may not predate the latest hit this life accepted. Unlike the accumulation paths this
            // refusal does NOT close the life: a clock that went backwards is an artifact, not a verdict on the kill.
            if (now < life.LastAt) { Refuse(ClientRefusal.TimeRegressed); return false; }

            double age = life.Lethal ? (double)now - life.LethalAt : double.MaxValue;
            bool credit = !competingSource && life.Lethal && age >= 0d && age <= ClientWindowMs;
            if (competingSource) Refuse(ClientRefusal.ConfirmCompetingSource);
            else if (!life.Lethal) Refuse(ClientRefusal.ConfirmNoLethal);
            else if (age < 0d || age > ClientWindowMs) Refuse(ClientRefusal.ConfirmWindowExpired);
            // Closed either way: one life can be confirmed once, credited or not, and a second death callback for the
            // same life (InstantDead followed by OnDead) can never take a second count.
            life.Closed = true; life.Tier = tier; life.Lethal = false;
            life.Estimated = credit && _estimates[i] < int.MaxValue;
            if (life.Estimated)
            {
                _estimates[i]++; _credited++;
                ticket = life.Ticket;
                _score.Kill(now);
            }
            _client[agent] = life;
            return life.Estimated;
        }
    }

    // Does this life still hold an uncredited lethal candidate? The pending-death completion asks BEFORE it confirms,
    // so a settlement that cannot publish may never close a candidate the asynchronous path could still use.
    internal bool HasClientCandidate(long agent)
    {
        lock (_gate)
        {
            return _client.TryGetValue(agent, out var life) && !life.Closed && life.Lethal
                   && life.Baseline > 0f && life.Dealt >= life.Baseline;
        }
    }
    internal void ForgetClientLife(long agent)
    {
        lock (_gate) { _client.Remove(agent); _score.Forget(agent); }
    }
    internal void EnterLevel()
    {
        lock (_gate)
        {
            _inLevel = true;
            _observed = _candidates = _credited = 0;
            Array.Clear(_refusals, 0, _refusals.Length);
        }
    }
    internal int Get(KillTier tier) => Get(tier, out _);
    internal int Get(KillTier tier, out bool estimated)
    {
        int i = (int)tier;
        lock (_gate)
        {
            estimated = (uint)i < 3 && _estimates[i] != 0;
            return (uint)i < 3 ? Saturate(_counts[i], _estimates[i]) : 0;
        }
    }
    internal void Reset()
    {
        lock (_gate)
        {
            _inLevel = false; _client.Clear();
            _score.Reset();
            Array.Clear(_counts, 0, _counts.Length); Array.Clear(_estimates, 0, _estimates.Length);
            _observed = _candidates = _credited = 0;
            Array.Clear(_refusals, 0, _refusals.Length);
        }
    }

    // ---- bounded diagnostics ----------------------------------------------------------------------
    // One snapshot per level, taken by the caller at level end. Nothing here is called per hit.
    internal void SnapshotTotals(out int minor, out int elite, out int boss,
        out int estMinor, out int estElite, out int estBoss,
        out int observed, out int candidates, out int credited, out string refusals)
    {
        lock (_gate)
        {
            // Same saturating addition Get() uses: an exact count at int.MaxValue plus an estimate must report the
            // ceiling, never a negative number produced by int overflow.
            minor = Saturate(_counts[0], _estimates[0]);
            elite = Saturate(_counts[1], _estimates[1]);
            boss = Saturate(_counts[2], _estimates[2]);
            estMinor = _estimates[0]; estElite = _estimates[1]; estBoss = _estimates[2];
            observed = _observed; candidates = _candidates; credited = _credited;
            refusals = DescribeRefusals();
        }
    }

    internal static int Saturate(int exact, int estimated)
        => (int)Math.Min(int.MaxValue, (long)exact + (long)estimated);

    internal bool HasActivity
    {
        get
        {
            lock (_gate)
            {
                if (_score.HasPoints || _observed != 0 || _credited != 0 || _candidates != 0) return true;
                if (_counts[0] != 0 || _counts[1] != 0 || _counts[2] != 0) return true;
                for (int i = 0; i < _refusals.Length; i++) if (_refusals[i] != 0) return true;
                return false;
            }
        }
    }

    private string DescribeRefusals()
    {
        var text = new StringBuilder();
        for (int i = 0; i < _refusals.Length; i++)
        {
            if (_refusals[i] == 0) continue;
            if (text.Length > 0) text.Append(',');
            text.Append(ShortName((ClientRefusal)i)).Append(':').Append(_refusals[i].ToString(CultureInfo.InvariantCulture));
        }
        return text.Length == 0 ? "none" : text.ToString();
    }

    private static string ShortName(ClientRefusal refusal)
        => refusal switch
        {
            ClientRefusal.InvalidInput => "invalid",
            ClientRefusal.NotInLevel => "lobby",
            ClientRefusal.ClosedLife => "closed",
            ClientRefusal.OtherGeneration => "other-gen",
            ClientRefusal.AccumulationExpired => "acc-expired",
            ClientRefusal.TimeRegressed => "time-back",
            ClientRefusal.BaselineRebuilt => "baseline-rebuilt",
            ClientRefusal.StaleCandidateReplaced => "stale-replaced",
            ClientRefusal.ConfirmNotInLevel => "kill-lobby",
            ClientRefusal.ConfirmBadTier => "kill-tier",
            ClientRefusal.ConfirmNoLife => "kill-no-life",
            ClientRefusal.ConfirmClosed => "kill-closed",
            ClientRefusal.ConfirmIdentityMismatch => "kill-identity",
            ClientRefusal.ConfirmCompetingSource => "kill-competing",
            ClientRefusal.ConfirmNoLethal => "kill-not-lethal",
            ClientRefusal.ConfirmWindowExpired => "kill-expired",
            _ => "other",
        };

    private void Refuse(ClientRefusal refusal)
    {
        int i = (int)refusal;
        if ((uint)i >= (uint)_refusals.Length) return;
        if (_refusals[i] < int.MaxValue) _refusals[i]++;
    }

    internal static string Format(int value, bool estimated = false) => (estimated && value > 0 ? "~" : "") + Math.Max(0, value).ToString(CultureInfo.InvariantCulture);
}

internal readonly struct KillCounterLayout
{
    internal readonly float X, Y, Scale, Width, Height;
    internal KillCounterLayout(float x, float y, float scale, float width, float height)
    { X = x; Y = y; Scale = scale; Width = width; Height = height; }
}

internal static class KillCounterPolicy
{
    internal const float Icon = 20f, Font = 14f, IconGap = 4f, GroupGap = 12f, BelowGap = 6f;
    internal static float GroupWidth(float textWidth) => Icon + IconGap + Math.Max(Font, textWidth);
    internal static bool TryLayout(float right, float bottom, float desiredScale, float contentWidth,
        float screenWidth, float screenHeight, out KillCounterLayout layout)
    {
        layout = default;
        if (!Finite(right) || !Finite(bottom) || !Finite(desiredScale) || !Finite(contentWidth)
            || !Finite(screenWidth) || !Finite(screenHeight) || screenWidth < 32 || screenHeight < 32
            || right < 24 || right > screenWidth - 2 || bottom < 0 || bottom >= screenHeight || contentWidth <= 0) return false;
        float scale = Math.Min(Math.Max(desiredScale, 0.7f), 2f);
        scale = Math.Min(scale, (right - 8f) / contentWidth);
        float y = bottom + BelowGap * scale;
        if (scale < 0.35f || y + Icon * scale > screenHeight - 4f) return false;
        layout = new KillCounterLayout(right - contentWidth * scale, y, scale, contentWidth * scale, Icon * scale);
        return true;
    }
    private static bool Finite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);
}
