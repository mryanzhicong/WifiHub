using System;
using System.Collections.Generic;
using System.Linq;

public sealed partial class Peer
{
    public string DownloadText { get; internal set; } = "—";
    public string UploadText { get; internal set; } = "—";
    public string UsageText { get; internal set; } = "—";
    public string LifetimeText { get; internal set; } = "—";
    internal string MeterStatus;
    public string TrafficHint
    {
        get {
            return IP + "    " + Mac + "\n下载 " + DownloadText + "    上传 " + UploadText
                + "\n本次用量 " + UsageText + "    历史累计 " + LifetimeText
                + "\n观察时长 " + Duration + "    " + State
                + "\n" + (MeterStatus ?? "等待设备流量") + "\n累计按 MAC 地址保存，随机地址变化会单独计量。";
        }
    }
}

public sealed partial class Metrics
{
    const int HistoryLimit = 4096;
    readonly Dictionary<string,long> history = new Dictionary<string,long>(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string,Usage> sessions = new Dictionary<string,Usage>(StringComparer.OrdinalIgnoreCase);
    HotspotMeter meter;
    double lastDrain;
    string trafficWarning;
    bool disposed;

    sealed class Usage
    {
        public long Down, Up, Session;
        public bool Matched;
        public double First;
    }

    static string FormatBytes(double value)
    {
        string units = " KMGTPE";
        int i = 0;
        while (value >= 1000 && i < units.Length - 1) { value /= 1000; i++; }
        return value.ToString(i == 0 ? "0" : "0.##") + (i == 0 ? " B" : " " + units[i] + "B");
    }

    void StartTraffic(string id)
    {
        lastDrain = clock.Elapsed.TotalSeconds;
        try
        {
            meter = new HotspotMeter();
            meter.Select(id);
        }
        catch (Exception)
        {
            StopTraffic();
            trafficWarning = "设备流量统计不可用，热点总流量仍独立统计";
        }
    }

    void StopTraffic()
    {
        if (meter != null)
        {
            try { meter.Select(null); ReadTraffic(); }
            catch (Exception) { /* Do not prevent shutdown if the adapter has vanished. */ }
            finally
            {
                try { meter.Dispose(); } catch (Exception) { }
                meter = null;
            }
        }
        sessions.Clear();
        trafficWarning = null;
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        StopTraffic();
        Flush();
    }

    void ReadTraffic()
    {
        double now = clock.Elapsed.TotalSeconds;
        double seconds = now - lastDrain;
        lastDrain = now;
        if (meter != null)
        {
            meter.Drain((mac,down,up) => {
                if (string.IsNullOrEmpty(mac) || mac.Length != 17 || down < 0 || up < 0 || (down == 0 && up == 0)) return;
                Usage usage;
                if (!sessions.TryGetValue(mac, out usage))
                {
                    if (sessions.Count >= 512) return;
                    sessions[mac] = usage = new Usage { First = now };
                }
                usage.Down += down;
                usage.Up += up;
            });
            trafficWarning = meter.Warning;
        }

        // The neighbor snapshot trails the stream. Buffer a few early frames
        // briefly, but persist only addresses matched on this hotspot.
        var present = new HashSet<string>(Devices.Select(p => p.Mac),StringComparer.OrdinalIgnoreCase);
        foreach (var pair in sessions.ToArray())
        {
            string mac = pair.Key;
            var usage = pair.Value;
            bool visible = present.Contains(mac);
            if (!visible && !usage.Matched)
            {
                if (now - usage.First > 8) sessions.Remove(mac);
                continue;
            }
            long bytes = usage.Down + usage.Up;
            if (bytes > 0)
            {
                usage.Session += bytes;
                long saved;
                if (history.TryGetValue(mac, out saved) || history.Count < HistoryLimit)
                {
                    history[mac] = bytes > long.MaxValue - saved ? long.MaxValue : saved + bytes;
                    dirty = true;
                }
                else trafficWarning = "设备累计记录已达上限，新增设备仅显示本次用量";
            }
            if (!visible)
            {
                // A failed neighbor read is not evidence of a disconnect.
                usage.Down = usage.Up = 0;
                if (readWarning == null) sessions.Remove(mac);
            }
        }

        foreach (var peer in Devices)
        {
            long total;
            Usage usage;
            bool measured = sessions.TryGetValue(peer.Mac, out usage);
            bool live = meter != null && meter.Available;
            peer.LifetimeText = history.TryGetValue(peer.Mac, out total) ? FormatBytes(total) :
                measured && history.Count < HistoryLimit ? "0 B" : "—";
            peer.UsageText = measured ? FormatBytes(usage.Session) : "—";
            peer.DownloadText = peer.UploadText = "—";
            if (measured)
            {
                // The first interval may include earlier buffered packets.
                if (live && seconds > 0 && (usage.Matched || usage.First == now))
                {
                    peer.DownloadText = FormatBytes(usage.Down / seconds) + "/s";
                    peer.UploadText = FormatBytes(usage.Up / seconds) + "/s";
                }
                usage.Matched = true;
                usage.Down = usage.Up = 0;
            }
            peer.MeterStatus = !string.IsNullOrWhiteSpace(trafficWarning) ? trafficWarning :
                !live ? "设备流量统计暂不可用" : !measured ? "等待设备流量" : "按热点侧收发数据估算";
        }
    }
}
