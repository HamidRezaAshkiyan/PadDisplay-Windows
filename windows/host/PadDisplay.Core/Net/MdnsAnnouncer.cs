using System.Net;
using System.Net.Sockets;
using System.Text;

namespace PadDisplay.Core;

public sealed class MdnsAnnouncer : IDisposable
{
    private readonly UdpClient _client;
    private readonly CancellationTokenSource _cancel = new();
    private readonly string _host = "paddisplay.local";

    public MdnsAnnouncer(IEnumerable<string> addresses)
    {
        Addresses = addresses.Where(a => a != "127.0.0.1").ToArray();
        _client = new UdpClient();
        _client.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        _client.JoinMulticastGroup(IPAddress.Parse("224.0.0.251"));
        _ = Task.Run(Loop);
    }

    public IReadOnlyList<string> Addresses { get; }

    public void Dispose()
    {
        _cancel.Cancel();
        _client.Dispose();
        _cancel.Dispose();
    }

    private async Task Loop()
    {
        while (!_cancel.IsCancellationRequested)
        {
            try
            {
                foreach (var address in Addresses)
                {
                    var packet = Build(address);
                    await _client.SendAsync(packet, packet.Length, new IPEndPoint(IPAddress.Parse("224.0.0.251"), 5353));
                }
            }
            catch
            {
                return;
            }
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(5), _cancel.Token);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private byte[] Build(string address)
    {
        var writer = new List<byte>();
        writer.AddRange(new byte[12]);
        WriteName(writer, $"{_host.Split('.')[0]}._paddisplay._tcp.local");
        WriteU16(writer, 12);
        WriteU16(writer, 1);
        WriteU32(writer, 120);
        var ptrData = NameBytes("_paddisplay._tcp.local");
        WriteU16(writer, (ushort)ptrData.Length);
        writer.AddRange(ptrData);

        WriteName(writer, "paddisplay.local");
        WriteU16(writer, 1);
        WriteU16(writer, 1);
        WriteU32(writer, 120);
        WriteU16(writer, 4);
        foreach (var part in address.Split('.'))
        {
            writer.Add(byte.Parse(part));
        }

        WriteName(writer, "PadDisplay._paddisplay._tcp.local");
        WriteU16(writer, 33);
        WriteU16(writer, 1);
        WriteU32(writer, 120);
        var target = NameBytes("paddisplay.local");
        WriteU16(writer, (ushort)(6 + target.Length));
        WriteU16(writer, 0);
        WriteU16(writer, 0);
        WriteU16(writer, (ushort)Protocol.Port);
        writer.AddRange(target);

        writer[2] = 0x84;
        writer[3] = 0x00;
        writer[6] = 0;
        writer[7] = 3;
        return writer.ToArray();
    }

    private static void WriteName(List<byte> writer, string name) => writer.AddRange(NameBytes(name));

    private static byte[] NameBytes(string name)
    {
        var bytes = new List<byte>();
        foreach (var label in name.Split('.'))
        {
            var raw = Encoding.ASCII.GetBytes(label);
            bytes.Add((byte)raw.Length);
            bytes.AddRange(raw);
        }
        bytes.Add(0);
        return bytes.ToArray();
    }

    private static void WriteU16(List<byte> writer, ushort value)
    {
        writer.Add((byte)(value >> 8));
        writer.Add((byte)value);
    }

    private static void WriteU32(List<byte> writer, uint value)
    {
        writer.Add((byte)(value >> 24));
        writer.Add((byte)(value >> 16));
        writer.Add((byte)(value >> 8));
        writer.Add((byte)value);
    }
}
