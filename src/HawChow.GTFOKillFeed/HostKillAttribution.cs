using System;
using System.Collections.Generic;

namespace HawChow.GTFOKillFeed;

// One host-authoritative death delivered through HawCore's Consumer.SubscribeHostKills callback.
// The signature matches the fixed contract; no game or HawCore compile-time dependency is used.
internal readonly struct HostKillEvent
{
    internal readonly long SessionToken;
    internal readonly long Seq;
    internal readonly ushort GlobalId;
    internal readonly ulong KillerLookup;
    internal readonly float MaxHealth;
    internal readonly byte Cause;
    internal readonly bool IsScout;
    internal readonly sbyte Sleeping;
    internal readonly bool Remote;

    internal HostKillEvent(long sessionToken, long seq, ushort globalId, ulong killerLookup, float maxHealth,
        byte cause, bool isScout, sbyte sleeping, bool remote)
    {
        SessionToken = sessionToken;
        Seq = seq;
        GlobalId = globalId;
        KillerLookup = killerLookup;
        MaxHealth = maxHealth;
        Cause = cause;
        IsScout = isScout;
        Sleeping = sleeping;
        Remote = remote;
    }
}

internal enum HostKillOutcome
{
    Ignored,
    LocalExact,
    ReplacedEstimate,
    DuplicateExact,
    OtherAttribution,
    RemoteConfirmed,
}

internal readonly struct HostKillVerdict
{
    internal readonly HostKillOutcome Outcome;
    internal readonly KillTier Tier;
    internal readonly KillEvidence Replaced;
    internal readonly bool Counted;
    internal readonly GearCredit CardGear;

    internal HostKillVerdict(HostKillOutcome outcome, KillTier tier, KillEvidence replaced, bool counted,
        GearCredit cardGear = default)
    {
        Outcome = outcome;
        Tier = tier;
        Replaced = replaced;
        Counted = counted;
        CardGear = cardGear;
    }
}

// 1.2.56: a host-authoritative local melee kill carries cause=Melee but no weapon identity. It can be
// resolved only from the local player's own GearMelee slot (or the hit snapshot an estimate already
// captured), never from the currently held weapon. Bullet/sentry gear comes from the settled verdict;
// other causes and other players stay Unknown.
internal static class HostKillMeleeSource
{
    internal const byte CauseMelee = 2; // HawCore HostKillWire.CauseMelee
    internal static bool ShouldResolve(byte cause, bool localKill, GearOrigin replacedOrigin)
        => localKill && cause == CauseMelee
           && (replacedOrigin == GearOrigin.Unknown || replacedOrigin == GearOrigin.Melee);
    internal static GearCredit Choose(GearCredit replaced, GearCredit slot)
    {
        if (replaced.Origin != GearOrigin.Unknown && replaced.Origin != GearOrigin.Melee) return replaced;
        bool replacedMelee = replaced.Origin == GearOrigin.Melee;
        if (replacedMelee && replaced.IconKey != null) return replaced;
        if (slot.Origin != GearOrigin.Melee || slot.IconKey == null) return replacedMelee ? replaced : default;
        if (!replacedMelee) return slot;
        if (string.IsNullOrEmpty(replaced.Name)) return slot;
        if (!string.Equals(replaced.Name, slot.Name, StringComparison.Ordinal)) return replaced;
        return replaced.WithIdentity(slot.GearChecksum, slot.IconPath);
    }
    // Same-backpack range fallback: a readable item checksum wins, otherwise GearIDRange may fill it.
    internal static uint PreferChecksum(uint itemChecksum, uint rangeChecksum)
        => itemChecksum != 0u ? itemChecksum : rangeChecksum;
}

// 1.2.55: shared HawCore host-kill attribution on the KillFeed side.
// Every event arriving here was already validated by HawCore: the active host's own capture
// (remote=false, HostKillCaptureActive=true) or a network kill event accepted by that host
// (remote=true, including on guests whose HostKillCaptureActive is false). Guests still estimate
// instantly; a later host confirmation credits a missing local kill or replaces the estimate in
// place. A host attribution to another player revokes only the matching estimate. Exact-first /
// estimate-first / original exact callback all funnel through KillCounterTotals so a single death
// can never be counted, scored or replayed twice. Session token, monotone seq and GlobalID life
// scoping handle round changes, host migration, plugin reloads and GlobalID reuse.
internal sealed class HostKillAttribution
{
    private readonly KillCounterTotals _counters;
    private readonly Func<ushort, long> _agentKeyForGlobalId;
    private readonly Func<long> _now;
    private readonly HashSet<ushort> _settled = new HashSet<ushort>();
    private Func<float, KillTier> _tierOf;
    private long _sessionToken, _lastSeq;
    private bool _captureActive;
    private ulong _localLookup;

