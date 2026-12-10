using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;
using RaGUI.Core.Robocopy;

namespace RaGUI.Core.Hardware;

/// <summary>
/// Deterministically works out what kind of storage a path lives on: NVMe/SATA SSD, hard drive, USB, SD card,
/// network (with link speed) … No admin rights needed, no benchmarks involved.
/// </summary>
public static class DriveProbe
{
    public static DriveProfile Probe(string path)
    {
        var existing = NearestExisting(path);
        var full = existing ?? path;

        // Mapped network drive → its UNC path
        string? unc = RoboCommand.IsUnc(full) ? full : null;
        if (unc is null && full.Length >= 2 && full[1] == ':')
        {
            var root2 = full.Substring(0, 2);
            if (StorageNative.GetDriveType(root2 + "\\") == StorageNative.DRIVE_REMOTE)
            {
                var sb = new StringBuilder(1024);
                int len = sb.Capacity;
                if (StorageNative.WNetGetConnection(root2, sb, ref len) == 0)
                    unc = sb.ToString() + full.Substring(2);
            }
        }

        var volRoot = VolumePath(full);
        var vol = ReadVolume(volRoot);

        if (unc is not null)
            return ProbeNetwork(path, volRoot, unc, vol);

        uint driveType = StorageNative.GetDriveType(volRoot);
        int[] disks = Array.Empty<int>();
        var guidSb = new StringBuilder(64);
        if (StorageNative.GetVolumeNameForVolumeMountPoint(volRoot, guidSb, guidSb.Capacity))
            disks = StorageNative.GetDiskNumbers(guidSb.ToString().TrimEnd('\\'));
        else if (volRoot.Length >= 2 && volRoot[1] == ':')
            disks = StorageNative.GetDiskNumbers(@"\\.\" + volRoot.Substring(0, 2));

        // A volume can span several disks; the slowest one decides.
        var perDisk = disks.Select(d => (disk: d, desc: StorageNative.GetDeviceDescriptor(d), seek: StorageNative.GetSeekPenalty(d), trim: StorageNative.GetTrim(d)))
            .ToList();
        var worst = perDisk
            .Select(p => (p, cls: Classify(driveType, p.desc, p.seek)))
            .OrderBy(x => x.cls.TypicalMBps())
            .FirstOrDefault();

        DeviceClass cls = worst.p.desc is null ? ClassifyByDriveType(driveType) : worst.cls;
        var desc = worst.p.desc;
        string model = desc is null ? "" : string.Join(" ", new[] { desc.Vendor, desc.Product }.Where(s => s.Length > 0)).Trim();
        string deviceId = desc is not null && (desc.Serial.Length > 0 || model.Length > 0)
            ? $"disk:{Clean(model)}:{ShortHash(desc.Serial)}"
            : $"vol:{vol.serial:X8}";

        return new DriveProfile
        {
            Path = path,
            VolumeRoot = volRoot,
            Class = cls,
            DeviceId = deviceId,
            Model = model,
            Bus = desc is null ? "" : StorageNative.BusName(desc.BusType),
            SeekPenalty = worst.p.seek,
            Trim = worst.p.trim,
            Removable = desc?.Removable ?? driveType == StorageNative.DRIVE_REMOVABLE,
            DiskNumbers = disks,
            FileSystem = vol.fs,
            VolumeLabel = vol.label,
            VolumeSerial = vol.serial,
            ClusterSize = vol.cluster,
            FreeBytes = vol.free,
            TotalBytes = vol.total,
        };
    }

    internal static DeviceClass Classify(uint driveType, StorageNative.DeviceDescriptor? d, bool? seekPenalty)
    {
        if (d is null) return ClassifyByDriveType(driveType);
        switch (d.BusType)
        {
            case 17: return DeviceClass.NvmeSsd;
            case 12: case 13: return DeviceClass.SdCard;
            case 7:
                if (seekPenalty == true) return DeviceClass.UsbHdd;
                if (d.Removable || driveType == StorageNative.DRIVE_REMOVABLE) return DeviceClass.UsbFlash;
                return seekPenalty == false ? DeviceClass.UsbSsd : DeviceClass.UsbHdd; // unknown → assume the slower
            case 14: case 15: return DeviceClass.Virtual;
            case 2: return DeviceClass.Optical;
        }
        if (driveType == StorageNative.DRIVE_CDROM) return DeviceClass.Optical;
        if (driveType == StorageNative.DRIVE_RAMDISK) return DeviceClass.RamDisk;
        return seekPenalty switch
        {
            true => DeviceClass.Hdd,
            false => DeviceClass.SataSsd,
            _ => DeviceClass.Hdd, // device doesn't say: be conservative (fewer threads)
        };
    }

    private static DeviceClass ClassifyByDriveType(uint driveType) => driveType switch
    {
        StorageNative.DRIVE_REMOVABLE => DeviceClass.UsbFlash,
        StorageNative.DRIVE_CDROM => DeviceClass.Optical,
        StorageNative.DRIVE_RAMDISK => DeviceClass.RamDisk,
        StorageNative.DRIVE_REMOTE => DeviceClass.NetworkUnknown,
        _ => DeviceClass.Unknown,
    };

    private static DriveProfile ProbeNetwork(string path, string volRoot, string unc, (string fs, string label, uint serial, long cluster, long free, long total) vol)
    {
        var server = unc.TrimStart('\\').Split('\\')[0];
        string? ifName = null;
        long speed = 0;
        bool wifi = false;
        bool resolved = false;
        try
        {
            var addrTask = Dns.GetHostAddressesAsync(server);
            if (addrTask.Wait(TimeSpan.FromSeconds(2)))
            {
                var v4 = addrTask.Result.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork);
                if (v4 is not null)
                {
                    resolved = true;
                    if (IPAddress.IsLoopback(v4))
                    {
                        ifName = "Loopback";
                    }
                    else if (StorageNative.GetBestInterface(BitConverter.ToUInt32(v4.GetAddressBytes(), 0), out var idx) == 0)
                    {
                        foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
                        {
                            var p = ni.GetIPProperties().GetIPv4Properties();
                            if (p is null || p.Index != idx) continue;
                            ifName = ni.Name;
                            speed = ni.Speed;
                            wifi = ni.NetworkInterfaceType == NetworkInterfaceType.Wireless80211;
                            break;
                        }
                    }
                }
            }
        }
        catch (Exception) { /* name resolution failed: unknown network */ }

        DeviceClass cls =
            !resolved ? DeviceClass.NetworkUnknown :
            ifName == "Loopback" ? DeviceClass.NetworkFast :
            wifi ? DeviceClass.NetworkWifi :
            speed >= 2_500_000_000 ? DeviceClass.NetworkFast :
            speed >= 1_000_000_000 ? DeviceClass.NetworkGigabit :
            speed > 0 ? DeviceClass.NetworkSlow :
            DeviceClass.NetworkUnknown;

        return new DriveProfile
        {
            Path = path,
            VolumeRoot = volRoot,
            Class = cls,
            DeviceId = $"net:{server.ToLowerInvariant()}:{(wifi ? "wifi" : "wired")}",
            UncPath = unc,
            Server = server,
            InterfaceName = ifName,
            LinkSpeedBitsPerSec = speed,
            Wireless = wifi,
            FileSystem = vol.fs,
            VolumeLabel = vol.label,
            VolumeSerial = vol.serial,
            ClusterSize = vol.cluster,
            FreeBytes = vol.free,
            TotalBytes = vol.total,
        };
    }

