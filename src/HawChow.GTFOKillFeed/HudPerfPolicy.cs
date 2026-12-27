using System;
using System.Diagnostics;
using System.Threading;

namespace HawChow.GTFOKillFeed;

internal static class HudPerfPolicy
{
    // Same float subtraction/comparison as the original descending removal. In particular NaN
    // is not expired; infinities and the exact boundary retain their former semantics.
    internal static bool Expired(float now,float at,HitMarkerKind kind)
        => now-at>=HitMarkerPolicy.Lifetime(kind);
    internal static int Compact<T>(T[] items,int count,float now,Func<T,float,bool> expired)
    {
        int write=0;
        for(int i=0;i<count;i++)
        {
            T item=items[i];
            if(expired(item,now))continue;
            if(write!=i)items[write]=item;
            write++;
        }
        return write;
    }
}

// Inclusive wall-clock receipts, not CPU/GPU attribution. Global process lifetime cap; toggling
// does not reset it. Disabled/exhausted path never reads the timer or allocates a report string.
internal static class HudStageTiming
{
    internal const int ReportCap=31;
    internal const double ThresholdMs=10;
    private static volatile bool enabled;
    private static Action<string,double> sink;
    private static int reported;
    internal static void Configure(bool active,Action<string,double> log)
    {
        sink=log;
        enabled=active;
    }
    internal static void SetEnabled(bool active)=>enabled=active;
    internal static long Begin()=>enabled&&Volatile.Read(ref reported)<ReportCap?Stopwatch.GetTimestamp():0;
    internal static void End(long start,string stage)
    {
        if(start==0||!enabled)return;
        TryReport(stage,(Stopwatch.GetTimestamp()-start)*1000d/Stopwatch.Frequency);
    }
    internal static bool TryReport(string stage,double elapsedMs)
    {
        if(!enabled||!double.IsFinite(elapsedMs)||elapsedMs<ThresholdMs)return false;
        var log=sink;if(log==null)return false;
        int prior;
        do{prior=Volatile.Read(ref reported);if(prior>=ReportCap)return false;}
        while(Interlocked.CompareExchange(ref reported,prior+1,prior)!=prior);
        try{log(stage,elapsedMs);}catch{}
        return true;
    }
}
