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
        return new HostKillVerdict(replaced != null ? HostKillOutcome.ReplacedEstimate : HostKillOutcome.LocalExact,
            tier, replaced, true, HostCardGear(e.Cause, settledGear));
    }

    // 1.2.56: the host event names only the damage cause (1 bullet, 6 sentry). A mismatched weapon origin
    // or any other cause never borrows gear identity.
    private static GearCredit HostCardGear(byte cause, GearCredit gear)
    {
        if (cause == 1) return gear.Origin == GearOrigin.Primary || gear.Origin == GearOrigin.Special ? gear : default;
        if (cause == 6) return gear.Origin == GearOrigin.Sentry ? gear : default;
        return default;
    }

    private static KillTier ClassifyTier(float maxHealth)
    {
        var bounds = KillPolicy.ResolveTierBoundaries(KillDefaults.MinorHealthThreshold,
            KillPolicy.DefaultHeavyHealthThreshold);
        return KillPolicy.ClassifyTier(maxHealth, bounds);
    }
}
