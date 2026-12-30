using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using BepInEx;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;
using UnityEngine.UI;

namespace HawChow.GTFOKillFeed;

// IL2CPP inlines both ShowDeathIndicator and PlayDeath. The death-specific iterator is the actual
// visual path. It always executes normally; only an accepted custom death marker may mask its own
// weakspot-pool image colors for a yielded frame. No native state, coroutine result, or hit routine is changed.
internal static class NativeDeathVisualBridge
{
    private const string VerifiedGame="C6A5C3CD8CA5FE2A8C1A71A3D107663E8CBF01404820DBBDA2EA10C4BFD7BF55";
    private const string VerifiedMap="472566D8A3973E9EAA5C3E30AF3B1751F03120B9121F28A9CA695657CB58703B";
    private const int MaxScopes=64;
    private static readonly Dictionary<IntPtr,Scope> scopes=new();
    private static readonly WrapperEvent[] wrapperEvents=new WrapperEvent[16];
    private static int wrapperWrite, warnings;
    [ThreadStatic] private static int wrapperDepth;
    private static bool enabled;
    private static readonly NativeDeathTraceBudget traceBudget=new();
    internal static void Trace(NativeDeathTraceReason reason)
    {
        try{if(enabled&&traceBudget.TryTake(reason))Plugin.Instance?.Log.LogInfo("[NATIVE-DEATH-DIAG] "+reason);}catch{}
    }
    private static Harmony harmony;
    private static MethodInfo target;

