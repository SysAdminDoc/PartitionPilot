using System.Text.Json.Serialization;

namespace PartitionPilot;

public class SmartReading
{
    public DateTimeOffset Timestamp { get; set; }
    public int? Temperature { get; set; }
    public int? Wear { get; set; }
    public long? ReallocatedSectors { get; set; }
    public long? PendingSectors { get; set; }
    public long? PowerOnHours { get; set; }
    public long? TotalBytesWritten { get; set; }
    public int? NvmeAvailableSpare { get; set; }
    public long? NvmeMediaErrors { get; set; }

    public static SmartReading FromSmartData(SmartData data) => new()
    {
        Timestamp = DateTimeOffset.UtcNow,
        Temperature = data.Temperature,
        Wear = data.Wear,
        ReallocatedSectors = data.ReallocatedSectors,
        PendingSectors = data.PendingSectors,
        PowerOnHours = data.PowerOnHours,
        TotalBytesWritten = data.TotalBytesWritten,
        NvmeAvailableSpare = data.NvmeAvailableSpare,
        NvmeMediaErrors = data.NvmeMediaErrors
    };
}

/// <summary>
/// A SMART trend. The plain members are English for the HTML report and the log; the window shows the
/// <c>*Display</c> twins, which read the interface language each time, so a language switch only has to
/// redraw the rows.
/// </summary>
public class SmartTrend
{
    public string Attribute { get; set; } = "";
    public string Direction { get; set; } = "Stable";
    public string Severity { get; set; } = "Info";
    public string Message { get; set; } = "";

    internal string? AttributeKey { get; init; }
    internal string? MessageKey { get; init; }
    internal object?[] MessageArgs { get; init; } = [];

    [JsonIgnore]
    public string AttributeDisplay => AttributeKey is null ? Attribute : CoreStrings.Get(AttributeKey);
    [JsonIgnore]
    public string DirectionDisplay => Direction is "Increasing" or "Decreasing" or "Stable"
        ? CoreStrings.Get("SmartTrend" + Direction)
        : Direction;
    [JsonIgnore]
    public string SeverityDisplay => SmartAttributeMetadataService.SeverityDisplay(Severity);
    [JsonIgnore]
    public string MessageDisplay => MessageKey is null ? Message : CoreStrings.Format(MessageKey, MessageArgs);

    internal static SmartTrend Create(string attributeKey, string direction, string severity, string messageKey, params object?[] args) => new()
    {
        Attribute = CoreStrings.English(attributeKey),
        AttributeKey = attributeKey,
        Direction = direction,
        Severity = severity,
        Message = CoreStrings.English(messageKey, args),
        MessageKey = messageKey,
        MessageArgs = args
    };
}