    public HostKillAttribution(KillCounterTotals counters, Func<ushort, long> agentKeyForGlobalId, Func<long> now)
    {
        _counters = counters;
        _agentKeyForGlobalId = agentKeyForGlobalId;
        _now = now;
    }

    public void Configure(bool captureActive, ulong localLookup)
    {
        _captureActive = captureActive;
        _localLookup = localLookup;
    }

    internal bool LocalLookupReady => _localLookup != 0;

    public void ConfigureTier(Func<float, KillTier> tierOf) => _tierOf = tierOf;

    public void Reset()
    {
        _settled.Clear();
        _sessionToken = 0;
        _lastSeq = 0;
    }

    // A spawned life may reuse a GlobalID from an earlier session or a despawned enemy.
    public void BeginLife(ushort globalId)
    {
        if (globalId != 0) { _settled.Remove(globalId); _counters.ForgetDetachedLife(globalId); }
    }
    public void EndLife(ushort globalId) { if (globalId != 0) _settled.Remove(globalId); }

    public HostKillVerdict Accept(HostKillEvent e)
    {
        if (e.SessionToken == 0 || e.Seq <= 0
            || !float.IsFinite(e.MaxHealth) || e.MaxHealth <= 0f || e.Cause > 6 || e.Sleeping < -1 || e.Sleeping > 1)
            return default;
        // Only the active host delivers local events; a guest consumes validated remote events.
        // An unready local lookup never consumes an event or misattributes an unknown killer.
        if (_localLookup == 0 || (!e.Remote && !_captureActive)) return default;
        // A zero GlobalID is credible only for the host's own local callback; remote zero is refused.
        if (e.GlobalId == 0 && (e.Remote || !_captureActive)) return default;

        if (_sessionToken != e.SessionToken)
        {
            _sessionToken = e.SessionToken;
            _lastSeq = 0;
            _settled.Clear();
        }
        if (e.Seq <= _lastSeq) return default;
        _lastSeq = e.Seq;

        long agentKey = e.GlobalId != 0 && _agentKeyForGlobalId != null ? _agentKeyForGlobalId(e.GlobalId) : 0L;
        bool local = e.KillerLookup == _localLookup;
        if (!local)
        {
            if (e.GlobalId == 0) return default;
            _settled.Add(e.GlobalId);
            _counters.RevokeHostEstimate(agentKey, e.GlobalId, out KillEvidence revoked);
            return new HostKillVerdict(HostKillOutcome.OtherAttribution, KillTier.Minor, revoked, false);
        }
        // Zero GlobalID deaths are deduplicated by session token + monotone seq, never by a shared zero key.
        if (e.GlobalId != 0 && !_settled.Add(e.GlobalId)) return default;

        KillTier tier = _tierOf != null ? _tierOf(e.MaxHealth) : ClassifyTier(e.MaxHealth);
        long now = _now != null ? _now() : Environment.TickCount64;
        if (!_counters.SettleHostKill(tier, agentKey, e.GlobalId, now, out KillEvidence replaced, out GearCredit settledGear))
            return new HostKillVerdict(HostKillOutcome.DuplicateExact, tier, null, false);
        GearCredit cardGear = HostCardGear(e.Cause, settledGear);
        if (cardGear.Origin == GearOrigin.Unknown) cardGear = HostToolCardGear(e.Cause, agentKey, e.GlobalId, now);
        return new HostKillVerdict(replaced != null ? HostKillOutcome.ReplacedEstimate : HostKillOutcome.LocalExact,
            tier, replaced, true, cardGear);
    }

    // 1.2.56: the host event names only the damage cause (1 bullet, 6 sentry). A mismatched weapon origin
    // or any other cause never borrows gear identity. 1.2.62: explosion (3) belongs to mine gear only.
    private static GearCredit HostCardGear(byte cause, GearCredit gear)
    {
        if (cause == 1) return gear.Origin == GearOrigin.Primary || gear.Origin == GearOrigin.Special ? gear : default;
        if (cause == 3) return gear.Origin == GearOrigin.Mine ? gear : default;
        if (cause == 6) return gear.Origin == GearOrigin.Sentry ? gear : default;
        return default;
    }

