using System;
using System.Reflection;
using Agents;
using BepInEx.Logging;
using Enemies;
using GameData;
using HarmonyLib;
using Player;
using UnityEngine;

namespace HawChow.GTFOKillFeed;

internal sealed class DamageRoot
{
    internal IntPtr EnemyPointer;
    internal IntPtr AgentPointer;
    internal bool Invalidated;
    internal float HealthBefore;
    internal bool LocalSource, LimbObserved, Weakspot, Credited, HitRecorded, HasValue, Processed;
    internal bool ClientHitSeen, SourceKnown;
    // 1.2.54: start-of-hit evidence, captured once when this root is created. A settlement that ends with Alive
    // already false may publish its candidate only when the hit started against a living target of the same life.
    internal bool AliveAtHitStart;
    internal ushort NetworkIdAtHitStart;
    // 1.2.38: a death callback that fired while THIS settlement was still on the stack. A bare bool is not evidence,
    // so the completion re-proves the same root, the same life and a real death (see CompletePendingDeath).
    internal PendingDeath Death;
    // Set by the one path that actually credited this root - the client counter refuses to settle a root twice.
    internal bool ClientCredited;
    internal ulong PlayerLookup;
    internal HitKind Kind;
    // 1.2.19: the entry this root came from. Written once when the root is created and only ever PROMOTED
    // afterwards (FeedbackPolicy.ResolveOrigin), so the inner ProcessReceivedDamage of a bullet can never turn it
    // back into Other - that would un-merge every pellet again. Defaults to Other (0).
    internal DamageOrigin Origin;
    internal float Damage;
    internal Vector3 Position, Direction;
    internal uint GearCategoryId;
    internal GearCredit Equipment;
    // 1.2.24: the stagger receipt for this settlement. The two accumulator values are read from the live game before
    // the original damage method runs and after it returned; `StaggerSeen`/`StaggerDecidedType` are what the nested
    // EnemyAgent.OnTakeDamage call delivered while THIS settlement was on the stack. Nothing here is derived from
    // damage magnitudes, gear categories or timing.
    internal bool StaggerSeen;
    internal int StaggerDecidedType;
    internal bool StaggerBeforeCaptured;
    internal bool StaggerAccumulatorKnown;
    internal float StaggerAccumulatorBefore;
    internal bool StaggerForbidden;
    internal bool StaggerReactionKnown;
    internal int StaggerReactionBefore;
}
internal sealed class DamageScope
{
    internal DamageScope Previous;
    internal DamageRoot Root;
    // Token of the local impact scope published for this damage call (0 = none). Popped by the finalizer,
    // so the hit-indicator event the game may show inside the original method can be tied to this impact.
    internal int ImpactId;
    internal bool MarkerLocal;
}

// 1.2.38: the evidence a death callback leaves on the settlement that is still running. It is snapshotted at the
// death and re-proved at completion, so a recycled agent, a different damage component, a changed global id, a stale
// frame or an already-credited root can never settle from it.
internal struct PendingDeath
{
    internal bool Armed;
    internal long AgentPointer;
    internal long DamagePointer;
    internal ushort NetworkId;
    internal int Frame;
}

// The origin label an entry that is NOT one of the four damage roots carries (ReceiveFireDamage / ReceivePushDamage).
// The game calls ProcessReceivedDamage from inside those methods, so the root created there must inherit their kind -
// and a fire tick must never be able to look like a pellet. The hint is a real CALL SCOPE (the prefix pushes it, the
// finalizer pops it), never a frame/time window: it can only ever label the call that is still on the stack, so it
// cannot leak into a later, unrelated hit on the same enemy.
internal sealed class DamageOriginScope
{
    internal DamageOriginScope Previous;
    internal IntPtr EnemyPointer;
    internal DamageOrigin Origin;
}

internal static class KillTracker
{
    private static readonly KillLedger Ledger = new();
    private static readonly KillCardQueue Cards = new();
    private static readonly BurstHistory Bursts = new();
    private static readonly RepeatedLogBudget KillLogBudget = new();
    internal static readonly KillCounterTotals Counters = new();
    [ThreadStatic] private static DamageScope _active;
    [ThreadStatic] private static DamageOriginScope _originScope;
    // 1.2.19 fix: 12 `[FEEDBACK]` lines per LEVEL (not per process). The Survival log spent the whole process budget
    // inside the first shotgun volley (twelve pellets), so the rest of the level - including every later shot - had no
    // feedback at all and "no record" became indistinguishable from "nothing happened".
    private const int FeedbackLines = 12;
    private static int _diagnosticBudget = FeedbackLines;
    private static bool _diagnosticBudgetNoted;
    // 1.2.35: the identity this life was credited under, keyed by the ENEMY pointer, so a despawn whose Damage is
    // already gone can still release the ledger entry. Bounded by the live enemy count.
    private static readonly System.Collections.Generic.Dictionary<long, long> _identityByAgent = new();
    // Its own receipts must not spend the 12-line feedback allowance that explains damage routing.
    private static readonly RepeatedLogBudget LedgerLogBudget = new();
    // 1.2.54: candidate/credit receipts and confirm refusals keep their own bounded per-reason allowance
    // (first 3 + every 100th), so a later miss stays visible without per-frame or unbounded logging.
    private static readonly RepeatedLogBudget ClientCandidateLogBudget = new();
    private static readonly RepeatedLogBudget ClientCreditLogBudget = new();
    private static readonly RepeatedLogBudget ClientRefusalLogBudget = new();
    // 1.2.38: the client-count receipts get their own allowance too. A counter diagnosis must never eat the 12 lines
    // that explain damage routing, and it must not spend the ledger budget either.
    private static readonly RepeatedLogBudget CountLogBudget = new();
    // Failures get their own allowance: an exception storm must never consume the receipt that explains a decision,
    // and a decision must never consume the allowance that would have reported a broken hook.
    private static readonly RepeatedLogBudget ErrorLogBudget = new();
    private static bool _countSummaryLogged;
    // 1.2.55: shared HawCore host-kill attribution (never a compile-time dependency on HawCore).
    private static readonly HostKillAttribution HostKills =
        new HostKillAttribution(Counters, AgentKeyForGlobalId, () => Environment.TickCount64);
    private static readonly Func<float, KillTier> HostKillTier =
        maxHealth => KillPolicy.ClassifyTier(maxHealth, CounterTierBoundaries());
    private static readonly System.Collections.Generic.Dictionary<ushort, long> _agentKeyByGlobalId = new();
    private static readonly System.Collections.Generic.Dictionary<long, EnemyAgent> _agentByKey = new();
    private static readonly RepeatedLogBudget HostKillLogBudget = new();
    // 1.2.62: own bounded receipt for the host-exact card gear decision (anonymous: no player or enemy identity).
    private static readonly RepeatedLogBudget CardGearLogBudget = new();

    // 1.2.24: the damage root of the settlement this thread is inside right now (null outside one). The stagger receipt
    // hook uses it to prove that OnTakeDamage was called from THIS settlement, on THIS thread, for THIS enemy.
    internal static DamageRoot ActiveRoot => _active?.Root;

