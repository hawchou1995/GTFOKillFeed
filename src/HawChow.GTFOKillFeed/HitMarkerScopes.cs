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

    internal int Push(float x, float y, float z, HitKind kind, int frame)
    {
        if (!HitMarkerPolicy.IsFinite(x) || !HitMarkerPolicy.IsFinite(y) || !HitMarkerPolicy.IsFinite(z)) return 0;
        PruneExpired(frame);
        if (_count >= _scopes.Length) return 0;   // bounded: refuse the nested scope instead of dropping evidence
        int id = ++_nextId;
        if (id == 0) id = ++_nextId;
        _scopes[_count++] = new ImpactScope { Id = id, X = x, Y = y, Z = z, Kind = kind, Frame = frame };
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