    /// <summary>Probes source and target in parallel (network lookups can take a moment).</summary>
    public static async Task<(DriveProfile source, DriveProfile target)> ProbePairAsync(string source, string target)
    {
        var a = Task.Run(() => Probe(source));
        var b = Task.Run(() => Probe(target));
        await Task.WhenAll(a, b).ConfigureAwait(false);
        return (a.Result, b.Result);
    }

    /// <summary>All drive letters, for the drive bar and the hardware debug view.</summary>
    public static IReadOnlyList<DriveProfile> ProbeAllDrives() =>
        DriveInfo.GetDrives()
            .Where(d => d.DriveType != DriveType.NoRootDirectory)
            .Select(d => { try { return d.IsReady ? Probe(d.RootDirectory.FullName) : null; } catch (Exception) { return null; } })
            .Where(p => p is not null)
            .Cast<DriveProfile>()
            .ToList();

    private static string? NearestExisting(string path)
    {
        try
        {
            var p = Path.GetFullPath(path);
            while (!string.IsNullOrEmpty(p))
            {
                if (Directory.Exists(p) || File.Exists(p)) return p;
                var parent = Path.GetDirectoryName(p);
                if (parent == p) break;
                p = parent!;
            }
        }
        catch (Exception) { }
        return null;
    }

    private static string VolumePath(string path)
    {
        var sb = new StringBuilder(1024);
        if (StorageNative.GetVolumePathName(path, sb, sb.Capacity)) return sb.ToString();
        try { return Path.GetPathRoot(path) ?? path; } catch (Exception) { return path; }
    }

    private static (string fs, string label, uint serial, long cluster, long free, long total) ReadVolume(string root)
    {
        var label = new StringBuilder(261);
        var fs = new StringBuilder(261);
        string fsName = "", labelText = "";
        uint serial = 0;
        if (StorageNative.GetVolumeInformation(root, label, label.Capacity, out serial, out _, out _, fs, fs.Capacity))
        {
            fsName = fs.ToString();
            labelText = label.ToString();
        }
        long cluster = 0;
        if (StorageNative.GetDiskFreeSpace(root, out var spc, out var bps, out _, out _)) cluster = (long)spc * bps;
        long free = 0, total = 0;
        if (Native.NativeMethods.GetDiskFreeSpaceEx(root, out var avail, out var tot, out _))
        {
            free = (long)avail;
            total = (long)tot;
        }
        return (fsName, labelText, serial, cluster, free, total);
    }

    /// <summary>Serial numbers are only needed to tell disks apart; keep a short hash, not the serial itself.</summary>
    private static string ShortHash(string s)
    {
        using var sha = System.Security.Cryptography.SHA256.Create();
        var h = sha.ComputeHash(Encoding.UTF8.GetBytes(s.Trim()));
        return BitConverter.ToString(h, 0, 5).Replace("-", "").ToLowerInvariant();
    }

    private static string Clean(string s) => new string(s.Where(c => char.IsLetterOrDigit(c) || c == '-' || c == '_').ToArray());
}