    internal static void Reset(string reason = "unspecified")
    {
        HawCoreHealthLink.ReportSummary();
        if (KillLogBudget.Suppressed > 0)
            Plugin.Instance?.Log.LogInfo($"[KILLFEED] diagnostics=summary;seen={KillLogBudget.Seen};printed={KillLogBudget.Printed};suppressed={KillLogBudget.Suppressed};policy=first-3-and-every-100-per-kind");
        KillLogBudget.Reset(); CountLogBudget.Reset(); ErrorLogBudget.Reset(); HostKillLogBudget.Reset(); CardGearLogBudget.Reset(); _countSummaryLogged = false;
        Counters.Reset(); KillCounterHud.Reset();
        HawCoreScores.Reset();
        _scoreFrame = int.MinValue; _scoreLookup = 0UL; _scoreRecent = default;
        _localLookupFrame = int.MinValue; _localLookup = 0UL;
        HostKills.Reset(); _agentKeyByGlobalId.Clear(); _agentByKey.Clear();
        ClientCandidateLogBudget.Reset(); ClientCreditLogBudget.Reset(); ClientRefusalLogBudget.Reset();
        Ledger.Reset(); _identityByAgent.Clear(); LedgerLogBudget.Reset(); Cards.Clear(); Bursts.Clear(); _active = null; _originScope = null;
        CardAttribution.Reset();
        HostToolGear.Reset();
        // 1.2.19: the feedback allowance is per LEVEL too (12 lines, then one exhaustion receipt), not per process.
        _diagnosticBudget = FeedbackLines;
        _diagnosticBudgetNoted = false;
        DamageNumbers.Clear(); ShotgunDamageNumberCapture.Reset(); StaggerHitCapture.Reset(); CorpseFeedback.Reset(reason); TeammateMarks.Reset(reason);
        DamageFx.Reset(reason); HitSound.Reset(reason); HitMarkerHud.Reset(reason); KillIconHud.Reset(reason); KillIconOccluders.Reset();
        HawCoreHostKillsLink.Refresh(true);
        SyncHostKillState();
    }
    internal static void Spawned(EnemyAgent agent)
    {
        if (agent == null) return;
        long agentKey = agent.Pointer.ToInt64();
        // EnemyAgent.Setup's prefix can expose GlobalID 0 or the previous life's stale id, so no
        // GlobalID mapping is written here. Setup's postfix and observed hits call RegisterLife.
        _agentByKey.Remove(agentKey);
        Counters.ForgetClientLife(agentKey);
        // The setup prefix can run before the damage component exists, so nothing below may depend on it: the bar
        // frame and the client-life bookkeeping are keyed by the AGENT, and the ledger/burst caches are cleared only
        // when a damage component is actually there.
        Dam_EnemyDamageBase damage = null;
        try { damage = agent.Damage; } catch { }
        if (damage != null)
        {
            Ledger.Forget(damage.Pointer.ToInt64());
            Bursts.Remove(damage.Pointer.ToInt64());
        }
        // A pooled clone can come back on the same agent pointer, so the identity recorded for the previous life is
        // dropped here as well - the new life must never inherit the old one's credit.
        _identityByAgent.Remove(agent.Pointer.ToInt64());
        VoidPendingFor(agent);
        HostToolGear.ForgetEnemy(agentKey);
        // 1.2.38 bar wiring: the frozen kill frame belongs to the agent, not to a maybe-missing damage component.
        NotifyBar(() => EnemyBar.OnSetup(agent), "setup");
    }
    // Called only after Setup completes and when a hit observes this life: GlobalID is initialized by then.
    internal static void RegisterLife(EnemyAgent agent)
    {
        ushort globalId = SafeNetworkId(agent);
        if (globalId == 0) return;
        long key = agent.Pointer.ToInt64();
        if (_agentKeyByGlobalId.TryGetValue(globalId, out long previous) && previous != key)
            _agentByKey.Remove(previous);
        if (_agentByKey.TryGetValue(key, out EnemyAgent old) && !ReferenceEquals(old, agent))
            _agentByKey.Remove(key);
        bool fresh = !_agentKeyByGlobalId.TryGetValue(globalId, out long mapped) || mapped != key
                     || !_agentByKey.ContainsKey(key);
        _agentKeyByGlobalId[globalId] = key;
        _agentByKey[key] = agent;
        // Only a genuinely new (agent, GlobalID) pair clears settled receipts: never re-clear a live candidate.
        if (fresh) HostKills.BeginLife(globalId);
    }
    // 1.2.35 (Survival: counter froze at 6/2/0): the credit ledger is keyed by the DAMAGE component
    // pointer, and a pooled enemy hands the same pointer out again. Setup alone is not enough to clear it -
    // that prefix can run before Damage exists - so the despawn is the other half of the lifecycle. Without
    // this, every later kill on a reused identity is silently refused as "already credited".
    internal static void Despawned(EnemyAgent agent)
    {
        if (agent == null) return;
        try
        {
            // Review 1.2.35: Damage may already be cleared here, so fall back to the identity recorded when this
            // life was credited. Without that fallback the whole fix would be a silent no-op.
            long damage = 0;
            try { if (agent.Damage != null) damage = agent.Damage.Pointer.ToInt64(); } catch { }
            long agentKey = agent.Pointer.ToInt64();
            HostToolGear.ForgetEnemy(agentKey);
            Counters.ForgetClientLife(agentKey);
            ushort globalId = SafeNetworkId(agent);
            if (globalId != 0)
            {
                if (_agentKeyByGlobalId.TryGetValue(globalId, out long mapped) && mapped == agentKey)
                    _agentKeyByGlobalId.Remove(globalId);
                HostKills.EndLife(globalId);
            }
            // Only drop a mapping that still points at this exact agent: a pooled newcomer on the
            // same pointer must never inherit the dead life's record.
            if (_agentByKey.TryGetValue(agentKey, out EnemyAgent mappedAgent) && ReferenceEquals(mappedAgent, agent))
                _agentByKey.Remove(agentKey);
            // A pending completion for this object dies with it: the root is still on the stack and its finalizer must
            // not settle a life that has already left.
            VoidPendingFor(agent);
            // A confirmed death may keep its frozen display after the live agent has left.
            NotifyBar(() => EnemyBar.OnDespawn(agent), "despawn");
            _identityByAgent.TryGetValue(agentKey, out long remembered);
            _identityByAgent.Remove(agentKey);
            long identity = KillLedger.IdentityForRelease(damage, remembered);
            if (identity == 0)
            {
                if (LedgerLogBudget.TryLog("despawn-identity-unknown"))
                    Plugin.Instance?.Log.LogInfo("[KILLFEED] identity=release-skipped;reason=no-damage-or-remembered-identity;note=ledger-entry-kept");
                return;
            }
            // Review 1.2.35: never clear an identity that still has a settlement on the stack. Despawn during the
            // killing call would otherwise let the outer finalizer credit the same death twice.
            if (!KillLedger.ShouldReleaseIdentity(identity, ActiveRoot?.EnemyPointer.ToInt64() ?? 0))
            {
                if (LedgerLogBudget.TryLog("despawn-identity-in-flight"))
                    Plugin.Instance?.Log.LogInfo($"[KILLFEED] identity=release-deferred;identity=0x{identity:X};reason=settlement-in-flight");
                return;
            }
            Ledger.Forget(identity);
        }
        catch (Exception error) { Note("despawn ledger clear skipped: " + error.GetType().Name); }
    }
    // ---- 1.2.19 damage origin: the enclosing-call proof and its scope ------------------------------------------
    // Fire and push are not damage roots of their own here: the game calls ProcessReceivedDamage from inside them, and
    // that call is where the root is created. So the entry publishes a real CALL SCOPE instead of a root. The prefix
    // pushes it and the finalizer pops it, which means it can only ever label a call that is still on the stack - it
    // is not a frame/time window and it cannot leak into a later, unrelated hit on the same enemy. Nothing about the
    // game is changed: the payload is never read for this and nothing is written back.
    internal static DamageOriginScope BeginOriginScope(Dam_EnemyDamageBase enemy, DamageOrigin origin)
    {
        if (!Plugin.MasterEnabled) return null;
        try
        {
            var scope = new DamageOriginScope
            {
                Previous = _originScope,
                EnemyPointer = enemy != null ? enemy.Pointer : IntPtr.Zero,
                Origin = origin,
            };
            _originScope = scope;
            return scope;
        }
        catch (Exception error) { Note("origin scope unavailable: " + error.GetType().Name); return null; }
    }
    internal static Exception EndOriginScope(DamageOriginScope scope, Exception error)
    {
        // Popped even when the original threw, so a failed fire/push call cannot relabel the next hit.
        try { if (scope != null && ReferenceEquals(_originScope, scope)) _originScope = scope.Previous; }
        catch (Exception popError) { Note("origin scope pop skipped: " + popError.GetType().Name); }
        return error;
    }
    // What an ANONYMOUS entry (ProcessReceivedDamage) may inherit: the still-open fire/push call for this enemy, or a
    // damage root of this enemy that an enclosing entry already created (the bullet that is nesting right now).
    // Nothing else - in particular never a guess from damage values, categories or timing.
    private static DamageOrigin EnclosingOrigin(IntPtr pointer)
    {
        DamageOriginScope hint = _originScope;
        if (hint != null && hint.EnemyPointer == pointer && hint.Origin != DamageOrigin.Other) return hint.Origin;
        DamageRoot enclosing = _active?.Root;
        if (enclosing != null && enclosing.EnemyPointer == pointer) return enclosing.Origin;
        return DamageOrigin.Other;
    }
    // One root per damage event. `entry` is the origin the CALLING ENTRY proved (Bullet from ReceiveBulletDamage /
    // Dam_EnemyDamageLimb.BulletDamage, Melee from MeleeDamage, Other from the anonymous ProcessReceivedDamage).
    // The root is shared by everything that entry calls, so its origin may only be promoted there - never replaced -
    // and a fresh root created by the anonymous entry inherits the enclosing call's proof (bullet ancestry, fire,
    // push) instead of guessing.
    internal static DamageScope BeginMine(Dam_EnemyDamageBase enemy, pExplosionDamageData data)
    {
        if (!Plugin.MasterEnabled) return null;
        var mine = CardAttribution.Active;
        if (enemy == null) return null;
        if (mine.Origin != GearOrigin.Mine || mine.Player == null)
        {
            // 1.2.63 review: an explosion outside a proven local mine scope has no source. Never
            // borrow a mine identity observed earlier in the level by category; a conflicting
            // explosion clears this enemy life's earlier evidence and keeps generic Explosion.
            ClearExplosionEvidence(enemy);
            return null;
        }
        if (mine.Category != 0 && data.gearCategoryId != 0 && data.gearCategoryId != mine.Category)
        {
            ClearExplosionEvidence(enemy);
            return null;
        }
        var scope = Begin(enemy, mine.Player, -1, enemy.transform.position, Vector3.zero, DamageOrigin.Other);
        scope.Root.GearCategoryId = data.gearCategoryId;
        // 1.2.63 review: a proven local mine scope must also record this same enemy life for the
        // later host-confirmed cause=3 card, not only for the local capture path.
        if (mine.Category != 0u)
        {
            GearCredit credit = HostToolGear.ResolveMine(mine.Category);
            var owner = enemy.Owner;
            ushort id = owner != null ? SafeNetworkId(owner) : (ushort)0;
            if (credit.Origin == GearOrigin.Mine && id != 0)
                HostToolGear.NoteEnemyExplosion(owner.Pointer.ToInt64(), id, mine.Category, credit, Environment.TickCount64, true);
        }
        return scope;
    }

    private static void ClearExplosionEvidence(Dam_EnemyDamageBase enemy)
    {
        try
        {
            var owner = enemy?.Owner;
            ushort id = owner != null ? SafeNetworkId(owner) : (ushort)0;
            if (id != 0) HostToolGear.ClearEnemyExplosion(owner.Pointer.ToInt64(), id);
        }
        catch { }
    }

