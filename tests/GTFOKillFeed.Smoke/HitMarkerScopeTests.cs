using System;
using HawChow.GTFOKillFeed;

// The event-rule matrix for the hit/kill lines and the bounded impact-scope stack that carries the armour
// verdict and the event identity. Everything here is Unity-free: these are the exact decisions the Harmony
// prefixes make.
//
// The requirement this file pins down:
//   * a zero-damage (`noDamage`) indicator event may be replaced ONLY by a confirmed local armour impact
//     whose world position matches and whose scope is still inside its original damage call. Friendly fire,
//     an unconfirmed noDamage event, a remote hit, a lost/expired scope or an undrawable marker always keep
//     the vanilla indicator - a noDamage event is never guessed as armour;
//   * the armour verdict is answered at most once per impact, while the impact's identity stays readable for
//     the whole damage call: that identity (a never-reused generation number, not a pointer and not a
//     distance) is the ONLY thing that may merge two events into one line (review F3).
internal static class HitMarkerScopeTests
{
    internal static void Run(Action<bool, string> check)
    {
        // ---- the routing rule --------------------------------------------------------------
        HitMarkerKind kind;
        check(HitMarkerPolicy.TryDecide(true, false, true, true, HitKind.Armor, false, out kind) && kind == HitMarkerKind.Armor,
            "hitmarker-scope: noDamage + confirmed local armour impact draws the armour line and suppresses that vanilla event");
        check(!HitMarkerPolicy.TryDecide(true, false, true, false, HitKind.Normal, false, out kind),
            "hitmarker-scope: a noDamage event without an impact scope keeps the vanilla indicator");
        check(!HitMarkerPolicy.TryDecide(true, false, true, true, HitKind.Normal, false, out kind)
            && !HitMarkerPolicy.TryDecide(true, false, true, true, HitKind.Weakspot, false, out kind),
            "hitmarker-scope: a noDamage event matched to a normal/weakspot impact is never drawn as armour");
        check(!HitMarkerPolicy.TryDecide(true, true, true, true, HitKind.Armor, false, out kind)
            && !HitMarkerPolicy.TryDecide(true, true, false, true, HitKind.Armor, false, out kind),
            "hitmarker-scope: friendly-fire events keep the vanilla indicator even with a matching armour scope");
        check(!HitMarkerPolicy.TryDecide(false, false, true, true, HitKind.Armor, false, out kind),
            "hitmarker-scope: with the feature off nothing is replaced");
        check(HitMarkerPolicy.TryDecide(true, false, false, false, HitKind.Normal, false, out kind) && kind == HitMarkerKind.Normal,
            "hitmarker-scope: an ordinary hit with no scope still draws the normal line (previous behaviour)");
        check(HitMarkerPolicy.TryDecide(true, false, false, false, HitKind.Normal, true, out kind) && kind == HitMarkerKind.Weakspot,
            "hitmarker-scope: the weakspot flag still decides a normal hit's line");
        check(HitMarkerPolicy.TryDecide(true, false, false, true, HitKind.Armor, false, out kind) && kind == HitMarkerKind.Armor,
            "hitmarker-scope: a matching armour scope turns an ordinary damage hit into the armour line");
        check(HitMarkerPolicy.TryDecide(true, false, false, true, HitKind.Weakspot, false, out kind) && kind == HitMarkerKind.Normal,
            "hitmarker-scope: a weakspot scope does not override the event's own weakspot flag");

        // ---- the bounded impact-scope stack -------------------------------------------------
        var stack = new ImpactScopeStack();
        int armour = stack.Push(10f, 0f, 0f, HitKind.Armor, 100);
        check(armour > 0 && stack.Depth == 1,
            "hitmarker-scope: a local armour impact publishes a scope with a token");
        check(stack.TryClaim(100, 10f, 0f, 0f, true, out HitKind taken, out int takenId)
            && taken == HitKind.Armor && takenId == armour,
            "hitmarker-scope: the armour-only lookup finds this impact in the same frame");
        check(!stack.TryClaim(100, 10f, 0f, 0f, true, out _, out _),
            "hitmarker-scope: the armour verdict is answered once, so a second event of the same call cannot re-read it");
        check(stack.Depth == 1,
            "hitmarker-scope: claiming the verdict keeps the scope alive for the event identity (not consumed)");
        check(stack.TryIdentify(100, 10f, 0f, 0f, out int armourIdentity) && armourIdentity == armour,
            "hitmarker-scope: the claimed scope still identifies its own event (hit + death of one lethal blow)");
        stack.Reset();

        // A normal/weakspot impact never answers a noDamage (armour-only) lookup.
        stack.Push(0f, 0f, 0f, HitKind.Normal, 200);
        check(!stack.TryClaim(200, 0f, 0f, 0f, true, out _, out _)
            && stack.TryClaim(200, 0f, 0f, 0f, false, out HitKind normalKind, out _) && normalKind == HitKind.Normal,
            "hitmarker-scope: an armour-only lookup ignores a normal impact (noDamage is never guessed as armour)");

        // Position: 0.25 m matches, 0.5 m is a different impact (two enemies standing close).
        stack.Reset();
        stack.Push(0f, 0f, 0f, HitKind.Armor, 300);
        check(stack.TryIdentify(300, 0.25f, 0f, 0f, out _),
            "hitmarker-scope: an impact 0.25 m away is still the same hit (inclusive match radius)");
        check(!stack.TryIdentify(300, 0.5f, 0f, 0f, out _),
            "hitmarker-scope: an impact 0.5 m away is a different target, not this armour hit");

        // Two enemies ~0.8 m apart, both hits in one frame: each event only ever sees its own scope and id.
        stack.Reset();
        int near = stack.Push(0f, 0f, 0f, HitKind.Armor, 400);
        int far = stack.Push(0.8f, 0f, 0f, HitKind.Normal, 400);
        check(near != far && near > 0 && far > 0,
            "hitmarker-scope: two nearby enemies publish two distinct scopes");
        check(stack.TryClaim(400, 0.8f, 0f, 0f, true, out _, out _) == false,
            "hitmarker-scope: the far enemy's event cannot claim the near enemy's armour scope");
        check(stack.TryClaim(400, 0.8f, 0f, 0f, false, out HitKind farKind, out int farId) && farKind == HitKind.Normal && farId == far,
            "hitmarker-scope: the far enemy's event matches its own normal scope (innermost wins)");
        check(stack.TryIdentify(400, 0.8f, 0f, 0f, out int farIdentity) && farIdentity == far,
            "hitmarker-scope: the far enemy's identity is its own, never the neighbour's (review F3)");
        check(stack.TryClaim(400, 0f, 0f, 0f, true, out HitKind nearKind, out int nearId) && nearKind == HitKind.Armor && nearId == near,
            "hitmarker-scope: the near enemy's armour scope is still there for its own event");
        check(stack.TryIdentify(400, 0f, 0f, 0f, out int nearIdentity) && nearIdentity == near && nearIdentity != farIdentity,
            "hitmarker-scope: neighbouring impacts keep two different identities, so neither can swallow the other");

        // Expired / popped / reset scopes never match.
        stack.Reset();
        stack.Push(0f, 0f, 0f, HitKind.Armor, 500);
        check(!stack.TryClaim(500 + HitMarkerPolicy.ImpactFrameWindow + 1, 0f, 0f, 0f, true, out _, out _)
            && !stack.TryIdentify(500 + HitMarkerPolicy.ImpactFrameWindow + 1, 0f, 0f, 0f, out _),
            "hitmarker-scope: an expired scope (a finalizer that never ran) can neither answer armour nor identify an event");
        stack.Reset();
        int popped = stack.Push(0f, 0f, 0f, HitKind.Armor, 600);
        check(stack.Pop(popped) && stack.Depth == 0
            && !stack.TryClaim(600, 0f, 0f, 0f, true, out _, out _)
            && !stack.TryIdentify(600, 0f, 0f, 0f, out _),
            "hitmarker-scope: popping the scope (the original method returned or threw) removes context and identity");
        stack.Reset();
        stack.Push(0f, 0f, 0f, HitKind.Armor, 700);
        stack.Reset();
        check(stack.Depth == 0 && !stack.TryClaim(700, 0f, 0f, 0f, true, out _, out _)
            && !stack.TryIdentify(700, 0f, 0f, 0f, out _),
            "hitmarker-scope: a level change clears every scope");

        // Broken positions never publish anything.
        stack.Reset();
        check(stack.Push(float.NaN, 0f, 0f, HitKind.Armor, 800) == 0
            && stack.Push(0f, float.PositiveInfinity, 0f, HitKind.Armor, 800) == 0
            && stack.Depth == 0,
            "hitmarker-scope: an unreadable impact position never publishes a scope");

        // Depth is bounded; a nested overflow is refused (and therefore falls back to vanilla) rather than
        // silently dropping an older scope.
        stack.Reset();
        bool allPushed = true;
        for (int i = 0; i < HitMarkerPolicy.MaxImpactDepth; i++)
            allPushed &= stack.Push(i, 0f, 0f, HitKind.Armor, 900) > 0;
        check(allPushed && stack.Depth == HitMarkerPolicy.MaxImpactDepth
            && stack.Push(99f, 0f, 0f, HitKind.Armor, 900) == 0,
            "hitmarker-scope: the scope stack is bounded at " + HitMarkerPolicy.MaxImpactDepth + " and refuses overflow");

        // Innermost-first: a nested damage call's scope wins over the outer one at the same spot.
        stack.Reset();
        int outer = stack.Push(0f, 0f, 0f, HitKind.Armor, 1000);
        int inner = stack.Push(0f, 0f, 0f, HitKind.Armor, 1000);
        check(stack.TryClaim(1000, 0f, 0f, 0f, true, out _, out int firstId) && firstId == inner,
            "hitmarker-scope: the innermost matching scope wins (nested damage calls)");
        stack.Pop(inner);
        check(stack.TryClaim(1000, 0f, 0f, 0f, true, out _, out int secondId) && secondId == outer,
            "hitmarker-scope: after the nested scope is popped the outer one is available again");

        // Out-of-order pops (a finalizer for an inner scope that already left) must not remove a stranger.
        stack.Reset();
        int a = stack.Push(0f, 0f, 0f, HitKind.Armor, 1100);
        check(!stack.Pop(12345) && stack.Depth == 1 && stack.Pop(a) && stack.Depth == 0,
            "hitmarker-scope: popping an unknown token removes nothing");

        // Generation numbers are never reused, so a pooling event can never resurrect an old identity.
        stack.Reset();
        int first = stack.Push(0f, 0f, 0f, HitKind.Armor, 1200);
        stack.Pop(first);
        int second = stack.Push(0f, 0f, 0f, HitKind.Armor, 1201);
        stack.Pop(second);
        int third = stack.Push(0f, 0f, 0f, HitKind.Armor, 1202);
        check(third > second && second > first,
            "hitmarker-scope: every impact gets a fresh generation number (a pooled object can never reuse one)");

        // ---- 1.2.38: the part half and the kill half are consumed INDEPENDENTLY --------------------
        // A death event and its hit event arrive in either order, the hit channel can be switched off
        // entirely, and a repeated event of either kind must never replay the marker. Every rule below is
        // the exact one the two Harmony prefixes rely on.
        var both = new ImpactScopeStack();
        int bothId = both.Push(1f, 0f, 0f, HitKind.Armor, 500);
        check(both.TryClaim(500, 1f, 0f, 0f, false, out HitKind bothKind, out int bothPartId)
            && bothKind == HitKind.Armor && bothPartId == bothId,
            "hitmarker-scope 1.2.38: the part half claims the armour verdict on the scope's own identity");
        check(both.TryClaimKill(500, 1f, 0f, 0f, out int bothKillId) && bothKillId == bothId,
            "hitmarker-scope 1.2.38: the kill half still resolves the same scope after the part half was read");
        check(!both.TryClaim(500, 1f, 0f, 0f, false, out _, out _),
            "hitmarker-scope 1.2.38: a repeated part event is refused");
        check(!both.TryClaimKill(500, 1f, 0f, 0f, out _),
            "hitmarker-scope 1.2.38: a repeated kill event is refused");
        check(both.TryIdentify(500, 1f, 0f, 0f, out int bothIdentity) && bothIdentity == bothId,
            "hitmarker-scope 1.2.38: the identity stays readable after both halves were consumed");

        var reversed = new ImpactScopeStack();
        int revId = reversed.Push(2f, 0f, 0f, HitKind.Weakspot, 600);
        check(reversed.TryClaimKill(600, 2f, 0f, 0f, out int revKill) && revKill == revId,
            "hitmarker-scope 1.2.38: a death event arriving first claims its own half");
        check(reversed.TryClaim(600, 2f, 0f, 0f, false, out HitKind revKind, out int revPart)
            && revKind == HitKind.Weakspot && revPart == revId,
            "hitmarker-scope 1.2.38: the later hit event still claims the part half of that same scope");

        var hitOff = new ImpactScopeStack();
        int offId = hitOff.Push(3f, 0f, 0f, HitKind.Normal, 700);
        check(hitOff.TryClaimKill(700, 3f, 0f, 0f, out int offKill) && offKill == offId,
            "hitmarker-scope 1.2.38: with the hit channel off the kill half still resolves exactly once");
        check(!hitOff.TryClaimKill(700, 3f, 0f, 0f, out _),
            "hitmarker-scope 1.2.38: the kill half is consumed at most once even when nothing else claimed it");

        var two = new ImpactScopeStack();
        int outerScope = two.Push(5f, 0f, 0f, HitKind.Armor, 800);
        int innerScope = two.Push(6f, 0f, 0f, HitKind.Normal, 800);
        check(two.TryClaim(800, 6f, 0f, 0f, false, out HitKind innerKind, out int innerPart)
            && innerKind == HitKind.Normal && innerPart == innerScope,
            "hitmarker-scope 1.2.38: the part half resolves the innermost matching scope");
        check(two.TryClaimKill(800, 5f, 0f, 0f, out int outerKill) && outerKill == outerScope,
            "hitmarker-scope 1.2.38: a kill at the outer position resolves the outer scope, not the inner one");
        check(two.TryClaim(800, 5f, 0f, 0f, false, out HitKind outerKind, out int outerPart)
            && outerKind == HitKind.Armor && outerPart == outerScope,
            "hitmarker-scope 1.2.38: the outer scope still owns its own part half");
        check(two.TryIdentify(800, 6f, 0f, 0f, out int innerIdentity) && innerIdentity == innerScope,
            "hitmarker-scope 1.2.38: TryIdentify picks the same innermost scope the part claim used");
        var nested = new ImpactScopeStack();
        int plate = nested.Push(41, 0, 0, HitKind.Armor, 900);
        int body = nested.Push(41, 0, 0, HitKind.Normal, 900);
        check(!nested.TryClaim(900, 41, 0, 0, true, out _, out _) && nested.PartFor(plate) == HitMarkerKind.Armor,
            "hitmarker-scope: an unconfirmed zero-damage hit cannot borrow outer armour");
        nested.RememberPart(body, HitMarkerKind.Weakspot);
        check(nested.TryClaimKill(900, 41, 0, 0, out int same) && same == body && nested.PartFor(same) == HitMarkerKind.Weakspot,
            "hitmarker-scope: hit muted, kill still uses the actual weakspot verdict");
        check(!nested.TryClaimKill(900, 41, 0, 0, out _) && nested.TryIdentify(900, 41, 0, 0, out int repeat) && repeat == body,
            "hitmarker-scope: duplicate death keeps the same identity and cannot start a second marker");
        nested.Pop(body);
        check(nested.PartFor(body) == HitMarkerKind.None && nested.PartFor(0) == HitMarkerKind.None,
            "hitmarker-scope: an expired or unknown identity has no part");

        // ---- 1.2.58: same-event limb hitArmor proof + native-local marker gating + bounded fallback receipt ----
        var proof = new ImpactScopeStack();
        int proofId = proof.Push(7f, 0f, 0f, HitKind.Normal, 1000, 501);
        check(proof.ConfirmArmor(1000, 7f, 0f, 0f, 501),
            "hitmarker-scope 1.2.58: a same-frame proof on the exact same limb upgrades the matching local impact scope");
        check(proof.TryClaim(1000, 7f, 0f, 0f, true, out HitKind proofKind, out int proofClaim)
            && proofKind == HitKind.Armor && proofClaim == proofId,
            "hitmarker-scope 1.2.58: the confirmed hitArmor event claims the armour line and suppresses vanilla noDamage");
        check(proof.PartFor(proofId) == HitMarkerKind.Armor && proof.TryIdentify(1000, 7f, 0f, 0f, out int proofIdentity) && proofIdentity == proofId,
            "hitmarker-scope 1.2.58: limb hitArmor proof keeps the same event identity for the paired death line");
        check(proof.ConfirmArmor(1000, 7f, 0f, 0f, 501) && proof.Depth == 1,
            "hitmarker-scope 1.2.58: a repeated limb proof is idempotent and never creates a second scope");

        var noProof = new ImpactScopeStack();
        noProof.Push(7f, 0f, 0f, HitKind.Normal, 1000, 501);
        check(!noProof.ConfirmArmor(1000, 7.5f, 0f, 0f, 501)
            && !noProof.TryClaim(1000, 7f, 0f, 0f, true, out _, out _),
            "hitmarker-scope 1.2.58: the right limb at another position cannot upgrade an unrelated impact");
        check(!noProof.ConfirmArmor(1000, 7f, 0f, 0f, 999)
            && !noProof.TryClaim(1000, 7f, 0f, 0f, true, out _, out _),
            "hitmarker-scope 1.2.58: a proof from another limb at the same position cannot upgrade this scope");
        check(!noProof.ConfirmArmor(1000, 7f, 0f, 0f, 0),
            "hitmarker-scope 1.2.58: a missing limb identity never confirms any scope");
        check(!noProof.ConfirmArmor(1002, 7f, 0f, 0f, 501) && noProof.ConfirmArmor(1001, 7f, 0f, 0f, 501),
            "hitmarker-scope 1.2.58: stale proofs are rejected while the previous-frame window still matches");
        var emptyProof = new ImpactScopeStack();
        check(!emptyProof.ConfirmArmor(1000, 0f, 0f, 0f, 501) && emptyProof.Depth == 0,
            "hitmarker-scope 1.2.58: a limb proof without an active local scope never invents context");
        int poppedProof = noProof.Push(8f, 0f, 0f, HitKind.Normal, 1003, 502);
        noProof.Pop(poppedProof);
        check(!noProof.ConfirmArmor(1003, 8f, 0f, 0f, 502),
            "hitmarker-scope 1.2.58: a popped or reused scope cannot inherit a late hitArmor proof");
        noProof.Reset();
        check(!noProof.ConfirmArmor(1003, 8f, 0f, 0f, 502),
            "hitmarker-scope 1.2.58: level reset clears every scope before any late limb proof");

        // One frame, one point, two different limbs from nested damage calls: the proof only reaches its own scope.
        var nestedLimb = new ImpactScopeStack();
        int outerBody = nestedLimb.Push(3f, 0f, 0f, HitKind.Normal, 2000, 10);
        int innerBody = nestedLimb.Push(3f, 0f, 0f, HitKind.Normal, 2000, 20);
        check(nestedLimb.ConfirmArmor(2000, 3f, 0f, 0f, 10)
            && nestedLimb.TryClaim(2000, 3f, 0f, 0f, false, out HitKind innerStill, out int innerClaim)
            && innerStill == HitKind.Normal && innerClaim == innerBody,
            "hitmarker-scope 1.2.58: a same-point limb proof upgrades only its own scope, never the nested one");
        check(!nestedLimb.TryClaim(2000, 3f, 0f, 0f, true, out _, out _),
            "hitmarker-scope 1.2.58: noDamage cannot borrow the confirmed outer armour while the inner scope is unconfirmed");
        nestedLimb.Pop(innerBody);
        check(nestedLimb.TryClaim(2000, 3f, 0f, 0f, true, out HitKind provedOuterKind, out int provedOuterClaim)
            && provedOuterKind == HitKind.Armor && provedOuterClaim == outerBody,
            "hitmarker-scope 1.2.58: once the nested call returns, the proved outer scope serves its own noDamage event");

        var innerLimb = new ImpactScopeStack();
        int outerNormal = innerLimb.Push(4f, 0f, 0f, HitKind.Normal, 3000, 30);
        int innerArmor = innerLimb.Push(4f, 0f, 0f, HitKind.Normal, 3000, 40);
        check(innerLimb.ConfirmArmor(3000, 4f, 0f, 0f, 40)
            && innerLimb.TryClaim(3000, 4f, 0f, 0f, true, out HitKind nestedArmorKind, out int nestedArmorId)
            && nestedArmorKind == HitKind.Armor && nestedArmorId == innerArmor,
            "hitmarker-scope 1.2.58: a nested same-point proof confirms the inner scope and its exact id");
        innerLimb.Pop(innerArmor);
        check(!innerLimb.TryClaim(3000, 4f, 0f, 0f, true, out _, out _)
            && innerLimb.TryIdentify(3000, 4f, 0f, 0f, out int outerIdentity) && outerIdentity == outerNormal,
            "hitmarker-scope 1.2.58: the inner proof never leaks onto the outer scope at the same point");

        var adjacent = new ImpactScopeStack();
        adjacent.Push(0f, 0f, 0f, HitKind.Normal, 4000, 100);
        adjacent.Push(0.8f, 0f, 0f, HitKind.Normal, 4000, 200);
        check(!adjacent.ConfirmArmor(4000, 0f, 0f, 0f, 200),
            "hitmarker-scope 1.2.58: a same-frame adjacent impact must be confirmed at its own impact point");
        check(adjacent.ConfirmArmor(4000, 0.8f, 0f, 0f, 200),
            "hitmarker-scope 1.2.58: the adjacent impact confirms at its own point and limb");

        var claimedIds = new ImpactScopeStack();
        int claimedOuter = claimedIds.Push(1f, 0f, 0f, HitKind.Armor, 5000, 1);
        int claimedInner = claimedIds.Push(1f, 0f, 0f, HitKind.Armor, 5000, 2);
        check(claimedIds.TryClaim(5000, 1f, 0f, 0f, true, out _, out int claimed) && claimed == claimedInner && claimed != claimedOuter,
            "hitmarker-scope 1.2.58: the claimed scope id is the exact event identity for the same-point nested hit");

        check(HitMarkerPolicy.ImpactIsLocal(true, false, false)
            && HitMarkerPolicy.ImpactIsLocal(false, true, true)
            && !HitMarkerPolicy.ImpactIsLocal(false, true, false)
            && !HitMarkerPolicy.ImpactIsLocal(false, false, true)
            && !HitMarkerPolicy.ImpactIsLocal(false, false, false),
            "hitmarker-scope 1.2.58: marker scope local gate matches the native LocalPlayerAgent gate without widening score attribution");

        var fallbacks = new HitMarkerFallbackBudget();
        int acceptedFallbacks = 0;
        for (int r = 0; r < (int)HitMarkerFallbackReason.Max; r++)
            for (int j = 0; j < 4; j++)
                if (fallbacks.TryTake((HitMarkerFallbackReason)r)) acceptedFallbacks++;
        check(acceptedFallbacks == (int)HitMarkerFallbackReason.Max * 2 && !fallbacks.TryTake((HitMarkerFallbackReason)0)
            && !fallbacks.TryTake((HitMarkerFallbackReason)(-1))
            && !fallbacks.TryTake(HitMarkerFallbackReason.Max),
            "hitmarker-fallback 1.2.58: fallback diagnostics are bounded (2 per reason, 32 per level)");
        var perReason = new HitMarkerFallbackBudget();
        check(perReason.TryTake(HitMarkerFallbackReason.Projection) && perReason.TryTake(HitMarkerFallbackReason.Projection)
            && !perReason.TryTake(HitMarkerFallbackReason.Projection) && perReason.TryTake(HitMarkerFallbackReason.NoArmorScope),
            "hitmarker-fallback 1.2.58: a frequent reason cannot hide the first receipt of another reason");
        perReason.Reset();
        check(perReason.TryTake(HitMarkerFallbackReason.Exception),
            "hitmarker-fallback 1.2.58: level reset restores the bounded fallback receipts");
    }
}
