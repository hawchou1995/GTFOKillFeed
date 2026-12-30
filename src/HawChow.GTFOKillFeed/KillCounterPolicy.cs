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
//   * the run stays open while consecutive accepted hits are at most ClientWindowMs apart (idle timeout), so a
//     sustained fight against one life keeps accumulating; a gap longer than the window evicts the run entirely,
//     never merged into the next one;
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
    // 1.2.55 lifecycle: despawn must not erase a settled life before the host confirmation arrives.
    // Bounded ring of detached receipts keyed by GlobalID, cleared only at new-life / level boundaries.
    private const int MaxDetached = 256;
    private readonly System.Collections.Generic.Dictionary<ushort, DetachedEvidence> _detached = new();
    private readonly ushort[] _detachedRing = new ushort[MaxDetached];
    private int _detachedNext;
    private readonly int[] _refusals = new int[(int)ClientRefusal.Count];
    private int _observed, _candidates, _credited;
    private bool _inLevel;
    private readonly RoundScore _score = new();

    private struct DetachedEvidence
    {
        internal long AgentKey;
        internal KillTier Tier;
        internal KillEvidence Ticket;
        internal int ScoreAward;
        internal bool Estimated;
    }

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
        => NeedsSource(agent, damage, networkId, now, health, dealt, null);

    // 1.2.54: the lethal window is judged exactly like ObserveClientHit. While the same shot or a live LethalAt
    // anchor still owns the run, no new source is needed; once the anchor expired, a hit that reaches the baseline
    // on its own starts a fresh run and needs its own source ticket.
    internal bool NeedsSource(long agent, long damage, ushort networkId, long now, float health, float dealt, object volley)
    {
        lock (_gate)
        {
            if (!_inLevel || agent == 0 || damage == 0) return false;
            if (!_client.TryGetValue(agent, out var life)) return dealt >= health;
            if (now < life.LastAt) return false;
            if (life.Damage != damage || life.NetworkId != networkId) return dealt >= health;
            if (life.Closed) return false;
            if (life.Baseline != health) return dealt >= health;
            if (life.Lethal)
            {
                bool sameShot = volley != null && ReferenceEquals(volley, life.Volley);
                bool anchorLive = life.LethalAt <= now && now - life.LethalAt <= ClientWindowMs;
                if (sameShot || anchorLive) return false;
                return dealt >= health;
            }
            if (now - life.LastAt > ClientWindowMs) return dealt >= health;
            return (float)((double)life.Dealt + dealt) >= health;
        }
    }

    private struct ClientLife
    {
        internal long Damage;
        internal ushort NetworkId;
        internal float Baseline;   // positive health this run is measured against
        internal float Dealt;      // accumulated damage since the baseline, never above it
        internal long FirstAt;     // first hit of this run (receipt only); 0 is a real timestamp
        internal long LethalAt;    // moment the accumulator first reached the baseline (frozen)
        internal long LastAt;      // latest ACCEPTED hit of this run; a hit older than this is a clock regression
        internal object Volley;    // the shot this hit belonged to, so one trigger cannot re-anchor another
        internal KillTier Tier;
        internal bool Lethal, Closed, Estimated, StaleAuthorityPlaceholder;
        internal KillEvidence Ticket;
        internal int ScoreAward;     // exact score bonus an estimate contributed, for revocation
    }

    // ---- exact credit -----------------------------------------------------------------------------
    internal KillEvidence Add(KillTier tier, long agent = 0, long now = -1)
        => Add(tier, agent, now, out _);

    internal KillEvidence Add(KillTier tier, long agent, long now, out bool duplicate)
        => Add(tier, agent, now, 0, out duplicate);

    internal KillEvidence Add(KillTier tier, long agent, long now, ushort globalId, out bool duplicate)
    {
        duplicate = false;
        int i = (int)tier;
        if ((uint)i >= 3) return null;
        KillEvidence replace = null;
        lock (_gate)
        {
            // 1.2.55: one credited life stays credited even when both the original exact callback and
            // HawCore's authoritative event arrive for the same death.
            if (agent != 0 && _client.TryGetValue(agent, out var existing) && existing.Closed && !existing.Estimated)
            {
                duplicate = true;
                return null;
            }
            // An exact settlement of the same life retires its estimate, whatever tier it lands in.
            if (agent != 0 && _client.TryGetValue(agent, out var life))
            {
                if (life.Estimated) { _estimates[(int)life.Tier]--; replace = life.Ticket; }
                life.Estimated = false; life.Closed = true; life.Lethal = false;
                if (globalId != 0) life.NetworkId = globalId;
                _client[agent] = life;
            }
            else if (agent != 0)
            {
                // Remember an exact settlement by agent key so a later authority event or death
                // callback cannot count the same life a second time.
                _client[agent] = new ClientLife { Damage = -1, NetworkId = globalId, Closed = true };
            }
            if (_counts[i] < int.MaxValue) _counts[i]++;
            if (_inLevel && replace == null) _score.Kill(now < 0 ? Environment.TickCount64 : now);
            return replace;
        }
    }

    // ---- host-authoritative settlement (HawCore shared attribution) -------------------------------
    private bool TryFindLife(long agentKey, ushort globalId, out long key, out ClientLife life)
    {
        if (agentKey != 0 && _client.TryGetValue(agentKey, out life)
            && (globalId == 0 || life.NetworkId == 0 || life.NetworkId == globalId))
        {
            key = agentKey;
            return true;
        }
        if (globalId != 0)
        {
            foreach (var pair in _client)
            {
                if (pair.Value.NetworkId == globalId
                    && (!pair.Value.Closed || pair.Value.Estimated || pair.Value.StaleAuthorityPlaceholder))
                {
                    key = pair.Key;
                    life = pair.Value;
                    return true;
                }
            }
        }
        key = 0;
        life = default;
        return false;
    }

    internal bool SettleHostKill(KillTier tier, long agentKey, ushort globalId, long now, out KillEvidence replaced)
        => SettleHostKill(tier, agentKey, globalId, now, out replaced, out _);

    internal bool SettleHostKill(KillTier tier, long agentKey, ushort globalId, long now, out KillEvidence replaced, out GearCredit cardGear)
    {
        replaced = null;
        cardGear = default;
        int i = (int)tier;
        if ((uint)i >= 3) return false;
        lock (_gate)
        {
            if (!_inLevel) return false;
            if (TryFindLife(agentKey, globalId, out long key, out var life))
            {
                if (life.Closed)
                {
                    if (life.Estimated)
                    {
                        _estimates[(int)life.Tier]--;
                        replaced = life.Ticket;
                        life.Estimated = false;
                        life.ScoreAward = 0;
                    }
                    else if (!life.StaleAuthorityPlaceholder) return false; // a real exact credit: never award twice
                    // A StaleAuthorityPlaceholder is from a previous session/life of this GlobalID: replace it.
                }
                // 1.2.56: only this player's own live lethal candidate inside the lethal window carries its
                // gear into the host card; anything closed, expired, foreign or placeholder stays Unknown.
                else if (agentKey != 0 && key == agentKey && !life.StaleAuthorityPlaceholder
                    && globalId != 0 && life.NetworkId == globalId
                    && life.Lethal && life.Ticket != null && life.LethalAt <= now && now - life.LethalAt <= ClientWindowMs)
                    cardGear = life.Ticket.Source;
                life.Closed = true;
                life.Lethal = false;
                _client[key] = life;
            }
            else if (TryTakeDetached(agentKey, globalId, out var receipt))
            {
                // A settled life survived despawn: replace its estimate in place, or refuse a second exact credit.
                if (!receipt.Estimated) return false;
                if ((uint)receipt.Tier < 3 && _estimates[(int)receipt.Tier] > 0) _estimates[(int)receipt.Tier]--;
                replaced = receipt.Ticket;
            }
            else if (agentKey != 0)
            {
                // No local candidate at all: the host's own attribution still credits this life once.
                _client[agentKey] = new ClientLife { Damage = -1, NetworkId = globalId, Closed = true, StaleAuthorityPlaceholder = true };
            }
            if (replaced != null) cardGear = replaced.Source;
            if (_counts[i] < int.MaxValue) _counts[i]++;
            if (replaced == null) _score.Kill(now);
            return true;
        }
    }

    internal bool RevokeHostEstimate(long agentKey, ushort globalId, out KillEvidence revoked)
    {
        revoked = null;
        lock (_gate)
        {
            if (!TryFindLife(agentKey, globalId, out long key, out var life))
            {
                if (!TryTakeDetached(agentKey, globalId, out var receipt) || !receipt.Estimated) return false;
                if ((uint)receipt.Tier < 3 && _estimates[(int)receipt.Tier] > 0) _estimates[(int)receipt.Tier]--;
                _credited = Math.Max(0, _credited - 1);
                _score.RevertKill(receipt.ScoreAward);
                revoked = receipt.Ticket;
                return true;
            }
            // A closed candidate or exact credit has no estimate: close it without touching another life's
            // same-tier estimate, credited count, score or estimate card.
            if (life.Estimated)
            {
                int est = (int)life.Tier;
                if ((uint)est < 3 && _estimates[est] > 0) _estimates[est]--;
                _credited = Math.Max(0, _credited - 1);
                _score.RevertKill(life.ScoreAward);
                revoked = life.Ticket;
            }
            life.Estimated = false;
            life.Closed = true;
            life.Lethal = false;
            life.Ticket = null;
            life.ScoreAward = 0;
            _client[key] = life;
            return true;
        }
    }

    private void RememberDetached(long agentKey, ClientLife life)
    {
        if (life.NetworkId == 0) return;
        ushort gid = life.NetworkId;
        int slot = _detachedNext;
        if (_detached.Count >= MaxDetached && !_detached.ContainsKey(gid))
            for (int i = 0; i < MaxDetached; i++)
            {
                int candidate = (slot + i) % MaxDetached;
                ushort old = _detachedRing[candidate];
                if (old != 0 && _detached.Remove(old)) { slot = candidate; break; }
            }
        _detachedRing[slot] = gid;
        _detachedNext = (slot + 1) % MaxDetached;
        _detached[gid] = new DetachedEvidence
        {
            AgentKey = agentKey, Tier = life.Tier, Ticket = life.Ticket,
            ScoreAward = life.ScoreAward, Estimated = life.Estimated,
        };
    }
    private void ClearDetachedRing(ushort globalId)
    {
        if (globalId == 0) return;
        for (int i = 0; i < MaxDetached; i++) if (_detachedRing[i] == globalId) _detachedRing[i] = 0;
    }
    private bool TryTakeDetached(long agentKey, ushort globalId, out DetachedEvidence evidence)
    {
        if (globalId != 0 && _detached.TryGetValue(globalId, out evidence)
            && (agentKey == 0 || evidence.AgentKey == 0 || evidence.AgentKey == agentKey))
        {
            _detached.Remove(globalId);
            ClearDetachedRing(globalId);
            return true;
        }
        evidence = default;
        return false;
    }
    internal KillEvidence EstimateTicket(long agent)
    {
        lock (_gate)
            return agent != 0 && _client.TryGetValue(agent, out var life) && life.Estimated ? life.Ticket : null;
    }
    internal void ForgetDetachedLife(ushort globalId)
    {
        if (globalId == 0) return;
        lock (_gate) { _detached.Remove(globalId); ClearDetachedRing(globalId); }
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
            else if (now - life.LastAt > ClientWindowMs) Refuse(ClientRefusal.AccumulationExpired);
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
        => ConfirmClientDeath(agent, damage, networkId, now, tier, competingSource, out _, out _);

    internal bool ConfirmClientDeath(long agent, long damage, ushort networkId, long now, KillTier tier,
        bool competingSource, out KillEvidence ticket)
        => ConfirmClientDeath(agent, damage, networkId, now, tier, competingSource, out ticket, out _);

    internal bool ConfirmClientDeath(long agent, long damage, ushort networkId, long now, KillTier tier,
        bool competingSource, out KillEvidence ticket, out ClientRefusal refusal)
    {
        ticket = null;
        refusal = ClientRefusal.InvalidInput;
        int i = (int)tier;
        lock (_gate)
        {
            if (!_inLevel) { Refuse(refusal = ClientRefusal.ConfirmNotInLevel); return false; }
            if ((uint)i >= 3) { Refuse(refusal = ClientRefusal.ConfirmBadTier); return false; }
            if (!_client.TryGetValue(agent, out var life)) { Refuse(refusal = ClientRefusal.ConfirmNoLife); return false; }
            if (life.Closed) { Refuse(refusal = ClientRefusal.ConfirmClosed); return false; }
            if (life.Damage != damage || life.NetworkId != networkId)
            {
                Refuse(refusal = ClientRefusal.ConfirmIdentityMismatch);
                return false;
            }
            // The confirmation may not predate the latest hit this life accepted. Unlike the accumulation paths this
            // refusal does NOT close the life: a clock that went backwards is an artifact, not a verdict on the kill.
            if (now < life.LastAt) { Refuse(refusal = ClientRefusal.TimeRegressed); return false; }

            double age = life.Lethal ? (double)now - life.LethalAt : double.MaxValue;
            bool credit = !competingSource && life.Lethal && age >= 0d && age <= ClientWindowMs;
            if (competingSource) refusal = ClientRefusal.ConfirmCompetingSource;
            else if (!life.Lethal) refusal = ClientRefusal.ConfirmNoLethal;
            else if (age < 0d || age > ClientWindowMs) refusal = ClientRefusal.ConfirmWindowExpired;
            if (!credit) Refuse(refusal);
            // Closed either way: one life can be confirmed once, credited or not, and a second death callback for the
            // same life (InstantDead followed by OnDead) can never take a second count.
            life.Closed = true; life.Tier = tier; life.Lethal = false;
            life.Estimated = credit && _estimates[i] < int.MaxValue;
            if (life.Estimated)
            {
                _estimates[i]++; _credited++;
                ticket = life.Ticket;
                life.ScoreAward = _score.Kill(now);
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
        lock (_gate)
        {
            // Despawn may precede the host confirmation: keep a bounded receipt for a settled life
            // so the shared entry can replace or revoke it instead of counting it a second time.
            if (_client.TryGetValue(agent, out var life) && life.Closed && (life.Estimated || life.NetworkId != 0))
                RememberDetached(agent, life);
            _client.Remove(agent); _score.Forget(agent);
        }
    }
    internal void EnterLevel()
    {
        lock (_gate)
        {
            _inLevel = true;
            _observed = _candidates = _credited = 0;
            _detached.Clear(); _detachedNext = 0; Array.Clear(_detachedRing, 0, _detachedRing.Length);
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
            _detached.Clear(); _detachedNext = 0; Array.Clear(_detachedRing, 0, _detachedRing.Length);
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
    // 1.2.54: a settlement may publish a client candidate while the enemy is still alive, or when the hit started
    // against a valid living target (start-of-hit evidence) and the same life is still being settled. A target that
    // was already dead at hit start, a recycled/changed identity or an unknown network id can never publish this
    // way; the candidate still needs the real death callback (same agent/damage/network id) to confirm it.
    internal static bool PublishableAtSettlement(bool aliveAtSettlement, bool aliveAtHitStart, bool sameAgent,
        bool sameDamage, bool sameNetworkId)
        => aliveAtSettlement || (aliveAtHitStart && sameAgent && sameDamage && sameNetworkId);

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