    private static DamageScope Begin(Dam_EnemyDamageBase enemy, Agent sourceAgent, int limbId, Vector3 position, Vector3 direction, DamageOrigin entry)
    {
        var tool = CardAttribution.Active;
        if (sourceAgent == null && tool.Origin == GearOrigin.Sentry && entry == DamageOrigin.Bullet)
            sourceAgent = tool.Player;
        if (sourceAgent == null && entry == DamageOrigin.Other && enemy != null
            && (tool.Origin == GearOrigin.Mine || tool.Origin == GearOrigin.Sentry)
            && _active?.Root?.EnemyPointer == enemy.Pointer && _active.Root.LocalSource)
            sourceAgent = tool.Player;
        var source = ResolveSource(sourceAgent);
        IntPtr pointer = enemy != null ? enemy.Pointer : IntPtr.Zero;
        DamageRoot root = _active?.Root;
        // A nested settlement with a different explicit owner disproves the enclosing tool attribution.
        if (root != null && root.EnemyPointer == pointer && root.LocalSource && !source.Local && sourceAgent != null
            && (tool.Origin == GearOrigin.Mine || tool.Origin == GearOrigin.Sentry)) root.Invalidated = true;
        bool reused = root != null && !root.Invalidated && !root.HitRecorded && root.EnemyPointer == pointer
            && root.PlayerLookup == source.Lookup && root.LocalSource == source.Local;
        if (reused)
        {
            // Reuse NEVER writes Other over Bullet: that is exactly the downgrade that would un-merge every pellet,
            // because the inner ProcessReceivedDamage entry is anonymous by construction.
            root.Origin = FeedbackPolicy.ResolveOrigin(true, root.Origin, entry, DamageOrigin.Other);
        }
        else
        {
            root = new DamageRoot
            {
                Kind = HitKind.Normal,
                Origin = FeedbackPolicy.ResolveOrigin(false, DamageOrigin.Other, entry, EnclosingOrigin(pointer)),
                EnemyPointer = pointer,
                HealthBefore = enemy != null ? enemy.Health : 0f,
                LocalSource = source.Local,
                SourceKnown = sourceAgent != null,
                PlayerLookup = source.Lookup,
                Position = position,
                Direction = direction,
            };
            try
            {
                var owner = enemy?.Owner;
                root.AgentPointer = owner?.Pointer ?? IntPtr.Zero;
                root.AliveAtHitStart = owner != null && owner.Alive;
                root.NetworkIdAtHitStart = owner != null ? owner.GlobalID : (ushort)0;
            }
            catch { root.AliveAtHitStart = false; root.NetworkIdAtHitStart = 0; }
        }
        if (enemy != null && limbId >= 0 && enemy.DamageLimbs != null && limbId < enemy.DamageLimbs.Length)
        {
            var limb = enemy.DamageLimbs[limbId];
            if (limb != null)
            {
                root.LimbObserved = true;
                root.Weakspot = limb.m_type == eLimbDamageType.Weakspot;
                root.Kind = root.Weakspot ? HitKind.Weakspot : limb.m_type == eLimbDamageType.Armor ? HitKind.Armor : HitKind.Normal;
            }
        }
        // 1.2.24: snapshot the pre-settlement stagger state ONCE per root, before the original method runs. The
        // accumulator is compared with the value read after the call returned; a settlement that leaves it at 0 while
        // it dealt damage proves the game's own threshold branch ran (ProcessReceivedDamage resets it there).
        if (!root.StaggerBeforeCaptured)
        {
            root.StaggerBeforeCaptured = true;
            root.StaggerAccumulatorKnown = StaggerHitCapture.TryReadAccumulator(enemy, out root.StaggerAccumulatorBefore);
            EnemyAgent owner = null;
            try { owner = enemy != null ? enemy.Owner : null; } catch { }
            root.StaggerReactionKnown = StaggerHitCapture.TryReadReaction(owner, out root.StaggerForbidden, out root.StaggerReactionBefore);
        }
        var scope = new DamageScope { Previous = _active, Root = root };
        _active = scope;
        return scope;
    }
    internal static DamageScope BeginLimb(Dam_EnemyDamageLimb limb, float damage, Agent source, Vector3 position, Vector3 direction, float precision, bool behind, bool melee, float backstabber = 1f, float sleeper = 1f, uint gearCategoryId = 0)
    {
        if (!Plugin.MasterEnabled) return null;
        var enemy = limb != null ? limb.m_base : null;
        // 1.2.19: the limb path names its own origin before anything is read. MeleeDamage is a melee blow, BulletDamage
        // is a projectile - this is the entry proof the pellet merge asks for, not a category or a timing guess.
        DamageOrigin entry = melee ? DamageOrigin.Melee : DamageOrigin.Bullet;
        var scope = Begin(enemy, source, limb != null ? limb.m_limbID : -1, position, direction, entry);
        var root = scope.Root;
        if (gearCategoryId != 0) root.GearCategoryId = gearCategoryId;
        // Publish the impact BEFORE the original damage method runs. The game may show its hit indicator from
        // inside that method, so a context created later (in the finalizer) would arrive too late - and the
        // position here is the game's own impact point, which is what the indicator event will carry.
        scope.MarkerLocal = root.LimbObserved && MarkerScopeLocal(root, source);
        if (scope.MarkerLocal) scope.ImpactId = HitMarkerHud.BeginImpact(position, root.Kind, true, LimbPointer(limb));
        if (!root.LocalSource || root.HealthBefore <= 0 || enemy == null || limb == null) return scope;
        try
        {
            float value = AgentModifierManager.ApplyModifier(enemy.Owner, melee ? AgentModifier.MeleeResistance : AgentModifier.ProjectileResistance, damage);
            if (melee && enemy.Owner.Locomotion.CurrentStateEnum == ES_StateEnum.Hibernate) value *= sleeper;
            value = limb.ApplyWeakspotAndArmorModifiers(value, precision);
            if (behind) value = limb.ApplyDamageFromBehindBonus(value, position, direction, backstabber);
            root.Damage = Dam_EnemyDamageBase.RoundDamage(value);
            root.HasValue = KillPolicy.IsFinite(root.Damage) && root.Damage >= 0;
        }
        catch (Exception error) { Note("modifier capture unavailable: " + error.GetType().Name); }
        return scope;
    }
    internal static DamageScope BeginBullet(Dam_EnemyDamageBase enemy, pBulletDamageData data)
    {
        if (!Plugin.MasterEnabled) return null;
        Agent source = null;
        try { data.source.TryGet(out source); } catch { }
        var scope = Begin(enemy, source, data.limbID, enemy != null ? enemy.transform.position + Vector3.up : Vector3.zero, Vector3.zero, DamageOrigin.Bullet);
        // Estimated pivot, not an impact point: this path deliberately publishes NO impact scope, so an
        // armour verdict can never be taken from a guessed position.
        if (data.gearCategoryId != 0) scope.Root.GearCategoryId = data.gearCategoryId;
        return scope;
    }
    internal static DamageScope BeginProcessedDamage(Dam_EnemyDamageBase enemy, Agent source, float damage, Vector3 position, Vector3 direction, int limbId, uint gearCategoryId = 0)
    {
        if (!Plugin.MasterEnabled) return null;
        // 1.2.19: this entry is ANONYMOUS - it is the settlement step of whatever called it (a bullet, a melee blow, a
        // fire tick, a push, an explosion...). It therefore passes Other and lets the shared root / the enclosing call
        // decide, so it can never invent a Bullet and never overwrite one that the real entry already proved.
        var scope = Begin(enemy, source, limbId, position, direction, DamageOrigin.Other);
        if (gearCategoryId != 0) scope.Root.GearCategoryId = gearCategoryId;
        scope.Root.Processed = true;
        scope.Root.Damage = damage;
        scope.Root.HasValue = KillPolicy.IsFinite(damage) && damage >= 0;
        scope.Root.Position = position; scope.Root.Direction = direction;
        // Same rule as the limb path: ProcessReceivedDamage carries the game's real impact point, and this
        // prefix runs before the original method (which may show the indicator itself).
        scope.MarkerLocal = scope.Root.LimbObserved && MarkerScopeLocal(scope.Root, source);
        if (scope.MarkerLocal) scope.ImpactId = HitMarkerHud.BeginImpact(position, scope.Root.Kind, true, LimbPointer(enemy, limbId));
        return scope;
    }
    private static void RecordHit(Dam_EnemyDamageBase enemy, DamageRoot root)
    {
        if (!Plugin.MasterEnabled || root.HitRecorded || !root.LocalSource || root.HealthBefore <= 0) return;
        root.HitRecorded = true;
        float value = root.HasValue ? root.Damage : Math.Max(0f, root.HealthBefore - enemy.Health);
        if (!KillPolicy.IsFinite(value) || value < 0) return;
        if (root.Processed && enemy.Health >= root.HealthBefore) value = 0;
        if (value > 0f)
        {
            try
            {
                bool predicted = !SNetwork.SNet.IsMaster && !root.Processed && root.LimbObserved && root.HasValue;
                Counters.ScoreHit(root.AgentPointer.ToInt64(), root.EnemyPointer.ToInt64(), root.HealthBefore,
                    enemy.Health, value, Environment.TickCount64, predicted);
            }
            catch (Exception error) { ErrorLog("[SCORE] hit unavailable;error=" + error.GetType().Name); }
        }
        if (value > 0) Bursts.Add(root.EnemyPointer.ToInt64(), Time.unscaledTime, value);
        // The crosshair marker is a hit confirmation, not a damage readout: it fires even when the blow dealt
        // no readable damage (immunity / already-dead settlement), where the vanilla indicator would also show.
        // The hit/kill lines come from the game's own world-position indicator events; the armour verdict is
        // carried by the impact scope published in the prefix (see BeginLimb/BeginProcessedDamage), never by
        // this late point in the pipeline.
        // 1.2.24: which part of this number the game itself proved it staggered with. Complete runs from the finalizer,
        // so the accumulator and the reaction type read here are the POST-settlement state; the receipt (decided
        // hitreact type) was delivered by the nested EnemyAgent.OnTakeDamage call of this same settlement. The decision
        // itself is the Unity-free StaggerHitPolicy.Decide, so the smoke suite exercises the production rule.
        float staggerTrigger = 0f;
        if (value > 0f)
        {
            try
            {
                bool afterKnown = StaggerHitCapture.TryReadAccumulator(enemy, out float accumulatedAfter);
                EnemyAgent owner = null;
                try { owner = enemy.Owner; } catch { }
                bool reactionKnown = StaggerHitCapture.TryReadReaction(owner, out bool forbiddenNow, out int reactionAfter);
                var facts = new StaggerHitFacts(root.LocalSource, enemy.Health > 0f, value, root.StaggerSeen,
                    root.StaggerDecidedType, root.StaggerForbidden || forbiddenNow,
                    root.StaggerAccumulatorKnown && afterKnown, root.StaggerAccumulatorBefore, accumulatedAfter,
                    root.StaggerReactionKnown && reactionKnown, root.StaggerReactionBefore, reactionAfter);
                StaggerHitVerdict verdict = StaggerHitPolicy.Decide(facts);
                if (verdict.Green) staggerTrigger = value;
                StaggerHitCapture.Report(in verdict, value, Time.frameCount);
            }
            catch (Exception error) { Note("stagger receipt skipped: " + error.GetType().Name); }
        }
        if (value > 0 || root.Kind == HitKind.Armor)
        {
            // 1.2.19: the root's origin travels with the number, and the classifier reports which route it took. The
            // route is the fact the Survival log could not show: twelve per-pellet `[FEEDBACK]` lines appear both when
            // a shot merged and when every pellet drew its own number.
            // D6: `root.PlayerLookup` is the local player this damage came from (ResolveSource: 0 for anybody else),
            // so the volley can refuse a hit that provably belongs to another shooter instead of summing it in.
            DamageNumberRoute route = DamageNumbers.Add(root.Position, value, root.Kind, false, root.GearCategoryId, root.Origin, root.PlayerLookup, staggerTrigger);
            if (value > 0f) DamageFx.NoteDamage(value);
            HitSound.OnLocalHit(root.Kind);
            Note($"number={value:0.####};kind={root.Kind};origin={root.Origin};route={route};hitCat={root.GearCategoryId};frame={Time.frameCount};source={(root.Processed ? "final-settlement" : root.HasValue ? "native-modifiers" : "health-delta")}");
        }
    }
    internal static void Complete(Dam_EnemyDamageBase enemy, DamageScope scope)
    {
        if (!Plugin.MasterEnabled || enemy == null || scope?.Root == null) return;
        DamageRoot root = scope.Root;
        if (root.Invalidated || root.EnemyPointer != enemy.Pointer || !root.LocalSource) return;
        HawCoreScores.SyncWindow();
        RecordHit(enemy, root);
        KillDecision decision = KillPolicy.ClassifyLethalHit(root.LocalSource, root.HealthBefore, enemy.Health, root.LimbObserved, root.Weakspot);
        if (!decision.Credited || root.Credited) return;
        long identity = root.EnemyPointer.ToInt64();
        if (!Ledger.TryCredit(identity))
        {
            // 1.2.35: a refused repeat is the one gate that can silently freeze the counter, so name it once
            // per bounded budget instead of disappearing (Note spends the 12-per-level feedback allowance).
            if (LedgerLogBudget.TryLog("credit-skipped"))
                Plugin.Instance?.Log.LogInfo($"[KILLFEED] credit skipped: identity 0x{identity:X} already credited this life");
            return;
        }
        root.Credited = true;
        EnemyAgent agent = enemy.Owner;
        try { if (agent != null && agent.Damage != null) _identityByAgent[agent.Pointer.ToInt64()] = identity; } catch { }
        // ONE presentation per credited local kill. The tier (live health lines), the flight identity (the
        // enemy's own behavior data) and the kind (the killing limb) are resolved here and then reused by
        // the kill cue, the card and, next phase, the head HUD - nothing re-derives them per frame.
        // The BOSS line is the player's existing KillIcon/HeavyHealthThreshold value, read live: the heavy
        // kill icon and the BOSS tier therefore share one authority, and a legacy cfg keeps its own line.
        KillTierBoundaries tiers = KillPolicy.ResolveTierBoundaries(
            Plugin.KillMinorHealthThreshold != null ? Plugin.KillMinorHealthThreshold.Value : KillDefaults.MinorHealthThreshold,
            Plugin.KillHeavyHealthThreshold != null ? Plugin.KillHeavyHealthThreshold.Value : KillPolicy.DefaultHeavyHealthThreshold);
        KillPresentation presentation = KillPresentationPolicy.Build(decision.Kind, enemy.HealthMax, tiers,
            IsFlyer(agent), HasArmorLimb(enemy));
        long agentKey = agent != null ? agent.Pointer.ToInt64() : 0;
        SyncHostKillState();
        bool sharedHost = SharedHostCreditsActive();
        bool duplicate = false;
        // A subscribed active host lets the shared entry credit once (including GlobalID=0).
        // Native presentation - gear source, kill cue, head icon and weakspot kind - stays intact.
        KillEvidence upgrade = sharedHost ? Counters.EstimateTicket(agentKey)
            : Counters.Add(presentation.Tier, agentKey, Environment.TickCount64, SafeNetworkId(agent), out duplicate);
        if (!sharedHost && duplicate) return; // 1.2.55: HawCore already settled this death; never replay card or sound
        HitSound.OnLocalKill(presentation.Tier, presentation.Flight);
        // Head-top kill icon: the world anchor is snapshotted ONCE, right here, while this enemy is still the
        // object that just died, and the icon freezes on it (1.2.16). The corpse may sink, be hidden or be
        // pooled into a new enemy later; the icon only ever reprojects the point it captured at the credit.
        // The returned token ties THIS kill to THAT slot. It is 0 when no anchor could be captured at all
        // (no finite head point AND no finite lethal position), which is exactly the case the card has to
        // cover as the visible fallback instead of the kill ending up as sound only (review F1).
        // 1.2.18 (finding 3, FIXED): a kill made while KillIcon/HeadEnabled is OFF must NOT mint an icon token.
        // A token extended this card's lifetime to the (invisible) icon's expiry and left a queued icon that the
        // player's next hot-enable replayed. The two channels are independent: a disabled head channel leaves no
        // trace on the card and cannot replay kills from the time it was off.
        float now = Time.unscaledTime;
        bool headChannel = Plugin.KillIconHeadEnabled != null && Plugin.KillIconHeadEnabled.Value;
        int iconToken = headChannel ? SnapshotKillIcon(agent, presentation, now, root.Position) : 0;
        float iconExpiresAt = iconToken > 0
            ? now + KillIconPolicy.Lifetime(Plugin.KillIconLifetime != null ? Plugin.KillIconLifetime.Value : KillIconPolicy.DefaultLifetimeSeconds)
            : 0f;
        if (agent == null) return;
        if (root.Equipment.Origin == GearOrigin.Unknown) root.Equipment = CardAttribution.Capture(root);
        float distance = float.NaN;
        try { var local = PlayerManager.GetLocalPlayerAgent(); if (local != null) distance = Vector3.Distance(local.transform.position, agent.transform.position); } catch { }
        string rawName = ResolveEnemyName(agent);
        string displayName = EnemyNames.Resolve(agent.EnemyDataID, rawName);
        var card = new KillCard(decision.Kind, presentation.Tier, rawName, distance, enemy.HealthMax, now,
            Plugin.MaxDistance?.Value ?? KillDefaults.MaxDistance, agent.EnemyDataID, presentation.Flight,
            iconToken, iconExpiresAt, root.Equipment, false, upgrade);
        if (Plugin.KillCardEnabled == null || Plugin.KillCardEnabled.Value)
            QueueCard(card, now);
        else if (upgrade != null) Cards.RemoveEstimate(upgrade);
        if (KillLogBudget.TryLog(decision.Kind == KillKind.Weakspot ? "classification=WEAKSPOT" : "classification=NORMAL"))
            Plugin.Instance.Log.LogInfo($"[KILLFEED] classification={(decision.Kind == KillKind.Weakspot ? "WEAKSPOT" : "NORMAL")};tier={presentation.Tier};flight={presentation.Flight};healthMax={enemy.HealthMax:0.##};enemyId={agent.EnemyDataID};rawName={rawName};displayName={displayName};distance={card.DistanceText};limbObserved={root.LimbObserved}.");
    }
    private static KillTierBoundaries CounterTierBoundaries() => KillPolicy.ResolveTierBoundaries(
        Plugin.KillMinorHealthThreshold != null ? Plugin.KillMinorHealthThreshold.Value : KillDefaults.MinorHealthThreshold,
        Plugin.KillHeavyHealthThreshold != null ? Plugin.KillHeavyHealthThreshold.Value : KillPolicy.DefaultHeavyHealthThreshold);
    internal static void CompleteFromAgent(EnemyAgent agent)
    {
        var enemy = agent?.Damage;
        if (!Plugin.MasterEnabled || enemy == null) return;
        if (_active?.Root == null)
        {
            if (ConfirmClientDeath(agent, enemy, null)) return;
            // An unmatched death is not a kill attribution; do not spend the damage-routing log budget.
            if (LedgerLogBudget.TryLog("completion-without-settlement"))
                Plugin.Instance?.Log.LogInfo("[KILLFEED] kill=unsettled;reason=no-active-damage-settlement;note=death-hook-outside-our-settlement");
            return;
        }
        if (_active.Root.EnemyPointer == enemy.Pointer)
        {
            DamageRoot root = _active.Root;
            Complete(enemy, _active);
            // 1.2.38: this death landed INSIDE our own still-running settlement (20 HP, three 8s: the third hit has
            // not been published at this point). Confirming here would judge the candidate from the earlier hits only
            // and CLOSE the life, which permanently kills the completion the finalizer is about to make after this
            // very hit. The armed flag is the proof that the finalizer will settle it, so the immediate confirmation
            // is skipped; a known competing source still cannot slip through, because the finalizer's confirmation
            // runs the same competing check against this same root.
            if (root.Death.Armed) return;
            ConfirmClientDeath(agent, enemy, root);
            return;
        }
        ConfirmClientDeath(agent, enemy, _active.Root);
    }
    internal static void EnemyDied(EnemyAgent agent, bool ranOriginal)
    {
        if (!Plugin.MasterEnabled || agent == null) return;
        // A POSTFIX still runs when a prefix skipped the original method. Nothing below may act on a call whose body
        // never executed - not the pending flag, not the bar frame, not the counting path, not the corpse schedule.
        if (!ranOriginal)
        {
            CountLog("[KILLCOUNTER] on-dead skipped;reason=original-skipped");
            return;
        }
        if (!DeathObserved(agent))
        {
            CountLog("[KILLCOUNTER] on-dead skipped;reason=death-not-proven");
            return;
        }
        MarkDeathPending(agent);
        NotifyBar(() => EnemyBar.OnDeath(agent), "on-dead");
        try { CompleteFromAgent(agent); }
        finally { ScheduleCorpseForDeath(agent, "EnemyAgent.OnDead"); }
    }
    internal static void ScheduleCorpseForDeath(EnemyAgent agent, string source)
    {
        if (!Plugin.MasterEnabled || agent == null) return;
        IntPtr damagePointer = IntPtr.Zero;
        try { if (agent.Damage != null) damagePointer = agent.Damage.Pointer; } catch { }
        DamageRoot root = _active?.Root;
        Vector3 direction = damagePointer != IntPtr.Zero && root != null && root.EnemyPointer == damagePointer ? root.Direction : Vector3.zero;
        float burstDamage = damagePointer != IntPtr.Zero ? Bursts.Sum(damagePointer.ToInt64(), Time.unscaledTime) : 0f;
        float strength = burstDamage > 0f ? FeedbackPolicy.Strength(burstDamage) : FeedbackPolicy.DefaultDeathStrength;
        CorpseFeedback.Schedule(agent, direction, strength, source);
    }
    internal static void CompleteFromActive(Dam_EnemyDamageBase enemy, bool ranOriginal)
    {
        if (!Plugin.MasterEnabled || enemy == null) return;
        // A POSTFIX still runs when a prefix skipped the original method. Nothing below may act for a call whose body
        // never executed, and that includes the corpse schedule in the finally block.
        if (!ranOriginal)
        {
            CountLog("[KILLCOUNTER] instant-dead skipped;reason=original-skipped");
            return;
        }
        EnemyAgent agent = null;
        bool died = false;
        try
        {
            agent = enemy.Owner;
            // "InstantDead happened" is not "this enemy died here": the proof is the state the method left behind, a
            // finite health at or below zero. Without it nothing runs - no pending flag, no bar frame, no confirmation,
            // and (via `died`) no corpse schedule either.
            float health = float.NaN;
            try { health = enemy.Health; } catch { }
            died = DeathProven(health);
            if (!died)
            {
                CountLog("[KILLCOUNTER] instant-dead skipped;reason=no-death-proof");
                return;
            }
            MarkDeathPending(agent);
            NotifyBar(() => EnemyBar.OnDeath(agent), "instant-dead");
            if (_active?.Root?.EnemyPointer == enemy.Pointer)
            {
                DamageRoot root = _active.Root;
                Complete(enemy, _active);
                // A local, armed settlement belongs to the finalizer. A KNOWN non-local one does not: it must be
                // revoked right here, or a later source-less OnDead could credit a kill that provably belongs to
                // somebody else.
                if (root.Death.Armed && root.LocalSource) return;
                ConfirmClientDeath(agent, enemy, root);
                return;
            }
            ConfirmClientDeath(agent, enemy, null);   // async death: the same fallback OnDead already uses
        }
        finally { if (died) ScheduleCorpseForDeath(agent, "Dam_EnemyDamageBase.InstantDead"); }
    }
    // 1.2.38: the death proof behind CompleteFromActive. `CrossedLethalHealth` needs both sides of the crossing, and
    // this path only ever sees the settled value, so it asserts the one fact that matters: health was readable and it
    // is at or below zero. NaN/Infinity (unreadable) never counts as a death.
    private static bool DeathProven(float health) => KillPolicy.IsFinite(health) && health <= 0f;
    // 1.2.38: is this enemy actually dead, proven from state rather than from "the hook ran"? A postfix still runs
    // when a prefix skipped the original, so the hook is never the proof: either the agent is already flagged dead or
    // its damage component settled a finite health at or below zero. Unreadable state proves nothing.
    private static bool DeathObserved(EnemyAgent agent)
    {
        try
        {
            if (agent == null) return false;
            if (!agent.Alive) return true;
            var damage = agent.Damage;
            return damage != null && DeathProven(damage.Health);
        }
        catch (Exception error) { ErrorLog("[KILLCOUNTER] death-proof unreadable;error=" + error.GetType().Name); return false; }
    }
    private static ushort SafeNetworkId(EnemyAgent agent)
    {
        try { return agent != null ? agent.GlobalID : (ushort)0; } catch { return 0; }
    }
    internal static Exception End(Dam_EnemyDamageBase enemy, DamageScope scope, Exception error)
    {
        try
        {
            if (error == null)
            {
                try { Complete(enemy, scope); }
                catch (Exception captureError) { Note("capture skipped: " + captureError.Message); }
            }

            try
            {
                DamageRoot root = scope?.Root;
                if (error == null && enemy != null && root != null && !root.Invalidated && root.EnemyPointer == enemy.Pointer
                    && KillPolicy.CrossedLethalHealth(root.HealthBefore, enemy.Health))
                {
                    ScheduleCorpseForDeath(enemy.Owner, "lethal-damage");
                }
            }
            catch (Exception scheduleError) { Note("lethal corpse scheduling skipped: " + scheduleError.GetType().Name); }
        }
        finally
        {
            // Pop the impact scope even when the original method threw, so a failed call cannot leave a
            // stale armour verdict behind for a later, unrelated indicator event.
            HitMarkerHud.EndImpact(scope != null ? scope.ImpactId : 0);
            if (ReferenceEquals(_active, scope)) _active = scope?.Previous;
        }
        return error;
    }
    internal static VisibleKillCard[] Snapshot(float now, VisibleKillCard[] buffer = null)
        => Cards.Snapshot(now, Plugin.CardLifetime.Value, Plugin.FadeSeconds.Value, ClampCards(Plugin.MaxCards.Value), buffer);
    internal static void AddPreview(bool weakspot)
    {
        if (!Plugin.MasterEnabled) return;
        float now = Time.unscaledTime;
        // The card channel and the head-icon channel are independent now: F9 queues a preview card only
        // when Card/Enabled is on, and a preview icon only when KillIcon/HeadEnabled is on.
        if (Plugin.KillCardEnabled == null || Plugin.KillCardEnabled.Value)
        {
            // F6: the weakspot sample is the ELITE tier, so its card icon is the medium/weakspot raster again
            // F6: the weakspot sample is the ELITE tier, so its card icon is the medium/weakspot raster again
            // instead of the same light one the normal sample uses. Token -1 marks "preview, not a kill": the
            // card follows the Display switch only and never claims a head icon.
            Cards.Enqueue(new KillCard(weakspot ? KillKind.Weakspot : KillKind.Normal, KillPresentationPolicy.PreviewTier(weakspot),
                weakspot ? "大壮" : "小白", weakspot ? 13f : 27f, weakspot ? 120f : 80f, now,
                KillDefaults.MaxDistance, 0u, KillFlight.None, -1, 0f,
                CardAttribution.Preview(weakspot ? GearOrigin.Special : GearOrigin.Primary,
                    KillPolicy.IsChinese(Plugin.Language.Value) ? (weakspot ? "机关枪" : "突击步枪") : (weakspot ? "Machine Gun" : "Assault Rifle"))),
                now, Plugin.CardLifetime.Value, Plugin.FadeSeconds.Value, ClampCards(Plugin.MaxCards.Value));
        }
        // F9 always previews the nine head-icon combinations (tier x flight) when the head channel is on; the
        // preview set replaces itself so a double key press cannot stack 18 preview icons.
        if (Plugin.KillIconHeadEnabled != null && Plugin.KillIconHeadEnabled.Value)
        {
            KillIconHud.AddPreview(now);
        }
    }

