using System;

namespace HawChow.GTFOKillFeed;

// One local damage impact, published by the KillTracker prefixes (which run BEFORE the original damage
// method, and therefore before the game may show its hit indicator from inside that method).
//
// This is the only source of the armour verdict: the game's own hit-indicator event carries the world
// position and the weakspot flag but no armour flag, so "this event is an armour hit" can only come from
// the limb the local damage landed on. Everything here is plain floats/ints, so the whole matching rule is
// asserted headlessly (the game's native call order is NOT proven by the interop assemblies - see
// reports/feature-1.2.17-hitkill-lines.md).
//
// The scope id doubles as the *event identity* (review F3): it is a never-reused generation number of one
// damage call, so the hit indicator and the death indicator that the same lethal blow produces can be
// recognised as ONE event, while two different damage calls - even on two enemies standing next to each
// other - can never be confused by their world positions.
internal struct ImpactScope
{
    internal int Id;
    internal float X, Y, Z;
    internal HitKind Kind;
    internal int Frame;
    // 1.2.58: native pointer of the limb that produced this impact (0 = unknown). The limb hitArmor proof is
    // only accepted for the exact same limb, so a same-point nested/adjacent hit can never borrow it.
    internal long Limb;
    // 1.2.38: the part verdict and the kill verdict are consumed INDEPENDENTLY. Turning the hit channel off
    // must not cost the kill channel its event identity, and a death event that arrives before (or after)
    // its hit event must still be able to claim its own half exactly once.
    internal bool PartClaimed;
    internal bool KillClaimed;
    internal HitMarkerKind ReportedPart;
}

// Bounded, LIFO stack of the local impacts currently inside their original damage call. Matching rules:
//   * only an ACTIVE scope can match (Popped = the original call returned, the context is gone);
//   * the scope must be from this frame or the previous one (a leaked scope can never match later);
//   * the impact position must be within HitMarkerPolicy.ImpactMatchDistanceMetres - deliberately much
//     tighter than a visual merge radius, so two enemies standing next to each other cannot trade scopes;
//   * the innermost matching scope wins (nested damage calls);
//   * ALL THREE lookups (part verdict, kill verdict, identity) resolve through the same Find, so they can
//     never disagree about which scope describes this event. Only the consumption differs.
internal sealed class ImpactScopeStack
{
    private readonly ImpactScope[] _scopes = new ImpactScope[HitMarkerPolicy.MaxImpactDepth];
    private int _count;
    private int _nextId;

    internal int Depth => _count;

    internal int Push(float x, float y, float z, HitKind kind, int frame, long limb = 0)
    {
        if (!HitMarkerPolicy.IsFinite(x) || !HitMarkerPolicy.IsFinite(y) || !HitMarkerPolicy.IsFinite(z)) return 0;
        PruneExpired(frame);
        if (_count >= _scopes.Length) return 0;   // bounded: refuse the nested scope instead of dropping evidence
        int id = ++_nextId;
        if (id == 0) id = ++_nextId;
        _scopes[_count++] = new ImpactScope { Id = id, X = x, Y = y, Z = z, Kind = kind, Frame = frame, Limb = limb };
        return id;
    }

    // Removes the scope by id (innermost first). Called from the Harmony finalizer, so a throwing original
    // method still leaves no stale context behind.
    internal bool Pop(int id)
    {
        if (id == 0) return false;
        for (int i = _count - 1; i >= 0; i--)
        {
            if (_scopes[i].Id != id) continue;
            RemoveAt(i);
            return true;
        }
        return false;
    }

    // Part verdict for one hit-indicator event. armourOnly restricts the search to confirmed armour impacts
    // (used for noDamage events, which must never be guessed as armour). The scope keeps its identity and
    // its kill half after this claim, so the paired death event still resolves the same id.
    internal bool TryClaim(int frame, float x, float y, float z, bool armourOnly, out HitKind kind, out int id)
    {
        kind = HitKind.Normal;
        id = 0;
        int index = Find(frame, x, y, z, armourOnly);
        if (index < 0 || _scopes[index].PartClaimed) return false;
        kind = _scopes[index].Kind;
        id = _scopes[index].Id;
        _scopes[index].PartClaimed = true;
        return true;
    }

