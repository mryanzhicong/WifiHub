using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

// One instance per hotspot lifetime. Only address keys and byte counters leave the callback.
internal sealed class HotspotMeter : IDisposable
{
    sealed class Counter { public long Down,Up; }
    readonly object gate=new object();
    readonly object lifecycle=new object();
    readonly Dictionary<long,Counter> totals=new Dictionary<long,Counter>();
    readonly Dictionary<int,long> ipMap=new Dictionary<int,long>();
    readonly long[] groups=new long[2048];
    readonly int[] signatures=new int[2048];
    volatile bool stopped,active,loss;
    volatile string warning;
    Task startup;
    PacketSession current;
    long local;

    public bool Available { get {return active && !stopped;} }
    public string Warning { get {return warning ?? (loss?"设备统计有漏计，数据仅供参考":null);} }

    public void Select(string id)
    {
        if(id==null){Dispose();return;}
        if(startup!=null || stopped)throw new InvalidOperationException();
        startup=Task.Run(()=>Open(id));
    }

    void Open(string id)
    {
        for(int attempt=0;attempt<3 && !stopped;attempt++){
            var session=new PacketSession(Receive);
            try{
                var nic=NetworkInterface.GetAllNetworkInterfaces().Single(n=>
                    n.OperationalStatus==OperationalStatus.Up &&
                    n.NetworkInterfaceType==NetworkInterfaceType.Wireless80211 &&
                    string.Equals(n.Id,id,StringComparison.OrdinalIgnoreCase) &&
                    n.Description.IndexOf("Wi-Fi Direct",StringComparison.OrdinalIgnoreCase)>=0);
                var bytes=nic.GetPhysicalAddress().GetAddressBytes();
                if(bytes.Length!=6)throw new InvalidOperationException();
                local=0;
                foreach(byte b in bytes)local=(local<<8)|b;
                if(stopped)return;
                session.Prepare(nic);
                lock(lifecycle){
                    if(stopped)return;
                    session.Activate();
                    current=session;
                    session=null;
                    active=true;
                }
                return;
            }catch(Exception ex){
                if(ex is DllNotFoundException || ex is EntryPointNotFoundException){
                    warning="系统不支持设备流量统计";return;
                }
                if(attempt==2){
                    warning=ex is InvalidOperationException?"无法定位热点统计接口":"设备统计不可用 0x"+ex.HResult.ToString("X8");
                    return;
                }
            }finally{if(session!=null)session.Dispose();}
            Thread.Sleep(900);
        }
    }

    public void Dispose()
    {
        PacketSession session;
        lock(lifecycle){stopped=true;session=current;current=null;}
        if(session!=null)session.Dispose();
    }

    public void SetPeers(IEnumerable<Peer> peers)
    {
        lock(gate){
            ipMap.Clear();
            foreach(var peer in peers){
                IPAddress ip;long mac;
                if(IPAddress.TryParse(peer.IP,out ip) && ip.AddressFamily==System.Net.Sockets.AddressFamily.InterNetwork &&
                    long.TryParse(peer.Mac.Replace("-",""),System.Globalization.NumberStyles.HexNumber,null,out mac))
                    ipMap[BitConverter.ToInt32(ip.GetAddressBytes(),0)]=mac;
            }
        }
    }

    public void Drain(Action<string,long,long> add)
    {
        KeyValuePair<long,Counter>[] snapshot;
        lock(gate){snapshot=totals.ToArray();totals.Clear();}
        foreach(var item in snapshot){
            var address=new byte[6];
            for(int i=0;i<6;i++)address[i]=(byte)(item.Key>>(40-i*8));
            add(BitConverter.ToString(address),item.Value.Down,item.Value.Up);
        }
    }

    static int Word(IntPtr p,int offset)
    {
        return Marshal.ReadByte(p,offset)*256+Marshal.ReadByte(p,offset+1);
    }
    static long Mac(IntPtr p,int offset)
    {
        long value=0;
        for(int i=0;i<6;i++)value=(value<<8)|Marshal.ReadByte(p,offset+i);
        return value;
    }

    void Receive(IntPtr context,ref PacketSession.Descriptor frame)
    {
        try{
            if(stopped || frame.Data==IntPtr.Zero)return;
            if(frame.MissedRead!=0 || frame.MissedWrite!=0)loss=true;
            if(frame.Size>int.MaxValue || frame.Size<28 || frame.MetadataOffset>frame.Size-28 ||
               frame.PacketOffset>=frame.Size)return;
            var meta=IntPtr.Add(frame.Data,(int)frame.MetadataOffset);
            if(Marshal.ReadInt32(meta,24)!=0)return; // drop indication
            int dir=Marshal.ReadInt16(meta,12),kind=Marshal.ReadInt16(meta,14);
            if(dir<1 || dir>6)return;
            bool down=(dir&1)==0; // host transmit = device download
            var packet=IntPtr.Add(frame.Data,(int)frame.PacketOffset);
            int length=(int)Math.Min(frame.PacketLength,frame.Size-frame.PacketOffset);
            int offset=0,etherType=0;
            long peer=0;
            if(kind==1){
                if(length<14)return;
                peer=Mac(packet,down?0:6);
                etherType=Word(packet,12);
                offset=14;
                while((etherType==0x8100 || etherType==0x88A8) && length>=offset+4){
                    etherType=Word(packet,offset+2);offset+=4;
                }
            }else if(kind==2){
                // Plain 802.11 data, including QoS, followed by LLC/SNAP.
                if(length<32 || (Marshal.ReadByte(packet)&12)!=8)return;
                int flags=Marshal.ReadByte(packet,1);
                if((flags&0x40)!=0 || (flags&3)==3){loss=true;return;}
                peer=Mac(packet,down?4:10);
                int llc=(Marshal.ReadByte(packet)&128)==0?24:26;
                if(length<llc+8 || Word(packet,llc)!=0xAAAA)return;
                etherType=Word(packet,llc+6);offset=llc+8;
            }else if(kind!=3)return;
            if(kind!=3 && etherType!=0x0800 && etherType!=0x86DD)return;
            if(length<offset+20)return;
            int version=Marshal.ReadByte(packet,offset)>>4;
            int size;
            if(version==4){
                size=Word(packet,offset+2);
                if(size<20)return;
            }else if(version==6 && length>=offset+40){
                size=40+Word(packet,offset+4);
            }else return;

            long group=Marshal.ReadInt64(meta,0);
            int count=(ushort)Marshal.ReadInt16(meta,8);
            int signature=(count<<1)|(down?1:0);
            int slot=(int)(group^(group>>32)^signature)&(groups.Length-1);
            lock(gate){
                if(stopped)return;
                if(kind==3 && version!=4){loss=true;return;}
                if(kind==3 && !ipMap.TryGetValue(Marshal.ReadInt32(packet,down?16:12),out peer))return;
                if(peer==local || peer==0 || (peer&0x010000000000L)!=0)return;
                // Multiple observations of one NDIS buffer must not inflate usage.
                if(group!=0 && groups[slot]==group && signatures[slot]==signature)return;
                groups[slot]=group;signatures[slot]=signature;
                Counter item;
                if(!totals.TryGetValue(peer,out item)){
                    if(totals.Count>=512){loss=true;return;}
                    totals[peer]=item=new Counter();
                }
                if(down)item.Down+=size;else item.Up+=size;
            }
        }catch(Exception){loss=true;} // never propagate exceptions through a native callback
    }
}
