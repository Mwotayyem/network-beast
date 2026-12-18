using System.Net;
using NetworkBeast.Core.Models;

namespace NetworkBeast.Core.Diagnostics;

public sealed record ActiveSelection(AdapterInfo? Adapter, IPAddress? Gateway, ActiveSelectionReason Reason, Provenance GatewayProvenance);

/// <summary>
/// Pure logic choosing the active interface and its gateway. Inputs come from Windows routing data;
/// nothing here assumes any particular address, vendor or adapter model.
/// </summary>
public static class ActiveRouteSelector
{
    public static ActiveSelection Select(
        IReadOnlyList<AdapterInfo> adapters,
        IReadOnlyList<DefaultRoute> defaultRoutes,
        int? windowsBestIPv4InterfaceIndex,
        string preferredAdapterId,
        string manualGateway)
    {
        var up = adapters.Where(a => a.IsUp && a.Media != AdapterMedia.Loopback).ToList();

        AdapterInfo? chosen = null;
        var reason = ActiveSelectionReason.None;

        if (!string.IsNullOrWhiteSpace(preferredAdapterId) && preferredAdapterId != "auto")
        {
            chosen = up.FirstOrDefault(a => a.Id == preferredAdapterId);
            if (chosen is not null) reason = ActiveSelectionReason.UserPreferred;
        }

        if (chosen is null && windowsBestIPv4InterfaceIndex is int best && best >= 0)
        {
            chosen = up.FirstOrDefault(a => a.IPv4InterfaceIndex == best);
            if (chosen is not null) reason = ActiveSelectionReason.WindowsBestRoute;
        }

        if (chosen is null && defaultRoutes.Count > 0)
        {
            foreach (var r in defaultRoutes.OrderBy(r => r.EffectiveMetric).ThenBy(r => r.IsIPv6))
            {
                chosen = up.FirstOrDefault(a => r.IsIPv6 ? a.IPv6InterfaceIndex == r.InterfaceIndex : a.IPv4InterfaceIndex == r.InterfaceIndex);
                if (chosen is not null) { reason = ActiveSelectionReason.LowestMetricDefaultRoute; break; }
            }
        }

        if (chosen is null)
        {
            chosen = up.Where(a => a.HasGateway && a.HasUsableAddress && a.Class != AdapterClass.System).OrderBy(a => a.LikelyVirtual).ThenBy(a => a.Class).FirstOrDefault();
            if (chosen is not null) reason = ActiveSelectionReason.FirstUpAdapterWithGateway;
        }

        if (chosen is null)
        {
            chosen = up.Where(a => a.HasUsableAddress && !a.LikelyVirtual && a.Class == AdapterClass.Physical).FirstOrDefault();
            if (chosen is not null) reason = ActiveSelectionReason.UpAdapterWithoutGateway;
        }

        // Gateway: manual entry wins only when explicitly configured; it is labelled user-supplied.
        if (!string.IsNullOrWhiteSpace(manualGateway) && IPAddress.TryParse(manualGateway.Trim(), out var manual))
            return new ActiveSelection(chosen, manual, reason, Provenance.UserSupplied);

        IPAddress? gw = null;
        if (chosen is not null)
        {
            var routesForAdapter = defaultRoutes
                .Where(r => r.IsIPv6 ? r.InterfaceIndex == chosen.IPv6InterfaceIndex : r.InterfaceIndex == chosen.IPv4InterfaceIndex)
                .Where(r => !IsUnspecified(r.NextHop))
                .OrderBy(r => r.IsIPv6).ThenBy(r => r.EffectiveMetric)
                .ToList();
            gw = routesForAdapter.FirstOrDefault()?.NextHop;
            gw ??= chosen.Gateways.Where(g => !IsUnspecified(g)).OrderBy(g => g.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6).FirstOrDefault();
        }

        return new ActiveSelection(chosen, gw, reason, gw is null ? Provenance.Unknown : Provenance.WindowsApi);
    }

    public static bool IsUnspecified(IPAddress a) => a.Equals(IPAddress.Any) || a.Equals(IPAddress.IPv6Any);
}