    internal void RememberPart(int id, HitMarkerKind part)
    {
        for (int i = _count - 1; i >= 0; i--)
        {
            if (_scopes[i].Id != id) continue;
            if (_scopes[i].ReportedPart == HitMarkerKind.None) _scopes[i].ReportedPart = part;
            return;
        }
    }

    internal HitMarkerKind PartFor(int id)
    {
        for (int i = _count - 1; i >= 0; i--)
        {
            if (_scopes[i].Id != id) continue;
            if (_scopes[i].ReportedPart != HitMarkerKind.None) return _scopes[i].ReportedPart;
            return _scopes[i].Kind switch
            {
                HitKind.Armor => HitMarkerKind.Armor,
                HitKind.Weakspot => HitMarkerKind.Weakspot,
                HitKind.Normal => HitMarkerKind.Normal,
                _ => HitMarkerKind.None
            };
        }
        return HitMarkerKind.None;
    }

    // 1.2.58: the native hitArmor flag is authoritative for a noDamage event of the SAME damage call AND the
    // exact same limb (Dam_EnemyDamageLimb.ShowHitIndicator). Only the active scope carrying that limb pointer
    // is upgraded, and its position must still match this event; the scope's identity and consumption flags
    // stay untouched, so the paired kill line still resolves it.
    internal bool ConfirmArmor(int frame, float x, float y, float z, long limb)
    {
        if (limb == 0) return false;
        for (int i = _count - 1; i >= 0; i--)
        {
            ImpactScope scope = _scopes[i];
            if (scope.Limb != limb) continue;
            float distance = HitMarkerPolicy.DistanceSquared(scope.X, scope.Y, scope.Z, x, y, z);
            if (!HitMarkerPolicy.ImpactMatches(frame, scope.Frame, distance)) return false;
            _scopes[i].Kind = HitKind.Armor;
            return true;
        }
        return false;
    }

    // Kill verdict for one death-indicator event. Independent of TryClaim: with the hit channel switched off
    // the part half is simply never consumed, and the kill half still resolves exactly once. Returns the
    // event identity so the death line can be tied to the very same damage call.
    internal bool TryClaimKill(int frame, float x, float y, float z, out int id)
    {
        id = 0;
        int index = Find(frame, x, y, z, false);
        if (index < 0 || _scopes[index].KillClaimed) return false;
        id = _scopes[index].Id;
        _scopes[index].KillClaimed = true;
        return true;
    }

    // The event identity: the id of the innermost ACTIVE scope that describes this impact, whether or not
    // either half was already read. Two events that resolve to the same id come from the same damage call
    // and may be merged into one line; anything else must stay its own line (review F3).
    internal bool TryIdentify(int frame, float x, float y, float z, out int id)
    {
        id = 0;
        int index = Find(frame, x, y, z, false);
        if (index < 0) return false;
        id = _scopes[index].Id;
        return true;
    }

    internal void Reset()
    {
        _count = 0;
    }

    // The one matching rule all three lookups share: innermost scope, this frame or the previous one, within
    // the tight impact radius, optionally armour-only. Consumption flags are deliberately not part of it.
    private int Find(int frame, float x, float y, float z, bool armourOnly)
    {
        for (int i = _count - 1; i >= 0; i--)
        {
            ImpactScope scope = _scopes[i];
            // A nested non-armour hit may not borrow an outer armour verdict.
            float distance = HitMarkerPolicy.DistanceSquared(scope.X, scope.Y, scope.Z, x, y, z);
            if (!HitMarkerPolicy.ImpactMatches(frame, scope.Frame, distance)) continue;
            if (armourOnly && scope.Kind != HitKind.Armor) return -1;
            return i;
        }
        return -1;
    }

