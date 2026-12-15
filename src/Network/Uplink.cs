using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;

internal enum UplinkMode { Auto, Regular }

internal static class Uplink
{
    [DllImport("iphlpapi.dll", ExactSpelling=true)]
    static extern uint GetBestRoute(uint destination, uint source, [Out] uint[] row);

    [DllImport("iphlpapi.dll", ExactSpelling=true)]
    static extern uint GetIpForwardTable([Out] byte[] table, ref uint size, int sort);

    internal struct Route
    {
        public uint Index, Destination, Mask, Metric;
    }

    // MIB_IPFORWARDTABLE starts with a DWORD count followed by 14-DWORD rows.
    // Addresses are in network order. Metric1 includes the interface metric.
    static Route[] ReadRoutes()
    {
        uint size=0;
        byte[] buffer=null;
        for(int attempt=0;attempt<4;attempt++){
            uint error=GetIpForwardTable(buffer,ref size,0);
            if(error==122 && size>=4 && size<=16*1024*1024){
                buffer=new byte[size];
                continue;
            }
            if(error!=0)throw new NetworkInformationException((int)error);
            if(buffer==null || buffer.Length<4)break;
            int count=BitConverter.ToInt32(buffer,0);
            if(count<0 || count>(buffer.Length-4)/56)break;
            var routes=new List<Route>();
            for(int i=0;i<count;i++){
                int offset=4+56*i;
                if(BitConverter.ToUInt32(buffer,offset+20)==2)continue; // MIB_IPROUTE_TYPE_INVALID
                routes.Add(new Route{
                    Destination=BitConverter.ToUInt32(buffer,offset),
                    Mask=BitConverter.ToUInt32(buffer,offset+4),
                    Index=BitConverter.ToUInt32(buffer,offset+16),
                    Metric=BitConverter.ToUInt32(buffer,offset+36)
                });
            }
            return routes.ToArray();
        }
        throw new InvalidOperationException("无法读取 IPv4 路由表");
    }

    internal static bool IsTun(NetworkInterfaceType type,string description)
    {
        // IF_TYPE_PROP_VIRTUAL (53) alone does not identify a TUN driver.
        if((int)type!=53 && type!=NetworkInterfaceType.Tunnel && type!=NetworkInterfaceType.Ethernet)return false;
        return description.IndexOf("Wintun",StringComparison.OrdinalIgnoreCase)>=0 ||
            description.IndexOf("sing-tun",StringComparison.OrdinalIgnoreCase)>=0 ||
            description.IndexOf("WireGuard Tunnel",StringComparison.OrdinalIgnoreCase)>=0 ||
            description.IndexOf("TAP-Windows",StringComparison.OrdinalIgnoreCase)>=0;
    }

    internal static bool Allowed(NetworkInterfaceType type,string description,UplinkMode mode)
    {
        if(description.IndexOf("Wi-Fi Direct",StringComparison.OrdinalIgnoreCase)>=0 ||
           type==NetworkInterfaceType.Loopback)return false;
        if(IsTun(type,description))return mode!=UplinkMode.Regular;
        return type==NetworkInterfaceType.Ppp || type==NetworkInterfaceType.Ethernet ||
            type==NetworkInterfaceType.Wireless80211 || type==NetworkInterfaceType.GigabitEthernet;
    }

    // Only a default or a matched pair of split defaults identifies an Internet uplink.
    // A host route or an isolated corporate subnet cannot nominate a shared interface.
    internal static uint Select(Route[] routes,Dictionary<uint,bool> candidates,UplinkMode mode,Route best)
    {
        var usable=routes.Where(r=>candidates.ContainsKey(r.Index) &&
            (mode==UplinkMode.Auto || !candidates[r.Index])).ToArray();
        var defaults=usable.Where(r=>r.Mask==0 && r.Destination==0).OrderBy(r=>r.Metric).ToArray();
        var splits=usable.Where(r=>r.Mask==128 && r.Destination==0 && candidates[r.Index] &&
            usable.Any(other=>other.Index==r.Index && other.Mask==128 && other.Destination==128))
            .OrderBy(r=>r.Metric).ToArray();
        if(mode==UplinkMode.Auto){
            if(best.Mask==0 && best.Destination==0 && defaults.Any(r=>r.Index==best.Index))return best.Index;
            if(best.Mask==128 && best.Destination==0 && splits.Any(r=>r.Index==best.Index))return best.Index;
            return 0;
        }
        return defaults.Length==0?0:defaults[0].Index;
    }

    internal static NetworkInterface Resolve(UplinkMode mode)
    {
        var routes=ReadRoutes();
        var row=new uint[14];
        // Local lookups only. A DNS host override must not mask the system default.
        if(mode==UplinkMode.Auto){
            bool found=false;
            foreach(uint destination in new uint[]{0x01010101,0x08080808,0x09090909,0x04030240}){
                if(GetBestRoute(destination,0,row)!=0 || (row[1]!=0 && row[1]!=128))continue;
                found=true;
                break;
            }
            if(!found)return null;
        }
        var interfaces=new Dictionary<uint,NetworkInterface>();
        var candidates=new Dictionary<uint,bool>();
        foreach(var n in NetworkInterface.GetAllNetworkInterfaces()){
            if(n.OperationalStatus!=OperationalStatus.Up || !n.Supports(NetworkInterfaceComponent.IPv4) ||
               !Allowed(n.NetworkInterfaceType,n.Description,mode))continue;
            try{
                var p=n.GetIPProperties();
                if(!p.UnicastAddresses.Any(a=>a.Address.AddressFamily==AddressFamily.InterNetwork))continue;
                uint index=(uint)p.GetIPv4Properties().Index;
                if(index==0)continue;
                interfaces[index]=n;
                candidates[index]=IsTun(n.NetworkInterfaceType,n.Description);
            }catch(NetworkInformationException){}
        }
        uint selected=Select(routes,candidates,mode,new Route{Index=row[4],Destination=row[0],Mask=row[1]});
        return selected==0?null:interfaces[selected];
    }
}
