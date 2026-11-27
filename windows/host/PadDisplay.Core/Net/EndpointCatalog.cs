using System.Net;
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
    public string Url => HttpUrl(Protocol.HttpPort);
    public string HttpUrl(int port) => $"http://{Address}:{port}/";
    public string HttpsUrl(int port) => $"https://{Address}:{port}/";
}

public sealed record NetworkSnapshot(
    IReadOnlyList<HostEndpoint> AllEndpoints,
    HostEndpoint? WifiEndpoint,
    HostEndpoint? UsbEndpoint,
    string LocalHostname)
{
    public IReadOnlyList<string> AllIps => AllEndpoints
        .Select(e => e.Address)
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .ToArray();

    public string LocalHttpUrl(int port) => $"http://{LocalHostname}:{port}/";
    public string LocalHttpsUrl(int port) => $"https://{LocalHostname}:{port}/";
}

public static class EndpointCatalog
{
    public static NetworkSnapshot CurrentSnapshot()
    {
        var all = List();
        var wifi = all.FirstOrDefault(e => e.Kind == EndpointKind.Lan);
        var usb = all.FirstOrDefault(e => e.Kind == EndpointKind.UsbTether);
        var host = ResolveLocalHostname();
        return new NetworkSnapshot(all, wifi, usb, host);
    }

    public static string ResolveLocalHostname()
    {
        var raw = (Environment.MachineName ?? "paddisplay").Trim().ToLowerInvariant();
        var clean = new string(raw.Where(c => char.IsLetterOrDigit(c) || c == '-').ToArray()).Trim('-');
        return string.IsNullOrEmpty(clean) ? "paddisplay.local" : $"{clean}.local";
    }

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
                if (IsLinkLocal(address.Address))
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
               text.Contains("teredo") || text.Contains("isatap") || text.Contains("wsl") ||
               text.Contains("tailscale") || text.Contains("zerotier") || text.Contains("wireguard");
    }

    private static bool IsLinkLocal(IPAddress address)
    {
        var bytes = address.GetAddressBytes();
        return bytes[0] == 169 && bytes[1] == 254;
    }
}

public sealed class NetworkMonitor : IDisposable
{
    private readonly Action<NetworkSnapshot> _onChanged;
    private readonly System.Threading.Timer _pollTimer;
    private string _lastSignature = "";
    private bool _disposed;

    public NetworkMonitor(Action<NetworkSnapshot> onChanged)
    {
        _onChanged = onChanged;
        NetworkChange.NetworkAddressChanged += OnAddressChanged;
        NetworkChange.NetworkAvailabilityChanged += OnAvailabilityChanged;
        _pollTimer = new System.Threading.Timer(_ => Refresh(), null, TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(3));
    }

    public void Refresh()
    {
        if (_disposed) return;
        try
        {
            var snap = EndpointCatalog.CurrentSnapshot();
            var sig = string.Join(",", snap.AllEndpoints.Select(e => $"{e.Kind}:{e.Address}")) + "|" + snap.LocalHostname;
            if (sig != _lastSignature)
            {
                _lastSignature = sig;
                _onChanged(snap);
            }
        }
        catch
        {
            // Transient NIC enumeration errors are ignored.
        }
    }

    private void OnAddressChanged(object? sender, EventArgs e) => Refresh();
    private void OnAvailabilityChanged(object? sender, NetworkAvailabilityEventArgs e) => Refresh();

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        NetworkChange.NetworkAddressChanged -= OnAddressChanged;
        NetworkChange.NetworkAvailabilityChanged -= OnAvailabilityChanged;
        _pollTimer.Dispose();
    }
}
