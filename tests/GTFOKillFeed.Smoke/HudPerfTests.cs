using System;
using System.Collections.Generic;
using HawChow.GTFOKillFeed;
internal static class HudPerfTests
{
    private readonly struct Marker
    {
        internal readonly int Receipt;
        internal readonly float At;
        internal readonly HitMarkerKind Kind;
        internal Marker(int receipt,float at,HitMarkerKind kind){Receipt=receipt;At=at;Kind=kind;}
    }
    private static bool Expire(Marker m,float now)=>HudPerfPolicy.Expired(now,m.At,m.Kind);
    internal static void Run(Action<bool,string> check)
    {
        var random=new Random(1425);
        for(int k=0;k<100;k++)
        {
            int count=random.Next(25);var data=new Marker[24];
            for(int i=0;i<count;i++)data[i]=new Marker(i,i%13==0?float.NaN:(float)random.NextDouble()*2,i%2==0?HitMarkerKind.Kill:HitMarkerKind.Normal);
            float now=k%11==0?float.NaN:k%7==0?float.PositiveInfinity:(float)random.NextDouble()*3;
            var old=(Marker[])data.Clone();int expected=count;
            for(int i=count-1;i>=0;i--)if(now-old[i].At>=HitMarkerPolicy.Lifetime(old[i].Kind)){for(int j=i;j<expected-1;j++)old[j]=old[j+1];expected--;}
            int actual=HudPerfPolicy.Compact(data,count,now,Expire);
            bool match=actual==expected;for(int i=0;i<actual&&match;i++)match=data[i].Receipt==old[i].Receipt;
            check(match,"stable marker compaction retains exact old survivors/receipt/order");
        }
        check(HudPerfPolicy.Expired(HitMarkerPolicy.Lifetime(HitMarkerKind.Kill),0,HitMarkerKind.Kill),"exact expiry boundary");
        check(!HudPerfPolicy.Expired(float.NaN,0,HitMarkerKind.Kill)&&!HudPerfPolicy.Expired(10,float.NaN,HitMarkerKind.Kill),"NaN parity");
        var keys=new HashSet<(string,string)>();
        check(keys.Add(("gear:123","C:\\foo.png"))&&!keys.Add(("gear:123","C:\\foo.png"))&&keys.Add(("gear:123","C:\\Foo.png")),"case-sensitive tuple log identity");
        // Generated icon keys contain no delimiter; even an arbitrary literal delimiter in a path
        // cannot collide when both valid key prefixes have fixed length and no delimiter.
        string g1=GearIconPolicy.IconKey(1),g2=GearIconPolicy.IconKey(2);
        check(g1.Length==g2.Length&&!g1.Contains("|")&&!g2.Contains("|"),"real icon key delimiter proof");
        var before=new HashSet<string>();var after=new HashSet<(string,string)>();
        string path="C:\\skin.png";
        before.Add(g1+"|"+path);after.Add((g1,path));
        for(int i=0;i<100;i++){before.Add(g1+"|"+path);after.Add((g1,path));}
        long initial=GC.GetAllocatedBytesForCurrentThread();
        for(int i=0;i<10000;i++)before.Add(g1+"|"+path);
        long oldAlloc=GC.GetAllocatedBytesForCurrentThread()-initial;
        initial=GC.GetAllocatedBytesForCurrentThread();
        for(int i=0;i<10000;i++)after.Add((g1,path));
        long newAlloc=GC.GetAllocatedBytesForCurrentThread()-initial;
        check(oldAlloc>0&&newAlloc==0&&before.Count==after.Count,$"log dedup allocation microfixture old={oldAlloc} bytes new={newAlloc} bytes (10000 repeats)");
        int received=0;Action<string,double> sink=(s,ms)=>received++;
        HudStageTiming.Configure(false,sink);
        check(HudStageTiming.Begin()==0&&!HudStageTiming.TryReport("test",50)&&received==0,"diagnostics default off");
        for(int i=0;i<100;i++)HudStageTiming.End(HudStageTiming.Begin(),"off");
        initial=GC.GetAllocatedBytesForCurrentThread();
        for(int i=0;i<10000;i++)HudStageTiming.End(HudStageTiming.Begin(),"off");
        long offAlloc=GC.GetAllocatedBytesForCurrentThread()-initial;
        check(offAlloc==0,$"disabled timing allocation microfixture bytes={offAlloc}");
        HudStageTiming.Configure(true,sink);
        check(!HudStageTiming.TryReport("test",9.99)&&!HudStageTiming.TryReport("test",double.NaN)&&!HudStageTiming.TryReport("test",double.PositiveInfinity),"threshold and finite");
        for(int i=0;i<31;i++)check(HudStageTiming.TryReport("test",10),"inclusive threshold until cap");
        check(!HudStageTiming.TryReport("test",1000)&&received==31&&HudStageTiming.Begin()==0,"global hard cap");
        HudStageTiming.Configure(false,null);
        check(!HudStageTiming.TryReport("test",50),"disabled after configured");

        // HudTextCache: content-keyed width/fit cache used by KillHud.TextWidth/Fit. The reference below is
        // the exact former KillHud.Fit algorithm (binary search, surrogate-safe, "…" suffix).
        int measured = 0;
        float FakeMeasure(object style, string text)
        {
            measured++;
            if (string.IsNullOrEmpty(text)) return 0f;
            float w = 0f;
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1])) { w += 25f; i++; }
                else if (c == '…' || c >= 0x2E80) w += 20f;
                else w += 11.6f;
            }
            return (float)Math.Ceiling(w) + 1f;
        }
        var cache = new HudTextCache(FakeMeasure);
        object styleA = new object(), styleB = new object();
        float RefWidth(object style, string text) => string.IsNullOrEmpty(text) ? 0f : FakeMeasure(style, text);
        string RefFit(object style, string text, float width)
        {
            if (RefWidth(style, text) <= width + 0.01f) return text;
            if (width < RefWidth(style, "…")) return string.Empty;
            int low = 0, high = text.Length;
            while (low < high)
            {
                int mid = (low + high + 1) / 2;
                int end = char.IsHighSurrogate(text[mid - 1]) ? mid - 1 : mid;
                if (RefWidth(style, text.Substring(0, end) + "…") <= width) low = mid;
                else high = mid - 1;
            }
            if (low > 0 && char.IsHighSurrogate(text[low - 1])) low--;
            return text.Substring(0, low) + "…";
        }
        var rng = new Random(6031);
        string[] seeds = { "", null, "大壮", "Scout", "突击步枪👨‍👩‍👧‍👦火焰喷射器超长名称", "👾👾👾", "混合Abc中文Def长名称1234567890", "…" };
        bool parity = true, surrogateSafe = true;
        for (int k = 0; k < 400; k++)
        {
            string text = seeds[k % seeds.Length];
            if (text != null && rng.Next(3) == 0) text += new string('A', rng.Next(0, 40)) + (rng.Next(2) == 0 ? "中文" : "👾");
            float width = (float)(rng.NextDouble() * 320.0 - 5.0);
            object style = rng.Next(2) == 0 ? styleA : styleB;
            string expected = RefFit(style, text, width);
            string actual = cache.Fit(style, text, width);
            if (expected != actual) parity = false;
            if (actual != null && actual.EndsWith("…") && actual.Length >= 2 && char.IsHighSurrogate(actual[actual.Length - 2])) surrogateSafe = false;
            if (cache.Width(style, text) != RefWidth(style, text)) parity = false;
        }
        check(parity, "HudTextCache.Fit/Width match the former KillHud algorithm for CJK, surrogate pairs, ellipsis and negative widths");
        check(surrogateSafe, "HudTextCache.Fit never leaves a dangling high surrogate before the ellipsis");
        measured = 0;
        var cached = new HudTextCache(FakeMeasure);
        object st = new object();
        string longText = "异常巨大的变异体名称测试字符串ABCDEFGHIJKLMNOPQRSTUVWXYZ👨‍👩‍👧‍👦";
        string first = cached.Fit(st, longText, 140f);
        int afterFirst = measured;
        string again = cached.Fit(st, longText, 140f);
        float w1 = cached.Width(st, longText);
        float w2 = cached.Width(st, longText);
        check(afterFirst > 2 && measured == afterFirst && ReferenceEquals(first, again) && w1 == w2,
            "HudTextCache pays CalcSize and allocation once per distinct fit/width; repeats are zero-measure hits");
        cached.Reset();
        measured = 0;
        cached.Width(st, longText);
        check(measured == 1, "HudTextCache.Reset drops cached widths (resolution change path)");
        measured = 0;
        var bounded = new HudTextCache(FakeMeasure);
        for (int i = 0; i < HudTextCache.MaxEntries * 2; i++) bounded.Width(st, "text-" + i);
        check(bounded.Width(st, "text-" + (HudTextCache.MaxEntries * 2 - 1)) == FakeMeasure(st, "text-" + (HudTextCache.MaxEntries * 2 - 1)),
            "HudTextCache stays usable after bounded overflow clears");
        // v2 slot/content cache: card-stack shift, fit short-circuit, style identity, reset, bounded tables.
        measured = 0;
        var reordered = new HudTextCache(FakeMeasure);
        object rs = new object();
        reordered.BeginFrame();
        float ra1 = reordered.Width(rs, "大壮"), rb1 = reordered.Width(rs, "Scout ABCDEFGH"), rc1 = reordered.Width(rs, "重装守卫");
        reordered.BeginFrame();
        float rb2 = reordered.Width(rs, "Scout ABCDEFGH"), rc2 = reordered.Width(rs, "重装守卫");
        check(measured == 3 && ra1 == rb1 - FakeMeasure(rs, "Scout ABCDEFGH") + ra1 && rb1 == rb2 && rc1 == rc2,
            "HudTextCache survives a leftward card-stack shift via content slots with no extra measure");
        measured = 0;
        var fitCache = new HudTextCache(FakeMeasure);
        object fs = new object();
        string longA = "异常巨大的变异体名称测试字符串ABCDEFGHIJKLMNOPQRSTUVWXYZ";
        string longB = "突击步枪👨‍👩‍👧‍👦火焰喷射器超长名称需要省略号截断测试";
        string longC = "混合Abc中文Def长名称1234567890👾👾👾👾👾";
        fitCache.BeginFrame();
        string fa = fitCache.Fit(fs, longA, 150f);
        string fb = fitCache.Fit(fs, longB, 150f);
        string fc = fitCache.Fit(fs, longC, 150f);
        int afterWarm = measured;
        fitCache.BeginFrame();
        string fb2 = fitCache.Fit(fs, longB, 150f);
        string fc2 = fitCache.Fit(fs, longC, 150f);
        check(afterWarm > 2 && measured == afterWarm && ReferenceEquals(fb, fb2) && ReferenceEquals(fc, fc2)
            && fa == RefFit(fs, longA, 150f) && fb == RefFit(fs, longB, 150f) && fc == RefFit(fs, longC, 150f),
            "HudTextCache fit results short-circuit per (style,text,width) even after a card-stack shift");
        string narrow = fitCache.Fit(fs, longA, 90f);
        string wide = fitCache.Fit(fs, longA, 700f);
        check(narrow != fa && wide == longA && narrow == RefFit(fs, longA, 90f),
            "fit cache key includes width; a narrower slot re-fits and a wide slot returns the full text");
        object sA = new object(), sB = new object();
        float StyleMeasure(object style, string text) => FakeMeasure(style, text) * (ReferenceEquals(style, sB) ? 2f : 1f);
        var perStyle = new HudTextCache(StyleMeasure);
        perStyle.BeginFrame();
        string sfA = perStyle.Fit(sA, longB, 220f);
        string sfB = perStyle.Fit(sB, longB, 220f);
        check(perStyle.Width(sA, longB) == StyleMeasure(sA, longB) && perStyle.Width(sB, longB) == StyleMeasure(sB, longB)
            && sfB != sfA && sfA == RefFit(sA, longB, 220f) && sfB.Length < sfA.Length && sfB.EndsWith("…"),
            "fit cache keys on style identity: the same text and width under another style measures with that style");
        measured = 0;
        fitCache.Reset();
        fitCache.Fit(fs, longA, 150f);
        check(measured > 4, "HudTextCache.Reset drops cached Fit results (font-size change path)");
        var manyFits = new HudTextCache(FakeMeasure);
        bool boundedFit = true;
        for (int i = 0; i < HudTextCache.MaxEntries * 2; i++)
        {
            string t = "长名称测试" + new string('A', 10 + (i % 20)) + i;
            string r = manyFits.Fit(rs, t, 120f);
            if (r != RefFit(rs, t, 120f)) boundedFit = false;
        }
        check(boundedFit, "HudTextCache fit table is bounded and stays correct past capacity");

    }
}
