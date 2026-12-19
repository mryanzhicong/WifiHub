using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net.NetworkInformation;
using System.Reflection;
using Microsoft.Win32;

internal sealed partial class Engine
{
    // A role from before this process started has no proof of ownership. Offer
    // explicit repair only for a lone TUN uplink or our own unpaired hotspot.
    internal static Connection OrphanCandidate(Connection[] state, Guid target, Guid ownedPublic,
                                               Guid ownedPrivate, Func<Guid,bool> isActiveTun)
    {
        if (ownedPublic != Guid.Empty || ownedPrivate != Guid.Empty) return null;
        var active = state.Where(c => c.Role >= 0).ToArray();
        if (active.Length != 1 || !active[0].Connected || target == Guid.Empty) return null;
        if (active[0].Role == 1) return active[0].Id == target ? active[0] : null;
        if (active[0].Role != 0) return null;
        var id = active[0].Id;
        if (id == Guid.Empty || id == target ||
            !state.Any(c => c.Id == target && c.Role == -1 && c.Connected)) return null;
        return isActiveTun(id) ? active[0] : null;
    }

    private static Connection FindOrphan(List<Connection> state, Guid target)
    {
        var hotspots = Hotspots();
        if (hotspots.Length != 1 || new Guid(hotspots[0].Id) != target) return null;
        return OrphanCandidate(state.ToArray(),target,Owned(0),Owned(1),id =>
            NetworkInterface.GetAllNetworkInterfaces().Any(n => n.OperationalStatus == OperationalStatus.Up &&
                Guid.TryParse(n.Id,out Guid nic) && nic == id && Uplink.IsTun(n.NetworkInterfaceType,n.Description)));
    }

    internal void RepairSharing(Guid confirmed)
    {
        if (!Running || publisher.Status != Windows.Devices.WiFiDirect.WiFiDirectAdvertisementPublisherStatus.Started ||
            RepairCandidate?.Id != confirmed || FindOrphan(ReadState(),new Guid(AdapterId))?.Id != confirmed)
            throw new InvalidOperationException("共享状态已变化，未执行清理");
        RepairCandidate = null;
        Change(confirmed,confirmed == new Guid(AdapterId) ? 1 : 0,false,new Guid(AdapterId));
        log("已按确认取消未配对的共享，正在重新共享网络");
        retryAt = verifyAt = DateTime.MinValue;
        Refresh();
    }

    // HNetCfg stops enumerating the TUN as soon as the proxy removes it.
    // Keep the original COM object in an isolated helper while this pair is active.
    private Process tunHandle;
    private Guid handleId;

    private void KeepTunHandle(Guid id, Guid target)
    {
        if (tunHandle != null && handleId == id && !tunHandle.HasExited) return;
        FinishTunHandle(false);
        string token = Guid.NewGuid().ToString("N");
        try
        {
            using (var key = Registry.LocalMachine.CreateSubKey(Ledger))
            {
                key.SetValue("Request", token + " hold 0 " + id.ToString("D") + " " + target.ToString("D"));
                try
                {
                    var info = new ProcessStartInfo(Process.GetCurrentProcess().MainModule.FileName, "--ics " + token)
                    {
                        UseShellExecute = false, CreateNoWindow = true,
                        RedirectStandardInput = true, RedirectStandardOutput = true
                    };
                    tunHandle = Process.Start(info);
                    handleId = id;
                    if (!WaitForTunHandle(tunHandle))
                        throw new InvalidOperationException("共享接口未就绪");
                }
                finally { key.DeleteValue("Request", false); }
            }
        }
        catch (Exception e)
        {
            FinishTunHandle(false);
            log("无法保留 TUN 共享接口，关闭代理前请先取消跟随 TUN。" + Explain(e));
        }
    }

    internal static bool WaitForTunHandle(Process child)
    {
        var ready = child.StandardOutput.ReadLineAsync();
        return ready.Wait(4500) && ready.Result == "ready";
    }

    internal static bool ReleaseRequested()
    {
        Console.WriteLine("ready");
        Console.Out.Flush();
        return Console.ReadLine() == "release";
    }

    private bool FinishTunHandle(bool release)
    {
        var child = tunHandle;
        tunHandle = null;
        if (child == null) return false;
        using (child)
        {
            try
            {
                if (!child.HasExited)
                {
                    if (release && handleId != Guid.Empty && handleId == verifiedTun) child.StandardInput.WriteLine("release");
                    child.StandardInput.Close();
                    if (!child.WaitForExit(release ? 6000 : 1000))
                    {
                        child.Kill();
                        child.WaitForExit(1000);
                        if (release) log("离线 TUN 共享清理超时，将核对宽带共享");
                        return false;
                    }
                }
                if (release) log(child.ExitCode == 0 ? "已请求撤销离线 TUN 共享" :
                    "离线 TUN 共享清理未确认，代码 0x" + child.ExitCode.ToString("X8"));
                return release && child.ExitCode == 0;
            }
            catch (Exception e) { log("释放 TUN 接口失败：" + Explain(e)); return false; }
        }
    }

    internal static bool CanReleaseMissingTun(IEnumerable<Connection> state, Guid expected, Guid owned,
                                             Guid hotspot, Guid ownedPrivate)
    {
        return expected != Guid.Empty && expected == owned && hotspot != Guid.Empty && hotspot != expected &&
            ownedPrivate == Guid.Empty && state.All(c => c.Role == -1 && (c.Id != expected || !c.Connected)) &&
            state.Any(c => c.Id == hotspot && c.Connected);
    }

    private static int HoldTun(string[] request)
    {
        if (request[2] != "0" || !Guid.TryParse(request[3], out Guid id) ||
            !Guid.TryParse(request[4], out Guid target) || id == Guid.Empty || target == Guid.Empty ||
            id == target || Owned(0) != id || Owned(1) != target) return 10;
        var source = NetworkInterface.GetAllNetworkInterfaces().SingleOrDefault(n =>
            Guid.TryParse(n.Id, out Guid nic) && nic == id && n.OperationalStatus == OperationalStatus.Up &&
            Uplink.IsTun(n.NetworkInterfaceType, n.Description));
        if (source == null || !Hotspots().Any(n => new Guid(n.Id) == target)) return 11;
        var state = ReadState();
        var original = state.SingleOrDefault(c => c.Id == id && c.Role == 0 && c.Connected);
        if (original == null || !state.Any(c => c.Id == target && c.Role == 1) ||
            state.Any(c => c.Role >= 0 && c.Id != Owned(c.Role))) return 12;
        // EOF, parent exit and ordinary stop never issue a sharing operation.
        if (!ReleaseRequested()) return 13;
        if (!CanReleaseMissingTun(ReadState(), id, Owned(0), target, Owned(1)) ||
            !Hotspots().Any(n => new Guid(n.Id) == target) ||
            NetworkInterface.GetAllNetworkInterfaces().Any(n => n.OperationalStatus == OperationalStatus.Up &&
                Guid.TryParse(n.Id, out Guid nic) && nic == id)) return 14;
        original.Config.GetType().InvokeMember("DisableSharing", BindingFlags.InvokeMethod, null, original.Config, null);
        return 0;
    }
}
