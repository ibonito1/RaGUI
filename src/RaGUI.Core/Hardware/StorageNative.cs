using System;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace RaGUI.Core.Hardware;

/// <summary>Raw Win32 storage queries. All of these work without admin rights (devices are opened with access 0).</summary>
internal static class StorageNative
{
    private const uint FILE_SHARE_READ = 1, FILE_SHARE_WRITE = 2;
    private const uint OPEN_EXISTING = 3;
    private const uint IOCTL_STORAGE_QUERY_PROPERTY = 0x002D1400;
    private const uint IOCTL_VOLUME_GET_VOLUME_DISK_EXTENTS = 0x00560000;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr sec, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle h, uint code, byte[] inBuf, int inSize, byte[] outBuf, int outSize, out int returned, IntPtr overlapped);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern bool GetVolumePathName(string fileName, StringBuilder volumePathName, int bufferLength);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern bool GetVolumeNameForVolumeMountPoint(string mountPoint, StringBuilder volumeName, int bufferLength);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern bool GetVolumeInformation(string root, StringBuilder? volumeName, int volumeNameSize, out uint serial,
        out uint maxComponentLength, out uint fsFlags, StringBuilder? fsName, int fsNameSize);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern bool GetDiskFreeSpace(string root, out uint sectorsPerCluster, out uint bytesPerSector, out uint freeClusters, out uint totalClusters);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    public static extern uint GetDriveType(string root);

    [DllImport("mpr.dll", CharSet = CharSet.Unicode)]
    public static extern int WNetGetConnection(string localName, StringBuilder remoteName, ref int length);

    [DllImport("iphlpapi.dll")]
    public static extern int GetBestInterface(uint destAddr, out uint bestIfIndex);

    public const uint DRIVE_REMOVABLE = 2, DRIVE_FIXED = 3, DRIVE_REMOTE = 4, DRIVE_CDROM = 5, DRIVE_RAMDISK = 6;

    private static SafeFileHandle OpenDevice(string path) =>
        CreateFile(path, 0, FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);

    /// <summary>Physical disk numbers backing a volume, e.g. "\\?\Volume{guid}" → [1].</summary>
    public static int[] GetDiskNumbers(string volumeDevicePath)
    {
        using var h = OpenDevice(volumeDevicePath);
        if (h.IsInvalid) return Array.Empty<int>();
        var outBuf = new byte[8 + 24 * 32];
        if (!DeviceIoControl(h, IOCTL_VOLUME_GET_VOLUME_DISK_EXTENTS, Array.Empty<byte>(), 0, outBuf, outBuf.Length, out _, IntPtr.Zero))
            return Array.Empty<int>();
        int count = BitConverter.ToInt32(outBuf, 0);
        var result = new int[Math.Min(count, 32)];
        for (int i = 0; i < result.Length; i++)
            result[i] = BitConverter.ToInt32(outBuf, 8 + i * 24); // DISK_EXTENT: DiskNumber(4) pad(4) Start(8) Length(8)
        return result;
    }

    public sealed class DeviceDescriptor
    {
        public int BusType;
        public bool Removable;
        public string Vendor = "", Product = "", Serial = "";
    }

    private static byte[]? QueryProperty(SafeFileHandle h, int propertyId, int outSize)
    {
        // STORAGE_PROPERTY_QUERY: PropertyId(4) QueryType(4)=PropertyStandardQuery AdditionalParameters(1)+pad
        var query = new byte[12];
        BitConverter.GetBytes(propertyId).CopyTo(query, 0);
        var outBuf = new byte[outSize];
        return DeviceIoControl(h, IOCTL_STORAGE_QUERY_PROPERTY, query, query.Length, outBuf, outBuf.Length, out var ret, IntPtr.Zero) && ret >= 8
            ? outBuf
            : null;
    }

    public static DeviceDescriptor? GetDeviceDescriptor(int diskNumber)
    {
        using var h = OpenDevice($@"\\.\PhysicalDrive{diskNumber}");
        if (h.IsInvalid) return null;
        var b = QueryProperty(h, 0 /* StorageDeviceProperty */, 1024);
        if (b is null) return null;
        string Str(int offsetField)
        {
            int off = BitConverter.ToInt32(b, offsetField);
            if (off <= 0 || off >= b.Length) return "";
            int end = off;
            while (end < b.Length && b[end] != 0) end++;
            return Encoding.ASCII.GetString(b, off, end - off).Trim();
        }
        return new DeviceDescriptor
        {
            Removable = b[10] != 0,
            Vendor = Str(12),
            Product = Str(16),
            Serial = Str(24),
            BusType = BitConverter.ToInt32(b, 28),
        };
    }

    /// <summary>True for spinning disks, false for SSDs, null when the device doesn't say.</summary>
    public static bool? GetSeekPenalty(int diskNumber)
    {
        using var h = OpenDevice($@"\\.\PhysicalDrive{diskNumber}");
        if (h.IsInvalid) return null;
        var b = QueryProperty(h, 7 /* StorageDeviceSeekPenaltyProperty */, 12);
        return b is null ? null : b[8] != 0;
    }

    public static bool? GetTrim(int diskNumber)
    {
        using var h = OpenDevice($@"\\.\PhysicalDrive{diskNumber}");
        if (h.IsInvalid) return null;
        var b = QueryProperty(h, 8 /* StorageDeviceTrimProperty */, 12);
        return b is null ? null : b[8] != 0;
    }

    public static string BusName(int bus) => bus switch
    {
        1 => "SCSI", 2 => "ATAPI", 3 => "ATA", 4 => "FireWire", 5 => "SSA", 6 => "Fibre Channel", 7 => "USB", 8 => "RAID",
        9 => "iSCSI", 10 => "SAS", 11 => "SATA", 12 => "SD", 13 => "MMC", 14 => "Virtual", 15 => "VHD", 16 => "Storage Spaces",
        17 => "NVMe", 18 => "SCM", 19 => "UFS",
        _ => "Unknown",
    };
}
