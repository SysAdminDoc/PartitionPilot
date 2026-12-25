namespace PartitionPilot;

public class PartitionInfo
{
    public int PartitionNumber { get; set; }
    public char? DriveLetter { get; set; }
    public string Label { get; set; } = "";
    public long Size { get; set; }
    public long FreeSpace { get; set; }
    public string Type { get; set; } = "Basic"; // "Basic", "System", "Recovery", "Reserved"
    public string FileSystem { get; set; } = "";
    public long Offset { get; set; }
    public bool IsBoot { get; set; }
    public bool IsSystem { get; set; }
    public bool IsActive { get; set; }
    public bool IsHidden { get; set; }
    public bool HasPagefile { get; set; }
    public int DiskNumber { get; set; }
    public string EncryptionStatus { get; set; } = "";

    /// <summary>The MBR partition type byte (MSFT_Partition.MbrType), or null on a GPT disk.</summary>
    public int? MbrType { get; set; }

    /// <summary>A logical drive inside an MBR extended partition.</summary>
    public bool IsLogical { get; set; }

    /// <summary>The GPT partition GUID (MSFT_Partition.Guid, "{...}"), empty on an MBR disk.</summary>
    public string Guid { get; set; } = "";

    private static readonly HashSet<string> UnsupportedTypes = new(StringComparer.OrdinalIgnoreCase)
        { "Linux", "Linux Swap", "Linux Home", "Linux Root (x86-64)", "LUKS", "HFS+", "APFS", "LDM Metadata", "LDM Data" };

    public bool IsCritical => IsSystem || IsBoot || Type.Equals("System", StringComparison.OrdinalIgnoreCase) || Type.Equals("Recovery", StringComparison.OrdinalIgnoreCase);

    public bool IsUnsupportedType => UnsupportedTypes.Contains(Type) || (Type.Equals("Unknown", StringComparison.OrdinalIgnoreCase) && !DriveLetter.HasValue);

    public string LetterDisplay => DriveLetter.HasValue ? $"{DriveLetter}:" : "-";

    public string PartitionDisplay
    {
        get
        {
            if (DriveLetter.HasValue && !string.IsNullOrWhiteSpace(Label))
                return $"{DriveLetter}: {Label}";
            if (DriveLetter.HasValue)
                return CoreStrings.Format("PartitionVolumeFallback", DriveLetter);
            return string.IsNullOrWhiteSpace(Label) ? CoreStrings.Format("PartitionNumberFallback", PartitionNumber) : Label;
        }
    }

    /// <summary>The partition grid shows this through the localized converter, which reads it again after a language switch.</summary>
    public override string ToString() => PartitionDisplay;

    public string SizeText => SizeUtil.Format(Size);

    public string FreeText => FreeSpace > 0 ? SizeUtil.Format(FreeSpace) : "-";

    public string FileSystemDisplay => string.IsNullOrWhiteSpace(FileSystem) ? "-" : FileSystem;

    public string Details => BuildDetails(translate: false);

    /// <summary>The partition grid's Status column: <see cref="Details"/> in the interface language.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string DetailsDisplay => BuildDetails(translate: true);

    /// <summary>The partition grid's Type column: <see cref="Type"/> in the interface language.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string TypeDisplay => PartitionWords.Type(Type);

    private string BuildDetails(bool translate)
    {
        var parts = new List<string>();
        void AddFlag(string flag) => parts.Add(translate ? PartitionWords.Flag(flag) : flag);
        if (IsBoot) AddFlag("Boot");
        if (IsSystem) AddFlag("System");
        if (IsActive) AddFlag("Active");
        if (IsHidden) AddFlag("Hidden");
        if (HasPagefile) AddFlag("Pagefile");
        if (!string.IsNullOrEmpty(EncryptionStatus))
            parts.Add(translate ? PartitionWords.BitLocker(EncryptionStatus) : EncryptionStatus);
        if (RefsOnRemovableDisk) parts.Insert(0, CoreStrings.Get("PartitionDetailRefsRemovable"));
        if (parts.Count > 0)
            return string.Join(", ", parts);
        return translate ? TypeDisplay : Type;
    }

    /// <summary>
    /// A ReFS volume on a USB disk or memory card. Windows stops mounting these from the January 2027
    /// security update. The Partitions view sets it from the disk's bus type.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool RefsOnRemovableDisk { get; set; }

    /// <summary>The full warning for the row's tooltip, or null when the partition has none.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? WarningText => RefsOnRemovableDisk ? CoreStrings.Get("RefsRemovableExistingWarning") : null;
}