    // The head point uses exactly the helper the enemy bar uses, plus a clearance that keeps the icon above
    // the bar when the bar itself is in Head mode. The anchor is frozen HERE (1.2.16): it is captured once,
    // while the enemy is still the object that died, and the icon never re-reads the corpse afterwards.
    // Order of sources, so nothing is ever faked:
    //   1. the enemy's own head point (KillIconPolicy.AnchorSourceHead) - the normal case;
    //   2. the world position the lethal damage call already carried (AnchorSourceLethal), lifted by the same
    //      clearance, because a head lookup can fail on a corpse whose head limb was just destroyed;
    //   3. nothing: the kill returns 0, which is the signal the card uses to show itself as the visible
    //      fallback (review F1). A screen-centre icon is never invented.
    private static int SnapshotKillIcon(EnemyAgent agent, KillPresentation presentation, float now, Vector3 lethalPosition)
    {
        if (agent == null) return 0;
        try
        {
            float gap = KillIconPolicy.Gap(Plugin.KillIconGap != null ? Plugin.KillIconGap.Value : KillIconPolicy.DefaultGapMetres);
            bool barEnabled = Plugin.EnemyBarEnabled == null || Plugin.EnemyBarEnabled.Value;
            bool barHead = BarPolicy.IsHeadMode(Plugin.EnemyBarAnchor != null ? Plugin.EnemyBarAnchor.Value : null);
            float barOffset = BarPolicy.HeadOffset(Plugin.EnemyBarHeadOffset != null ? Plugin.EnemyBarHeadOffset.Value : BarPolicy.DefaultHeadOffsetMetres);
            float clearance = KillIconPolicy.HeadAnchorOffset(barEnabled, barHead, barOffset, gap);
            if (EnemyFocus.TryGetHeadWorld(agent, clearance, out Vector3 head))
                return KillIconHud.Add(agent, head, presentation, clearance, now, KillIconPolicy.AnchorSourceHead);
            Vector3 fallback = lethalPosition + Vector3.up * clearance;
            if (!KillPolicy.IsFinite(fallback.x) || !KillPolicy.IsFinite(fallback.y) || !KillPolicy.IsFinite(fallback.z)) return 0;
            return KillIconHud.Add(agent, fallback, presentation, clearance, now, KillIconPolicy.AnchorSourceLethal);
        }
        catch (Exception error) { Note("kill-icon snapshot skipped: " + error.GetType().Name); return 0; }
    }
    internal static void ObserveState(eGameStateName state)
    {
        if (state == eGameStateName.InLevel) { Counters.EnterLevel(); HawCoreHostKillsLink.Refresh(true); SyncHostKillState(); HawCoreScores.Reset(); HawCoreScores.SyncWindow(); CorpseFeedback.EnterLevel(); TeammateMarks.EnterLevel(); KillIconOccluders.EnterLevel(); return; }
        // 1.2.38: one bounded receipt per level, before the reset wipes the tallies. A level that counted nothing
        // still says why (the refusal groups), so a quiet log can never be mistaken for a quiet counter.
        LogCounterSummary("state:" + state);
        Reset("state:" + state);
    }
    internal static void LogPatchReceipts(Harmony harmony, ManualLogSource log)
    {
        foreach (MethodBase method in harmony.GetPatchedMethods())
        {
            var info = Harmony.GetPatchInfo(method);
            log.LogInfo($"[DIAG] patch {method.DeclaringType.Name}.{method.Name}: pre={info.Prefixes.Count},post={info.Postfixes.Count},final={info.Finalizers.Count}");
        }
    }
    private static int ClampCards(int value) => Math.Max(1, Math.Min(6, value));
    private static (bool Local, ulong Lookup) ResolveSource(Agent source)
    {
        try { var owner = source?.TryCast<PlayerAgent>()?.Owner; return owner != null && owner.IsLocal ? (true, owner.Lookup) : (false, 0); }
        catch { return (false, 0); }
    }
    // 1.2.58: marker-only local gate matching native LocalPlayerAgent.IsLocallyOwned. Never widens score
    // attribution. Null source and any interop exception degrade to the existing root-local verdict.
    private static bool MarkerScopeLocal(DamageRoot root, Agent source)
    {
        bool rootLocal = root != null && root.LocalSource;
        bool player = false, owned = false;
        try
        {
            if (source != null)
            {
                player = source.TryCast<PlayerAgent>() != null;
                owned = player && source.IsLocallyOwned;
            }
        }
        catch { player = false; owned = false; }
        return HitMarkerPolicy.ImpactIsLocal(rootLocal, player, owned);
    }
    private static long LimbPointer(Dam_EnemyDamageLimb limb)
    {
        try { return limb != null && !limb.WasCollected ? limb.Pointer.ToInt64() : 0; }
        catch { return 0; }
    }
    private static long LimbPointer(Dam_EnemyDamageBase enemy, int limbId)
    {
        try
        {
            if (enemy == null || limbId < 0) return 0;
            var limbs = enemy.DamageLimbs;
            return limbs != null && limbId < limbs.Length ? LimbPointer(limbs[limbId]) : 0;
        }
        catch { return 0; }
    }
    // Flight identity: the game's own behavior block, never a guess from the enemy name or id. The agent
    // exposes it directly; the data-block lookup is the fallback for an agent whose reference is not
    // populated yet. Unreadable data means "not a flyer" and the log line only fires once per reason.
    private static bool IsFlyer(EnemyAgent agent)
    {
        if (agent == null) return false;
        try
        {
            EnemyBehaviorDataBlock behavior = agent.EnemyBehaviorData;
            if (behavior == null)
            {
                EnemyDataBlock data = agent.EnemyData;
                uint behaviorId = data != null ? data.BehaviorDataId : 0;
                if (behaviorId != 0) behavior = GameDataBlockBase<EnemyBehaviorDataBlock>.GetBlock(behaviorId);
            }
            return behavior != null && behavior.IsFlyer;
        }
        catch (Exception error)
        {
            Note("flyer probe skipped: " + error.GetType().Name);
            return false;
        }
    }

