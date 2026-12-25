using System.IO;
using System.Text.Json.Serialization;

namespace PartitionPilot;

public class PartitionSnapshot
{
    public string FilePath { get; set; } = "";
    public string Timestamp { get; set; } = "";
    public int DiskNumber { get; set; }
    public string DiskName { get; set; } = "";
    public long DiskSize { get; set; }
    public string PartitionStyle { get; set; } = "";
    public DiskIdentitySnapshot? DiskIdentity { get; set; }
    public List<PartitionSnapshotPartition> Partitions { get; set; } = new();

    public string FileName => string.IsNullOrWhiteSpace(FilePath) ? "" : Path.GetFileName(FilePath);
    public DateTimeOffset? CapturedAt => DateTimeOffset.TryParse(Timestamp, out var parsed) ? parsed : null;
    public string CapturedAtText => CapturedAt?.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss") ?? "Unknown time";
    public DiskIdentitySnapshot EffectiveDiskIdentity => DiskIdentity ?? new DiskIdentitySnapshot
    {
        DiskNumber = DiskNumber,
        FriendlyName = DiskName,
        Size = DiskSize,
        PartitionStyle = PartitionStyle
    };
    public string DiskSummary => EffectiveDiskIdentity.Summary;
    public string PartitionCountText => Partitions.Count == 1 ? "1 partition" : $"{Partitions.Count} partitions";

    // The snapshot list's columns in the interface language; the English members above stay for pp.
    [JsonIgnore]
    public string CapturedAtDisplay =>
        CapturedAt?.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss") ?? CoreStrings.Get("SnapshotUnknownTime");

    [JsonIgnore]
    public string PartitionCountDisplay => Partitions.Count == 1
        ? CoreStrings.Get("SnapshotPartitionCountOne")
        : CoreStrings.Format("SnapshotPartitionCount", Partitions.Count);
}

public class PartitionSnapshotPartition
{
    public int PartitionNumber { get; set; }
    public string? DriveLetter { get; set; }
    public string Label { get; set; } = "";
    public long Size { get; set; }
    public long Offset { get; set; }
    public string Type { get; set; } = "";
    public string FileSystem { get; set; } = "";
    public bool IsBoot { get; set; }
    public bool IsSystem { get; set; }
    public bool IsActive { get; set; }
    public bool IsHidden { get; set; }

    public string LetterDisplay => string.IsNullOrWhiteSpace(DriveLetter) ? "-" : $"{DriveLetter}:";
    public string SizeText => SizeUtil.Format(Size);
    public string OffsetText => SizeUtil.Format(Offset);
    public string RoleText => BuildRoles(translate: false);

    [JsonIgnore]
    public string RoleDisplay => BuildRoles(translate: true);

    [JsonIgnore]
    public string TypeDisplay => PartitionWords.Type(Type);

    private string BuildRoles(bool translate)
    {
        var roles = new List<string>();
        void AddRole(string role) => roles.Add(translate ? PartitionWords.Flag(role) : role);
        if (IsBoot) AddRole("Boot");
        if (IsSystem) AddRole("System");
        if (IsActive) AddRole("Active");
        if (IsHidden) AddRole("Hidden");
        if (roles.Count > 0)
            return string.Join(", ", roles);
        return translate ? TypeDisplay : Type;
    }
}
