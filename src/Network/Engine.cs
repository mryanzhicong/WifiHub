using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net.NetworkInformation;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Microsoft.Win32;
using Windows.Devices.WiFiDirect;
using Windows.Security.Credentials;

// All calls except the status callback are serialized on the app's network thread.
internal sealed partial class Engine
{
    private readonly Action<string> log;
    private WiFiDirectAdvertisementPublisher publisher;
    private volatile string radioError;
    private string sharedSource;
    // A removed TUN can return with its old ICS public role. Keep the proof
    // local to this publisher lifetime, never trust an arbitrary orphan at startup.
    private Guid verifiedTun, detachedTun;
    private DateTime retryAt, verifyAt;
    private string failedSource;
    private string previousIssue;
    public string Source { get; private set; } = "未连接";
    public string AdapterId { get; private set; }
    public bool Running { get; private set; }
    public bool CleanupPending { get; private set; }
    public string Status { get; private set; } = "已关闭";
    internal Connection RepairCandidate { get; private set; }

    public Engine(Action<string> log) { this.log = log ?? delegate { }; }

    private static NetworkInterface[] Hotspots()
    {
        return NetworkInterface.GetAllNetworkInterfaces().Where(n =>
            n.NetworkInterfaceType == NetworkInterfaceType.Wireless80211 &&
            n.OperationalStatus == OperationalStatus.Up &&
            n.Description.IndexOf("Wi-Fi Direct", StringComparison.OrdinalIgnoreCase) >= 0).ToArray();
    }

    private UplinkMode mode;
    public void SetUplink(UplinkMode value)
    {
        if (!Enum.IsDefined(typeof(UplinkMode), value)) throw new ArgumentOutOfRangeException(nameof(value));
        mode = value;
        retryAt = verifyAt = DateTime.MinValue;
        if (Running) Refresh();
    }

    public void Start(string ssid, string password)
    {
        if (publisher != null) throw new InvalidOperationException("热点正在运行，请先停止。");
        if (string.IsNullOrWhiteSpace(ssid) || Encoding.UTF8.GetByteCount(ssid) > 32 || ssid.Any(char.IsControl))
            throw new ArgumentException("热点名称需要 1 到 32 个 UTF-8 字节，不能含控制字符。");
        if (password == null || password.Length < 8 || password.Length > 63 || password.Any(c => c < 32 || c > 126))
            throw new ArgumentException("密码需要 8 到 63 个可打印的 ASCII 字符。");
        if (Hotspots().Length != 0) throw new InvalidOperationException("已有 Wi-Fi Direct 连接，请先关闭系统移动热点或其他热点。");
        // Reconcile any remaining owned ICS roles before creating a new hotspot.
        ReleaseOwned();
        try
        {
            radioError = null;
            publisher = new WiFiDirectAdvertisementPublisher();
            var ad = publisher.Advertisement;
            ad.IsAutonomousGroupOwnerEnabled = true;
            ad.LegacySettings.IsEnabled = true;
            ad.LegacySettings.Ssid = ssid;
            ad.LegacySettings.Passphrase = new PasswordCredential { Password = password };
            publisher.StatusChanged += RadioChanged;
            publisher.Start();
            var deadline = Stopwatch.StartNew();
            while (deadline.Elapsed.TotalSeconds < 12)
            {
                if (publisher.Status == WiFiDirectAdvertisementPublisherStatus.Aborted ||
                    publisher.Status == WiFiDirectAdvertisementPublisherStatus.Stopped)
                    throw new InvalidOperationException("无线热点启动失败，请检查 Wi-Fi 开关和驱动。" + radioError);
                var matches = Hotspots();
                if (matches.Length > 1) throw new InvalidOperationException("发现多个活动虚拟网卡，无法安全选择热点。");
                if (matches.Length == 1 && publisher.Status == WiFiDirectAdvertisementPublisherStatus.Started)
                {
                    AdapterId = matches[0].Id;
                    Running = true;
                    retryAt = verifyAt = DateTime.MinValue;
                    previousIssue = null;
                    log("Wi-Fi Direct 热点已启动");
                    Refresh();
                    return;
                }
                Thread.Sleep(250);
            }
            throw new TimeoutException("等待热点网卡超时，请确认无线网卡已启用。");
        }
        catch
        {
            Stop();
            throw;
        }
    }

