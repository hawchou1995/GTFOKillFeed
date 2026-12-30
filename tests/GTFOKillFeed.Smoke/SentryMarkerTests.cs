using System;
using System.IO;
using HawChow.GTFOKillFeed;

// 1.2.59: vanilla hit/kill lines produced synchronously by the local player's own sentry.
// Everything here is Unity-free: the exact call-scoped sentry source, projection verdict and
// block/draw/fallback rules the two GUI prefixes and Submit use.
internal static class SentryMarkerTests
{
    internal static void Run(Action<bool, string> check)
    {
        // ---- call-scoped sentry fire source: FireBullet + UpdateFireShotgunSemi, nested, exception-safe ----
        var stack = new SentryFireScopeStack();
        check(stack.Depth == 0 && !stack.CurrentLocal && stack.CurrentSource == SentryFireSource.None,
            "sentry-scope 1.2.59: no active sentry call means no sentry context");
        int bullet = stack.Push(true, SentryFireSource.FireBullet);
        check(bullet > 0 && stack.Depth == 1 && stack.CurrentLocal && stack.CurrentSource == SentryFireSource.FireBullet,
            "sentry-scope 1.2.59: FireBullet publishes a local sentry source for the duration of its call");
        check(stack.Pop(bullet) && stack.Depth == 0 && !stack.CurrentLocal && stack.CurrentSource == SentryFireSource.None,
            "sentry-scope 1.2.59: the finalizer pops FireBullet even after the original returns");
        int shotgun = stack.Push(true, SentryFireSource.ShotgunSemi);
        check(shotgun > bullet && stack.CurrentLocal && stack.CurrentSource == SentryFireSource.ShotgunSemi,
            "sentry-scope 1.2.59: UpdateFireShotgunSemi is the independent second sentry source path");
        check(stack.Pop(shotgun) && stack.Depth == 0,
            "sentry-scope 1.2.59: the shotgun semiauto scope pops cleanly");
        stack.Reset();
        int clientDispatch = stack.Push(true, SentryFireSource.ClientDispatch);
        check(clientDispatch > 0 && stack.CurrentLocal && stack.CurrentSource == SentryFireSource.ClientDispatch,
            "sentry-scope 1.2.59: the verified client dispatch path is the third local sentry source (client packet)");
        stack.Pop(clientDispatch);
        check(SentryMarkerPolicy.SourceName(SentryFireSource.FireBullet, true) == "fire-bullet"
            && SentryMarkerPolicy.SourceName(SentryFireSource.ShotgunSemi, true) == "shotgun-semi"
            && SentryMarkerPolicy.SourceName(SentryFireSource.ClientDispatch, true) == "client-dispatch"
            && SentryMarkerPolicy.SourceName(SentryFireSource.FireBullet, false) == "remote-fire-bullet"
            && SentryMarkerPolicy.SourceName(SentryFireSource.ShotgunSemi, false) == "remote-shotgun-semi"
            && SentryMarkerPolicy.SourceName(SentryFireSource.None, false) == "unknown"
            && SentryMarkerPolicy.SourceName(SentryFireSource.ClientDispatch, false) == "unknown",
            "sentry-diag 1.2.59: diagnostic source names distinguish fire-bullet, shotgun-semi, client-dispatch, remote sentry and unknown");
        int remote = stack.Push(SentryMarkerPolicy.LocalSentry(false, true, false), SentryFireSource.FireBullet);
        check(remote > 0 && stack.Depth == 1 && !stack.CurrentLocal && stack.CurrentSource == SentryFireSource.FireBullet,
            "sentry-scope 1.2.59: a remote sentry fire keeps the source for diagnostics but is never local");
        stack.Reset();

        // Nested call: an inner non-local sentry call cannot inherit the outer local verdict; LIFO restores it.
        int outer = stack.Push(true, SentryFireSource.FireBullet);
        int inner = stack.Push(false, SentryFireSource.ShotgunSemi);
        check(stack.Depth == 2 && !stack.CurrentLocal && stack.CurrentSource == SentryFireSource.ShotgunSemi,
            "sentry-scope 1.2.59: nested remote sentry call never inherits the enclosing local context");
        check(!stack.Pop(outer) && stack.Depth == 2 && stack.CurrentSource == SentryFireSource.ShotgunSemi,
            "sentry-scope 1.2.59: an out-of-order finalizer cannot pop the outer scope under a live inner scope");
        check(stack.Pop(inner) && stack.Depth == 1 && stack.CurrentLocal && stack.CurrentSource == SentryFireSource.FireBullet,
            "sentry-scope 1.2.59: popping the inner scope restores the outer FireBullet context");
        check(stack.Pop(outer) && stack.Depth == 0,
            "sentry-scope 1.2.59: both nested scopes pop cleanly");

        // Exception cleanup: the finalizer always pops the token it entered with.
        int throwing = stack.Push(true, SentryFireSource.ShotgunSemi);
        try { throw new InvalidOperationException("native throw"); }
        catch (InvalidOperationException) { stack.Pop(throwing); }
        check(stack.Depth == 0 && !stack.CurrentLocal && stack.CurrentSource == SentryFireSource.None,
            "sentry-scope 1.2.59: a throwing sentry fire still clears its context in the finalizer");
        check(!stack.Pop(0) && !stack.Pop(9999),
            "sentry-scope 1.2.59: popping a missing or unknown token removes nothing");
        bool filled = true;
        for (int i = 0; i < SentryFireScopeStack.MaxDepth; i++) filled &= stack.Push(true, SentryFireSource.FireBullet) > 0;
        check(filled && stack.Depth == SentryFireScopeStack.MaxDepth && stack.Push(true, SentryFireSource.FireBullet) == 0,
            "sentry-scope 1.2.59: the scope stack is bounded and refuses overflow as unknown");
        stack.Reset();
        check(stack.Depth == 0 && stack.Push(true, SentryFireSource.None) == 0,
            "sentry-scope 1.2.59: reset clears every leaked scope and an unknown source never publishes context");

        // ---- local owner proof: client doDamage/isMaster=false still uses owner identity ----
        check(SentryMarkerPolicy.LocalSentry(true, false, false)
            && SentryMarkerPolicy.LocalSentry(false, true, true)
            && !SentryMarkerPolicy.LocalSentry(false, true, false)
            && !SentryMarkerPolicy.LocalSentry(false, false, false)
            && !SentryMarkerPolicy.LocalSentry(false, false, true),
            "sentry-scope 1.2.59: local sentry is proved by owner identity only, never by doDamage/isMaster");
        check(SentryMarkerPolicy.ClientFlagEvidence(true, true, false, false)
            && !SentryMarkerPolicy.ClientFlagEvidence(false, true, false, false)
            && !SentryMarkerPolicy.ClientFlagEvidence(true, false, false, false)
            && !SentryMarkerPolicy.ClientFlagEvidence(true, true, true, false)
            && !SentryMarkerPolicy.ClientFlagEvidence(true, true, false, true),
            "sentry-client 1.2.59: optional plugin flag is evidence only on a client, with no local damage scope or other local weapon contradiction");
        check(SentryMarkerPolicy.VerifiedClientDispatch(true, true, true, true)
            && !SentryMarkerPolicy.VerifiedClientDispatch(false, true, true, true)
            && !SentryMarkerPolicy.VerifiedClientDispatch(true, false, true, true)
            && !SentryMarkerPolicy.VerifiedClientDispatch(true, true, false, true)
            && !SentryMarkerPolicy.VerifiedClientDispatch(true, true, true, false),
            "sentry-client 1.2.59: unverified/missing optional plugin structure keeps ordinary behavior");

        // ---- projection verdict: explicit finite off-screen/behind vs genuine failure ----
        check(HitMarkerPolicy.ClassifyProjection(1f, 960f, 540f, 1920f, 1080f, 0f) == ProjectionVerdict.OnScreen,
            "sentry-projection 1.2.59: a finite in-front on-screen point is OnScreen");
        check(HitMarkerPolicy.ClassifyProjection(-1f, 960f, 540f, 1920f, 1080f, 0f) == ProjectionVerdict.Offscreen
            && HitMarkerPolicy.ClassifyProjection(0.01f, 960f, 540f, 1920f, 1080f, 0f) == ProjectionVerdict.Offscreen,
            "sentry-projection 1.2.59: a finite point behind the camera or at the near plane is explicit Offscreen");
        check(HitMarkerPolicy.ClassifyProjection(1f, -40f, 540f, 1920f, 1080f, 0f) == ProjectionVerdict.Offscreen
            && HitMarkerPolicy.ClassifyProjection(1f, 960f, 1200f, 1920f, 1080f, 0f) == ProjectionVerdict.Offscreen,
            "sentry-projection 1.2.59: a finite point outside the screen rectangle is explicit Offscreen");
        check(HitMarkerPolicy.ClassifyProjection(float.NaN, 960f, 540f, 1920f, 1080f, 0f) == ProjectionVerdict.Invalid
            && HitMarkerPolicy.ClassifyProjection(1f, float.PositiveInfinity, 540f, 1920f, 1080f, 0f) == ProjectionVerdict.Invalid
            && HitMarkerPolicy.ClassifyProjection(1f, 960f, 540f, 0f, 1080f, 0f) == ProjectionVerdict.Invalid,
            "sentry-projection 1.2.59: non-finite values or a zero-sized screen are Invalid (genuine failure)");
        check(HitMarkerPolicy.IsProjectable(1f, 960f, 540f, 1920f, 1080f, 0f)
            && !HitMarkerPolicy.IsProjectable(1f, -40f, 540f, 1920f, 1080f, 0f)
            && !HitMarkerPolicy.IsProjectable(float.NaN, 960f, 540f, 1920f, 1080f, 0f)
            && !HitMarkerPolicy.IsProjectable(-1f, 960f, 540f, 1920f, 1080f, 0f),
            "sentry-projection 1.2.59: IsProjectable stays exactly the OnScreen verdict");

        // ---- sentry hit policy: switches, friendly, noDamage proof, projection branches ----
        SentryMarkerReason reason;
        check(SentryMarkerPolicy.Hit(true, false, false, false, true, true, ProjectionVerdict.OnScreen, out reason) == HitMarkerVerdict.Draw
            && reason == SentryMarkerReason.Accepted,
            "sentry-hit 1.2.59: proven local sentry on-screen hit draws custom and suppresses vanilla");
        check(SentryMarkerPolicy.Hit(true, false, false, false, true, true, ProjectionVerdict.Offscreen, out reason) == HitMarkerVerdict.BlockNoDraw
            && reason == SentryMarkerReason.Offscreen,
            "sentry-hit 1.2.59: proven local sentry hit with explicit off-screen/behind projection blocks vanilla without drawing");
        check(SentryMarkerPolicy.Hit(false, false, false, false, true, true, ProjectionVerdict.OnScreen, out reason) == HitMarkerVerdict.KeepVanilla
            && reason == SentryMarkerReason.Disabled,
            "sentry-hit 1.2.59: master/feature switch off keeps vanilla");
        check(SentryMarkerPolicy.Hit(true, true, false, false, true, true, ProjectionVerdict.OnScreen, out reason) == HitMarkerVerdict.KeepVanilla
            && reason == SentryMarkerReason.Friendly,
            "sentry-hit 1.2.59: friendly fire keeps vanilla even inside a proven local sentry call");
        check(SentryMarkerPolicy.Hit(true, false, false, false, false, true, ProjectionVerdict.OnScreen, out reason) == HitMarkerVerdict.KeepVanilla
            && reason == SentryMarkerReason.Channel,
            "sentry-hit 1.2.59: HitEnabled off keeps vanilla");
        check(SentryMarkerPolicy.Hit(true, false, false, false, true, false, ProjectionVerdict.OnScreen, out reason) == HitMarkerVerdict.KeepVanilla
            && reason == SentryMarkerReason.Icon,
            "sentry-hit 1.2.59: missing HUD/icon resource keeps vanilla");
        check(SentryMarkerPolicy.Hit(true, false, false, false, true, true, ProjectionVerdict.Invalid, out reason) == HitMarkerVerdict.KeepVanilla
            && reason == SentryMarkerReason.Projection,
            "sentry-hit 1.2.59: invalid camera/projection is a genuine failure and keeps vanilla");
        check(SentryMarkerPolicy.Hit(true, false, true, false, true, true, ProjectionVerdict.OnScreen, out reason) == HitMarkerVerdict.BlockNoDraw
            && reason == SentryMarkerReason.NoArmorProof,
            "sentry-hit 1.2.59: sentry direct noDamage without armour proof is never forged as armour and blocks the vanilla orange line");
        check(SentryMarkerPolicy.Hit(true, false, true, false, true, true, ProjectionVerdict.Offscreen, out reason) == HitMarkerVerdict.BlockNoDraw
            && reason == SentryMarkerReason.NoArmorProof,
            "sentry-hit 1.2.59: sentry noDamage without proof is blocked for any valid projection, never drawn");
        check(SentryMarkerPolicy.Hit(true, false, true, false, false, true, ProjectionVerdict.OnScreen, out reason) == HitMarkerVerdict.KeepVanilla && reason == SentryMarkerReason.Channel
            && SentryMarkerPolicy.Hit(true, false, true, false, true, false, ProjectionVerdict.OnScreen, out reason) == HitMarkerVerdict.KeepVanilla && reason == SentryMarkerReason.Icon
            && SentryMarkerPolicy.Hit(true, false, true, false, true, true, ProjectionVerdict.Invalid, out reason) == HitMarkerVerdict.KeepVanilla && reason == SentryMarkerReason.Projection,
            "sentry-hit 1.2.59: unproved noDamage still keeps the existing fallback on switch off, missing resource or invalid projection");
        check(SentryMarkerPolicy.Hit(true, false, true, true, true, true, ProjectionVerdict.OnScreen, out reason) == HitMarkerVerdict.Draw
            && reason == SentryMarkerReason.Accepted,
            "sentry-hit 1.2.59: sentry noDamage with same-call limb armour proof draws the armour line and blocks vanilla");
        check(SentryMarkerPolicy.Hit(true, false, true, true, true, true, ProjectionVerdict.Offscreen, out reason) == HitMarkerVerdict.BlockNoDraw
            && reason == SentryMarkerReason.Offscreen,
            "sentry-hit 1.2.59: proved armour hit off-screen blocks vanilla without drawing");

        // ---- sentry kill policy ----
        check(SentryMarkerPolicy.Kill(true, true, true, ProjectionVerdict.OnScreen, out reason) == HitMarkerVerdict.Draw
            && reason == SentryMarkerReason.Accepted,
            "sentry-kill 1.2.59: proven local sentry on-screen kill draws custom and suppresses vanilla");
        check(SentryMarkerPolicy.Kill(true, true, true, ProjectionVerdict.Offscreen, out reason) == HitMarkerVerdict.BlockNoDraw
            && reason == SentryMarkerReason.Offscreen,
            "sentry-kill 1.2.59: proven local sentry kill with explicit off-screen/behind projection blocks vanilla without drawing");
        check(SentryMarkerPolicy.Kill(false, true, true, ProjectionVerdict.OnScreen, out reason) == HitMarkerVerdict.KeepVanilla
            && reason == SentryMarkerReason.Disabled,
            "sentry-kill 1.2.59: master/feature switch off keeps vanilla");
        check(SentryMarkerPolicy.Kill(true, false, true, ProjectionVerdict.OnScreen, out reason) == HitMarkerVerdict.KeepVanilla
            && reason == SentryMarkerReason.Channel,
            "sentry-kill 1.2.59: KillEnabled off keeps vanilla");
        check(SentryMarkerPolicy.Kill(true, true, false, ProjectionVerdict.OnScreen, out reason) == HitMarkerVerdict.KeepVanilla
            && reason == SentryMarkerReason.Icon,
            "sentry-kill 1.2.59: missing HUD/icon resource keeps vanilla");
        check(SentryMarkerPolicy.Kill(true, true, true, ProjectionVerdict.Invalid, out reason) == HitMarkerVerdict.KeepVanilla
            && reason == SentryMarkerReason.Projection,
            "sentry-kill 1.2.59: invalid camera/projection keeps vanilla");

        // ---- non-sentry fallback unchanged; same-frame normal gun vs sentry is scoped to the call ----
        check(SentryMarkerPolicy.Projection(false, ProjectionVerdict.Offscreen, out reason) == HitMarkerVerdict.KeepVanilla && reason == SentryMarkerReason.Offscreen
            && SentryMarkerPolicy.Projection(true, ProjectionVerdict.Offscreen, out reason) == HitMarkerVerdict.BlockNoDraw
            && SentryMarkerPolicy.Projection(true, ProjectionVerdict.Invalid, out reason) == HitMarkerVerdict.KeepVanilla && reason == SentryMarkerReason.Projection
            && SentryMarkerPolicy.Projection(true, ProjectionVerdict.OnScreen, out reason) == HitMarkerVerdict.Draw,
            "sentry-projection 1.2.59: only a proven sentry blocks explicit finite off-screen projection; normal guns and invalid projections keep vanilla");
        var frame = new SentryFireScopeStack();
        int sentryCall = frame.Push(true, SentryFireSource.FireBullet);
        bool during = frame.CurrentLocal && frame.CurrentSource == SentryFireSource.FireBullet;
        frame.Pop(sentryCall);
        bool after = frame.CurrentLocal && frame.CurrentSource == SentryFireSource.FireBullet;
        check(during && !after,
            "sentry-scope 1.2.59: a normal gun event in the same frame outside the sentry call is never classified as sentry");

        // ---- bounded diagnostics: dedicated sentry budget is isolated from non-sentry fallbacks ----
        var fallbackBudget = new HitMarkerFallbackBudget();
        for (int r = 0; r < (int)HitMarkerFallbackReason.Max; r++)
            for (int j = 0; j < 5; j++) fallbackBudget.TryTake((HitMarkerFallbackReason)r);
        var sentryBudget = new SentryMarkerBudget();
        int sentryLines = 0;
        for (int r = 0; r < (int)SentryMarkerReason.Max; r++)
            for (int j = 0; j < 5; j++) if (sentryBudget.TryTake((SentryMarkerReason)r)) sentryLines++;
        check(sentryLines == (int)SentryMarkerReason.Max * 2,
            "sentry-diag 1.2.59: exhausting every non-sentry fallback reason cannot consume the sentry diagnostic budget (2 per reason)");
        check(!sentryBudget.TryTake(SentryMarkerReason.Accepted) && !sentryBudget.TryTake((SentryMarkerReason)(-1))
            && !sentryBudget.TryTake(SentryMarkerReason.Max),
            "sentry-diag 1.2.59: the sentry budget rejects exhausted and invalid reasons");
        var freshFallback = new HitMarkerFallbackBudget();
        check(freshFallback.TryTake(HitMarkerFallbackReason.Projection) && freshFallback.TryTake(HitMarkerFallbackReason.Projection)
            && !freshFallback.TryTake(HitMarkerFallbackReason.Projection),
            "sentry-diag 1.2.59: sentry diagnostics never consume the non-sentry fallback budget");
        sentryBudget.Reset();
        check(sentryBudget.TryTake(SentryMarkerReason.Offscreen) && sentryBudget.TryTake(SentryMarkerReason.Offscreen)
            && !sentryBudget.TryTake(SentryMarkerReason.Offscreen) && sentryBudget.TryTake(SentryMarkerReason.NoArmorProof),
            "sentry-diag 1.2.59: level reset restores the sentry receipts and each reason keeps its own allowance");

        // ---- same-call limb evidence: real hitArmor without any KillTracker DamageScope (client path) ----
        var limb = new LimbIndicatorScopeStack();
        int limbHitToken = limb.Push(true, false, false, 4f, 1f, 2f, true, true, SentryFireSource.ClientDispatch);
        LimbProof limbProof = default;
        bool limbHitMatched = limb.Match(false, 4f, 1f, 2f, out limbProof);
        check(limbHitToken > 0 && limbHitMatched
            && limbProof.HitArmor && limbProof.SentryLocal && limbProof.SentrySource == SentryFireSource.ClientDispatch
            && !limb.Match(true, 4f, 1f, 2f, out _),
            "sentry-limb 1.2.59: exact same-call limb hitArmor/worldPos and client sentry evidence are captured for the hit branch only");
        check(SentryMarkerPolicy.Hit(true, false, true, limbProof.HitArmor, true, true, ProjectionVerdict.OnScreen, out reason) == HitMarkerVerdict.Draw
            && reason == SentryMarkerReason.Accepted,
            "sentry-limb 1.2.59: a client sentry limb hitArmor=true event with NO KillTracker DamageScope draws the real armour line and suppresses vanilla");
        check(!limb.Match(false, 4.01f, 1f, 2f, out _),
            "sentry-limb 1.2.59: the same-call limb proof never matches a different world position");
        check(limb.Pop(limbHitToken) && !limb.Match(false, 4f, 1f, 2f, out _),
            "sentry-limb 1.2.59: the finalizer pop removes the limb evidence when the call returns");
        int limbUnprovedToken = limb.Push(true, false, false, 5f, 0f, 0f, false, true, SentryFireSource.ClientDispatch);
        LimbProof unproved = default;
        bool unprovedMatched = limb.Match(false, 5f, 0f, 0f, out unproved);
        check(unprovedMatched && !unproved.HitArmor
            && SentryMarkerPolicy.Hit(true, false, true, unproved.HitArmor, true, true, ProjectionVerdict.OnScreen, out reason) == HitMarkerVerdict.BlockNoDraw
            && reason == SentryMarkerReason.NoArmorProof,
            "sentry-limb 1.2.59: a same-call limb noDamage event with hitArmor=false is never forged as armour and still blocks the sentry vanilla orange line");
        limb.Pop(limbUnprovedToken);
        int limbDeathToken = limb.Push(true, true, true, 7f, 0f, 0f, false, true, SentryFireSource.ClientDispatch);
        LimbProof deathProof = default;
        bool deathMatched = limb.Match(true, 7f, 0f, 0f, out deathProof);
        check(deathMatched && deathProof.WillDie && !deathProof.HitArmor
            && !limb.Match(false, 7f, 0f, 0f, out _),
            "sentry-limb 1.2.59: a willDie limb call matches only the death GUI branch at the same position with its exact hitArmor");
        limb.Pop(limbDeathToken);
        int invalidLimb = limb.Push(false, false, false, 0f, 0f, 0f, true, true, SentryFireSource.ClientDispatch);
        int nanLimb = limb.Push(true, false, false, float.NaN, 0f, 0f, true, true, SentryFireSource.ClientDispatch);
        check(!limb.Match(false, 0f, 0f, 0f, out _), "sentry-limb 1.2.59: an invalid limb call never publishes usable evidence");
        limb.Pop(nanLimb); limb.Pop(invalidLimb);
        int limbOuter = limb.Push(true, false, false, 1f, 1f, 1f, false, false, SentryFireSource.None);
        int limbInner = limb.Push(true, false, true, 2f, 2f, 2f, true, true, SentryFireSource.ClientDispatch);
        LimbProof innerProof = default;
        bool innerMatched = limb.Match(true, 2f, 2f, 2f, out innerProof);
        check(limb.Depth == 2 && innerMatched && innerProof.HitArmor && innerProof.SentryLocal
            && !limb.Match(false, 1f, 1f, 1f, out _) && !limb.Pop(limbOuter) && limb.Depth == 2,
            "sentry-limb 1.2.59: nested limb calls keep only the innermost evidence and reject an out-of-order finalizer");
        bool poppedInner = limb.Pop(limbInner);
        LimbProof outerProof = default;
        bool outerMatched = limb.Match(false, 1f, 1f, 1f, out outerProof);
        check(poppedInner && limb.Depth == 1 && outerMatched
            && !outerProof.HitArmor && !outerProof.SentryLocal,
            "sentry-limb 1.2.59: popping the inner limb call restores the outer evidence exactly");
        limb.Reset();
        check(limb.Depth == 0 && !limb.Match(false, 1f, 1f, 1f, out _),
            "sentry-limb 1.2.59: level reset clears every limb scope");
        bool limbFull = true;
        for (int i = 0; i < LimbIndicatorScopeStack.MaxDepth; i++) limbFull &= limb.Push(true, false, false, i, 0f, 0f, false, false, SentryFireSource.None) > 0;
        check(limbFull && limb.Depth == LimbIndicatorScopeStack.MaxDepth
            && limb.Push(true, false, false, 99f, 0f, 0f, true, true, SentryFireSource.ClientDispatch) == 0,
            "sentry-limb 1.2.59: the limb evidence stack is bounded and refuses overflow as unknown");

        // ---- 1.2.59 gap fix: no-DamageScope armour fallback is sentry-only; nested non-sentry cannot borrow outer sentry ----
        int sentryProofCases = 0;
        for (int bits = 0; bits < 16; bits++)
        {
            bool proofLocal = (bits & 1) != 0, proofLimb = (bits & 2) != 0, proofNoDamage = (bits & 4) != 0, proofArmor = (bits & 8) != 0;
            bool expected = proofLocal && proofLimb && proofNoDamage && proofArmor;
            if (SentryMarkerPolicy.SentryLimbArmorProof(proofLocal, proofLimb, proofNoDamage, proofArmor) == expected) sentryProofCases++;
        }
        check(sentryProofCases == 16,
            "sentry-limb 1.2.59: the no-scope limb hitArmor fallback is true only for a proven local sentry with limbMatched+noDamage+hitArmor");
        check(!HitMarkerPolicy.TryDecide(true, false, true,
                SentryMarkerPolicy.SentryLimbArmorProof(false, true, true, true), HitKind.Normal, false, out HitMarkerKind ordinaryKind),
            "sentry-limb 1.2.59: an ordinary/unknown weapon limb hitArmor event with no local damage scope is not upgraded to armour (vanilla kept)");
        SentryMarkerPolicy.EffectiveSource(true, SentryFireSource.FireBullet, true,
            new LimbProof { Valid = true, HitArmor = true, SentryLocal = false, SentrySource = SentryFireSource.None },
            out bool nestedLocal, out SentryFireSource nestedSource);
        check(!nestedLocal && nestedSource == SentryFireSource.None
            && !SentryMarkerPolicy.SentryLimbArmorProof(nestedLocal, true, true, true),
            "sentry-limb 1.2.59: a nested non-sentry limb call inside an outer local FireBullet scope never borrows the outer local sentry context");
        SentryMarkerPolicy.EffectiveSource(true, SentryFireSource.FireBullet, false, default,
            out bool directOnlyLocal, out SentryFireSource directOnlySource);
        check(directOnlyLocal && directOnlySource == SentryFireSource.FireBullet,
            "sentry-limb 1.2.59: without same-call limb evidence the direct FireBullet scope still proves the local sentry source");
        SentryMarkerPolicy.EffectiveSource(false, SentryFireSource.None, true,
            new LimbProof { Valid = true, HitArmor = true, SentryLocal = true, SentrySource = SentryFireSource.ClientDispatch },
            out bool dispatchLocal, out SentryFireSource dispatchSource);
        check(dispatchLocal && dispatchSource == SentryFireSource.ClientDispatch
            && SentryMarkerPolicy.SentryLimbArmorProof(dispatchLocal, true, true, true),
            "sentry-limb 1.2.59: verified client-dispatch limb evidence enables the same sentry-only no-scope armour proof");

        // ---- wrapper pairing and runtime wiring assertions ----
        check(NativeDeathVisualPolicy.WrapperRoute(0, 1, false, 0, 0, 0) == -1
            && NativeDeathWrapperOutcome.Retained != NativeDeathWrapperOutcome.Blocked
            && NativeDeathWrapperOutcome.Blocked != NativeDeathWrapperOutcome.Accepted
            && NativeDeathWrapperOutcome.Accepted != NativeDeathWrapperOutcome.Retained,
            "sentry-death 1.2.59: blocked/retained death decisions stay distinct from accepted and cannot reuse a receipt");

        string hud = Source("HitMarkerHud.cs");
        string bridge = Source("NativeDeathVisualBridge.cs");
        string deathPrefix = Slice(hud, "private static bool ShowDeathIndicatorPrefix(", "internal static void ShutdownNativeDeath()");
        check(deathPrefix.Length > 0 && Count(deathPrefix, "NativeDeathVisualBridge.WrapperEnter();") == 1
            && deathPrefix.IndexOf("NativeDeathVisualBridge.WrapperEnter();", StringComparison.Ordinal) < deathPrefix.IndexOf("try", StringComparison.Ordinal)
            && Count(deathPrefix, "finally") == 1 && Count(deathPrefix, "NativeDeathVisualBridge.WrapperDecision(") == 1
            && deathPrefix.IndexOf("NativeDeathVisualBridge.WrapperDecision(", StringComparison.Ordinal) > deathPrefix.IndexOf("finally", StringComparison.Ordinal),
            "sentry-death 1.2.59: death prefix pairs WrapperEnter and WrapperDecision on every return and exception path through one finally");
        check(deathPrefix.Contains("NativeDeathWrapperOutcome.Blocked") && deathPrefix.Contains("NativeDeathWrapperOutcome.Accepted")
            && deathPrefix.Contains("NativeDeathWrapperOutcome.Retained"),
            "sentry-death 1.2.59: death prefix reports drawn accept, sentry-blocked and retained separately without faking draw success");
        check(bridge.Contains("internal static Exception WrapperFinalizer(Exception __exception)")
            && bridge.Contains("if(wrapperDepth>0)wrapperDepth--;return __exception;")
            && bridge.Contains("outcome==NativeDeathWrapperOutcome.Accepted")
            && bridge.Contains("NativeDeathTraceReason.WrapperBlocked"),
            "sentry-death 1.2.59: wrapper finalizer always pairs the enter and blocked decisions stay non-accepted");
        string hitPrefix = Slice(hud, "private static bool ShowHitIndicatorPrefix(", "private static bool ShowDeathIndicatorPrefix(");
        check(hitPrefix.Length > 0 && hitPrefix.Contains("SentryFireSourcePatch.Current(") && hitPrefix.Contains("SentryMarkerPolicy.Hit(")
            && hitPrefix.Contains("LogSentry(") && hitPrefix.Contains("_lastVerdict == HitMarkerVerdict.BlockNoDraw"),
            "sentry-hit 1.2.59: hit prefix handles proven local sentry hits through the pure policy and blocks finite off-screen vanilla");
        string patch = Slice(hud, "internal static class SentryFireSourcePatch", "// 1.2.58:");
        check(patch.Length > 0 && patch.Contains("FireBullet") && patch.Contains("UpdateFireShotgunSemi")
            && patch.Contains("FirePrefix") && patch.Contains("FireFinalizer")
            && patch.Contains("ShotgunPrefix") && patch.Contains("ShotgunFinalizer")
            && patch.Contains("IsLocallyOwned") && !patch.Contains("doDamage") && !patch.Contains("isMaster"),
            "sentry-scope 1.2.59: runtime patches both sentry entry points with prefix/finalizer and never treats doDamage/isMaster as local");
        check(hud.Contains("[HITMARKER] sentry;frame=") && hud.Contains(";source=") && hud.Contains(";kind=") && hud.Contains(";blocked=") && hud.Contains(";reason=")
            && hud.Contains("SentryBudget.TryTake") && hud.Contains("FallbackBudget.TryTake")
            && hud.Contains("SentryFireSourcePatch.Install(") && hud.Contains("SentryFireSourcePatch.Reset()"),
            "sentry-diag 1.2.59: diagnostics carry frame/source/kind/blocked/reason in one line with isolated budgets and reset");
        check(hitPrefix.Contains("MatchLimb(false") && hitPrefix.Contains("limbArmorProof") && deathPrefix.Contains("MatchLimb(true"),
            "sentry-limb 1.2.59: both GUI prefixes read the exact same-call limb evidence for their own hit/death branch");
        int sourceAt = hitPrefix.IndexOf("SentryMarkerPolicy.EffectiveSource(sentryLocal, source, limbMatched, limbProof", StringComparison.Ordinal);
        int proofAt = hitPrefix.IndexOf("SentryMarkerPolicy.SentryLimbArmorProof(sentryLocal, limbMatched, noDamage, limbProof.HitArmor)", StringComparison.Ordinal);
        check(sourceAt >= 0 && proofAt > sourceAt
            && deathPrefix.Contains("SentryMarkerPolicy.EffectiveSource(sentryLocal,source,limbDeath,limbProof"),
            "sentry-limb 1.2.59: both GUI prefixes resolve same-call limb evidence before the sentry-only armour fallback");
        check(Count(patch, "harmony.Patch(") == 2 && Count(patch, "!= null) attached++") == 2
            && Count(patch, "return __exception;") == 2 && patch.Contains("[ThreadStatic]")
            && patch.Contains("try { __state = Enter(") && patch.Contains("try { if (token != 0) Scopes.Pop(token); } catch { }")
            && patch.Contains("Scopes.Push(") && patch.Contains("Scopes.Pop(token)"),
            "sentry-scope 1.2.59: both new sentry patch points check Harmony.Patch return, catch prefix enter and finalizer exit, and return the original exception unchanged");
        string kif = Slice(hud, "internal static class KifSentryFlag", "// 1.2.58:");
        check(kif.Length > 0 && kif.Contains("KillIndicatorFix.Patches.Kill") && kif.Contains("sentryShot")
            && kif.Contains("RecieveBytes_Prefix") && kif.Contains("SNetwork.SNet_Replication")
            && kif.Contains("IsInitOnly") && !kif.Contains("SetValue") && !kif.Contains("CreateDelegate")
            && !kif.Contains("HarmonyPatchType"),
            "sentry-client 1.2.59: optional KillIndicatorFix is fixed to verified type/field/dispatch shape and read read-only without patching receive logic");
        string limbPatch = Slice(hud, "internal static class HitArmorProofPatch", "\n}\n");
        check(limbPatch.Length > 0 && limbPatch.Contains("Finalizer") && limbPatch.Contains("hitWeakspot") && limbPatch.Contains("willDie")
            && limbPatch.Contains("BeginLimbIndicator") && limbPatch.Contains("EndLimbIndicator") && limbPatch.Contains("ConfirmArmor"),
            "sentry-limb 1.2.59: existing limb ShowHitIndicator prefix/finalizer keeps exact args/validity and restores the scope on exceptions");
        check(hud.Contains("SentryMarkerPolicy.ClientFlagEvidence(") && hud.Contains("KillTracker.ActiveRoot")
            && hud.Contains("CardAttribution.Active") && hud.Contains("SNetwork.SNet.IsMaster") && hud.Contains("SentryFireSource.ClientDispatch"),
            "sentry-client 1.2.59: client limb prefix combines the verified flag with client role and rejects contradictory local damage/held weapon sources");
        string kifRead = Slice(kif, "internal static bool Read(", "private static void TryResolve(");
        string kifInstall = Slice(kif, "internal static void Install(", "internal static void Shutdown(");
        string kifResolve = Slice(kif, "private static void TryResolve(", "\n}\n");
        check(kifInstall.Length > 0 && kifInstall.IndexOf("AssemblyLoad += OnAssemblyLoad", StringComparison.Ordinal) >= 0
            && kifInstall.IndexOf("TryResolve();", StringComparison.Ordinal) > kifInstall.IndexOf("AssemblyLoad += OnAssemblyLoad", StringComparison.Ordinal)
            && Count(kif, "GetAssemblies()") == 1 && kifResolve.Contains("GetAssemblies()")
            && kifRead.Length > 0 && !kifRead.Contains("GetAssemblies") && !kifRead.Contains("TryResolve")
            && !kifInstall.Contains("GetAssemblies"),
            "sentry-client 1.2.59: KillIndicatorFix resolution happens only at Install and target AssemblyLoad, never by enumerating assemblies on the Read hot path");
        check(kif.Contains("if (asm == null) return;") && kif.Contains("lock (Gate)")
            && kif.Contains("if (_resolved && _subscribed)") && kif.Contains("AppDomain.CurrentDomain.AssemblyLoad -= OnAssemblyLoad")
            && kifResolve.IndexOf("if (_resolved) return;", StringComparison.Ordinal) > kifResolve.IndexOf("try", StringComparison.Ordinal)
            && kifResolve.Contains("finally")
            && kifRead.Contains("if (!_verified) return false;") && kifRead.Contains("catch { return false; }"),
            "sentry-client 1.2.59: absent optional assembly keeps the load subscription, repeated Install releases the subscription through finally, and resolution/read exceptions fail closed without throwing");
        check(!kif.Contains("SentryBudget") && !kif.Contains("LogSentry")
            && Count(hud, "SentryBudget.TryTake") == 1
            && Slice(hud, "private static void LogSentry(", "// Bounded diagnostics:").Contains("SentryBudget.TryTake")
            && !Slice(hud, "internal static int BeginLimbIndicator(", "internal static void EndLimbIndicator(").Contains("LogSentry"),
            "sentry-diag 1.2.59: KIF probing and absent-plugin hits never touch the sentry diagnostic budget");
    }

    private static string Source(string name)
    {
        DirectoryInfo root = SourceLayout.SourceDir();
        if (root == null) throw new InvalidOperationException("killfeed source root missing");
        return File.ReadAllText(Path.Combine(root.FullName, name));
    }

    private static string Slice(string text, string start, string end)
    {
        int a = text.IndexOf(start, StringComparison.Ordinal);
        if (a < 0) return string.Empty;
        int b = text.IndexOf(end, a + start.Length, StringComparison.Ordinal);
        return b > a ? text.Substring(a, b - a) : text.Substring(a);
    }

    private static int Count(string text, string token)
    {
        int count = 0, at = 0;
        while ((at = text.IndexOf(token, at, StringComparison.Ordinal)) >= 0) { count++; at += token.Length; }
        return count;
    }
}