    private void PruneExpired(int frame)
    {
        for (int i = _count - 1; i >= 0; i--)
            if (!HitMarkerPolicy.ImpactFrameCurrent(frame, _scopes[i].Frame)) RemoveAt(i);
    }

    private void RemoveAt(int index)
    {
        for (int i = index; i < _count - 1; i++) _scopes[i] = _scopes[i + 1];
        _count--;
    }
}

// 1.2.59: the only two native entry points proven to run a sentry gun's fire synchronously on this machine.
internal enum SentryFireSource { None = 0, FireBullet = 1, ShotgunSemi = 2, ClientDispatch = 3 }

// 1.2.59: outcome of one sentry marker decision. BlockNoDraw means the vanilla line is suppressed even though
// no custom line is drawn (explicit finite off-screen/behind projection, or direct noDamage without armour proof).
internal enum HitMarkerVerdict { KeepVanilla = 0, Draw = 1, BlockNoDraw = 2 }

internal enum SentryMarkerReason
{
    None = 0, Accepted, NoArmorProof, Offscreen, Disabled, Friendly, Channel, Icon, Projection, Queue, Exception, Hud, Max
}

// Call-scoped sentry fire context. Pushed by the FireBullet / UpdateFireShotgunSemi prefixes and popped by their
// Harmony finalizers, so it only describes an indicator event triggered synchronously by this very call.
// The innermost entry wins: a nested remote sentry call can never inherit an enclosing local verdict.
internal sealed class SentryFireScopeStack
{
    internal const int MaxDepth = 8;
    private struct Entry { internal int Token; internal bool Local; internal SentryFireSource Source; }
    private readonly Entry[] _entries = new Entry[MaxDepth];
    private int _count;
    private int _nextToken;

    internal int Depth => _count;
    internal SentryFireSource CurrentSource => _count > 0 ? _entries[_count - 1].Source : SentryFireSource.None;
    internal bool CurrentLocal => _count > 0 && _entries[_count - 1].Local;

    internal int Push(bool local, SentryFireSource source)
    {
        if (source == SentryFireSource.None || _count >= _entries.Length) return 0;
        int token = ++_nextToken;
        if (token == 0) token = ++_nextToken;
        _entries[_count++] = new Entry { Token = token, Local = local, Source = source };
        return token;
    }

    // Only the innermost active scope may be popped: an out-of-order finalizer must not remove an enclosing call.
    internal bool Pop(int token)
    {
        if (token == 0 || _count == 0 || _entries[_count - 1].Token != token) return false;
        _count--;
        return true;
    }

    internal void Reset() { _count = 0; }
}

// Pure rules for the proven-local-sentry branch of the two GUI indicator entries. No UnityEngine reference.
internal static class SentryMarkerPolicy
{
    // Owner-local proof mirrors the native indicator gate: IsLocallyOwned (LocalPlayerAgent) or net owner
    // IsLocal. A client sentry call with doDamage/isMaster=false is just as local when its owner is local.
    internal static bool LocalSentry(bool locallyOwned, bool netOwnerKnown, bool netOwnerIsLocal)
        => locallyOwned || (netOwnerKnown && netOwnerIsLocal);

    // Projection branch: only a proven sentry blocks the vanilla line on an explicit finite off-screen/behind
    // projection; an invalid projection (camera missing, interop throw, non-finite value) always keeps vanilla.
    internal static HitMarkerVerdict Projection(bool sentryLocal, ProjectionVerdict projection, out SentryMarkerReason reason)
    {
        reason = SentryMarkerReason.None;
        if (projection == ProjectionVerdict.Invalid) { reason = SentryMarkerReason.Projection; return HitMarkerVerdict.KeepVanilla; }
        if (projection == ProjectionVerdict.Offscreen)
        {
            reason = SentryMarkerReason.Offscreen;
            return sentryLocal ? HitMarkerVerdict.BlockNoDraw : HitMarkerVerdict.KeepVanilla;
        }
        return HitMarkerVerdict.Draw;
    }

