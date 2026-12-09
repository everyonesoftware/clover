using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security;
using Microsoft.Win32;
using Windows.Devices.Sensors;

namespace Clover.Service.Pairing;

// The hardware subset is deliberately separate from local-only network and volume-label details.
internal sealed record LocalPcInventory(DeviceHardware Hardware, string? VolumeLabel, string Addresses, string WiFi)
{
    internal const string Unavailable = "Not available";

    internal static LocalPcInventory Read()
    {
        var adapters = Try(NetworkInterface.GetAllNetworkInterfaces, Array.Empty<NetworkInterface>());
        var (hardware, label) = ReadHardware();
        return new(hardware, label, ReadAddresses(adapters), Try(() => ReadWiFi(adapters), $"Wi-Fi capability: {Unavailable}"));
    }

    internal static (DeviceHardware Hardware, string? VolumeLabel) ReadHardware()
    {
        var storage = Try(LocalSystemVolume.Read, null);
        int processors = Environment.ProcessorCount;
        return (new(DeviceOverviewWire.SafeLocalText(ReadModel()), $"Windows (build {Environment.OSVersion.Version})",
            RuntimeInformation.OSArchitecture.ToString(),
            DeviceOverviewWire.SafeLocalText(ReadRegistry(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0", "ProcessorNameString")),
            processors is > 0 and <= ushort.MaxValue ? (ushort)processors : (ushort)0,
            storage?.TotalBytes ?? 0, storage?.FreeBytes ?? 0, Try(ReadVisibleRam, 0L), ReadSensors()), storage?.Name);
    }

    private static long ReadVisibleRam()
    {
        var status = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
        return GlobalMemoryStatusEx(ref status) && status.TotalPhysical <= long.MaxValue ? (long)status.TotalPhysical : 0;
    }

    private static string? ReadModel()
    {
        const string bios = @"HARDWARE\DESCRIPTION\System\BIOS";
        string? model = ReadRegistry(bios, "SystemProductName");
        string? manufacturer = ReadRegistry(bios, "SystemManufacturer");
        if (model is null || manufacturer is null || model.StartsWith(manufacturer, StringComparison.OrdinalIgnoreCase)) return model;
        return $"{manufacturer} · {model}";
    }

    private static string? ReadRegistry(string path, string name) => Try<string?>(() =>
    {
        using var key = Registry.LocalMachine.OpenSubKey(path);
        var value = (key?.GetValue(name) as string)?.Trim();
        return string.IsNullOrWhiteSpace(value) || value.ToUpperInvariant() is "SYSTEM PRODUCT NAME" or "SYSTEM MANUFACTURER"
            or "TO BE FILLED BY O.E.M." or "DEFAULT STRING" or "NOT SPECIFIED" or "NONE" ? null : value;
    }, null);

    private static string ReadAddresses(NetworkInterface[] adapters)
    {
        var rows = new List<string>();
        foreach (var adapter in adapters)
        {
            if (adapter.OperationalStatus != OperationalStatus.Up || adapter.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
            var addresses = Try(() => adapter.GetIPProperties().UnicastAddresses.Select(item => item.Address)
                .Where(ip => (ip.AddressFamily is AddressFamily.InterNetwork or AddressFamily.InterNetworkV6) &&
                    !IPAddress.IsLoopback(ip) && !ip.Equals(IPAddress.Any) && !ip.Equals(IPAddress.IPv6Any))
                .Distinct().OrderBy(ip => ip.AddressFamily).Select(ip =>
                    $"{(ip.AddressFamily == AddressFamily.InterNetwork ? "IPv4" : "IPv6")}: {ip}").ToArray(), Array.Empty<string>());
            if (addresses.Length > 0) rows.Add($"{adapter.Name}\n{string.Join("\n", addresses)}");
        }
        return rows.Count == 0 ? "No local IP addresses reported by active adapters." : string.Join("\n\n", rows);
    }

    private static string ReadWiFi(NetworkInterface[] adapters)
    {
        var wireless = adapters.Where(adapter => adapter.NetworkInterfaceType == NetworkInterfaceType.Wireless80211).ToArray();
        if (wireless.Length == 0 || WlanOpenHandle(2, 0, out _, out var handle) != 0) return $"Wi-Fi capability: {Unavailable}";
        try
        {
            var rows = new List<string>();
            foreach (var adapter in wireless)
            {
                var standards = Guid.TryParse(adapter.Id, out var id) ? ReadStandards(handle, id) : [];
                rows.Add($"{adapter.Name}: {(standards.Length == 0 ? Unavailable : string.Join(" · ", standards))}");
            }
            return "Wi-Fi standards reported by Windows\n" + string.Join("\n", rows);
        }
        finally { WlanCloseHandle(handle, 0); }
    }

    private static string[] ReadStandards(nint handle, Guid id)
    {
        if (WlanGetInterfaceCapability(handle, in id, 0, out var capability) != 0 || capability == 0) return [];
        try
        {
            // WLAN_INTERFACE_CAPABILITY: four 32-bit fields, count, then up to 64 PHY enum values.
            int count = Math.Clamp(Marshal.ReadInt32(capability, 16), 0, 64);
            return Enumerable.Range(0, count).Select(i => Marshal.ReadInt32(capability, 20 + sizeof(int) * i))
                .Distinct().OrderDescending().Select(PhyLabel).OfType<string>().ToArray();
        }
        finally { WlanFreeMemory(capability); }
    }

    private static string? PhyLabel(int phy) => phy switch
    {
        11 => "802.11be", 10 => "802.11ax", 9 => "802.11ad", 8 => "802.11ac", 7 => "802.11n",
        6 => "802.11g", 5 or 2 => "802.11b", 4 => "802.11a", _ => null
    };

    private static IReadOnlyList<string>? ReadSensors()
    {
        var sensors = new List<string>();
        bool complete = true;
        Add("Accelerometer", () => Accelerometer.GetDefault() is not null);
        Add("Gyroscope", () => Gyrometer.GetDefault() is not null);
        Add("Magnetometer", () => Magnetometer.GetDefault() is not null);
        Add("Barometer", () => Barometer.GetDefault() is not null);
        Add("Ambient light", () => LightSensor.GetDefault() is not null);

        return sensors.Count == 0 && !complete ? null : sensors.ToArray();

        void Add(string label, Func<bool> exposed)
        {
            bool? available = Try<bool?>(() => exposed(), null);
            if (available is true) sensors.Add(label);
            else if (available is null) complete = false;
        }
    }

    private static T Try<T>(Func<T> read, T fallback)
    {
        try { return read(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or SecurityException or
            NetworkInformationException or COMException or InvalidOperationException or NotSupportedException or
            EntryPointNotFoundException or DllNotFoundException) { return fallback; }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatus
    {
        internal uint Length, Load;
        internal ulong TotalPhysical, AvailablePhysical, TotalPageFile, AvailablePageFile, TotalVirtual, AvailableVirtual, ExtendedVirtual;
    }
    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);
    [DllImport("wlanapi.dll", ExactSpelling = true)]
    private static extern uint WlanOpenHandle(uint version, nint reserved, out uint negotiatedVersion, out nint handle);
    [DllImport("wlanapi.dll", ExactSpelling = true)]
    private static extern uint WlanGetInterfaceCapability(nint handle, in Guid id, nint reserved, out nint capability);
    [DllImport("wlanapi.dll", ExactSpelling = true)]
    private static extern void WlanFreeMemory(nint memory);
    [DllImport("wlanapi.dll", ExactSpelling = true)]
    private static extern uint WlanCloseHandle(nint handle, nint reserved);
}
