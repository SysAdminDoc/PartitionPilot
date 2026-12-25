using System.Text.Json.Serialization;

namespace PartitionPilot;

public class DiskInfo
{
    public int Number { get; set; }
    public string FriendlyName { get; set; } = "";
    /// <summary>MSFT_Disk.Manufacturer; many NVMe and USB drives leave it blank and put the maker in <see cref="Model"/>.</summary>
    public string Manufacturer { get; set; } = "";
    public string Model { get; set; } = "";
    public long Size { get; set; }
    public string PartitionStyle { get; set; } = ""; // "MBR", "GPT", "RAW"
    /// <summary>The MBR disk signature (MSFT_Disk.Signature), or null on a GPT or RAW disk.</summary>
    public uint? Signature { get; set; }
    public string UniqueId { get; set; } = "";
    public string SerialNumber { get; set; } = "";
    public string Path { get; set; } = "";
    public string BusType { get; set; } = "";
    public string Location { get; set; } = "";
    public int LogicalSectorSize { get; set; } = DiskGeometry.DefaultLogicalSectorSize;
    public long LargestFreeExtent { get; set; }
    public int NumberOfPartitions { get; set; }
    /// <summary>Windows has the disk offline, for example after a disk ID collision with another disk.</summary>
    public bool IsOffline { get; set; }
    public string StoragePoolName { get; set; } = "";
    public string StoragePoolHealth { get; set; } = "";
    public string StoragePoolStatus { get; set; } = "";
    public bool StoragePoolReadOnly { get; set; }
    public bool IsPooled => !string.IsNullOrEmpty(StoragePoolName);
    public bool IsRaw => PartitionStyle.Equals("RAW", StringComparison.OrdinalIgnoreCase);
    [JsonIgnore]
    public bool HasStableIdentity => !string.IsNullOrWhiteSpace(UniqueId) ||
                                     !string.IsNullOrWhiteSpace(SerialNumber) ||
                                     !string.IsNullOrWhiteSpace(Path);
    [JsonIgnore]
    public string DisplayText => IsPooled
        ? CoreStrings.Format("DiskDisplayPooled", Number, FriendlyName, SizeUtil.Format(Size), PartitionStyle, StoragePoolName)
        : CoreStrings.Format("DiskDisplay", Number, FriendlyName, SizeUtil.Format(Size), PartitionStyle);

    /// <summary>The disk pickers show this through the localized converter, which reads it again after a language switch.</summary>
    public override string ToString() => DisplayText;

    [JsonIgnore]
    public string IdentitySummary => ToIdentitySnapshot().StableIdentityText;
    [JsonIgnore]
    public string ConfirmationSummary => $"{DisplayText}{Environment.NewLine}{IdentitySummary}";
    public DiskIdentitySnapshot ToIdentitySnapshot() => DiskIdentitySnapshot.FromDisk(this);
}

public class DiskIdentitySnapshot
{
    public int DiskNumber { get; set; }
    public string FriendlyName { get; set; } = "";
    public long Size { get; set; }
    public string PartitionStyle { get; set; } = "";
    public string UniqueId { get; set; } = "";
    public string SerialNumber { get; set; } = "";
    public string Path { get; set; } = "";
    public string BusType { get; set; } = "";
    public string Location { get; set; } = "";

    [JsonIgnore]
    public bool HasStableIdentity => !string.IsNullOrWhiteSpace(UniqueId) ||
                                     !string.IsNullOrWhiteSpace(SerialNumber) ||
                                     !string.IsNullOrWhiteSpace(Path);

    [JsonIgnore]
    public string Summary => CoreStrings.Format("IdentitySummary", DiskNumber, FriendlyName, SizeUtil.Format(Size), PartitionStyle);

