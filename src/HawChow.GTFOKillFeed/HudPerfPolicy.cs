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

// Measurement cache for KillHud.TextWidth/Fit with no dictionaries and no string hashing. Each call site
// owns a slot in call order; on a miss after a card-stack shift a bounded scan of the live slots finds the
// same (style, text) content before falling back to GUIStyle.CalcSize, and the hit moves into the call
// site slot so the next frame is direct. Fit results and binary-search probes have their own slot tables,
// keyed by (style, text, width), so a truncated string pays its Substring allocations and CalcSize once.
// Fixed-size tables: past capacity a call measures uncached, so memory never grows with session length.
internal sealed class HudTextCache
{
    internal const int MaxEntries = 64;
    private readonly Func<object, string, float> _measure;
    private readonly (object Style, string Text, float Width)[] _widths = new (object, string, float)[MaxEntries * 2];
    private readonly (object Style, string Text, float Width)[] _probes = new (object, string, float)[MaxEntries];
    private readonly (object Style, string Text, float Width, string Fitted)[] _fits = new (object, string, float, string)[MaxEntries];
    private int _widthCount, _widthIndex, _probeCount, _probeIndex, _fitCount, _fitIndex;

    internal HudTextCache(Func<object, string, float> measure) { _measure = measure; }

    // Called once per DrawCards pass, exactly where the old _measureIndex = 0 lived.
    internal void BeginFrame() { _widthIndex = _probeIndex = _fitIndex = 0; }
    internal void Reset() { _widthCount = _probeCount = _fitCount = 0; BeginFrame(); }

    internal float Width(object style, string text) => Lookup(_widths, ref _widthCount, ref _widthIndex, style, text);

    internal string Fit(object style, string text, float width)
    {
        int i = _fitIndex++;
        if (i < _fitCount && FitHit(_fits[i], style, text, width)) return _fits[i].Fitted;
        for (int j = 0; j < _fitCount; j++)
            if (j != i && FitHit(_fits[j], style, text, width)) { string hit = _fits[j].Fitted; Store(_fits, ref _fitCount, i, _fits[j]); return hit; }
        string fitted = ComputeFit(style, text, width);
        Store(_fits, ref _fitCount, i, (style, text, width, fitted));
        return fitted;
    }

    // Former KillHud.Fit algorithm (binary search, surrogate-safe, "…" suffix). The full-text width goes
    // through the shared Width table, so layout and Fit pay one CalcSize for the same string.
    private string ComputeFit(object style, string text, float width)
    {
        if (Width(style, text) <= width + 0.01f) return text;
        if (width < ProbeWidth(style, "…")) return string.Empty;
        int low = 0, high = text.Length;
        while (low < high)
        {
            int mid = (low + high + 1) / 2;
            int end = char.IsHighSurrogate(text[mid - 1]) ? mid - 1 : mid;
            if (ProbeWidth(style, text.Substring(0, end) + "…") <= width) low = mid;
            else high = mid - 1;
        }
        if (low > 0 && char.IsHighSurrogate(text[low - 1])) low--;
        return text.Substring(0, low) + "…";
    }

    private float ProbeWidth(object style, string text) => Lookup(_probes, ref _probeCount, ref _probeIndex, style, text);

    private float Lookup((object Style, string Text, float Width)[] slots, ref int count, ref int index, object style, string text)
    {
        if (string.IsNullOrEmpty(text)) return 0f;
        int i = index++;
        if (i < count && WidthHit(slots[i], style, text)) return slots[i].Width;
        for (int j = 0; j < count; j++)
            if (j != i && WidthHit(slots[j], style, text)) { float hit = slots[j].Width; Store(slots, ref count, i, slots[j]); return hit; }
        float measured = _measure(style, text);
        Store(slots, ref count, i, (style, text, measured));
        return measured;
    }

    // Reference identity for the style, ordinal content for text, exact float for width (NaN never hits).
    private static bool WidthHit(in (object Style, string Text, float Width) slot, object style, string text)
        => ReferenceEquals(slot.Style, style) && slot.Text == text;
    private static bool FitHit(in (object Style, string Text, float Width, string Fitted) slot, object style, string text, float width)
        => ReferenceEquals(slot.Style, style) && slot.Width == width && slot.Text == text;
    private static void Store<T>(T[] slots, ref int count, int i, T value)
    { if ((uint)i >= (uint)slots.Length) return; slots[i] = value; if (i >= count) count = i + 1; }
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