    private struct WrapperEvent { internal bool Valid,Accepted; internal int Frame, Identity; internal long Receipt; internal Vector3 World; }
    private sealed class Scope
    {
        internal CrosshairHitIndicator Owner;internal IntPtr Layer,Iterator,Coroutine;
        internal CrosshairHitIndicator._DoPlayDeath_d__29 State;
        internal Image[] Images;internal Color[] Native,Hidden;
        internal Vector3 World;internal long Receipt;internal int LastFrame=-1;internal bool Applied;
    }
    private static string Hash(string path){using var file=File.OpenRead(path);using var sha=SHA256.Create();return Convert.ToHexString(sha.ComputeHash(file));}
    internal static void Install(Harmony owner,ManualLogSource log)
    {
        enabled=false;
        try
        {
            if(!string.Equals(Hash(Path.Combine(Paths.GameRootPath,"GameAssembly.dll")),VerifiedGame,StringComparison.OrdinalIgnoreCase)||
               !string.Equals(Hash(Path.Combine(Paths.BepInExRootPath,"interop","MethodAddressToToken.db")),VerifiedMap,StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("unverified native death iterator build");
            var type=typeof(CrosshairHitIndicator._DoPlayDeath_d__29);
            target=AccessTools.DeclaredMethod(type,"MoveNext",Type.EmptyTypes);
            if(target==null||target.DeclaringType!=type||target.MetadataToken!=100675289||target.Module.Name!="Modules-ASM.dll"||target.ReturnType!=typeof(bool))
                throw new InvalidOperationException("unverified death iterator token");
            harmony=owner;
            if(owner.Patch(target,prefix:new HarmonyMethod(typeof(NativeDeathVisualBridge),nameof(BeforeMove)),postfix:new HarmonyMethod(typeof(NativeDeathVisualBridge),nameof(AfterMove)))==null)
                throw new InvalidOperationException("native death iterator hook unavailable");
            enabled=true;
            log?.LogInfo("[HITMARKER] verified native death iterator fallback; exact weakspot pool; custom queue receipt; visual-only");
        }
        catch(Exception error){enabled=false;log?.LogWarning("[HITMARKER] native death iterator fallback refused: "+error.GetType().Name);}
    }

    internal static void WrapperEnter(){if(wrapperDepth<int.MaxValue)wrapperDepth++;}
    // Harmony finalizer runs whether the wrapper original was skipped or ran; never alter exception propagation.
    internal static Exception WrapperFinalizer(Exception __exception){if(wrapperDepth>0)wrapperDepth--;return __exception;}
    internal static void WrapperDecision(Vector3 world,NativeDeathWrapperOutcome outcome,long receipt,int identity)
    {
        if(!enabled)return;
        Trace(outcome==NativeDeathWrapperOutcome.Accepted?NativeDeathTraceReason.WrapperAccepted:outcome==NativeDeathWrapperOutcome.Blocked?NativeDeathTraceReason.WrapperBlocked:NativeDeathTraceReason.WrapperRetained);
        try{wrapperEvents[wrapperWrite++ % wrapperEvents.Length]=new WrapperEvent{Valid=true,Frame=Time.frameCount,World=world,Accepted=outcome==NativeDeathWrapperOutcome.Accepted,Receipt=receipt,Identity=identity};if(wrapperWrite>=wrapperEvents.Length)wrapperWrite=0;}catch{}
    }
    private static bool Same(Vector3 a,Vector3 b)=>NativeDeathVisualPolicy.SamePosition(a.x,a.y,a.z,b.x,b.y,b.z);
    private static bool WrapperMatch(Vector3 world,out long reuse)
    {
        reuse=0;
        if(wrapperDepth>0)return true; // original wrapper intentionally allowed its own native feedback
        int frame=Time.frameCount,matches=0;WrapperEvent found=default;
        foreach(var w in wrapperEvents) if(w.Valid&&w.Frame==frame&&Same(w.World,world)){matches++;found=w;}
        long route=NativeDeathVisualPolicy.WrapperRoute(wrapperDepth,matches,found.Accepted,found.Receipt,found.Identity,matches==1&&found.Accepted&&found.Identity>0?HitMarkerHud.NativeImpactIdentity(world):0);
        reuse=route>0?route:0;
        return route!=0; // without exact shared impact identity, never enqueue twice or suppress ambiguous feedback
    }

    private static void BeforeMove(CrosshairHitIndicator._DoPlayDeath_d__29 __instance,out bool __state)
    {
        __state=false;
        try{__state=enabled&&__instance!=null&&__instance.__1__state==0;}catch{}
    }
    private static void AfterMove(CrosshairHitIndicator._DoPlayDeath_d__29 __instance,bool __state,bool __result)
    {
        try
        {
            if(!enabled||__instance==null)return;
            IntPtr id=__instance.Pointer;if(id==IntPtr.Zero)return;
            if(!__result){if(scopes.Remove(id))Trace(NativeDeathTraceReason.Completed);return;} // native completion already restores color and visibility
            int frame=Time.frameCount;
            if(__state)
            {
                Trace(NativeDeathTraceReason.FirstYield);
                scopes.Remove(id); // pooled/reused iterator cannot inherit suppression
                var owner=__instance.__4__this;
                if(!TryOwner(owner,out IntPtr layer)){Trace(NativeDeathTraceReason.OwnerRejected);return;}
                if(!NativeDeathVisualPolicy.Begin(true,true,false,true,Plugin.MarkerChannel(HitMarkerKind.Kill))){Trace(NativeDeathTraceReason.ChannelDisabled);return;}
                Vector3 world=owner.WorldPos;
                if(!Same(world,world)||!TryImages(owner,out var images)){Trace(NativeDeathTraceReason.ImagesRejected);return;}
                if(scopes.Count>=MaxScopes){Trace(NativeDeathTraceReason.ScopeLimit);return;}
                bool wrapper=WrapperMatch(world,out long receipt);
                if(wrapper){if(receipt<=0||!HitMarkerHud.NativeDeathDrawable(receipt)){Trace(NativeDeathTraceReason.WrapperReceiptRejected);return;}}
                else if(!HitMarkerHud.TryShowKill(world,out receipt,out _)){Trace(NativeDeathTraceReason.CustomRejected);return;}
                Trace(NativeDeathTraceReason.ScopeAccepted);
                scopes[id]=new Scope{Owner=owner,State=__instance,Layer=layer,Iterator=id,Images=images,Native=new Color[images.Length],Hidden=new Color[images.Length],World=world,Receipt=receipt};
            }
            if(!scopes.TryGetValue(id,out var s))return;
            // First StartCoroutine yield can run before the owner receives Coroutine; only subsequent yields
            // may bind a concrete native coroutine pointer for later restoration.
            if(__state){Trace(NativeDeathTraceReason.FirstFrameKept);return;} // do not alter unbound first frame: StartCoroutine has not demonstrably assigned owner pointer.
            {
                var co=s.Owner.m_deathCoroutine;
                if(co==null||co.WasCollected||co.Pointer==IntPtr.Zero){Trace(NativeDeathTraceReason.CoroutineMissing);scopes.Remove(id);return;}
                if(s.Coroutine==IntPtr.Zero)s.Coroutine=co.Pointer;
                if(!NativeDeathVisualPolicy.CanMaskBound(s.Coroutine!=IntPtr.Zero,s.Coroutine==co.Pointer)){Trace(NativeDeathTraceReason.CoroutineChanged);scopes.Remove(id);return;}
            }
            bool same=SameScope(s),drawable=HitMarkerHud.NativeDeathDrawable(s.Receipt);
            if(!NativeDeathVisualPolicy.Hide(__result,same,drawable,Plugin.MarkerChannel(HitMarkerKind.Kill)))
            {Trace(!same?NativeDeathTraceReason.ScopeChanged:!drawable?NativeDeathTraceReason.DrawableExpired:NativeDeathTraceReason.ChannelDisabled);scopes.Remove(id);return;} // original just wrote fresh colors; no stale restore here
            if(!Mask(s,frame)){Trace(NativeDeathTraceReason.MaskFailed);scopes.Remove(id);}else Trace(NativeDeathTraceReason.MaskApplied);
        }
        catch(Exception error){Warn(error);}
    }

    private static bool TryOwner(CrosshairHitIndicator owner,out IntPtr layerId)
    {
        layerId=IntPtr.Zero;
        if(owner==null||owner.WasCollected||owner.Pointer==IntPtr.Zero)return false;
        var layer=GuiManager.CrosshairLayer;
        if(layer==null||layer.WasCollected||layer.Pointer==IntPtr.Zero)return false;
        var friendly=layer.m_hitIndicatorFriendly;
        if(friendly!=null&&friendly.Pointer==owner.Pointer)return false;
        // Native ShowDeathIndicator selects the same +0x80 array as ShowHitIndicator(isWeakspot=true).
        var pool=layer.m_weakspotHitIndicators;if(pool==null||pool.Length<=0||pool.Length>128)return false;
        bool found=false;
        for(int i=0;i<pool.Length;i++){var item=pool[i];if(item!=null&&!item.WasCollected&&item.Pointer==owner.Pointer){found=true;break;}}
        if(!found)return false;
        layerId=layer.Pointer;return true;
    }
    private static bool TryImages(CrosshairHitIndicator owner,out Image[] images)
    {
        images=null;var comps=owner.m_comps;if(comps==null||comps.Length<=0||comps.Length>32)return false;
        var result=new Image[comps.Length];
        for(int i=0;i<comps.Length;i++)
        {
            var comp=comps[i];if(comp==null||comp.WasCollected)return false;
            var image=comp.m_image;if(image==null||image.WasCollected||image.Pointer==IntPtr.Zero)return false;
            for(int j=0;j<i;j++)if(result[j].Pointer==image.Pointer)return false;
            result[i]=image;
        }
        images=result;return true;
    }
    private static bool SameScope(Scope s)
    {
        if(s.State==null||s.State.WasCollected||s.State.Pointer!=s.Iterator||!TryOwner(s.Owner,out IntPtr layer)||layer!=s.Layer||!Same(s.Owner.WorldPos,s.World))return false;
        var parent=s.State.__4__this;if(parent==null||parent.WasCollected||parent.Pointer!=s.Owner.Pointer)return false;
        var comps=s.Owner.m_comps;if(comps==null||comps.Length!=s.Images.Length)return false;
        for(int i=0;i<comps.Length;i++){var comp=comps[i];var image=comp!=null?comp.m_image:null;if(image==null||image.WasCollected||s.Images[i]==null||s.Images[i].WasCollected||image.Pointer!=s.Images[i].Pointer)return false;}
        return true;
    }
    private static bool Mask(Scope s,int frame)
    {
        s.Applied=false;int changed=0;
        try
        {
            for(int i=0;i<s.Images.Length;i++)
            {
                Color c=s.Images[i].color;
                if(!float.IsFinite(c.r)||!float.IsFinite(c.g)||!float.IsFinite(c.b)||!float.IsFinite(c.a))return false;
                s.Native[i]=c;c.a=0f;s.Hidden[i]=c;
            }
            for(int i=0;i<s.Images.Length;i++){changed=i+1;s.Images[i].color=s.Hidden[i];}
            s.LastFrame=frame;s.Applied=true;return true;
        }
        catch(Exception error)
        {
            // Partial commit only: undo the exact colors we just wrote in this synchronous call.
            for(int i=0;i<changed;i++)try{if(s.Images[i]!=null&&s.Images[i].color.Equals(s.Hidden[i]))s.Images[i].color=s.Native[i];}catch{}
            Warn(error);return false;
        }
    }
    private static void Restore(Scope s)
    {
        try
        {
            if(!s.Applied||!SameScope(s)||s.Coroutine==IntPtr.Zero)return;
            var co=s.Owner.m_deathCoroutine;bool sameCo=co!=null&&!co.WasCollected&&co.Pointer==s.Coroutine;
            for(int i=0;i<s.Images.Length;i++)
                if(NativeDeathVisualPolicy.Restore(true,sameCo,s.LastFrame==Time.frameCount,s.Images[i].color.Equals(s.Hidden[i])))s.Images[i].color=s.Native[i];
        }
        catch(Exception error){Warn(error);}
        finally{s.Applied=false;}
    }
    internal static void Tick()
    {
        if(scopes.Count==0)return;
        if(!HitMarkerHud.Enabled()||!Plugin.MarkerChannel(HitMarkerKind.Kill)){Reset();return;}
        // Interrupted native coroutines have no completion callback; expire bookkeeping only, never write stale colors.
        if(scopes.Count>=MaxScopes){var dead=new List<IntPtr>();int frame=Time.frameCount;foreach(var entry in scopes)if(frame-entry.Value.LastFrame>2)dead.Add(entry.Key);foreach(var id in dead)scopes.Remove(id);}
    }
    internal static void Reset(){foreach(var s in scopes.Values)Restore(s);scopes.Clear();Array.Clear(wrapperEvents,0,wrapperEvents.Length);wrapperWrite=0;}
    internal static void Shutdown(){enabled=false;Reset();try{if(harmony!=null&&target!=null)harmony.Unpatch(target,HarmonyPatchType.All,harmony.Id);}catch(Exception error){Warn(error);}harmony=null;target=null;}
    private static void Warn(Exception error){if(warnings++<5)try{Plugin.Instance?.Log.LogWarning("[HITMARKER] native death fallback kept stock feedback: "+error.GetType().Name);}catch{}}
}