    private void RadioChanged(WiFiDirectAdvertisementPublisher sender, WiFiDirectAdvertisementPublisherStatusChangedEventArgs args)
    {
        if (sender == publisher && args.Status == WiFiDirectAdvertisementPublisherStatus.Aborted)
            radioError = args.Error.ToString();
    }

    public void Refresh()
    {
        if (!Running) return;
        if (publisher.Status != WiFiDirectAdvertisementPublisherStatus.Started ||
            !Hotspots().Any(n => n.Id == AdapterId))
        {
            Stop();
            throw new InvalidOperationException("热点已被系统中断。" + radioError);
        }
        string next = null;
        try
        {
            var source = Uplink.Resolve(mode);
            next = source == null ? null : source.Id;
            if (DateTime.UtcNow < retryAt && !ShouldRetryNow(mode, failedSource, next)) return;
            RepairCandidate = null;
            if (next != sharedSource || previousIssue != null)
            {
                ReleaseOwned();
                sharedSource = null;
            }
            if (source == null)
            {
                if (previousIssue == null && verifyAt == DateTime.MinValue) ReleaseOwned();
                Source = "仅局域网";
                Status = mode == UplinkMode.Regular ? "未检测到可共享的宽带、Wi-Fi 或以太网" : "未检测到可用的 IPv4 网络";
            }
            else
            {
                if (next != sharedSource || DateTime.UtcNow >= verifyAt)
                {
                    EnsureShared(source, new Guid(AdapterId));
                    sharedSource = next;
                    verifyAt = DateTime.UtcNow.AddSeconds(30);
                }
                Source = Uplink.IsTun(source.NetworkInterfaceType,source.Description) ? "TUN" :
                         source.NetworkInterfaceType == NetworkInterfaceType.Ppp ? "PPPoE 宽带" :
                         source.NetworkInterfaceType == NetworkInterfaceType.Wireless80211 ? "Wi-Fi" : "以太网";
                Status = "已开启网络共享 · " + source.Name;
            }
            previousIssue = null;
            retryAt = DateTime.MinValue;
            failedSource = null;
        }
        catch (Exception e)
        {
            string issue = Explain(e);
            try { ReleaseOwned(); } catch (Exception cleanup) { issue += "，清理待重试：" + Explain(cleanup); }
            sharedSource = null;
            Source = "共享未确认";
            Status = RepairCandidate != null ? "网络共享未配对，请点击「修复共享」" :
                issue.Contains("0x80040201") ? "共享失败 (0x80040201)，如使用过 TUN，请重新开启后检查共享" : issue;
            failedSource = next;
            retryAt = DateTime.UtcNow.AddSeconds(20);
            if (issue != previousIssue) log("共享将在 20 秒后重试。"+issue);
            previousIssue = issue;
        }
    }

    internal static bool ShouldRetryNow(UplinkMode selection, string failed, string next)
    {
        return selection == UplinkMode.Auto && !string.IsNullOrEmpty(next) &&
            !string.Equals(failed, next, StringComparison.OrdinalIgnoreCase);
    }

    public void Stop()
    {
        try
        {
            // Disable sharing while the virtual adapter is still enumerable.
            ReleaseOwned();
        }
        finally
        {
            var current = publisher;
            FinishTunHandle(false);
            publisher = null;
            verifiedTun = detachedTun = Guid.Empty;
            RepairCandidate = null;
            Running = false;
            sharedSource = null;
            AdapterId = null;
            Source = "未连接";
            Status = "已关闭";
            if (current != null)
            {
                current.StatusChanged -= RadioChanged;
                if (current.Status == WiFiDirectAdvertisementPublisherStatus.Started ||
                    current.Status == WiFiDirectAdvertisementPublisherStatus.Created) current.Stop();
                for (int i = 0; i < 16 && Hotspots().Length != 0; i++) Thread.Sleep(150);
                log("热点已停止");
            }
        }
    }

    private static string Explain(Exception e)
    {
        return e is TargetInvocationException || e is COMException
            ? "Windows 共享接口错误 0x" + e.GetBaseException().HResult.ToString("X8") : e.Message;
    }

