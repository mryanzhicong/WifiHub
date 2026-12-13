using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

public sealed partial class Peer
{
    public string Name { get; internal set; }
    public string IP { get; internal set; }
    public string Mac { get; internal set; }
    public string Note { get; internal set; }
    public string State { get; internal set; }
    public string Duration { get; internal set; }
    internal double FirstSeen;
}

public sealed partial class Metrics : IDisposable
{
    public DateTime SampleTime { get; private set; }
    public double DownRate { get; private set; }
    public double UpRate { get; private set; }
    public long Down { get; private set; }
    public long Up { get; private set; }
    public long Total { get; private set; }
    public List<Peer> Devices { get; private set; } = new List<Peer>();
    public string Warning { get { return saveWarning ?? readWarning ?? trafficWarning ?? ""; } }

    private readonly Stopwatch clock = Stopwatch.StartNew();
    private readonly Dictionary<string,string> notes = new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
    private readonly string store;
    private string adapter, saveWarning, readWarning;
    private bool dirty;
    private double lastSave;
    private Task<Reading> pending;
    private Reading previous;

    public Metrics() : this(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                                         "WiFiHotspot", "metrics.dat")) { }

    internal Metrics(string file)
    {
        store = file;
        if (file == null || !File.Exists(file)) return;
        try
        {
            using (var stream = File.OpenRead(file))
            using (var reader = new BinaryReader(stream))
            {
                int version = reader.ReadInt32();
                if (stream.Length > 4 * 1024 * 1024 || (version != 1 && version != 2)) throw new InvalidDataException();
                var total = reader.ReadInt64();
                int count = reader.ReadInt32();
                if (total < 0 || count < 0 || count > 4096) throw new InvalidDataException();
                for (int i = 0; i < count; i++)
                {
                    string mac = reader.ReadString(), note = reader.ReadString();
                    if (mac.Length != 17 || note.Length > 80) throw new InvalidDataException();
                    notes.Add(mac, note);
                }
                if (version == 2)
                {
                    int records = reader.ReadInt32();
                    if (records < 0 || records > HistoryLimit) throw new InvalidDataException();
                    for (int i = 0; i < records; i++)
                    {
                        string mac = reader.ReadString();
                        long bytes = reader.ReadInt64();
                        if (mac.Length != 17 || bytes < 0) throw new InvalidDataException();
                        history.Add(mac, bytes);
                    }
                }
                Total = total;
            }
        }
        catch (Exception)
        {
            notes.Clear();
            history.Clear();
            saveWarning = "无法读取历史流量和备注，当前数据仅保存在内存中";
            store = null; // Preserve an unreadable file.
        }
    }

    public void ResetTotal()
    {
        // Include bytes already queued in the current session, not in the next lifetime.
        ReadTraffic();
        history.Clear();
        foreach (var entry in sessions.Where(pair => !pair.Value.Matched).ToArray())
            sessions.Remove(entry.Key);
        foreach (var peer in Devices)
            peer.LifetimeText = sessions.ContainsKey(peer.Mac) ? "0 B" : "—";
        Devices = new List<Peer>(Devices);
        Total = 0;
        // Do not apply a queued sample that predates the reset.
        previous = null;
        pending = null;
        DownRate = UpRate = 0;
        dirty = true;
        Flush();
    }

    public string SetNote(string mac, string note)
    {
        if (string.IsNullOrEmpty(mac) || mac.Length != 17) return "设备地址无效，无法保存备注";
        note = (note ?? "").Trim();
        if (note.Length > 80) note = note.Substring(0, 80);
        if (note.Length == 0) notes.Remove(mac);
        else if (notes.Count < 4096 || notes.ContainsKey(mac)) notes[mac] = note;
        else return "设备备注已达上限";
        foreach (var peer in Devices.Where(p => string.Equals(p.Mac, mac, StringComparison.OrdinalIgnoreCase)))
        {
            peer.Note = note;
            peer.Name = note.Length == 0 ? "未命名设备" : note;
        }
        dirty = true;
        Flush();
        return saveWarning;
    }

    public void Flush()
    {
        if (!dirty || store == null) return;
        lastSave = clock.Elapsed.TotalSeconds;
        string temp = store + "." + Guid.NewGuid().ToString("N");
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(store));
            using (var writer = new BinaryWriter(new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None)))
            {
                writer.Write(2);
                writer.Write(Total);
                writer.Write(notes.Count);
                foreach (var kv in notes) { writer.Write(kv.Key); writer.Write(kv.Value); }
                writer.Write(history.Count);
                foreach (var kv in history) { writer.Write(kv.Key); writer.Write(kv.Value); }
            }
            if (File.Exists(store)) File.Replace(temp, store, null);
            else File.Move(temp, store);
            dirty = false;
            saveWarning = null;
        }
        catch (Exception)
        {
            saveWarning = "无法保存累计流量和设备备注";
            try { File.Delete(temp); } catch (Exception) { }
        }
    }

    private sealed class Reading
    {
        public double At;
        public DateTime Captured;
        public long Sent, Received;
        public int Index;
        public List<Peer> Peers;
    }

    // Only the UI thread publishes results. Never wait on IP Helper or NIC enumeration.
    public void Sample(string adapterId)
    {
        if (disposed) return;
        SampleTime=default(DateTime);
        if (string.IsNullOrEmpty(adapterId)) adapterId = null;
        if (!string.Equals(adapter, adapterId, StringComparison.OrdinalIgnoreCase))
        {
            if (pending != null && pending.IsCompleted) Apply(pending.Result);
            StopTraffic();
            Flush();
            pending = null;
            previous = null;
            adapter = adapterId;
            DownRate = UpRate = 0;
            Down = Up = 0;
            Devices = new List<Peer>();
            readWarning = null;
            if (adapter != null) StartTraffic(adapter);
        }
        if (adapter == null) return;
        if (pending != null)
        {
            if (!pending.IsCompleted)
            {
                DownRate = UpRate = 0;
                ReadTraffic();
                Devices = new List<Peer>(Devices);
                if (clock.Elapsed.TotalSeconds - lastSave >= 10) Flush();
                return;
            }
            Apply(pending.Result);
        }
        ReadTraffic();
        pending = Task.Run(() => Read(adapterId));
        if (clock.Elapsed.TotalSeconds - lastSave >= 10) Flush();
    }

    private Reading Read(string id)
    {
        try
        {
            var nic = NetworkInterface.GetAllNetworkInterfaces().FirstOrDefault(n =>
                string.Equals(n.Id, id, StringComparison.OrdinalIgnoreCase) && n.OperationalStatus == OperationalStatus.Up);
            if (nic == null) return null;
            var stats = nic.GetIPStatistics();
            var properties = nic.GetIPProperties();
            var item = new Reading
            {
                At = clock.Elapsed.TotalSeconds, Captured=DateTime.Now, Sent = stats.BytesSent, Received = stats.BytesReceived,
                Index = properties.GetIPv4Properties().Index
            };
            item.Peers = ReadNeighbors(item.Index, properties.UnicastAddresses.Select(a => a.Address.ToString()));
            return item;
        }
        catch (Exception) { return null; } // Interface removed during the sample.
    }

    private void Apply(Reading item)
    {
        DownRate = UpRate = 0;
        if (item == null)
        {
            previous = null;
            Devices = new List<Peer>();
            meter?.SetPeers(Devices);
            readWarning = "等待热点网卡就绪";
            return;
        }
        if (previous != null && item.Index == previous.Index && item.At > previous.At)
        {
            SampleTime=item.Captured;
            // Adapter sends to clients when clients download.
            long down = Math.Max(0L, item.Sent - previous.Sent);
            long up = Math.Max(0L, item.Received - previous.Received);
            DownRate = down / (item.At - previous.At);
            UpRate = up / (item.At - previous.At);
            Down += down;
            Up += up;
            Total += down + up;
            dirty |= down + up > 0;
        }
        previous = item;
        readWarning = item.Peers == null ? "无法读取热点设备邻居表" : null;
        var peers = item.Peers ?? new List<Peer>();
        foreach (var p in peers)
        {
            var old = Devices.FirstOrDefault(d => d.Mac == p.Mac);
            p.FirstSeen = old == null ? item.At : old.FirstSeen;
            var age = TimeSpan.FromSeconds(item.At - p.FirstSeen);
            p.Duration = string.Format("{0:00}:{1:00}:{2:00}", (long)age.TotalHours, age.Minutes, age.Seconds);
            string note;
            p.Note = notes.TryGetValue(p.Mac, out note) ? note : "";
            p.Name = string.IsNullOrEmpty(p.Note) ? "未命名设备" : p.Note;
        }
        Devices = peers;
        meter?.SetPeers(peers);
    }

    // MIB_IPNET_TABLE2 and MIB_IPNET_ROW2 on Windows x64, AF_INET only.
    [DllImport("iphlpapi.dll")] private static extern uint GetIpNetTable2(ushort family, out IntPtr table);
    [DllImport("iphlpapi.dll")] private static extern void FreeMibTable(IntPtr table);
    private static List<Peer> ReadNeighbors(int index, IEnumerable<string> localAddresses)
    {
        IntPtr table;
        if (GetIpNetTable2(2, out table) != 0 || table == IntPtr.Zero) return null;
        try { return ParseNeighbors(table, index, localAddresses); }
        finally { FreeMibTable(table); }
    }

    private static List<Peer> ParseNeighbors(IntPtr table, int index, IEnumerable<string> localAddresses)
    {
        var found = new List<Peer>();
        int count = Marshal.ReadInt32(table);
        for (int i = 0; i < count; i++)
        {
            var row = IntPtr.Add(table, 8 + 88 * i);
            if (Marshal.ReadInt16(row) != 2 || Marshal.ReadInt32(row, 28) != index ||
                Marshal.ReadInt32(row, 72) != 6 || (Marshal.ReadByte(row, 80) & 2) != 0) continue;
            int state = Marshal.ReadInt32(row, 76);
            if (state < 2 || state > 6) continue;
            var ip = new byte[4];
            var mac = new byte[6];
            Marshal.Copy(IntPtr.Add(row, 4), ip, 0, 4);
            Marshal.Copy(IntPtr.Add(row, 40), mac, 0, 6);
            if (ip[0] == 0 || ip[0] == 127 || ip[0] >= 224 || (mac[0] & 1) != 0 || mac.All(b => b == 0)) continue;
            string address = new IPAddress(ip).ToString();
            if (localAddresses.Contains(address)) continue;
            string label = state == 5 ? "近期可达" : state == 6 ? "已发现" : state == 4 ? "缓存记录" : "待确认";
            found.Add(new Peer { IP = address, Mac = BitConverter.ToString(mac), State = label });
        }
        return found.OrderBy(p => p.State == "近期可达" ? 0 : p.State == "已发现" ? 1 : 2)
            .ThenBy(p => p.IP).GroupBy(p => p.Mac).Select(g => g.First()).ToList();
    }
}
