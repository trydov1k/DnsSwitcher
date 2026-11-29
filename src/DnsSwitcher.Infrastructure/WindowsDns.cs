using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using DnsSwitcher.Core;

namespace DnsSwitcher.Infrastructure;

public sealed record DohProperty(uint ServerIndex, string? Template, ulong Flags);

public sealed record DnsState(string[] Servers, DohProperty[] Properties)
{
    public static DnsState Automatic => new([], []);

    public static DnsState Manual(string address, string? template) =>
        new([address], [new DohProperty(0, template, template is null ? 0UL : 2UL)]);

    public bool Matches(DnsState other) => SameServers(other) && SameDoh(other);

    public bool SameServers(DnsState other) => Servers.SequenceEqual(other.Servers);

    public bool SameDoh(DnsState other) =>
        ActiveProperties().SequenceEqual(other.ActiveProperties());

    private IEnumerable<DohProperty> ActiveProperties() => Properties
        .Where(property => property.Flags != 0 || property.Template is not null)
        .OrderBy(property => property.ServerIndex);

    public string Describe()
    {
        if (Servers.Length == 0)
            return "Автоматически";

        var addresses = string.Join(", ", Servers);
        var encrypted = Properties.Where(property => (property.Flags & 3) != 0)
            .Select(property => property.Template ?? "автоматический шаблон").ToArray();
        return encrypted.Length == 0 ? $"{addresses} · DoH выключен"
            : $"{addresses} · DoH: {string.Join(", ", encrypted)}";
    }
}

[SupportedOSPlatform("windows")]
public static class WindowsDns
{
    private const ulong NameServerFlag = 0x0002;
    private const ulong DohFlag = 0x1000;

    public static DnsState Read(Guid adapter)
    {
        var settings = new NativeSettings { Version = 3 };
        Check(GetInterfaceDnsSettings(adapter, ref settings));
        try
        {
            var names = Marshal.PtrToStringUni(settings.NameServer) ?? "";
            var servers = names.Split([',', ' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            if (servers.Any(server => Configuration.ParseIPv4(server) is null) ||
                settings.PropertyCount > servers.Length || (settings.PropertyCount != 0 && settings.Properties == 0))
                throw new InvalidOperationException("Windows вернула неподдерживаемую конфигурацию IPv4 DNS.");

            var properties = new List<DohProperty>();
            for (var index = 0; index < settings.PropertyCount; index++)
            {
                var native = Marshal.PtrToStructure<NativeProperty>(
                    settings.Properties + index * Marshal.SizeOf<NativeProperty>());
                if (native.Version != 1 || native.Type != 1 || native.ServerIndex >= servers.Length || native.Settings == 0)
                    throw new InvalidOperationException("Windows вернула неподдерживаемую конфигурацию DoH.");

                var doh = Marshal.PtrToStructure<NativeDoh>(native.Settings);
                properties.Add(new(native.ServerIndex, Marshal.PtrToStringUni(doh.Template), doh.Flags));
            }

            return new(servers, properties.ToArray());
        }
        finally
        {
            FreeInterfaceDnsSettings(ref settings);
        }
    }

    public static void Write(Guid adapter, DnsState newState)
    {
        var allocated = new List<nint>();
        var settings = new NativeSettings { Version = 3, Flags = NameServerFlag };
        try
        {
            settings.NameServer = AllocateText(string.Join(",", newState.Servers), allocated);
            if (newState.Servers.Length != 0)
            {
                settings.Flags |= DohFlag;
                settings.PropertyCount = (uint)newState.Properties.Length;
                if (settings.PropertyCount != 0)
                    settings.Properties = Allocate(Marshal.SizeOf<NativeProperty>() * newState.Properties.Length, allocated);

                for (var index = 0; index < newState.Properties.Length; index++)
                {
                    var source = newState.Properties[index];
                    var native = new NativeProperty
                    {
                        Version = 1,
                        ServerIndex = source.ServerIndex,
                        Type = 1,
                        Settings = Allocate(Marshal.SizeOf<NativeDoh>(), allocated)
                    };
                    Marshal.StructureToPtr(new NativeDoh
                    {
                        Template = source.Template is null ? 0 : AllocateText(source.Template, allocated),
                        Flags = source.Flags
                    }, native.Settings, false);
                    Marshal.StructureToPtr(native, settings.Properties + index * Marshal.SizeOf<NativeProperty>(), false);
                }
            }

            Check(SetInterfaceDnsSettings(adapter, ref settings));
        }
        finally
        {
            foreach (var pointer in allocated)
                Marshal.FreeHGlobal(pointer);
        }
    }

    private static nint Allocate(int length, List<nint> allocated)
    {
        var pointer = Marshal.AllocHGlobal(length);
        allocated.Add(pointer);
        return pointer;
    }

    private static nint AllocateText(string text, List<nint> allocated)
    {
        var pointer = Marshal.StringToHGlobalUni(text);
        allocated.Add(pointer);
        return pointer;
    }

    private static void Check(uint status)
    {
        if (status != 0)
            throw new Win32Exception(unchecked((int)status));
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeSettings
    {
        public uint Version;
        public ulong Flags;
        public nint Domain;
        public nint NameServer;
        public nint SearchList;
        public uint RegistrationEnabled;
        public uint RegisterAdapterName;
        public uint EnableLlmnr;
        public uint QueryAdapterName;
        public nint ProfileNameServer;
        public uint DisableUnconstrainedQueries;
        public nint SupplementalSearchList;
        public uint PropertyCount;
        public nint Properties;
        public uint ProfilePropertyCount;
        public nint ProfileProperties;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeProperty
    {
        public uint Version;
        public uint ServerIndex;
        public uint Type;
        public nint Settings;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeDoh
    {
        public nint Template;
        public ulong Flags;
    }

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern uint GetInterfaceDnsSettings(Guid adapter, ref NativeSettings settings);

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern uint SetInterfaceDnsSettings(Guid adapter, ref NativeSettings settings);

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern void FreeInterfaceDnsSettings(ref NativeSettings settings);
}
