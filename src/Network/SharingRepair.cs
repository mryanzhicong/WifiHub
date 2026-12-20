using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.NetworkInformation;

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
}