    [JsonIgnore]
    public string StableIdentityText
    {
        get
        {
            // The labels follow the interface language; support files build this inside CoreStrings.InEnglish.
            var parts = new List<string>();
            AddPart(parts, "IdentityLabelUniqueId", UniqueId);
            AddPart(parts, "IdentityLabelSerial", SerialNumber);
            AddPart(parts, "IdentityLabelPath", Path);
            AddPart(parts, "IdentityLabelBus", BusType);
            AddPart(parts, "IdentityLabelLocation", Location);
            return parts.Count == 0
                ? CoreStrings.Get("IdentityStableUnavailable")
                : CoreStrings.Format("IdentityStable", string.Join("; ", parts));
        }
    }

    [JsonIgnore]
    public string ConfirmationSummary => $"{Summary}{Environment.NewLine}{StableIdentityText}";

    public static DiskIdentitySnapshot FromDisk(DiskInfo disk)
    {
        ArgumentNullException.ThrowIfNull(disk);
        return new DiskIdentitySnapshot
        {
            DiskNumber = disk.Number,
            FriendlyName = disk.FriendlyName,
            Size = disk.Size,
            PartitionStyle = disk.PartitionStyle,
            UniqueId = disk.UniqueId,
            SerialNumber = disk.SerialNumber,
            Path = disk.Path,
            BusType = disk.BusType,
            Location = disk.Location
        };
    }

    public bool Matches(DiskInfo? currentDisk, out string mismatch)
    {
        if (currentDisk is null)
        {
            mismatch = CoreStrings.Format("IdentityNotConnected", DiskNumber);
            return false;
        }

        var mismatches = new List<string>();
        if (DiskNumber != currentDisk.Number)
            mismatches.Add(CoreStrings.Format("IdentityNumberChanged", DiskNumber, currentDisk.Number));
        if (Size > 0 && currentDisk.Size > 0 && Size != currentDisk.Size)
            mismatches.Add(CoreStrings.Format("IdentitySizeChanged", SizeUtil.Format(Size), SizeUtil.Format(currentDisk.Size)));
        CompareStableField(mismatches, "IdentityLabelUniqueId", UniqueId, currentDisk.UniqueId);
        CompareStableField(mismatches, "IdentityLabelSerial", SerialNumber, currentDisk.SerialNumber);
        CompareStableField(mismatches, "IdentityLabelPath", Path, currentDisk.Path);

        if (HasStableIdentity && !currentDisk.HasStableIdentity)
            mismatches.Add(CoreStrings.Get("IdentityNoLongerStable"));

        if (mismatches.Count == 0)
        {
            mismatch = "";
            return true;
        }

        mismatch = string.Join("; ", mismatches.Distinct(StringComparer.OrdinalIgnoreCase));
        return false;
    }

    public async Task VerifyCurrentAsync(IWmiDiskService wmiService)
    {
        var disks = await wmiService.GetDisksAsync();
        var current = disks.FirstOrDefault(d => d.Number == DiskNumber);
        if (!Matches(current, out var mismatch))
            throw new InvalidOperationException(CoreStrings.Format("IdentityChanged", mismatch));
    }

    private static void AddPart(List<string> parts, string labelKey, string value)
    {
        if (!string.IsNullOrWhiteSpace(value))
            parts.Add($"{CoreStrings.Get(labelKey)}={TrimForDisplay(value.Trim())}");
    }

    private static void CompareStableField(List<string> mismatches, string labelKey, string expected, string actual)
    {
        if (string.IsNullOrWhiteSpace(expected))
            return;

        var label = CoreStrings.Get(labelKey);

        if (string.IsNullOrWhiteSpace(actual))
        {
            mismatches.Add(CoreStrings.Format("IdentityFieldMissing", label, TrimForDisplay(expected)));
            return;
        }

        if (!string.Equals(expected.Trim(), actual.Trim(), StringComparison.OrdinalIgnoreCase))
            mismatches.Add(CoreStrings.Format("IdentityFieldChanged", label, TrimForDisplay(expected), TrimForDisplay(actual)));
    }

    private static string TrimForDisplay(string value)
    {
        const int max = 96;
        return value.Length <= max ? value : value[..(max - 3)] + "...";
    }
}
