using System;
using System.Collections.Generic;
using System.Linq;

namespace RaGUI.Core.Hardware;

public enum DeviceClass
{
    Unknown,
    NvmeSsd,
    SataSsd,
    Hdd,
    UsbFlash,
    UsbSsd,
    UsbHdd,
    SdCard,
    Optical,
    RamDisk,
    Virtual,
    NetworkFast,   // >= 2.5 Gbit/s wired
    NetworkGigabit,
    NetworkSlow,   // < 1 Gbit/s wired
    NetworkWifi,
    NetworkUnknown,
}

public static class DeviceClassInfo
{
    public static bool IsNetwork(this DeviceClass c) =>
        c is DeviceClass.NetworkFast or DeviceClass.NetworkGigabit or DeviceClass.NetworkSlow or DeviceClass.NetworkWifi or DeviceClass.NetworkUnknown;

    public static bool IsSpinning(this DeviceClass c) => c is DeviceClass.Hdd or DeviceClass.UsbHdd or DeviceClass.Optical;

    public static bool IsFlashSlow(this DeviceClass c) => c is DeviceClass.UsbFlash or DeviceClass.SdCard;

    public static string DisplayName(this DeviceClass c) => c switch
    {
        DeviceClass.NvmeSsd => "NVMe SSD",
        DeviceClass.SataSsd => "SSD",
        DeviceClass.Hdd => "Hard drive",
        DeviceClass.UsbFlash => "USB stick",
        DeviceClass.UsbSsd => "USB SSD",
        DeviceClass.UsbHdd => "USB hard drive",
        DeviceClass.SdCard => "SD card",
        DeviceClass.Optical => "Optical drive",
        DeviceClass.RamDisk => "RAM disk",
        DeviceClass.Virtual => "Virtual disk",
        DeviceClass.NetworkFast => "Fast network",
        DeviceClass.NetworkGigabit => "Gigabit network",
        DeviceClass.NetworkSlow => "Slow network",
        DeviceClass.NetworkWifi => "Wi-Fi network",
        DeviceClass.NetworkUnknown => "Network",
        _ => "Unknown drive",
    };

    /// <summary>Rough sequential speed class (MB/s) used only to order things and sanity-check benchmarks.</summary>
    public static double TypicalMBps(this DeviceClass c) => c switch
    {
        DeviceClass.NvmeSsd => 2500,
        DeviceClass.RamDisk => 5000,
        DeviceClass.SataSsd => 500,
        DeviceClass.UsbSsd => 400,
        DeviceClass.Virtual => 400,
        DeviceClass.NetworkFast => 600,
        DeviceClass.Hdd => 180,
        DeviceClass.UsbHdd => 120,
        DeviceClass.NetworkGigabit => 110,
        DeviceClass.NetworkWifi => 40,
        DeviceClass.NetworkSlow => 11,
        DeviceClass.UsbFlash => 30,
        DeviceClass.SdCard => 30,
        DeviceClass.Optical => 10,
        _ => 100,
    };
}

/// <summary>Everything RaGUI found out about where a path lives.</summary>
public sealed class DriveProfile
{
    public string Path { get; init; } = "";
    /// <summary>"C:\", "D:\mount\", or "\\server\share\".</summary>
    public string VolumeRoot { get; init; } = "";
    public DeviceClass Class { get; init; }
    /// <summary>Stable id of the physical device (or network server) — key for the tuning cache.</summary>
    public string DeviceId { get; init; } = "";
    public string Model { get; init; } = "";
    public string Bus { get; init; } = "";
    public bool? SeekPenalty { get; init; }
    public bool? Trim { get; init; }
    public bool Removable { get; init; }
    public IReadOnlyList<int> DiskNumbers { get; init; } = Array.Empty<int>();
    public string FileSystem { get; init; } = "";
    public string VolumeLabel { get; init; } = "";
    public uint VolumeSerial { get; init; }
    public long ClusterSize { get; init; }
    public long FreeBytes { get; init; }
    public long TotalBytes { get; init; }

    // Network
    public string? UncPath { get; init; }
    public string? Server { get; init; }
    public string? InterfaceName { get; init; }
    public long LinkSpeedBitsPerSec { get; init; }
    public bool Wireless { get; init; }

    public bool IsNetwork => Class.IsNetwork();
    public bool IsFat => FileSystem.Equals("FAT32", StringComparison.OrdinalIgnoreCase) || FileSystem.Equals("FAT", StringComparison.OrdinalIgnoreCase);

    /// <summary>Largest file this file system can hold, or null if effectively unlimited.</summary>
    public long? MaxFileSize => IsFat ? 4L * 1024 * 1024 * 1024 - 1 : null;

    public bool SharesDiskWith(DriveProfile other) =>
        !IsNetwork && !other.IsNetwork && DiskNumbers.Count > 0 && DiskNumbers.Intersect(other.DiskNumbers).Any();

    public bool SameVolumeAs(DriveProfile other) =>
        string.Equals(VolumeRoot, other.VolumeRoot, StringComparison.OrdinalIgnoreCase) && VolumeSerial == other.VolumeSerial;

    /// <summary>Short one-liner like "NVMe SSD · Samsung SSD 990 PRO 4TB · NTFS".</summary>
    public string Summary
    {
        get
        {
            var parts = new List<string> { Class.DisplayName() };
            if (IsNetwork)
            {
                if (Server is not null) parts.Add(Server);
                if (LinkSpeedBitsPerSec > 0) parts.Add(FormatLink(LinkSpeedBitsPerSec));
            }
            else if (Model.Length > 0) parts.Add(Model);
            if (FileSystem.Length > 0) parts.Add(FileSystem);
            return string.Join(" · ", parts);
        }
    }

    public static string FormatLink(long bps) =>
        bps >= 1_000_000_000 ? $"{bps / 1e9:0.#} Gbit/s" : $"{bps / 1e6:0} Mbit/s";

    public override string ToString() => $"{Path} → {Summary} [{DeviceId}]";
}
