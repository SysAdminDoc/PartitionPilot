namespace PartitionPilot;

public class AlignmentInfo
{
    public int DiskNumber { get; set; }
    public int PartitionNumber { get; set; }
    public char? DriveLetter { get; set; }
    public long Offset { get; set; }
    public bool IsAligned { get; set; }

    /// <summary>English status kept for the CLI and the HTML report. The window shows <see cref="StatusDisplay"/>.</summary>
    public string Status { get; set; } = "";

    public string PartitionDisplay => CoreStrings.Format("AlignmentPartition", DiskNumber, PartitionNumber);
    public string LetterDisplay => DriveLetter.HasValue ? $"{DriveLetter}:" : "—";
    public string OffsetDisplay => CoreStrings.Format("AlignmentOffsetBytes", Offset.ToString("N0"));
    /// <summary>English, for pp.exe's table and the HTML report. The window shows <see cref="IsAligned"/> through its localized converter.</summary>
    public string AlignedDisplay => IsAligned ? "Yes" : "No";

    public string StatusDisplay => IsAligned
        ? CoreStrings.Get("AlignmentStatusAligned")
        : CoreStrings.Format("AlignmentStatusMisaligned", Offset);
}