    private static HitMarkerVerdict SubmitGate(bool channelOn, bool hudReady, ProjectionVerdict projection, out SentryMarkerReason reason)
    {
        reason = SentryMarkerReason.None;
        if (!channelOn) { reason = SentryMarkerReason.Channel; return HitMarkerVerdict.KeepVanilla; }
        if (!hudReady) { reason = SentryMarkerReason.Icon; return HitMarkerVerdict.KeepVanilla; }
        if (projection == ProjectionVerdict.Invalid) { reason = SentryMarkerReason.Projection; return HitMarkerVerdict.KeepVanilla; }
        if (projection == ProjectionVerdict.Offscreen) { reason = SentryMarkerReason.Offscreen; return HitMarkerVerdict.BlockNoDraw; }
        reason = SentryMarkerReason.Accepted;
        return HitMarkerVerdict.Draw;
    }

    // A direct noDamage event without a same-call limb hitArmor proof is never guessed as armour: it draws
    // nothing, but for a proven local sentry the vanilla orange line is still blocked when the HUD is healthy.
    internal static HitMarkerVerdict Hit(bool enabled, bool friendly, bool noDamage, bool armorProved,
        bool channelOn, bool hudReady, ProjectionVerdict projection, out SentryMarkerReason reason)
    {
        reason = SentryMarkerReason.None;
        if (!enabled) { reason = SentryMarkerReason.Disabled; return HitMarkerVerdict.KeepVanilla; }
        if (friendly) { reason = SentryMarkerReason.Friendly; return HitMarkerVerdict.KeepVanilla; }
        if (noDamage && !armorProved)
        {
            if (!channelOn) { reason = SentryMarkerReason.Channel; return HitMarkerVerdict.KeepVanilla; }
            if (!hudReady) { reason = SentryMarkerReason.Icon; return HitMarkerVerdict.KeepVanilla; }
            if (projection == ProjectionVerdict.Invalid) { reason = SentryMarkerReason.Projection; return HitMarkerVerdict.KeepVanilla; }
            reason = SentryMarkerReason.NoArmorProof;
            return HitMarkerVerdict.BlockNoDraw;
        }
        return SubmitGate(channelOn, hudReady, projection, out reason);
    }

    internal static HitMarkerVerdict Kill(bool enabled, bool channelOn, bool hudReady, ProjectionVerdict projection, out SentryMarkerReason reason)
    {
        reason = SentryMarkerReason.None;
        if (!enabled) { reason = SentryMarkerReason.Disabled; return HitMarkerVerdict.KeepVanilla; }
        return SubmitGate(channelOn, hudReady, projection, out reason);
    }

    // Identity-free source token used in both diagnostic lines.
    internal static string SourceName(SentryFireSource source, bool local)
    {
        if (source == SentryFireSource.None) return "unknown";
        if (local)
        {
            if (source == SentryFireSource.FireBullet) return "fire-bullet";
            if (source == SentryFireSource.ShotgunSemi) return "shotgun-semi";
            if (source == SentryFireSource.ClientDispatch) return "client-dispatch";
            return "unknown";
        }
        if (source == SentryFireSource.FireBullet) return "remote-fire-bullet";
        if (source == SentryFireSource.ShotgunSemi) return "remote-shotgun-semi";
        return "unknown";
    }

    // Verified optional KillIndicatorFix structure: assembly/type/field plus the exact HarmonyPatch target of
    // its client dispatch method. Any mismatch keeps ordinary behavior (never guess a sentry source).
    internal static bool VerifiedClientDispatch(bool assemblyOk, bool typeOk, bool fieldOk, bool dispatchOk)
        => assemblyOk && typeOk && fieldOk && dispatchOk;

    // Client-only, same-call evidence: the verified plugin's sentry flag is only trusted while its own direct
    // limb ShowHitIndicator call is running, on a client, and only when no local damage scope or local held
    // weapon/fire context contradicts it. The flag alone is never global authorization.
    internal static bool ClientFlagEvidence(bool client, bool pluginFlag, bool localDamageScope, bool otherLocalWeapon)
        => client && pluginFlag && !localDamageScope && !otherLocalWeapon;

