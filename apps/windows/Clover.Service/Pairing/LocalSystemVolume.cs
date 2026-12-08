using System.Runtime.InteropServices;

namespace Clover.Service.Pairing;

internal sealed record LocalSystemVolume(string Name, long TotalBytes, long FreeBytes)
{
    internal delegate int DiskSpaceQuery(string root, out DiskSpaceInformation info);

    [StructLayout(LayoutKind.Sequential)]
    internal struct DiskSpaceInformation
    {
        internal ulong ActualTotalAllocationUnits;
        internal ulong ActualAvailableAllocationUnits;
        private ulong ActualPoolUnavailableAllocationUnits;
        internal ulong CallerTotalAllocationUnits;
        internal ulong CallerAvailableAllocationUnits;
        private ulong CallerPoolUnavailableAllocationUnits;
        private ulong UsedAllocationUnits;
        private ulong TotalReservedAllocationUnits;
        private ulong VolumeStorageReserveAllocationUnits;
        private ulong AvailableCommittedAllocationUnits;
        private ulong PoolAvailableAllocationUnits;
        internal uint SectorsPerAllocationUnit;
        internal uint BytesPerSector;
    }

    internal static LocalSystemVolume? Read() => Path.GetPathRoot(Environment.SystemDirectory) is { Length: > 0 } root &&
        new DriveInfo(root).DriveType == DriveType.Fixed ? Read(root, GetDiskSpaceInformationW) : null;

    internal static LocalSystemVolume? Read(string root, DiskSpaceQuery query)
    {
        // GetDiskFreeSpaceExW reports a caller-scoped total. The Actual* fields here
        // report both counts for the volume, even when the caller has a quota.
        if (query(root, out var info) != 0) return null;
        ulong bytesPerUnit = (ulong)info.SectorsPerAllocationUnit * info.BytesPerSector;
        if (bytesPerUnit == 0 || info.ActualTotalAllocationUnits == 0 ||
            info.ActualTotalAllocationUnits > (ulong)long.MaxValue / bytesPerUnit ||
            info.ActualAvailableAllocationUnits > info.ActualTotalAllocationUnits) return null;

        return new(root.TrimEnd('\\'), (long)(info.ActualTotalAllocationUnits * bytesPerUnit),
            (long)(info.ActualAvailableAllocationUnits * bytesPerUnit));
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetDiskSpaceInformationW(string root, out DiskSpaceInformation info);
}