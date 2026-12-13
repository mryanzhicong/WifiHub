using System;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;

internal sealed class PacketSession : IDisposable
{
    const string Dll="PktMonApi.dll";
    IntPtr api,session,stream;
    bool started;
    readonly DataCallback callback;

    [StructLayout(LayoutKind.Sequential)]
    internal struct Descriptor
    {
        public IntPtr Data;
        public uint Size, MetadataOffset, PacketOffset, PacketLength, MissedWrite, MissedRead;
    }
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    internal delegate void DataCallback(IntPtr context, ref Descriptor packet);
    [StructLayout(LayoutKind.Sequential)]
    struct StreamOptions
    {
        public IntPtr Context, Events, Data;
        public ushort Buffers, HeaderLength;
    }

    [DllImport(Dll,ExactSpelling=true),DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern int PacketMonitorInitialize(uint version,IntPtr reserved,out IntPtr api);
    [DllImport(Dll,ExactSpelling=true),DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern void PacketMonitorUninitialize(IntPtr api);
    [DllImport(Dll,ExactSpelling=true),DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern int PacketMonitorCreateLiveSession(IntPtr api,[MarshalAs(UnmanagedType.LPWStr)] string name,out IntPtr session);
    [DllImport(Dll,ExactSpelling=true),DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern int PacketMonitorEnumDataSources(IntPtr api,int kind,byte hidden,UIntPtr capacity,out UIntPtr needed,IntPtr list);
    [DllImport(Dll,ExactSpelling=true),DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern int PacketMonitorAddSingleDataSourceToSession(IntPtr session,IntPtr spec);
    [DllImport(Dll,ExactSpelling=true),DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern int PacketMonitorCreateRealtimeStream(IntPtr api,ref StreamOptions options,out IntPtr stream);
    [DllImport(Dll,ExactSpelling=true),DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern int PacketMonitorAttachOutputToSession(IntPtr session,IntPtr stream);
    [DllImport(Dll,ExactSpelling=true),DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern int PacketMonitorSetSessionActive(IntPtr session,byte active);
    [DllImport(Dll,ExactSpelling=true),DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern void PacketMonitorCloseRealtimeStream(IntPtr stream);
    [DllImport(Dll,ExactSpelling=true),DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern void PacketMonitorCloseSessionHandle(IntPtr session);

    static void Require(int hr)
    {
        if(hr!=0)throw new COMException("PktMon",hr);
    }
    public PacketSession(DataCallback receive){callback=receive;}

    public void Prepare(NetworkInterface nic)
    {
        Require(PacketMonitorInitialize(0x10000,IntPtr.Zero,out api));
        Require(PacketMonitorCreateLiveSession(api,"WifiHub-"+Guid.NewGuid().ToString("N"),out session));
        Bind(nic);
        var options=new StreamOptions {
            Data=Marshal.GetFunctionPointerForDelegate(callback), Buffers=4, HeaderLength=64
        };
        Require(PacketMonitorCreateRealtimeStream(api,ref options,out stream));
        Require(PacketMonitorAttachOutputToSession(session,stream));
    }

    public void Activate()
    {
        Require(PacketMonitorSetSessionActive(session,1));
        started=true;
    }

    static string Wide(IntPtr ptr,int offset,int limit)
    {
        string value=Marshal.PtrToStringUni(IntPtr.Add(ptr,offset),limit);
        int end=value.IndexOf('\0');
        return end<0?value:value.Substring(0,end);
    }

    // x64 PACKETMONITOR_DATA_SOURCE_SPECIFICATION: WCHAR[64], WCHAR[128],
    // three IDs, a presence mask and a union aligned to 8 bytes.
    internal static int Match(IntPtr spec, Guid id, byte[] mac, string alias, string description)
    {
        if(Marshal.ReadInt32(spec)!=1)return 0;
        int present=Marshal.ReadInt32(spec,400);
        if((present&1)!=0){
            Guid guid=Marshal.PtrToStructure<Guid>(IntPtr.Add(spec,408));
            if(guid==id && id!=Guid.Empty)return 3;
            // With both flags set, PktMon can overwrite the first six GUID
            // bytes with the MAC in the shared union. Check both parts.
            if(guid!=Guid.Empty){
                if((present&8)==0)return 0;
                byte[] expected=id.ToByteArray();
                for(int i=6;i<16;i++)if(Marshal.ReadByte(spec,408+i)!=expected[i])return 0;
            }
        }
        if((present&8)!=0){
            if(mac.Length!=6)return 0;
            for(int i=0;i<6;i++)if(Marshal.ReadByte(spec,408+i)!=mac[i])return 0;
            return 2;
        }
        string name=Wide(spec,4,64),desc=Wide(spec,132,128);
        return string.Equals(name,alias,StringComparison.OrdinalIgnoreCase) &&
               string.Equals(desc,description,StringComparison.OrdinalIgnoreCase)?1:0;
    }

    void Bind(NetworkInterface nic)
    {
        UIntPtr needed;
        int hr=PacketMonitorEnumDataSources(api,1,0,UIntPtr.Zero,out needed,IntPtr.Zero);
        if(needed==UIntPtr.Zero)Require(hr);
        ulong capacity=needed.ToUInt64();
        if(capacity<8 || capacity>16777216)throw new InvalidOperationException();
        IntPtr buffer=Marshal.AllocHGlobal((int)capacity);
        try{
            Require(PacketMonitorEnumDataSources(api,1,0,needed,out needed,buffer));
            int count=Marshal.ReadInt32(buffer);
            if(count<1 || count>((int)capacity-8)/8)throw new InvalidOperationException();
            int best=0;
            var id=new Guid(nic.Id);
            var mac=nic.GetPhysicalAddress().GetAddressBytes();
            IntPtr selected=IntPtr.Zero;
            for(int i=0;i<count;i++){
                var spec=Marshal.ReadIntPtr(buffer,8+i*8);
                long offset=spec.ToInt64()-buffer.ToInt64();
                if(offset<8+8*count || offset>(long)capacity-424)continue;
                int rank=Match(spec,id,mac,nic.Name,nic.Description);
                if(rank>best){selected=spec;best=rank;}
                else if(rank==best)selected=IntPtr.Zero;
            }
            // Do not activate without one unambiguous network interface filter.
            if(selected==IntPtr.Zero)throw new InvalidOperationException();
            Require(PacketMonitorAddSingleDataSourceToSession(session,selected));
        }finally{Marshal.FreeHGlobal(buffer);}
    }

    public void Dispose()
    {
        if(started){PacketMonitorSetSessionActive(session,0);started=false;}
        if(stream!=IntPtr.Zero){PacketMonitorCloseRealtimeStream(stream);stream=IntPtr.Zero;}
        if(session!=IntPtr.Zero){PacketMonitorCloseSessionHandle(session);session=IntPtr.Zero;}
        if(api!=IntPtr.Zero){PacketMonitorUninitialize(api);api=IntPtr.Zero;}
        GC.KeepAlive(callback);
    }
}
