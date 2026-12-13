using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

public sealed partial class Metrics
{
    public static void SelfTest()
    {
        CheckPacketSource();
        var m = new Metrics(null);
        m.Apply(new Reading { At = 1, Sent = 1000, Received = 500 });
        m.Apply(new Reading { At = 3, Sent = 3000, Received = 600 });
        if (m.DownRate != 1000 || m.UpRate != 50 || m.Total != 2100) throw new Exception("Rate calculation");
        m.Apply(new Reading { At = 4, Sent = 4, Received = 3 });
        if (m.Total != 2100 || m.DownRate != 0 || m.UpRate != 0) throw new Exception("Counter reset");
        m.Apply(new Reading { At = 5, Index = 1, Sent = 999999, Received = 555555 });
        if (m.Total != 2100) throw new Exception("Interface reset");
        m.ResetTotal();
        if (m.Total != 0 || m.Down != 2000 || m.Up != 100) throw new Exception("Total reset");
        const string mac = "02-01-02-03-04-05";
        m.SetNote(mac, "手机");
        m.Apply(new Reading { At = 6, Peers = new List<Peer> { new Peer { Mac = mac } } });
        m.Apply(new Reading { At = 70, Peers = new List<Peer> { new Peer { Mac = mac } } });
        if (m.Devices[0].Note != "手机" || m.Devices[0].Duration != "00:01:04") throw new Exception("Peer tracking");
        m.Apply(null);
        if (m.Devices.Count != 0) throw new Exception("Device removal");
        var table = GCHandle.Alloc(new byte[8 + 88 * 6], GCHandleType.Pinned);
        try
        {
            var baseAddress = table.AddrOfPinnedObject();
            Marshal.WriteInt32(baseAddress, 6);
            for (int i = 0; i < 6; i++)
            {
                var row = IntPtr.Add(baseAddress, 8 + 88 * i);
                Marshal.WriteInt16(row, 2);
                Marshal.Copy(new byte[] {192, 168, 137, (byte)(i+1)}, 0, IntPtr.Add(row, 4), 4);
                Marshal.WriteInt32(row, 28, i == 1 ? 9 : 8);
                Marshal.Copy(new byte[] {2, 1, 2, 3, 4, (byte)(i == 4 ? 5 : i)}, 0, IntPtr.Add(row, 40), 6);
                Marshal.WriteInt32(row, 72, 6);
                Marshal.WriteInt32(row, 76, i == 2 ? 0 : i == 4 ? 4 : 6);
                if (i == 3) Marshal.WriteByte(row, 80, 2);
            }
            var filtered = ParseNeighbors(baseAddress, 8, new[] { "192.168.137.1" });
            if (filtered.Count != 1 || filtered[0].Mac != mac || filtered[0].IP != "192.168.137.6" ||
                filtered[0].State != "已发现") throw new Exception("Neighbor filtering");
        }
        finally { table.Free(); }
    }

    static void CheckPacketSource()
    {
        var id = new Guid("12345678-1234-4567-89ab-0123456789ab");
        var mac = new byte[] { 2, 3, 4, 5, 6, 7 };
        var data = GCHandle.Alloc(new byte[424], GCHandleType.Pinned);
        try
        {
            var spec = data.AddrOfPinnedObject();
            Func<int> match = () => PacketSession.Match(spec, id, mac, "Local", "Wi-Fi Direct");
            Marshal.WriteInt32(spec, 1);
            Marshal.WriteInt32(spec, 400, 1);
            Marshal.Copy(id.ToByteArray(), 0, IntPtr.Add(spec, 408), 16);
            if (match() != 3) throw new Exception("Interface GUID");
            Marshal.WriteInt32(spec, 400, 9);
            Marshal.Copy(mac, 0, IntPtr.Add(spec, 408), 6);
            if (match() != 2) throw new Exception("Overlapping GUID and MAC");
            Marshal.WriteByte(spec, 423, 0);
            if (match() != 0) throw new Exception("Different interface with same MAC");
            Marshal.WriteInt32(spec, 400, 8);
            if (match() != 2) throw new Exception("MAC only");
            Marshal.WriteByte(spec, 408, 4);
            if (match() != 0) throw new Exception("Different MAC");
        }
        finally { data.Free(); }
    }
}
