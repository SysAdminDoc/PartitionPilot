using System.Text.Json.Serialization;

namespace PartitionPilot;

public class PhysicalDiskInfo
{
    public string DeviceId { get; set; } = "";
    public string FriendlyName { get; set; } = "";
    public string SerialNumber { get; set; } = "";
    public string FirmwareVersion { get; set; } = "";
    public string MediaType { get; set; } = "Unknown"; // "HDD", "SSD", "Unknown"
    public string BusType { get; set; } = "";           // "NVMe", "SATA", "USB", etc.
    public long Size { get; set; }
    public int LogicalSectorSize { get; set; }
    public int PhysicalSectorSize { get; set; }
    /// <summary>Windows' health value as data ("Healthy", "Warning", "Unhealthy", "Unknown"). The window shows <see cref="HealthStatusDisplay"/>.</summary>
    public string HealthStatus { get; set; } = "";
    public string OperationalStatus { get; set; } = "";

    [JsonIgnore]
    public string HealthStatusDisplay => HealthStatus switch
    {
        "Healthy" => CoreStrings.Get("DiskHealthHealthy"),
        "Warning" => CoreStrings.Get("DiskHealthWarning"),
        "Unhealthy" => CoreStrings.Get("DiskHealthUnhealthy"),
        "Unknown" => CoreStrings.Get("DiskHealthUnknown"),
        var other => other
    };

    /// <summary>"HDD" and "SSD" read the same everywhere; only "Unknown" needs translating.</summary>
    [JsonIgnore]
    public string MediaTypeDisplay => MediaType == "Unknown" ? CoreStrings.Get("DiskHealthUnknown") : MediaType;

    public string DisplayText =>
        CoreStrings.Format("PhysicalDiskDisplay", FriendlyName, SizeUtil.Format(Size), MediaTypeDisplay, BusType, HealthStatusDisplay);

    /// <summary>The disk pickers show this through the localized converter, which reads it again after a language switch.</summary>
    public override string ToString() => DisplayText;
}
