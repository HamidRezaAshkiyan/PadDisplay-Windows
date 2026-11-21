using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace PadDisplay.Core;

public enum EndpointKind
{
    Loopback,
    Lan,
    UsbTether
}

public sealed record HostEndpoint(string Address, EndpointKind Kind)
{
    public string Url => $"http://{Address}:{Protocol.Port}/";
}

public static class EndpointCatalog
{
    public static IReadOnlyList<HostEndpoint> List()
    {
        var found = new List<HostEndpoint> { new("127.0.0.1", EndpointKind.Loopback) };
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up)
            {
                continue;
            }
            var label = $"{nic.Name} {nic.Description}";
            if (IsVirtual(label))
            {
                continue;
            }

            foreach (var address in nic.GetIPProperties().UnicastAddresses)
            {
                if (address.Address.AddressFamily != AddressFamily.InterNetwork)
                {
                    continue;
                }
                if (IPAddressIsLinkLocal(address.Address))
                {
                    continue;
                }
                var text = address.Address.ToString();
                if (text.StartsWith("127.", StringComparison.Ordinal))
                {
                    continue;
                }
                var kind = IsTether(label, text) ? EndpointKind.UsbTether : EndpointKind.Lan;
                found.Add(new HostEndpoint(text, kind));
            }
        }

        return found
            .GroupBy(e => e.Address)
            .Select(g => g.OrderByDescending(e => e.Kind).First())
            .OrderByDescending(e => e.Kind)
            .ToList();
    }

    public static HostEndpoint Best(IReadOnlyList<HostEndpoint> endpoints) =>
        endpoints.FirstOrDefault(e => e.Kind == EndpointKind.UsbTether)
        ?? endpoints.FirstOrDefault(e => e.Kind == EndpointKind.Lan)
        ?? endpoints[0];

    private static bool IsTether(string label, string address)
    {
        var text = label.ToLowerInvariant();
        if (text.Contains("apple mobile") || text.Contains("iphone") || text.Contains("ipad") || text.Contains("remote ndis"))
        {
            return true;
        }
        return address.StartsWith("172.20.10.", StringComparison.Ordinal);
    }

    private static bool IsVirtual(string label)
    {
        var text = label.ToLowerInvariant();
        return text.Contains("vethernet") || text.Contains("virtualbox") || text.Contains("vmware") ||
               text.Contains("hyper-v") || text.Contains("bluetooth") || text.Contains("loopback") ||
               text.Contains("teredo") || text.Contains("isatap");
    }

    private static bool IPAddressIsLinkLocal(System.Net.IPAddress address)
    {
        var bytes = address.GetAddressBytes();
        return bytes[0] == 169 && bytes[1] == 254;
    }
}