    // HNetCfg exposes indexed properties as IDispatch property getters.
    private static object Read(object instance, string property, params object[] args)
    {
        return instance.GetType().InvokeMember(property, BindingFlags.GetProperty, null, instance, args);
    }
    internal sealed class Connection
    {
        public Guid Id;
        public string Name;
        public int Media, Role;
        public bool Connected;
        public object Config;
    }
    private static List<Connection> ReadState()
    {
        var manager = Activator.CreateInstance(Type.GetTypeFromProgID("HNetCfg.HNetShare", true));
        var entries = new List<Connection>();
        foreach (object item in (IEnumerable)Read(manager, "EnumEveryConnection"))
        {
            var props = Read(manager, "NetConnectionProps", item);
            var config = Read(manager, "INetSharingConfigurationForINetConnection", item);
            entries.Add(new Connection {
                Id = new Guid((string)Read(props, "Guid")),
                Name = (string)Read(props, "Name"),
                Media = Convert.ToInt32(Read(props, "MediaType")),
                Connected = Convert.ToInt32(Read(props, "Status")) == 2,
                Role = (bool)Read(config, "SharingEnabled") ? Convert.ToInt32(Read(config, "SharingConnectionType")) : -1,
                Config = config
            });
        }
        if (entries.Count == 0) throw new InvalidOperationException("系统未返回网络共享接口，请检查管理员权限。");
        return entries;
    }
    private static Connection FindSource(IEnumerable<Connection> state, NetworkInterface source)
    {
        if (source == null) return null;
        Guid routeId;
        Guid.TryParse(source.Id, out routeId);
        return state.SingleOrDefault(c => c.Connected &&
            (source.NetworkInterfaceType == NetworkInterfaceType.Ppp
                ? c.Media == 6 && (c.Id == routeId || c.Name == source.Name)
                : c.Id == routeId));
    }

    private const string Ledger = @"SOFTWARE\NativeWifiHotspot\Session";
    private static string RoleKey(int role) { return role == 0 ? "Public" : "Private"; }
    private static Guid Owned(int role)
    {
        Guid id;
        using (var key = Registry.LocalMachine.OpenSubKey(Ledger))
            return key != null && Guid.TryParse(key.GetValue(RoleKey(role)) as string, out id) ? id : Guid.Empty;
    }
    private static void Record(int role, Guid id)
    {
        using (var key = Registry.LocalMachine.CreateSubKey(Ledger))
        {
            if (id == Guid.Empty) key.DeleteValue(RoleKey(role), false);
            else key.SetValue(RoleKey(role), id.ToString("D"));
            key.Flush();
        }
    }

    internal static bool MatchesDetachedTun(IEnumerable<Connection> state, Guid detached, Guid target)
    {
        if (detached == Guid.Empty || detached == target || target == Guid.Empty) return false;
        var active = state.Where(c => c.Role >= 0).ToArray();
        return active.Length == 1 && active[0].Id == detached && active[0].Role == 0;
    }

    internal static bool CanResumeTun(IEnumerable<Connection> state, Guid detached, Guid source, Guid target)
    {
        return detached == source && MatchesDetachedTun(state, detached, target) &&
            state.Any(c => c.Id == source && c.Role == 0 && c.Connected) &&
            state.Any(c => c.Id == target && c.Role == -1 && c.Connected);
    }

    internal static bool KeepDetachedClaim(bool released, Connection[] current, Guid id, Guid target)
    {
        // The original public role can reappear before the tunnel reports connected.
        // Retain the identifier only. CanResumeTun must still recheck both endpoints.
        return !released && id != Guid.Empty && target != Guid.Empty && id != target &&
            (!current.Any(c => c.Role >= 0) || MatchesDetachedTun(current, id, target));
    }

    internal static bool WasDetached(Guid verified, Guid owned, Connection entry)
    {
        return verified != Guid.Empty && owned == verified &&
            (entry == null || (entry.Id == owned && !entry.Connected && entry.Role == -1));
    }

