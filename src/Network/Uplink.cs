using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;

internal static class Uplink
{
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

    // MIB_IF_ROW2 on Windows x64. Only the index, identity and flags are needed.
    [StructLayout(LayoutKind.Explicit, Size=1352)]
    struct InterfaceRow
    {
        [FieldOffset(8)] public uint Index;
        [FieldOffset(12)] public Guid Id;
        [FieldOffset(1152)] public byte Flags;
    }

    [DllImport("iphlpapi.dll", ExactSpelling=true)]
    static extern uint GetIfEntry2(ref InterfaceRow row);

    // RASCONNW through szDeviceName (Windows supports earlier structure sizes).
    [StructLayout(LayoutKind.Sequential, Pack=4, CharSet=CharSet.Unicode)]
    struct DialConnection
    {
        public int Size;
        public IntPtr Handle;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst=257)] public string Name;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst=17)] public string DeviceType;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst=129)] public string DeviceName;
    }

    [DllImport("rasapi32.dll", ExactSpelling=true)]
    static extern uint RasEnumConnectionsW([In, Out] DialConnection[] rows, ref int bytes, out int count);

    static bool IsBroadband(string name)
    {
        int size=Marshal.SizeOf(typeof(DialConnection));
        var rows=new DialConnection[1];
        for(int i=0;i<3;i++){
            rows[0].Size=size;
            int bytes=rows.Length*size;
            uint result=RasEnumConnectionsW(rows,ref bytes,out int count);
            if(result==603 && bytes>rows.Length*size && bytes<=1024*size){
                rows=new DialConnection[(bytes+size-1)/size];
                continue;
            }
            return result==0 && rows.Take(count).Any(r=>
                string.Equals(r.DeviceType,"PPPoE",StringComparison.OrdinalIgnoreCase) &&
                string.Equals(r.Name,name,StringComparison.OrdinalIgnoreCase));
        }
        return false;
    }

    internal static bool Allowed(NetworkInterfaceType type,string description,bool hardware,bool broadband)
    {
        if(type==NetworkInterfaceType.Ppp)return broadband;
        if(!hardware || IsTun(type,description) ||
           description.IndexOf("Wi-Fi Direct",StringComparison.OrdinalIgnoreCase)>=0)return false;
        return type==NetworkInterfaceType.Ethernet || type==NetworkInterfaceType.Wireless80211 ||
            type==NetworkInterfaceType.GigabitEthernet;
    }

    internal static uint Select(Route[] routes,ICollection<uint> candidates)
    {
        return routes.Where(r=>r.Mask==0 && r.Destination==0 && candidates.Contains(r.Index))
            .OrderBy(r=>r.Metric).ThenBy(r=>r.Index).Select(r=>r.Index).FirstOrDefault();
    }

    internal static NetworkInterface Resolve()
    {
        var routes=ReadRoutes();
        var interfaces=new Dictionary<uint,NetworkInterface>();
        foreach(var n in NetworkInterface.GetAllNetworkInterfaces()){
            if(n.OperationalStatus!=OperationalStatus.Up || !n.Supports(NetworkInterfaceComponent.IPv4))continue;
            try{
                var p=n.GetIPProperties();
                if(!p.UnicastAddresses.Any(a=>a.Address.AddressFamily==AddressFamily.InterNetwork))continue;
                uint index=(uint)p.GetIPv4Properties().Index;
                if(index==0 || !routes.Any(r=>r.Index==index && r.Mask==0 && r.Destination==0))continue;
                var row=new InterfaceRow{Index=index};
                bool ppp=n.NetworkInterfaceType==NetworkInterfaceType.Ppp;
                bool hardware=!ppp && GetIfEntry2(ref row)==0 && (row.Flags & 1)!=0 &&
                    Guid.TryParse(n.Id,out Guid id) && row.Id==id;
                if(Allowed(n.NetworkInterfaceType,n.Description,hardware,ppp && IsBroadband(n.Name)))
                    interfaces[index]=n;
            }catch(NetworkInformationException){}
        }
        uint selected=Select(routes,interfaces.Keys);
        return selected==0?null:interfaces[selected];
    }
}