    // 1.2.63: fallback only when the settled gear did not already match the cause. Sentry (6) uses
    // this player's unique observed own-sentry gear; explosion (3) uses only gear recorded for this
    // same enemy life's matched explosion event. Every other cause and identity stays Unknown.
    private static GearCredit HostToolCardGear(byte cause, long agentKey, ushort globalId, long now)
    {
        if (cause == 6) return HostToolGear.ResolveSentry();
        if (cause == 3)
        {
            GearCredit mine = HostToolGear.TakeEnemyExplosion(agentKey, globalId, now);
            return mine.Origin == GearOrigin.Mine ? mine : new GearCredit(GearOrigin.Explosion);
        }
        return default;
    }

    private static KillTier ClassifyTier(float maxHealth)
    {
        var bounds = KillPolicy.ResolveTierBoundaries(KillDefaults.MinorHealthThreshold,
            KillPolicy.DefaultHeavyHealthThreshold);
        return KillPolicy.ClassifyTier(maxHealth, bounds);
    }
}

// 1.2.63: only gear identities this client observed on its own owner-local tool events. Sentry
// gear comes from the actual firing sentry core; mine gear comes from the actual detonated mine
// instance and only reaches a cause=3 kill through that same enemy life's explosion event with a
// matching nonzero gearCategoryId. Held weapon/backpack slots, damage values, timing proximity,
// zero checksums and conflicting identities never supply an icon.
internal static class HostToolGear
{
    private const int MaxMines = 8, MaxEnemyExplosions = 64;
    private static readonly object Gate = new object();
    private static bool _sentrySeen, _sentryAmbiguous;
    private static uint _sentryChecksum;
    private static GearCredit _sentry;
    private static readonly uint[] _mineCategory = new uint[MaxMines];
    private static readonly uint[] _mineChecksum = new uint[MaxMines];
    private static readonly GearCredit[] _mineCredit = new GearCredit[MaxMines];
    private static int _mineCount;
    private static bool _mineOverflow;
    private struct EnemyExplosion { internal long AgentKey; internal ushort GlobalId; internal GearCredit Credit; internal long At; }
    private static readonly EnemyExplosion[] _enemyExplosions = new EnemyExplosion[MaxEnemyExplosions];
    private static int _enemyNext;

    internal static void Reset()
    {
        lock (Gate)
        {
            _sentrySeen = false; _sentryAmbiguous = false; _sentryChecksum = 0u; _sentry = default;
            Array.Clear(_mineCategory, 0, _mineCategory.Length);
            Array.Clear(_mineChecksum, 0, _mineChecksum.Length);
            Array.Clear(_mineCredit, 0, _mineCredit.Length);
            _mineCount = 0; _mineOverflow = false;
            Array.Clear(_enemyExplosions, 0, _enemyExplosions.Length);
            _enemyNext = 0;
        }
    }

    private static bool Usable(GearOrigin origin, GearCredit credit)
        => credit.Origin == origin && (credit.GearChecksum == 0u || !string.IsNullOrEmpty(credit.IconKey));

    internal static void ObserveSentry(GearCredit credit)
    {
        if (!Usable(GearOrigin.Sentry, credit)) return;
        lock (Gate)
        {
            if (!_sentrySeen) { _sentrySeen = true; _sentryChecksum = credit.GearChecksum; _sentry = credit; return; }
            if (credit.GearChecksum == 0u) { if (_sentryChecksum == 0u) _sentry = credit; return; }
            if (_sentryChecksum == 0u) { _sentryChecksum = credit.GearChecksum; _sentry = credit; return; }
            if (credit.GearChecksum == _sentryChecksum) _sentry = credit;
            else _sentryAmbiguous = true;
        }
    }

    // 1.2.63 review: the sentry fire hot path asks first; an already recorded piece needs no new
    // icon request or disk probe for every bullet.
    internal static bool SentryKnown(uint checksum)
    {
        lock (Gate)
            return _sentrySeen && (_sentryAmbiguous || checksum == _sentryChecksum);
    }

    internal static void ObserveMine(uint category, GearCredit credit)
    {
        if (category == 0u || !Usable(GearOrigin.Mine, credit)) return;
        lock (Gate)
        {
            for (int i = 0; i < _mineCount; i++)
            {
                if (_mineCategory[i] != category) continue;
                if (_mineChecksum[i] == credit.GearChecksum) { _mineCredit[i] = credit; return; }
                if (_mineChecksum[i] == 0u && credit.GearChecksum != 0u)
                {
                    _mineChecksum[i] = credit.GearChecksum; _mineCredit[i] = credit; return;
                }
                if (_mineChecksum[i] != 0u && credit.GearChecksum == 0u) return;
            }
            if (_mineCount >= MaxMines) { _mineOverflow = true; return; }
            _mineCategory[_mineCount] = category;
            _mineChecksum[_mineCount] = credit.GearChecksum;
            _mineCredit[_mineCount] = credit;
            _mineCount++;
        }
    }