    // 1.2.59: exact same-call limb evidence overrides any enclosing direct sentry fire scope, so a nested
    // non-sentry limb call can never borrow an outer local sentry context. Without limb evidence only the
    // direct FireBullet/UpdateFireShotgunSemi scope can prove a local sentry.
    internal static void EffectiveSource(bool directLocal, SentryFireSource directSource,
        bool limbMatched, LimbProof limb, out bool sentryLocal, out SentryFireSource source)
    {
        sentryLocal = limbMatched ? limb.SentryLocal : directLocal;
        SentryFireSource chosen = limbMatched ? limb.SentrySource : directSource;
        source = sentryLocal ? chosen : SentryFireSource.None;
    }

    // 1.2.59: the no-DamageScope limb hitArmor fallback is limited to a proven local sentry event. Ordinary
    // and unknown weapons continue to use only the KillTracker scope upgraded by the same-limb ConfirmArmor.
    internal static bool SentryLimbArmorProof(bool sentryLocal, bool limbMatched, bool noDamage, bool hitArmor)
        => sentryLocal && limbMatched && noDamage && hitArmor;
}

// Exact same-call evidence published by the existing Dam_EnemyDamageLimb.ShowHitIndicator prefix and popped
// by its finalizer. The GUI indicator must stay inside that limb call, at the same world position, with the
// matching hit/death branch; nested calls restore LIFO and an exception still pops the scope.
internal struct LimbProof
{
    internal bool Valid, HitWeakspot, WillDie, HitArmor, SentryLocal;
    internal float X, Y, Z;
    internal SentryFireSource SentrySource;
}

internal sealed class LimbIndicatorScopeStack
{
    internal const int MaxDepth = 8;
    internal const float MatchDistanceMetres = 0.001f;
    private const float MatchDistanceSquared = MatchDistanceMetres * MatchDistanceMetres;
    private struct Entry { internal int Token; internal LimbProof Proof; }
    private readonly Entry[] _entries = new Entry[MaxDepth];
    private int _count;
    private int _nextToken;

    internal int Depth => _count;

    internal int Push(bool valid, bool hitWeakspot, bool willDie, float x, float y, float z, bool hitArmor, bool sentryLocal, SentryFireSource sentrySource)
    {
        if (_count >= _entries.Length) return 0;
        int token = ++_nextToken;
        if (token == 0) token = ++_nextToken;
        bool finite = HitMarkerPolicy.IsFinite(x) && HitMarkerPolicy.IsFinite(y) && HitMarkerPolicy.IsFinite(z);
        _entries[_count++] = new Entry
        {
            Token = token,
            Proof = new LimbProof
            {
                Valid = valid && finite,
                HitWeakspot = hitWeakspot,
                WillDie = willDie,
                HitArmor = hitArmor,
                SentryLocal = sentryLocal,
                SentrySource = sentryLocal ? sentrySource : SentryFireSource.None,
                X = x, Y = y, Z = z,
            },
        };
        return token;
    }

    internal bool Pop(int token)
    {
        if (token == 0 || _count == 0 || _entries[_count - 1].Token != token) return false;
        _count--;
        return true;
    }

    internal bool Match(bool wantDeath, float x, float y, float z, out LimbProof proof)
    {
        proof = default;
        if (_count == 0) return false;
        LimbProof top = _entries[_count - 1].Proof;
        if (!top.Valid || top.WillDie != wantDeath) return false;
        if (!HitMarkerPolicy.IsFinite(x) || !HitMarkerPolicy.IsFinite(y) || !HitMarkerPolicy.IsFinite(z)) return false;
        float distance = HitMarkerPolicy.DistanceSquared(top.X, top.Y, top.Z, x, y, z);
        if (!(distance <= MatchDistanceSquared)) return false;
        proof = top;
        return true;
    }

    internal void Reset() { _count = 0; }
}
