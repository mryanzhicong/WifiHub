using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net.NetworkInformation;
using Route=Uplink.Route;

internal static class UplinkTests
{
    public static void Run()
    {
        if(Settings.LoadUplink(null)!=UplinkMode.Regular || Settings.LoadUplink(99)!=UplinkMode.Regular ||
           Settings.LoadUplink(1)!=UplinkMode.Regular || Settings.LoadUplink(0)!=UplinkMode.Auto ||
           Settings.LoadUplink(2)!=UplinkMode.Auto)throw new Exception("Follow TUN preference");
        var virtualType=(NetworkInterfaceType)53;
        if(!Uplink.Allowed(virtualType,"sing-tun Tunnel",UplinkMode.Auto) ||
           !Uplink.Allowed(virtualType,"Wintun Userspace Tunnel",UplinkMode.Auto) ||
           Uplink.Allowed(virtualType,"Other Virtual Adapter",UplinkMode.Auto) ||
           Uplink.Allowed(virtualType,"sing-tun Tunnel",UplinkMode.Regular) ||
           !Uplink.Allowed(NetworkInterfaceType.Ppp,"PPPoE",UplinkMode.Regular) ||
           Uplink.Allowed(NetworkInterfaceType.Wireless80211,"Microsoft Wi-Fi Direct Virtual Adapter",UplinkMode.Auto))
            throw new Exception("Uplink adapter classification");
        var candidates=new Dictionary<uint,bool>{{17,true},{45,false},{18,false}};
        var tun=new Route{Index=17,Metric=0};
        var ppp=new Route{Index=45,Metric=26};
        var lan=new Route{Index=18,Metric=75};
        var both=new[]{tun,lan,ppp};
        if(Uplink.Select(both,candidates,UplinkMode.Auto,tun)!=17 ||
           Uplink.Select(both,candidates,UplinkMode.Regular,tun)!=45 ||
           Uplink.Select(both,candidates,UplinkMode.Auto,ppp)!=45 ||
           Uplink.Select(new[]{ppp},candidates,UplinkMode.Auto,ppp)!=45 ||
           Uplink.Select(new[]{tun},candidates,UplinkMode.Regular,tun)!=0)
            throw new Exception("TUN and PPPoE default routes");
        var low=new Route{Index=17,Mask=128};
        var high=new Route{Index=17,Mask=128,Destination=128};
        var host=new Route{Index=17,Mask=uint.MaxValue,Destination=0x01010101};
        if(Uplink.Select(new[]{ppp,low,high},candidates,UplinkMode.Auto,low)!=17 ||
           Uplink.Select(new[]{ppp,low,high},candidates,UplinkMode.Regular,low)!=45 ||
           Uplink.Select(new[]{ppp,low},candidates,UplinkMode.Auto,low)!=0 ||
           Uplink.Select(new[]{ppp,host},candidates,UplinkMode.Auto,host)!=0 ||
           Uplink.Select(new[]{ppp,host},candidates,UplinkMode.Auto,ppp)!=45)
            throw new Exception("Split defaults and isolated routes");
        CheckReconnect();
        CheckMissingTunRelease();
        CheckOrphanRepair();
        CheckPipe("release",0);
        CheckPipe("other",13);
        CheckPipe(null,13);
        if(!Engine.ShouldRetryNow(UplinkMode.Auto,"ppp","tun") ||
           Engine.ShouldRetryNow(UplinkMode.Auto,"tun","TUN") ||
           Engine.ShouldRetryNow(UplinkMode.Auto,"tun",null) ||
           Engine.ShouldRetryNow(UplinkMode.Regular,"ppp","tun"))
            throw new Exception("Retry only on a new automatic uplink");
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

    static void CheckPipe(string command,int expected)
    {
        var info=new ProcessStartInfo(typeof(UplinkTests).Assembly.Location,"--test-tun-pipe"){
            UseShellExecute=false,CreateNoWindow=true,RedirectStandardInput=true,RedirectStandardOutput=true
        };
        using(var child=Process.Start(info)){
            try{
                if(!Engine.WaitForTunHandle(child))throw new Exception("TUN helper handshake");
                if(command!=null)child.StandardInput.WriteLine(command);
                child.StandardInput.Close();
                if(!child.WaitForExit(5000) || child.ExitCode!=expected)throw new Exception("TUN helper command");
            }finally{
                if(!child.HasExited){child.Kill();child.WaitForExit(2000);}
            }
        }
    }

    static void CheckMissingTunRelease()
    {
        var tun=new Engine.Connection{Id=Guid.NewGuid(),Connected=false,Role=-1};
        var ap=new Engine.Connection{Id=Guid.NewGuid(),Connected=true,Role=-1};
        var other=new Engine.Connection{Id=Guid.NewGuid(),Connected=true,Role=-1};
        var missing=new[]{ap,other};
        var present=new[]{ap,other,tun};
        bool CanRelease(Engine.Connection[] state) =>
            Engine.CanReleaseMissingTun(state,tun.Id,tun.Id,ap.Id,Guid.Empty);

        if(!CanRelease(missing) || !CanRelease(present))
            throw new Exception("Release verified TUN only after disappearance or disconnection");
        if(Engine.CanReleaseMissingTun(missing,Guid.Empty,Guid.Empty,ap.Id,Guid.Empty) ||
           Engine.CanReleaseMissingTun(missing,tun.Id,Guid.Empty,ap.Id,Guid.Empty) ||
           Engine.CanReleaseMissingTun(missing,tun.Id,other.Id,ap.Id,Guid.Empty) ||
           Engine.CanReleaseMissingTun(missing,tun.Id,tun.Id,ap.Id,ap.Id) ||
           Engine.CanReleaseMissingTun(missing,tun.Id,tun.Id,Guid.Empty,Guid.Empty) ||
           Engine.CanReleaseMissingTun(missing,ap.Id,ap.Id,ap.Id,Guid.Empty))
            throw new Exception("Require matching public ownership and cleared private ownership");
        if(CanRelease(new[]{other}))throw new Exception("Missing hotspot");
        ap.Connected=false;
        if(CanRelease(missing))throw new Exception("Disconnected hotspot");
        ap.Connected=true;
        tun.Connected=true;
        if(CanRelease(present))throw new Exception("Reconnected tunnel");
        tun.Connected=false;
        foreach(var entry in present)
        {
            foreach(int role in new[]{0,1})
            {
                entry.Role=role;
                if(CanRelease(present))throw new Exception("Preserve active ICS roles");
            }
            entry.Role=-1;
        }
    }

    static void CheckReconnect()
    {
        var tunnel=new Engine.Connection{Id=Guid.NewGuid(),Connected=true,Role=0};
        var hotspot=new Engine.Connection{Id=Guid.NewGuid(),Connected=true,Role=-1};
        var state=new[]{tunnel,hotspot};
        var other=new Engine.Connection{Id=Guid.NewGuid(),Connected=true,Role=1};
        if(!Engine.WasDetached(tunnel.Id,tunnel.Id,null) ||
           Engine.WasDetached(tunnel.Id,other.Id,null) ||
           Engine.WasDetached(tunnel.Id,tunnel.Id,tunnel) ||
           !Engine.WasDetached(tunnel.Id,tunnel.Id,new Engine.Connection{Id=tunnel.Id,Role=-1}))
            throw new Exception("Remember only a previously verified missing or disconnected TUN");
        if(!Engine.CanResumeTun(state,tunnel.Id,tunnel.Id,hotspot.Id) ||
           Engine.CanResumeTun(state,Guid.Empty,tunnel.Id,hotspot.Id) ||
           Engine.CanResumeTun(state,other.Id,tunnel.Id,hotspot.Id) ||
           Engine.CanResumeTun(state,tunnel.Id,tunnel.Id,other.Id) ||
           Engine.CanResumeTun(new[]{tunnel,hotspot,other},tunnel.Id,tunnel.Id,hotspot.Id))
            throw new Exception("Only resume this session's disconnected TUN");
        hotspot.Role=1;
        if(Engine.CanResumeTun(state,tunnel.Id,tunnel.Id,hotspot.Id))
            throw new Exception("Preserve existing ICS pair");
        hotspot.Role=-1;
        tunnel.Connected=false;
        if(!Engine.KeepDetachedClaim(false,state,tunnel.Id,hotspot.Id) ||
           !Engine.KeepDetachedClaim(false,new[]{hotspot},tunnel.Id,hotspot.Id) ||
           Engine.KeepDetachedClaim(true,state,tunnel.Id,hotspot.Id) ||
           Engine.KeepDetachedClaim(false,new[]{tunnel,hotspot,other},tunnel.Id,hotspot.Id))
            throw new Exception("Do not claim an external pair or a successfully released tunnel");
        if(!Engine.MatchesDetachedTun(state,tunnel.Id,hotspot.Id) ||
           Engine.CanResumeTun(state,tunnel.Id,tunnel.Id,hotspot.Id))
            throw new Exception("Disconnected tunnel");
    }
}
