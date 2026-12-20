using System;
using System.Net.NetworkInformation;
using Route=Uplink.Route;

internal static class UplinkTests
{
    public static void Run()
    {
        var ethernet=NetworkInterfaceType.Ethernet;
        var wifi=NetworkInterfaceType.Wireless80211;
        var ppp=NetworkInterfaceType.Ppp;
        if(Uplink.Allowed((NetworkInterfaceType)53,"sing-tun Tunnel",false,false) ||
           Uplink.Allowed(ethernet,"Wintun Userspace Tunnel",true,false) ||
           Uplink.Allowed(ethernet,"TAP-Windows Adapter",true,false) ||
           Uplink.Allowed(ethernet,"Unrecognized virtual driver",false,false) ||
           Uplink.Allowed(wifi,"Microsoft Wi-Fi Direct Virtual Adapter",true,false) ||
           Uplink.Allowed(ppp,"VPN",false,false) ||
           !Uplink.Allowed(ppp,"宽带连接",false,true) ||
           !Uplink.Allowed(wifi,"Wireless",true,false) ||
           !Uplink.Allowed(ethernet,"USB Ethernet",true,false))
            throw new Exception("Only verified broadband or physical adapters");
        var candidates=new uint[]{45,18};
        var tun=new Route{Index=17,Metric=0};
        var dial=new Route{Index=45,Metric=26};
        var lan=new Route{Index=18,Metric=75};
        var low=new Route{Index=17,Mask=128};
        var high=new Route{Index=17,Mask=128,Destination=128};
        var host=new Route{Index=18,Mask=uint.MaxValue,Destination=0x01010101};
        if(Uplink.Select(new[]{tun,lan,dial},candidates)!=45 ||
           Uplink.Select(new[]{dial,low,high},candidates)!=45 ||
           Uplink.Select(new[]{tun,lan},candidates)!=18 ||
           Uplink.Select(new[]{tun,host},candidates)!=0 ||
           Uplink.Select(new[]{dial,lan},new uint[0])!=0)
            throw new Exception("Ignore virtual, split and host routes");
        var engine=new Engine(null);
        if(!engine.WaitForStableSource("ppp",null) || engine.WaitForStableSource("ppp","ppp") ||
           !engine.WaitForStableSource("ppp",null) || !engine.WaitForStableSource("ppp","lan") ||
           engine.WaitForStableSource("ppp","lan") || !engine.WaitForStableSource("lan",null) ||
           engine.WaitForStableSource("lan",null) || engine.WaitForStableSource(null,"ppp"))
            throw new Exception("Transient route changes must not release sharing");
        CheckOrphanRepair();
    }

    static void CheckOrphanRepair()
    {
        var tun=new Engine.Connection{Id=Guid.NewGuid(),Connected=true,Role=0};
        var ap=new Engine.Connection{Id=Guid.NewGuid(),Connected=true,Role=-1};
        var other=new Engine.Connection{Id=Guid.NewGuid(),Connected=true,Role=1};
        var state=new[]{tun,ap};
        var empty=Guid.Empty;
        Func<Guid,bool> known=id=>id==tun.Id;
        if(Engine.OrphanCandidate(state,ap.Id,empty,empty,known)!=tun ||
           Engine.OrphanCandidate(state,ap.Id,empty,empty,id=>false)!=null ||
           Engine.OrphanCandidate(state,other.Id,empty,empty,known)!=null ||
           Engine.OrphanCandidate(state,ap.Id,tun.Id,empty,known)!=null ||
           Engine.OrphanCandidate(state,ap.Id,empty,ap.Id,known)!=null ||
           Engine.OrphanCandidate(new[]{tun,ap,other},ap.Id,empty,empty,known)!=null)
            throw new Exception("Manual repair scope");
        tun.Connected=false;
        if(Engine.OrphanCandidate(state,ap.Id,empty,empty,known)!=null)throw new Exception("Inactive tunnel");
        tun.Connected=true;
        ap.Role=1;
        if(Engine.OrphanCandidate(state,ap.Id,empty,empty,known)!=null)throw new Exception("Existing ICS pair");
        tun.Role=-1;
        if(Engine.OrphanCandidate(state,ap.Id,empty,empty,id=>false)!=ap ||
           Engine.OrphanCandidate(state,other.Id,empty,empty,known)!=null ||
           Engine.OrphanCandidate(state,ap.Id,empty,ap.Id,known)!=null ||
           Engine.OrphanCandidate(new[]{tun,ap,other},ap.Id,empty,empty,known)!=null)
            throw new Exception("Only the current unpaired hotspot may be repaired");
        ap.Connected=false;
        if(Engine.OrphanCandidate(state,ap.Id,empty,empty,known)!=null)
            throw new Exception("Disconnected hotspot repair");
    }
}
