using System;

namespace HawChow.GTFOKillFeed;

// The death iterator is an exact native visual event; never suppress ordinary hit paths or game state.
internal enum NativeDeathWrapperOutcome { Retained = 0, Accepted = 1, Blocked = 2 }
internal static class NativeDeathVisualPolicy
{
    internal static bool Begin(bool firstState, bool yielded, bool wrapperOrigin, bool ownerProven, bool enabled)
        => firstState && yielded && !wrapperOrigin && ownerProven && enabled;
    // 0: independent native event, positive: reuse accepted exact receipt, -1: keep stock/no duplicate.
    internal static long WrapperRoute(int depth,int matches,bool accepted,long receipt,int recordedIdentity,int currentIdentity)
    {
        if(depth>0)return -1;
        if(matches==0)return 0;
        return matches==1&&accepted&&receipt>0&&recordedIdentity>0&&recordedIdentity==currentIdentity?receipt:-1;
    }
    internal static bool CanMaskBound(bool bound,bool current) => bound&&current;
    internal static bool Hide(bool yielded, bool sameScope, bool customDrawable, bool enabled)
        => yielded && sameScope && customDrawable && enabled;
    internal static bool Restore(bool sameOwnerAndIterator, bool sameNativeCoroutine, bool sameFrame, bool exactWrittenColor)
        => sameOwnerAndIterator && sameNativeCoroutine && sameFrame && exactWrittenColor;
    internal static bool SamePosition(float ax,float ay,float az,float bx,float by,float bz)
        => float.IsFinite(ax)&&float.IsFinite(ay)&&float.IsFinite(az)&&float.IsFinite(bx)&&float.IsFinite(by)&&float.IsFinite(bz)&&
           Math.Abs(ax-bx)<=.001f&&Math.Abs(ay-by)<=.001f&&Math.Abs(az-bz)<=.001f;
}



// Trace only the decision categories, never coordinates, player IDs, or actual game data.
internal enum NativeDeathTraceReason { WrapperAccepted,WrapperRetained,WrapperBlocked,FirstYield,OwnerRejected,ChannelDisabled,ImagesRejected,ScopeLimit,WrapperReceiptRejected,CustomRejected,ScopeAccepted,FirstFrameKept,CoroutineMissing,CoroutineChanged,ScopeChanged,DrawableExpired,MaskApplied,MaskFailed,Completed,SubmitChannel,SubmitIcon,SubmitProjection,SubmitDropped,SubmitAccepted,Max }
internal sealed class NativeDeathTraceBudget
{
    private readonly byte[] perReason=new byte[(int)NativeDeathTraceReason.Max];
    private int total;
    internal bool TryTake(NativeDeathTraceReason reason)
    {
        int i=(int)reason;if(i<0||i>=perReason.Length||total>=32||perReason[i]>=2)return false;
        perReason[i]++;total++;return true;
    }
}
