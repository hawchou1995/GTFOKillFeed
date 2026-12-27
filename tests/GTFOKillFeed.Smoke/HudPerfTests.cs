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
    }
}