    internal static GearCredit ResolveTool(GearOrigin origin, uint category)
    {
        lock (Gate)
        {
            if (origin == GearOrigin.Sentry)
                return _sentrySeen && !_sentryAmbiguous ? _sentry : new GearCredit(GearOrigin.Sentry);
            if (origin != GearOrigin.Mine || category == 0u || _mineOverflow) return default;
            GearCredit match = default;
            bool several = false;
            for (int i = 0; i < _mineCount; i++)
            {
                if (_mineCategory[i] != category) continue;
                if (match.Origin == GearOrigin.Mine && match.GearChecksum != 0u && _mineChecksum[i] != 0u
                    && match.GearChecksum != _mineChecksum[i]) several = true;
                if (match.Origin != GearOrigin.Mine || match.GearChecksum == 0u) match = _mineCredit[i];
            }
            if (several) return new GearCredit(GearOrigin.Mine);
            return match;
        }
    }

    internal static GearCredit ResolveSentry() => ResolveTool(GearOrigin.Sentry, 0u);
    internal static GearCredit ResolveMine(uint category) => ResolveTool(GearOrigin.Mine, category);

    internal static bool NoteEnemyExplosion(long agentKey, ushort globalId, uint category, GearCredit credit, long now)
        => NoteEnemyExplosion(agentKey, globalId, category, credit, now, true);

    // 1.2.63 review: only a proven local mine scope may record mine evidence for this enemy life.
    // A source-less same-category explosion conflicts with earlier evidence and clears it, so the
    // host-confirmed cause=3 card stays on the generic Explosion fallback.
    internal static bool NoteEnemyExplosion(long agentKey, ushort globalId, uint category, GearCredit credit, long now, bool localMineScope)
    {
        if (!localMineScope) { ClearEnemyExplosion(agentKey, globalId); return false; }
        if (agentKey == 0 || globalId == 0 || category == 0u || credit.Origin != GearOrigin.Mine) return false;
        lock (Gate)
        {
            GearCredit mine = ResolveTool(GearOrigin.Mine, category);
            if (mine.Origin != GearOrigin.Mine) return false;
            for (int i = 0; i < _enemyExplosions.Length; i++)
            {
                if (_enemyExplosions[i].AgentKey != agentKey || _enemyExplosions[i].GlobalId != globalId) continue;
                _enemyExplosions[i].Credit = mine; _enemyExplosions[i].At = now;
                return true;
            }
            int slot = _enemyNext;
            _enemyNext = (_enemyNext + 1) % _enemyExplosions.Length;
            _enemyExplosions[slot] = new EnemyExplosion { AgentKey = agentKey, GlobalId = globalId, Credit = mine, At = now };
            return true;
        }
    }

    internal static void ClearEnemyExplosion(long agentKey, ushort globalId)
    {
        if (agentKey == 0 || globalId == 0) return;
        lock (Gate)
        {
            for (int i = 0; i < _enemyExplosions.Length; i++)
                if (_enemyExplosions[i].AgentKey == agentKey && _enemyExplosions[i].GlobalId == globalId)
                    _enemyExplosions[i] = default;
        }
    }

    internal static GearCredit TakeEnemyExplosion(long agentKey, ushort globalId, long now)
    {
        if (agentKey == 0 || globalId == 0) return default;
        lock (Gate)
        {
            for (int i = 0; i < _enemyExplosions.Length; i++)
            {
                if (_enemyExplosions[i].AgentKey != agentKey || _enemyExplosions[i].GlobalId != globalId) continue;
                EnemyExplosion entry = _enemyExplosions[i];
                _enemyExplosions[i] = default;
                return entry.At <= now && now - entry.At <= KillCounterTotals.ClientWindowMs ? entry.Credit : default;
            }
            return default;
        }
    }

    internal static void ForgetEnemy(long agentKey)
    {
        if (agentKey == 0) return;
        lock (Gate)
        {
            for (int i = 0; i < _enemyExplosions.Length; i++)
                if (_enemyExplosions[i].AgentKey == agentKey) _enemyExplosions[i] = default;
        }
    }
}