    // Armor identity: the enemy's own limb layout (does any limb carry armor), NOT the limb that landed
    // the killing blow - a head shot on an armored flyer still reports armored flight.
    private static bool HasArmorLimb(Dam_EnemyDamageBase enemy)
    {
        if (enemy == null) return false;
        try
        {
            var limbs = enemy.DamageLimbs;
            if (limbs == null) return false;
            for (int i = 0; i < limbs.Length; i++)
            {
                var limb = limbs[i];
                if (limb != null && limb.m_type == eLimbDamageType.Armor) return true;
            }
        }
        catch (Exception error)
        {
            Note("armor probe skipped: " + error.GetType().Name);
        }
        return false;
    }

    private static string ResolveEnemyName(EnemyAgent agent)
    {
        try { var block = GameDataBlockBase<EnemyDataBlock>.GetBlock(agent.EnemyDataID); if (block != null && !string.IsNullOrWhiteSpace(block.name)) return block.name; } catch { }
        try { return agent.name; } catch { return "Unknown"; }
    }
    internal static DamageScope Guard(Func<DamageScope> capture)
    {
        if (!Plugin.MasterEnabled) return null;
        var previous = _active;
        try { return capture(); }
        catch (Exception error) { _active = previous; Note("capture unavailable: " + error.Message); return null; }
    }
    internal static void GuardAction(Action action)
    {
        try { action(); } catch (Exception error) { Note("feedback skipped: " + error.Message); }
    }
    internal static Exception EndLimb(Dam_EnemyDamageLimb limb, DamageScope scope, Exception error, bool ranOriginal)
    {
        Dam_EnemyDamageBase enemy = null;
        try { enemy = limb?.m_base; } catch { }
        if (!ranOriginal && scope?.Root != null) scope.Root.Death = default;
        Exception result = End(ranOriginal ? enemy : null, scope, error);
        if (ranOriginal && error == null)
        {
            ObserveClientHit(enemy, scope?.Root);
            // 1.2.38: a death that landed INSIDE this call left its flag on the root. The finalizer is the only place
            // that can prove the settlement really ran (ranOriginal) and threw nothing, and it runs AFTER the health
            // settled - so this is where a killing blow becomes countable.
            CompletePendingDeath(enemy, scope?.Root);
        }
        return result;
    }
    // Everything the estimate needs before it may build a candidate: our own hit, a readable positive baseline, a
    // readable positive damage value, an observed limb, and one observation per root. `Processed` is part of the gate:
    // it says the damage number came from the game's own settlement step, and a settled root is not ours to estimate
    // from.
    private static bool ClientHitEligible(DamageRoot root)
        => root != null && !root.Invalidated && root.LocalSource && root.PlayerLookup != 0 && root.HasValue && root.LimbObserved
           && !root.Processed && !root.Credited && !root.ClientHitSeen && root.HealthBefore > 0 && root.Damage > 0;
    // 1.2.62: a processed local settlement never publishes a client estimate, but its own gear evidence survives.
    private static bool ProcessedHitGearEligible(DamageRoot root)
        => root != null && KillCounterPolicy.ProcessedGearOnly(true, root.Invalidated, root.LocalSource, root.PlayerLookup,
            root.HasValue, root.LimbObserved, root.Processed, root.Credited, root.ClientHitSeen, root.HealthBefore, root.Damage);
    private static void ObserveClientHit(Dam_EnemyDamageBase enemy, DamageRoot root)
    {
        if (!Plugin.MasterEnabled || root == null) return;
        bool eligible = ClientHitEligible(root);
        bool processedGear = !eligible && ProcessedHitGearEligible(root);
        if (!eligible && !processedGear) return;
        try
        {
            if (SNetwork.SNet.IsMaster || enemy == null || enemy.Pointer != root.EnemyPointer) return;
            var agent = enemy.Owner;
            if (agent == null) return;
            ushort networkId = SafeNetworkId(agent);
            if (networkId == 0) return;
            // 1.2.54: the old "!agent.Alive" early-out dropped local killing blows whose death callback landed
            // outside the settlement. A target already dead at settlement may publish only when this hit started
            // against a living target and the same life (agent + damage + network id) is still being settled; the
            // real death callback must still confirm it. Dead-at-start targets, recycled identities and unknown
            // network ids never publish this way.
            bool publishable = KillCounterPolicy.PublishableAtSettlement(agent.Alive, root.AliveAtHitStart,
                root.AgentPointer == agent.Pointer, root.EnemyPointer == enemy.Pointer,
                root.NetworkIdAtHitStart != 0 && root.NetworkIdAtHitStart == networkId);
            if (!publishable) return;
            if (eligible) PublishClientHit(enemy, agent, root, "hit");
            else RecordProcessedHitGear(agent, root);
            // The one-shot flag is spent only after the observation was actually published: a guard that bailed out
            // above must leave the root open, otherwise this damage call can never be observed again.
            root.ClientHitSeen = true;
        }
        catch (Exception error) { ErrorLog("[KILLCOUNTER] client=capture-unavailable;error=" + error.GetType().Name); }
    }
    private static void PublishClientHit(Dam_EnemyDamageBase enemy, EnemyAgent agent, DamageRoot root, string source)
    {
        RegisterLife(agent);
        var volley = root.Origin == DamageOrigin.Bullet ? ShotgunDamageNumberCapture.CurrentLocalVolley(root.PlayerLookup) : null;
        long owner = agent.Pointer.ToInt64(), damage = enemy.Pointer.ToInt64(), now = Environment.TickCount64;
        ushort id = agent.GlobalID;
        if (root.Equipment.Origin == GearOrigin.Unknown && Counters.NeedsSource(owner, damage, id, now, root.HealthBefore, root.Damage, volley))
            root.Equipment = CardAttribution.Capture(root);
        // 1.2.62: the host may confirm this life as ours even when this client's own accounting never
        // crossed its lethal threshold; capture or reuse the gear actually observed on this life's own local hit
        // once per life/weapon/window, never the currently held weapon.
        if (root.Equipment.Origin == GearOrigin.Unknown)
            root.Equipment = ResolveHitGear(owner, damage, id, now, root);
        bool unproven = root.Equipment.Origin == GearOrigin.Unknown && root.Equipment.GearChecksum == 0u;
        bool candidate = Counters.ObserveClientHit(owner, damage, id, now, root.HealthBefore, root.Damage, volley,
            root.Equipment, root.Weakspot, unproven);
        if (candidate && ClientCandidateLogBudget.TryLog("candidate"))
            Plugin.Instance?.Log.LogInfo($"[KILLCOUNTER] client=candidate;source={source};enemyId={agent.EnemyDataID};instance={agent.GlobalID};healthBefore={root.HealthBefore:0.##};hit={root.Damage:0.##};volley={volley != null}");
    }
    // 1.2.62: resolve this hit's gear evidence. A matching same-gun context reuses the life's fresh cached gear,
    // so a baseline rebuild keeps it and every real same-gun hit refreshes its timestamp; a changed context
    // captures its own gear and, when that capture fails, drops the disproved old gear; no context and the
    // currently held weapon never borrow one.
    private static GearCredit ResolveHitGear(long owner, long damage, ushort id, long now, DamageRoot root)
    {
        if (root.Equipment.Origin != GearOrigin.Unknown) return root.Equipment;
        if (Counters.NeedsHitGear(owner, damage, id, now, CardAttribution.Active.Origin, CardAttribution.Active.Checksum, root.GearCategoryId != 0))
        {
            GearCredit captured = CardAttribution.Capture(root);
            if (captured.Origin == GearOrigin.Unknown)
                Counters.DropMismatchedHitGear(owner, damage, id, CardAttribution.Active.Origin, CardAttribution.Active.Checksum);
            return captured;
        }
        return Counters.TryReuseHitGear(owner, damage, id, now, CardAttribution.Active.Origin, CardAttribution.Active.Checksum, out GearCredit cached)
            ? cached : default;
    }
    // 1.2.62: a local hit whose settlement already ran through ProcessReceivedDamage keeps its own gear evidence
    // for the later host confirmation; no client candidate, damage accumulation, count, score or kill is made.
    private static void RecordProcessedHitGear(EnemyAgent agent, DamageRoot root)
    {
        long owner = agent.Pointer.ToInt64(), damage = root.EnemyPointer.ToInt64(), now = Environment.TickCount64;
        ushort id = SafeNetworkId(agent);
        root.Equipment = ResolveHitGear(owner, damage, id, now, root);
        Counters.RecordHitGear(owner, damage, id, now, root.Equipment);
    }
    // 1.2.38: a death callback fired while this settlement was still on the stack. Nothing is settled on the strength
    // of the flag alone - by the time the finalizer runs, every fact that made the flag meaningful is proved again:
    //   * the same root (damage component pointer) of the same enemy, still the one this call is settling;
    //   * the same LIFE: the agent object is the one that died, and its global id did not change (a recycled clone
    //     would differ in at least one of them);
    //   * a real death, proven from state - not from the fact that a hook ran;
    //   * the original method really ran and threw nothing (checked by EndLimb before calling this);
    //   * nothing already credited this root: neither the exact path (root.Credited) nor a previous completion;
    //   * our own hit with a readable positive baseline and a readable positive damage value, plus the observed limb
    //     the normal path also requires.
    // A stale frame, a despawn, or a pooled reuse fails one of these and the death is left to the asynchronous path.
    private static void CompletePendingDeath(Dam_EnemyDamageBase enemy, DamageRoot root)
    {
        if (!Plugin.MasterEnabled) return;
        if (root == null || !root.Death.Armed) return;
        PendingDeath pending = root.Death;
        root.Death.Armed = false;   // one completion attempt per root, whatever the outcome
        try
        {
            if (enemy == null || root.EnemyPointer != enemy.Pointer) return;
            if (pending.DamagePointer == 0 || pending.DamagePointer != enemy.Pointer.ToInt64()) return;
            if (root.Credited || root.ClientCredited) return;
            // This path may never become a second, weaker entrance to the counter: a processed root, an unreadable
            // global id, an unobserved limb or a foreign source can add nothing from here.
            if (root.Processed) { CountLog("[KILLCOUNTER] pending-death skipped;reason=processed-root"); return; }
            if (pending.NetworkId == 0) { CountLog("[KILLCOUNTER] pending-death skipped;reason=no-network-id"); return; }
            if (!root.LimbObserved) { CountLog("[KILLCOUNTER] pending-death skipped;reason=no-limb"); return; }
            var agent = enemy.Owner;
            if (agent == null || agent.Pointer.ToInt64() != pending.AgentPointer) return;
            if (SafeNetworkId(agent) != pending.NetworkId) return;
            if (!DeathObserved(agent)) { CountLog("[KILLCOUNTER] pending-death skipped;reason=death-not-proven"); return; }
            if (Time.frameCount - pending.Frame > 1) { CountLog("[KILLCOUNTER] pending-death skipped;reason=stale-frame"); return; }
            if (SNetwork.SNet.IsMaster) return;
            if (GameStateManager.CurrentStateName != eGameStateName.InLevel) return;
            if (!root.ClientHitSeen)
            {
                // Only a fully eligible root may add a hit here - exactly the gate the normal path uses.
                if (!ClientHitEligible(root)) { CountLog("[KILLCOUNTER] pending-death skipped;reason=ineligible-root"); return; }
                PublishClientHit(enemy, agent, root, "pending-death");
                root.ClientHitSeen = true;
            }
            // Confirming a life that holds no candidate would CLOSE it and swallow what the asynchronous OnDead path
            // could still use, so the counter is asked before any confirmation.
            if (!Counters.HasClientCandidate(agent.Pointer.ToInt64())) return;
            if (ConfirmClientDeath(agent, enemy, root, "pending-death")) root.ClientCredited = true;
        }
        catch (Exception error) { ErrorLog("[KILLCOUNTER] pending-death skipped;error=" + error.GetType().Name); }
    }
    // A setup or a despawn of the object that owns an armed settlement voids that settlement. A pooled clone handed
    // back on the same pointer must never let the previous life's death settle against the new one.
    private static void VoidPendingFor(EnemyAgent agent)
    {
        try
        {
            if (agent == null) return;
            var owner = agent.Pointer;
            IntPtr damage = IntPtr.Zero;
            try { damage = agent.Damage?.Pointer ?? IntPtr.Zero; } catch { }
            for (DamageScope scope = _active; scope != null; scope = scope.Previous)
            {
                DamageRoot root = scope.Root;
                if (root == null || root.Invalidated) continue;
                if (root.AgentPointer != owner && root.Death.AgentPointer != owner.ToInt64()
                    && (damage == IntPtr.Zero || root.EnemyPointer != damage)) continue;
                root.Invalidated = true;
                root.Death = default;
            }
        }
        catch (Exception error) { ErrorLog("[KILLCOUNTER] pending-void skipped;error=" + error.GetType().Name); }
    }
    // Called from both real death hooks before anything else. It only arms the settlement of THIS enemy that is on the
    // stack right now, and only when that settlement could credit at all; everything else is left to the asynchronous
    // path. The evidence it snapshots is re-proved at completion - a bare flag would not survive a recycled agent.
    private static void MarkDeathPending(EnemyAgent agent)
    {
        try
        {
            DamageRoot root = _active?.Root;
            if (root == null || root.Invalidated || agent == null) return;
            var damage = agent.Damage;
            if (damage == null || damage.Pointer != root.EnemyPointer) return;
            if (root.Death.Armed) return;
            // Arming is pointless for a root that can never complete, and a zero global id is not an identity: it can
            // never prove "same life" later, so it must not be recorded as if it did.
            if (root.Processed) return;
            if (!root.LocalSource || root.PlayerLookup == 0 || !root.HasValue || root.HealthBefore <= 0 || root.Damage <= 0) return;
            if (!root.LimbObserved) return;
            if (root.Credited || root.ClientCredited) return;
            ushort networkId = SafeNetworkId(agent);
            if (networkId == 0) { CountLog("[KILLCOUNTER] pending-flag skipped;reason=no-network-id"); return; }
            root.Death = new PendingDeath
            {
                Armed = true,
                AgentPointer = agent.Pointer.ToInt64(),
                DamagePointer = damage.Pointer.ToInt64(),
                NetworkId = networkId,
                Frame = Time.frameCount,
            };
        }
        catch (Exception error) { ErrorLog("[KILLCOUNTER] pending-flag skipped;error=" + error.GetType().Name); }
    }
    private static bool ConfirmClientDeath(EnemyAgent agent, Dam_EnemyDamageBase enemy, DamageRoot active, string source = "EnemyAgent.OnDead")
    {
        try
        {
            if (!Plugin.MasterEnabled) return false;
            HawCoreScores.SyncWindow();
            if (SNetwork.SNet.IsMaster || GameStateManager.CurrentStateName != eGameStateName.InLevel || enemy == null || SafeNetworkId(agent) == 0) return false;
            KillTier tier = KillPolicy.ClassifyTier(enemy.HealthMax, CounterTierBoundaries());
            bool competing = active != null && active.EnemyPointer == enemy.Pointer && active.SourceKnown && !active.LocalSource;
            if (!Counters.ConfirmClientDeath(agent.Pointer.ToInt64(), enemy.Pointer.ToInt64(), agent.GlobalID,
                Environment.TickCount64, tier, competing, out KillEvidence ticket, out ClientRefusal refusal))
            {
                if (ClientRefusalLogBudget.TryLog("refused;reason=" + refusal))
                    Plugin.Instance?.Log.LogInfo($"[KILLCOUNTER] client=refused;reason={refusal}");
                return false;
            }
            try { QueueEstimate(agent, enemy, tier, ticket); }
            catch (Exception cardError) { ErrorLog("[CARD] estimate unavailable;error=" + cardError.GetType().Name); }
            if (ClientCreditLogBudget.TryLog("credited"))
                Plugin.Instance?.Log.LogInfo($"[KILLCOUNTER] client=credited;estimated=true;source={source};tier={tier};enemyId={agent.EnemyDataID};instance={agent.GlobalID}");
            return true;
        }
        catch (Exception error) { ErrorLog("[KILLCOUNTER] client=confirmation-unavailable;error=" + error.GetType().Name); return false; }
    }
    private static void Note(string message)
    {
        if (_diagnosticBudget-- > 0) { Plugin.Instance?.Log.LogInfo("[FEEDBACK] " + message); return; }
        // One receipt the first time the allowance runs out, so a quiet log can never be mistaken for a quiet fight.
        if (_diagnosticBudgetNoted) return;
        _diagnosticBudgetNoted = true;
        Plugin.Instance?.Log.LogInfo($"[FEEDBACK] suppressed;reason=budget;limit={FeedbackLines};note=one-line-per-level-then-silent");
    }
    // 1.2.38: the counter's own receipts. They use their own allowance (first three per key, then every hundredth), so
    // diagnosing the counter can never eat the 12 feedback lines that explain damage routing, and the level summary
    // below is emitted exactly once per level regardless.
    private static void CountLog(string message)
    {
        try { if (CountLogBudget.TryLog(message)) Plugin.Instance?.Log.LogInfo(message); } catch { }
    }
    private static void ErrorLog(string message)
    {
        try { if (ErrorLogBudget.TryLog(message)) Plugin.Instance?.Log.LogInfo(message); } catch { }
    }
    // The bar hooks are read-only and must never be able to change what this class does. One isolation point for all
    // three of them, so a bar-side exception can only cost its own frame.
    private static void NotifyBar(Action action, string stage)
    {
        try { action(); }
        catch (Exception error) { ErrorLog("[ENEMYBAR] " + stage + " skipped;error=" + error.GetType().Name); }
    }
    private static void QueueEstimate(EnemyAgent agent, Dam_EnemyDamageBase enemy, KillTier tier, KillEvidence ticket)
    {
        if (ticket == null || (Plugin.KillCardEnabled != null && !Plugin.KillCardEnabled.Value)) return;
        float distance = float.NaN;
        try
        {
            var local = PlayerManager.GetLocalPlayerAgent();
            if (local != null) distance = Vector3.Distance(local.transform.position, agent.transform.position);
        }
        catch { }
        var kind = ticket.Weak ? KillKind.Weakspot : KillKind.Normal;
        float now = Time.unscaledTime;
        var flight = KillPresentationPolicy.Build(kind, enemy.HealthMax, CounterTierBoundaries(),
            IsFlyer(agent), HasArmorLimb(enemy)).Flight;
        var card = new KillCard(kind, tier, ResolveEnemyName(agent), distance, enemy.HealthMax, now,
            Plugin.MaxDistance?.Value ?? KillDefaults.MaxDistance, agent.EnemyDataID, flight,
            source: ticket.Source, estimated: true, ticket: ticket);
        QueueCard(card, now);
    }