    private void EnsureShared(NetworkInterface source, Guid target)
    {
        var state = ReadState();
        if (detachedTun != Guid.Empty && state.Any(c => c.Role >= 0 && c.Id != Owned(c.Role)) &&
            !MatchesDetachedTun(state, detachedTun, target)) detachedTun = Guid.Empty;
        var upstream = FindSource(state, source);
        if (upstream == null || !state.Any(c => c.Id == target))
            throw new InvalidOperationException("ICS 暂未识别所选出口或热点接口");
        bool tun = Uplink.IsTun(source.NetworkInterfaceType, source.Description);
        if (tun && Owned(0) == Guid.Empty && Owned(1) == Guid.Empty &&
            CanResumeTun(state, detachedTun, upstream.Id, target))
        {
            Record(0, upstream.Id);
            detachedTun = Guid.Empty;
            log("已识别本次热点断开后重新出现的 TUN 共享，正在恢复热点端");
        }
        if (state.Any(c => c.Role >= 0 && c.Id != Owned(c.Role)))
        {
            RepairCandidate = FindOrphan(state, target);
            throw new InvalidOperationException(RepairCandidate == null ? "已有其他网络共享，已保留原配置" :
                "检测到未配对的共享 " + RepairCandidate.Name + "，等待用户确认");
        }
        var ids = new[] { upstream.Id, target };
        for (int role = 0; role <= 1; role++)
        {
            var entry = state.Single(c => c.Id == ids[role]);
            if (entry.Role == role && Owned(role) == entry.Id) continue;
            if (entry.Role != -1 || Owned(role) != Guid.Empty)
                throw new InvalidOperationException("共享接口状态已变化");
            Change(entry.Id, role, true);
        }
        var after = ReadState();
        if (!after.Any(c => c.Id == target && c.Role == 1) || !after.Any(c => c.Id == upstream.Id && c.Role == 0))
            throw new InvalidOperationException("共享状态校验失败");
        verifiedTun = tun ? upstream.Id : Guid.Empty;
        if (tun) KeepTunHandle(upstream.Id, target);
        if (upstream.Id == detachedTun) detachedTun = Guid.Empty;
        if (sharedSource == null) log("已核对 ICS 共享出口 " + source.Name + " 与热点接口");
    }

    private void ReleaseOwned()
    {
        CleanupPending = true;
        if (Owned(0) == Guid.Empty && Owned(1) == Guid.Empty && detachedTun == Guid.Empty) { CleanupPending=false; return; }
        var active = ReadState();
        if (active.Any(c => c.Role >= 0 && Owned(c.Role) != c.Id))
        {
            FinishTunHandle(false);
            bool returning = Running && detachedTun != Guid.Empty &&
                MatchesDetachedTun(active, detachedTun, new Guid(AdapterId));
            verifiedTun = Guid.Empty;
            if (!returning) detachedTun = Guid.Empty;
            // An external tool has taken over. Never tear down a different pairing.
            Record(0, Guid.Empty);
            Record(1, Guid.Empty);
            CleanupPending=false;
            if (!returning) log("检测到其他共享配置，已保留当前网络设置");
            return;
        }
        foreach (int role in new[] { 1, 0 })
        {
            try
            {
                Guid id = Owned(role);
                if (id == Guid.Empty) continue;
                var entry = ReadState().SingleOrDefault(c => c.Id == id);
                if (role == 0 && Running && WasDetached(verifiedTun, id, entry))
                {
                    bool released = FinishTunHandle(true);
                    detachedTun = KeepDetachedClaim(released, ReadState().ToArray(), id, new Guid(AdapterId))
                        ? id : Guid.Empty;
                    Record(role, Guid.Empty);
                    continue;
                }
                if (entry == null)
                {
                    log("共享接口已离线，已停止管理该接口");
                    Record(role, Guid.Empty);
                    continue;
                }
                if (entry.Role == role) Change(id, role, false);
                Record(role, Guid.Empty);
            }
            catch (Exception e)
            {
                // Keep the helper and public ownership for a retry if the private
                // role has not been released. The helper refuses out-of-order writes.
                throw new InvalidOperationException("部分共享清理失败：" + Explain(e), e);
            }
        }
        FinishTunHandle(false);
        verifiedTun = Guid.Empty;
        CleanupPending=false;
    }

