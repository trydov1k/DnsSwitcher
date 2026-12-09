using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace DnsSwitcher.Infrastructure;

public sealed record Adapter(Guid Id, string Name)
{
    public override string ToString() => Name;
}

public sealed record NetworkBinding(Guid AdapterId, int Index, IPAddress Address, string Fingerprint)
{
    private string? LinuxInterface { get; init; }

    public static Adapter[] List() => NetworkInterface.GetAllNetworkInterfaces()
        .Where(item => item.Supports(NetworkInterfaceComponent.IPv4) &&
            item.NetworkInterfaceType is not (NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel))
        .Select(item => Guid.TryParse(item.Id, out var id) ? new Adapter(id, item.Name) : null)
        .OfType<Adapter>().OrderBy(item => item.Name).ToArray();

    public static NetworkBinding Capture(Guid id) =>
        Capture(NetworkInterface.GetAllNetworkInterfaces()
            .FirstOrDefault(item => Guid.TryParse(item.Id, out var itemId) && id == itemId), id);

    public static NetworkBinding CaptureLinux(string name) =>
        Capture(NetworkInterface.GetAllNetworkInterfaces().FirstOrDefault(item => item.Name == name), Guid.Empty)
            with { LinuxInterface = name };

    private static NetworkBinding Capture(NetworkInterface? adapter, Guid id)
    {
        if (adapter is null || adapter.OperationalStatus != OperationalStatus.Up)
            throw new InvalidOperationException("Выбранный адаптер отключён или недоступен.");

        var properties = adapter.GetIPProperties();
        var ipv4 = properties.GetIPv4Properties();
        var addresses = properties.UnicastAddresses
            .Where(item => item.Address.AddressFamily == AddressFamily.InterNetwork)
            .Select(item => item.Address)
            .Where(address => !address.Equals(IPAddress.Any))
            .OrderBy(address => address.GetAddressBytes() is [169, 254, _, _])
            .ThenBy(address => address.ToString(), StringComparer.Ordinal).ToArray();
        if (ipv4 is null || addresses.Length == 0)
            throw new InvalidOperationException("У выбранного адаптера нет рабочего IPv4-адреса.");

        var gateways = properties.GatewayAddresses.Select(item => item.Address)
            .Where(address => address.AddressFamily == AddressFamily.InterNetwork)
            .Select(address => address.ToString()).Order(StringComparer.Ordinal);
        var fingerprint = string.Join(",", addresses.Select(address => address.ToString())) + "|" + string.Join(",", gateways);
        return new(id, ipv4.Index, addresses[0], fingerprint);
    }

    public bool IsCurrent()
    {
        try { return this == (LinuxInterface is null ? Capture(AdapterId) : CaptureLinux(LinuxInterface)); }
        catch (Exception error) when (error is InvalidOperationException or NetworkInformationException) { return false; }
    }

    public Socket Open(SocketType type, ProtocolType protocol)
    {
        var socket = new Socket(AddressFamily.InterNetwork, type, protocol);
        try
        {
            if (OperatingSystem.IsWindows())
            {
                // Windows IP_UNICAST_IF takes the interface index in network byte order.
                socket.SetSocketOption(SocketOptionLevel.IP, (SocketOptionName)31,
                    IPAddress.HostToNetworkOrder(Index));
            }
            else if (OperatingSystem.IsLinux() && LinuxInterface is not null)
            {
                // Linux IP_UNICAST_IF has the same value format, with a different option number.
                socket.SetRawSocketOption(0, 50, BitConverter.GetBytes(IPAddress.HostToNetworkOrder(Index)));
            }

            socket.Bind(new IPEndPoint(Address, 0));
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}