    // ---- 1.2.55: HawCore host-authoritative kill event --------------------------------------------
    private static long AgentKeyForGlobalId(ushort globalId)
        => globalId != 0 && _agentKeyByGlobalId.TryGetValue(globalId, out long key) ? key : 0L;

    private static void SyncHostKillState()
    {
        ulong local = 0L;
        try
        {
            var player = PlayerManager.GetLocalPlayerAgent();
            if (player != null && player.Owner != null) local = player.Owner.Lookup;
        }
        catch { }
        HostKills.Configure(HawCoreHostKillsLink.CaptureActive, local);
        HostKills.ConfigureTier(HostKillTier);
    }

    // 1.2.55: shared cumulative score display. One frame snapshot (real local lookup + frame number)
    // feeds both display paths: KillCounterHud's persistent row and KillHud's short-lived hint.
    private static int _localLookupFrame = int.MinValue;
    private static ulong _localLookup;
    private static int _scoreFrame = int.MinValue;
    private static ulong _scoreLookup;
    private static ScoreView _scoreRecent;

    // The real local player network lookup, read once per frame (mid-round join / lookup change
    // re-reads on the next frame; a missing identity is never cached permanently).
    private static ulong LocalLookup(int frame)
    {
        if (frame == _localLookupFrame) return _localLookup;
        ulong lookup = 0UL;
        try
        {
            var player = PlayerManager.GetLocalPlayerAgent();
            if (player != null && player.Owner != null) lookup = player.Owner.Lookup;
        }
        catch { }
        _localLookupFrame = frame;
        _localLookup = lookup;
        return lookup;
    }