    // Some PPPoE drivers terminate the calling process after committing ICS.
    // Issue one write per isolated child and always inspect the resulting state.
    private void Change(Guid id, int role, bool enable, Guid repairTarget = default(Guid))
    {
        string token = Guid.NewGuid().ToString("N");
        bool repair = repairTarget != Guid.Empty;
        string command = repair ? token + " repair " + role + " " + id.ToString("D") + " " + repairTarget.ToString("D") :
            token + " " + (enable ? "on" : "off") + " " + role + " " + id.ToString("D") + " " + (int)mode;
        using (var key = Registry.LocalMachine.CreateSubKey(Ledger))
        {
            key.SetValue("Request", command);
            try
            {
                var info = new ProcessStartInfo(Process.GetCurrentProcess().MainModule.FileName, "--ics " + token)
                    { UseShellExecute = false, CreateNoWindow = true };
                using (var worker = Process.Start(info))
                {
                    if (!worker.WaitForExit(18000))
                    {
                        worker.Kill();
                        worker.WaitForExit(3000);
                    }
                    for (int i = 0; i < 5; i++)
                    {
                        var found = ReadState().SingleOrDefault(c => c.Id == id);
                        if (repair)
                        {
                            if (worker.ExitCode != 0) throw new InvalidOperationException("未清理共享，请重新检查网络状态。代码 0x" + worker.ExitCode.ToString("X8"));
                            if (found != null && found.Role == -1) return;
                        }
                        else if (found != null && (found.Role == role) == enable && Owned(role) == id) return;
                        Thread.Sleep(350);
                    }
                    throw new InvalidOperationException((enable ? "开启" : "撤销") + (role == 0 ? "外网" : "热点") +
                        "共享未通过验证，代码 0x" + worker.ExitCode.ToString("X8"));
                }
            }
            finally { key.DeleteValue("Request", false); }
        }
    }

    public static int Worker(string[] args)
    {
        try
        {
            if (args.Length != 2 || args[0] != "--ics") return 2;
            string[] request;
            using (var key = Registry.LocalMachine.OpenSubKey(Ledger, true))
            {
                if (key == null) return 3;
                request = (key.GetValue("Request", "") as string).Split(' ');
                if (request.Length != 5 || request[0] != args[1] ||
                    (request[1] != "on" && request[1] != "off" && request[1] != "hold" && request[1] != "repair")) return 4;
                key.DeleteValue("Request");
            }
            if (request[1] == "hold") return HoldTun(request);
            bool enable = request[1] == "on";
            int role = int.Parse(request[2]);
            Guid id = Guid.Parse(request[3]);
            if (role < 0 || role > 1 || id == Guid.Empty) return 5;
            var state = ReadState();
            var entry = state.Single(c => c.Id == id);
            if (request[1] == "repair")
            {
                if (role != entry.Role || !Guid.TryParse(request[4], out Guid hotspot) ||
                    FindOrphan(state, hotspot) != entry) return 15;
                entry.Config.GetType().InvokeMember("DisableSharing", BindingFlags.InvokeMethod, null, entry.Config, null);
            }
            else if (enable)
            {
                if (entry.Role != -1 || Owned(role) != Guid.Empty || state.Any(c => c.Role >= 0 && Owned(c.Role) != c.Id)) return 6;
                if (!int.TryParse(request[4], out int selected) || !Enum.IsDefined(typeof(UplinkMode), selected)) return 7;
                var upstream = FindSource(state, Uplink.Resolve((UplinkMode)selected));
                var target = Hotspots().Single();
                if (upstream == null || (role == 0 ? upstream.Id != id : new Guid(target.Id) != id || upstream.Role != 0)) return 7;
                // Write ahead so even a COM crash leaves a recoverable ownership marker.
                Record(role, id);
                entry.Config.GetType().InvokeMember("EnableSharing", BindingFlags.InvokeMethod, null, entry.Config, new object[] { role });
            }
            else
            {
                if (Owned(role) != id || entry.Role != role) return 8;
                if (state.Any(c=>c.Role>=0 && Owned(c.Role)!=c.Id)) return 9;
                entry.Config.GetType().InvokeMember("DisableSharing", BindingFlags.InvokeMethod, null, entry.Config, null);
            }
            return 0;
        }
        catch (Exception e) { return e.GetBaseException().HResult; }
    }
}
