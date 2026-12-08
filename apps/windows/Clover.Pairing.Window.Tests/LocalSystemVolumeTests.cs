using System.Runtime.InteropServices;
using Clover.Service.Pairing;

internal static class LocalSystemVolumeTests
{
    internal static void Run()
    {
        if (Marshal.SizeOf<LocalSystemVolume.DiskSpaceInformation>() != 96 ||
            Marshal.OffsetOf<LocalSystemVolume.DiskSpaceInformation>(nameof(LocalSystemVolume.DiskSpaceInformation.SectorsPerAllocationUnit)).ToInt32() != 88 ||
            Marshal.OffsetOf<LocalSystemVolume.DiskSpaceInformation>(nameof(LocalSystemVolume.DiskSpaceInformation.BytesPerSector)).ToInt32() != 92)
            throw new Exception("DISK_SPACE_INFORMATION must retain its native layout before calling Windows.");

        var root = OperatingSystem.IsWindows() ? Path.GetPathRoot(Environment.SystemDirectory)! : "/";
        var info = new LocalSystemVolume.DiskSpaceInformation
        {
            ActualTotalAllocationUnits = 20_000_000,
            ActualAvailableAllocationUnits = 8_000_000,
            CallerTotalAllocationUnits = 1_000_000,
            CallerAvailableAllocationUnits = 200_000,
            SectorsPerAllocationUnit = 8,
            BytesPerSector = 512,
        };

        var disk = LocalSystemVolume.Read(root, (string path, out LocalSystemVolume.DiskSpaceInformation result) =>
        {
            if (path != root) throw new Exception("Disk space must be queried at the system volume root.");
            result = info;
            return 0;
        });
        if (disk is not { TotalBytes: 81_920_000_000, FreeBytes: 32_768_000_000 } || disk.Name != root.TrimEnd('\\'))
            throw new Exception("System volume with a caller quota must use both volume-wide allocation counts, converted to bytes.");

        if (LocalSystemVolume.Read(root, (string _, out LocalSystemVolume.DiskSpaceInformation result) =>
            {
                result = info;
                return unchecked((int)0x80070005);
            }) is not null)
            throw new Exception("Failed disk space queries must not display a reading.");

        info.ActualAvailableAllocationUnits = info.ActualTotalAllocationUnits + 1;
        if (LocalSystemVolume.Read(root, Reply) is not null)
            throw new Exception("Invalid allocation counts must not display a reading.");
        info.ActualAvailableAllocationUnits = 0;
        if (LocalSystemVolume.Read(root, Reply) is not { FreeBytes: 0, TotalBytes: 81_920_000_000 })
            throw new Exception("A full volume must still display capacity.");
        info.ActualTotalAllocationUnits = ulong.MaxValue;
        if (LocalSystemVolume.Read(root, Reply) is not null)
            throw new Exception("Overflowing disk sizes must not display a reading.");

        if (OperatingSystem.IsWindows() && LocalSystemVolume.Read() is not { TotalBytes: > 0, FreeBytes: >= 0 })
            throw new Exception("The native system-volume query did not return a valid capacity.");

        Console.WriteLine("System volume uses matched quota-independent allocation counts; invalid readings stay unavailable.");
        if (OperatingSystem.IsWindows()) Console.WriteLine("Native Windows system-volume query returned a valid reading.");

        int Reply(string _, out LocalSystemVolume.DiskSpaceInformation result)
        {
            result = info;
            return 0;
        }
    }
}