    private static ScoreView FrameRecent(int frame, ulong lookup, long now)
    {
        if (frame == _scoreFrame && lookup == _scoreLookup) return _scoreRecent;
        _scoreRecent = Counters.Score(now);
        _scoreFrame = frame;
        _scoreLookup = lookup;
        return _scoreRecent;
    }

    // Persistent native counter row (KillCounterHud): HawCore's authoritative cumulative counts and
    // total override the local estimate when served; otherwise the existing local values remain.
    internal static ScoreBoard Scores()
    {
        int frame = Time.frameCount;
        ulong lookup = LocalLookup(frame);
        long now = Environment.TickCount64;
        ScoreView recent = FrameRecent(frame, lookup, now);
        int minor = Counters.Get(KillTier.Minor, out bool minorEst);
        int elite = Counters.Get(KillTier.Elite, out bool eliteEst);
        int boss = Counters.Get(KillTier.Boss, out bool bossEst);
        return HawCoreScores.Counter(lookup, frame, now, minor, minorEst, elite, eliteEst, boss, bossEst, recent.Total, recent.Estimated);
    }

    // Short-lived hint (KillHud): reads the same frame snapshot through the shared path, but returns
    // only the local recent hit / kill-streak view - cumulative values never enter the hint or audio.
    internal static ScoreView RecentScore()
    {
        int frame = Time.frameCount;
        ulong lookup = LocalLookup(frame);
        long now = Environment.TickCount64;
        ScoreView recent = FrameRecent(frame, lookup, now);
        int minor = Counters.Get(KillTier.Minor, out bool minorEst);
        int elite = Counters.Get(KillTier.Elite, out bool eliteEst);
        int boss = Counters.Get(KillTier.Boss, out bool bossEst);
        HawCoreScores.Hint(lookup, frame, now, minor, minorEst, elite, eliteEst, boss, bossEst, recent.Total, recent.Estimated);
        return recent;
    }

    // Only a subscribed, capture-active host with a resolved local lookup hands credit to the shared
    // entry. Older HawCore, failed subscription and hot unload fall back to the original exact path.
    private static bool SharedHostCreditsActive()
        => Plugin.MasterEnabled && HawCoreHostKillsLink.Attached && HawCoreHostKillsLink.CaptureActive
           && HostKills.LocalLookupReady;

    // 1.2.55: every event here comes from HawCore's validated host-kill channel. Refresh before accepting
    // so a hot join, host migration or capture install updates local identity and authority without a restart.
    internal static void OnHostKill(HostKillEvent e)
    {
        if (!Plugin.MasterEnabled) return;
        try
        {
            HawCoreHostKillsLink.Refresh();
            SyncHostKillState();
            HawCoreScores.SyncWindow();
            bool sharedHost = SharedHostCreditsActive();
            HostKillVerdict verdict = HostKills.Accept(e);
            if (verdict.Outcome == HostKillOutcome.OtherAttribution)
            {
                if (verdict.Replaced != null) Cards.RemoveEstimate(verdict.Replaced);
                if (HostKillLogBudget.TryLog("host-kill=other"))
                    CountLog($"[KILLCOUNTER] host-kill=other;corrected={verdict.Replaced != null};remote={e.Remote}");
                return;
            }
            if (!verdict.Counted) return;
            CardGearTrace(e, verdict);
            // An active host keeps the native card (weapon source, weakspot kind, head icon):
            // only retire the estimate card the shared settlement replaced.
            if (sharedHost) { if (verdict.Replaced != null) Cards.RemoveEstimate(verdict.Replaced); }
            else QueueHostExactCard(e, verdict);
            if (HostKillLogBudget.TryLog("host-kill=exact"))
                CountLog($"[KILLCOUNTER] host-kill=exact;tier={verdict.Tier};replaced={verdict.Replaced != null};cause={e.Cause};remote={e.Remote}");
        }
        catch (Exception error) { ErrorLog("[KILLCOUNTER] host-kill-skipped;error=" + error.GetType().Name); }
    }

