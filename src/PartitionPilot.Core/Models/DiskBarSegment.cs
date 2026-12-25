namespace PartitionPilot;

public class DiskBarSegment
{
    public string Type { get; set; } = "";
    public long SizeBytes { get; set; }
    public string Label { get; set; } = "";
    public string ColorHex { get; set; } = "#888888";
    public double Proportion { get; set; }
    public string SizeText => SizeUtil.Format(SizeBytes);

    /// <summary>The partition this segment draws, or null for unallocated space.</summary>
    public PartitionInfo? Partition { get; set; }

    // Read again each time the disk map redraws, so a language switch reaches the map's text.
    public string LabelDisplay => Partition?.PartitionDisplay ??
        (Type == "Unallocated" ? PartitionWords.Type(Type) : Label);

    public string TypeDisplay => PartitionWords.Type(Type);
}