    // 1.2.62: one bounded anonymous receipt for the exact-card gear decision: origin, cause and whether an
    // icon identity exists, never a player, account or enemy name. First three per reason, then every hundredth.
    private static void CardGearTrace(HostKillEvent e, HostKillVerdict verdict)
    {
        string key = $"[KILLCOUNTER] card-gear={verdict.CardGear.Origin};cause={e.Cause}";
        if (!CardGearLogBudget.TryLog(key)) return;
        Plugin.Instance?.Log.LogInfo(key + $";hasKey={!string.IsNullOrEmpty(verdict.CardGear.IconKey)};replaced={verdict.Replaced != null};remote={e.Remote}");
    }

    private static void QueueHostExactCard(HostKillEvent e, HostKillVerdict verdict)
    {
        if (Plugin.KillCardEnabled == null || !Plugin.KillCardEnabled.Value)
        {
            if (verdict.Replaced != null) Cards.RemoveEstimate(verdict.Replaced);
            return;
        }
        long agentKey = AgentKeyForGlobalId(e.GlobalId);
        if (agentKey == 0 || !_agentByKey.TryGetValue(agentKey, out EnemyAgent agent) || agent == null)
        {
            if (verdict.Replaced != null) Cards.RemoveEstimate(verdict.Replaced);
            return;
        }
        Dam_EnemyDamageBase enemy = null;
        try { enemy = agent.Damage; } catch { }
        float healthMax = enemy != null && KillPolicy.IsFinite(enemy.HealthMax) ? enemy.HealthMax : e.MaxHealth;
        float distance = float.NaN;
        try
        {
            var local = PlayerManager.GetLocalPlayerAgent();
            if (local != null) distance = Vector3.Distance(local.transform.position, agent.transform.position);
        }
        catch { }
        float now = Time.unscaledTime;
        var kind = KillKind.Normal;
        var flight = KillPresentationPolicy.Build(kind, healthMax, CounterTierBoundaries(),
            IsFlyer(agent), HasArmorLimb(enemy)).Flight;
        string rawName = ResolveEnemyName(agent);
        // 1.2.56: the host event has no weapon identity; a locally proven melee kill resolves its own
        // GearMelee slot / already captured hit snapshot. Bullet, mine and sentry gear comes from the settled verdict.
        GearOrigin replacedOrigin = verdict.Replaced != null ? verdict.Replaced.Source.Origin : GearOrigin.Unknown;
        GearCredit source = verdict.CardGear;
        if (HostKillMeleeSource.ShouldResolve(e.Cause, verdict.Counted, replacedOrigin))
            source = HostKillMeleeSource.Choose(verdict.Replaced != null ? verdict.Replaced.Source : default(GearCredit),
                CardAttribution.Melee(e.KillerLookup));
        var card = new KillCard(kind, verdict.Tier, EnemyNames.Resolve(agent.EnemyDataID, rawName), distance, healthMax, now,
            Plugin.MaxDistance?.Value ?? KillDefaults.MaxDistance, agent.EnemyDataID, flight,
            source: source, estimated: false, ticket: verdict.Replaced, authorityCard: true);
        QueueCard(card, now);
    }

    private static void QueueCard(KillCard card, float now)
    {
        bool queued = Cards.Enqueue(card, now, Plugin.CardLifetime.Value, Plugin.FadeSeconds.Value, ClampCards(Plugin.MaxCards.Value));
        string channel = card.Estimated ? "estimated" : card.Ticket != null ? "upgraded" : "exact";
        if (KillLogBudget.TryLog("card-" + channel))
            Plugin.Instance?.Log.LogInfo($"[CARD] path={channel};queued={queued};gear={card.Source.Origin};name={card.Source.Name};score={Counters.Score(Environment.TickCount64).Total}");
    }

    private static void LogCounterSummary(string reason)
    {
        if (_countSummaryLogged) return;
        _countSummaryLogged = true;
        if (!Counters.HasActivity) return;
        Counters.SnapshotTotals(out int minor, out int elite, out int boss,
            out int estMinor, out int estElite, out int estBoss,
            out int observed, out int candidates, out int credited, out string refusals);
        CountLog($"[KILLCOUNTER] level-summary;reason={reason};counts={minor}/{elite}/{boss};estimated={estMinor}/{estElite}/{estBoss};observed={observed};candidates={candidates};credited={credited};refusals={refusals};score={Counters.Score(Environment.TickCount64).Total}");
    }
}

[HarmonyPatch(typeof(Dam_EnemyDamageLimb), "BulletDamage")]
internal static class LocalBulletPatch
{
    [HarmonyPrefix] private static void Prefix(Dam_EnemyDamageLimb __instance, float dam, Agent sourceAgent, Vector3 position, Vector3 direction, float precisionMulti, bool allowDirectionalBonus, uint gearCategoryId, out DamageScope __state)
        => __state = KillTracker.Guard(() => KillTracker.BeginLimb(__instance, dam, sourceAgent, position, direction, precisionMulti, allowDirectionalBonus, false, 1f, 1f, gearCategoryId));
    [HarmonyFinalizer] private static Exception Finalizer(Dam_EnemyDamageLimb __instance, DamageScope __state, Exception __exception, bool __runOriginal) => KillTracker.EndLimb(__instance, __state, __exception, __runOriginal);
}
[HarmonyPatch(typeof(Dam_EnemyDamageLimb), "MeleeDamage")]
internal static class LocalMeleePatch
{
    [HarmonyPrefix] private static void Prefix(Dam_EnemyDamageLimb __instance, float dam, Agent sourceAgent, Vector3 position, Vector3 direction, float precisionMulti, float backstabberMulti, float sleeperMulti, uint gearCategoryId, out DamageScope __state)
        => __state = KillTracker.Guard(() => KillTracker.BeginLimb(__instance, dam, sourceAgent, position, direction, precisionMulti, true, true, backstabberMulti, sleeperMulti, gearCategoryId));
    [HarmonyFinalizer] private static Exception Finalizer(Dam_EnemyDamageLimb __instance, DamageScope __state, Exception __exception, bool __runOriginal) => KillTracker.EndLimb(__instance, __state, __exception, __runOriginal);
}
[HarmonyPatch(typeof(Dam_EnemyDamageBase), "ReceiveBulletDamage")]
internal static class EnemyBulletDamagePatch
{
    [HarmonyPrefix] private static void Prefix(Dam_EnemyDamageBase __instance, pBulletDamageData data, out DamageScope __state) => __state = KillTracker.Guard(() => KillTracker.BeginBullet(__instance, data));
    [HarmonyFinalizer] private static Exception Finalizer(Dam_EnemyDamageBase __instance, DamageScope __state, Exception __exception) => KillTracker.End(__instance, __state, __exception);
}
[HarmonyPatch(typeof(Dam_EnemyDamageBase), "ProcessReceivedDamage")]
internal static class EnemyProcessedDamagePatch
{
    [HarmonyPrefix] private static void Prefix(Dam_EnemyDamageBase __instance, Agent damageSource, float damage, Vector3 position, Vector3 direction, int limbID, uint gearCategoryId, out DamageScope __state)
        => __state = KillTracker.Guard(() => KillTracker.BeginProcessedDamage(__instance, damageSource, damage, position, direction, limbID, gearCategoryId));
    [HarmonyFinalizer] private static Exception Finalizer(Dam_EnemyDamageBase __instance, DamageScope __state, Exception __exception) => KillTracker.End(__instance, __state, __exception);
}
// 1.2.19 damage origin, fire and push: read-only labels, no root of their own. Both entries end up in
// ProcessReceivedDamage (that is where the damage root is created), so the only thing these prefixes do is publish
// the call scope that tells that root "this came from fire / a push". Nothing is written back, no payload field is
// read, and no damage number or game state changes because of it - a fire DoT and a push keep drawing exactly what
// they drew before, they are simply never mistaken for a shotgun pellet any more.
[HarmonyPatch(typeof(Dam_EnemyDamageBase), "ReceiveFireDamage")]
internal static class EnemyFireDamagePatch
{
    [HarmonyPrefix] private static void Prefix(Dam_EnemyDamageBase __instance, out DamageOriginScope __state)
        => __state = KillTracker.BeginOriginScope(__instance, DamageOrigin.Fire);
    [HarmonyFinalizer] private static Exception Finalizer(DamageOriginScope __state, Exception __exception) => KillTracker.EndOriginScope(__state, __exception);
}
[HarmonyPatch(typeof(Dam_EnemyDamageBase), "ReceivePushDamage")]
internal static class EnemyPushDamagePatch
{
    [HarmonyPrefix] private static void Prefix(Dam_EnemyDamageBase __instance, out DamageOriginScope __state)
        => __state = KillTracker.BeginOriginScope(__instance, DamageOrigin.Push);
    [HarmonyFinalizer] private static Exception Finalizer(DamageOriginScope __state, Exception __exception) => KillTracker.EndOriginScope(__state, __exception);
}
[HarmonyPatch(typeof(Dam_EnemyDamageBase), "InstantDead")]
internal static class EnemyDamageDeathPatch
{
    [HarmonyPostfix] private static void Postfix(Dam_EnemyDamageBase __instance, bool __runOriginal) => KillTracker.GuardAction(() => KillTracker.CompleteFromActive(__instance, __runOriginal));
}
[HarmonyPatch(typeof(EnemyAgent), "OnDead")]
internal static class EnemyAgentDeathPatch
{
    [HarmonyPostfix] private static void Postfix(EnemyAgent __instance, bool __runOriginal) => KillTracker.GuardAction(() => KillTracker.EnemyDied(__instance, __runOriginal));
}
[HarmonyPatch(typeof(EnemyAgent), "Setup")]
internal static class EnemySpawnPatch
{
    [HarmonyPrefix] private static void Prefix(EnemyAgent __instance) => KillTracker.GuardAction(() => { if (__instance == null) return; CorpseFeedback.Restore(__instance, "enemy-setup"); KillIconOccluders.Register(__instance); KillTracker.Spawned(__instance); });
    // GlobalID can be assigned during Setup, so the mapping is registered after the original completes.
    [HarmonyPostfix] private static void Postfix(EnemyAgent __instance) => KillTracker.GuardAction(() => { if (__instance != null) KillTracker.RegisterLife(__instance); });
}
[HarmonyPatch(typeof(GameStateManager), "DoChangeState")]
internal static class KillFeedStatePatch
{
    [HarmonyPrefix] private static void Prefix(eGameStateName nextState) => KillTracker.GuardAction(() => KillTracker.ObserveState(nextState));
}

[HarmonyPatch(typeof(EnemyAgent), "OnDeSpawn")]
internal static class EnemyDespawnPatch
{
    [HarmonyPrefix] private static void Prefix(EnemyAgent __instance) => KillTracker.GuardAction(() => { KillIconOccluders.Unregister(__instance); CorpseFeedback.Restore(__instance, "enemy-despawn"); KillTracker.Despawned(__instance); });
}
