using System.Text.Json.Serialization;

namespace PartitionPilot;

public enum HealthStatus { Good, Warning, Critical, Unknown }

public class SmartAttribute
{
    public byte Id { get; set; }
    public string Name { get; set; } = "";
    public int Current { get; set; }
    public int Worst { get; set; }
    public long RawValue { get; set; }
    public string RawDisplay => RawValue.ToString("N0");
    public string DisplayName => SmartAttributeMetadataService.DescribeAttribute(this).Name;
    public string AdvisorySeverity => SmartAttributeMetadataService.DescribeAttribute(this).Severity;
    public string AdvisoryText => SmartAttributeMetadataService.DescribeAttribute(this).Explanation;
    public string Recommendation => SmartAttributeMetadataService.DescribeAttribute(this).Recommendation;
    public string MetadataVersion => SmartAttributeMetadataService.MetadataVersion;
    public bool HasCuratedMetadata => SmartAttributeMetadataService.DescribeAttribute(this).HasCuratedMetadata;
}

public class SmartAdvisory
{
    public string Source { get; set; } = "";
    public string Name { get; set; } = "";
    public string Severity { get; set; } = "";
    public string Detail { get; set; } = "";
    public string Recommendation { get; set; } = "";
    public long? RawValue { get; set; }
    public string MetadataVersion { get; set; } = SmartAttributeMetadataService.MetadataVersion;
}

public class SmartData
{
    public int? Temperature { get; set; }
    public int? Wear { get; set; }
    public long? PowerOnHours { get; set; }
    public long? ReadErrorsTotal { get; set; }
    public long? ReadErrorsCorrected { get; set; }
    public long? WriteErrorsTotal { get; set; }
    public long? WriteErrorsCorrected { get; set; }
    public long? ReadLatencyMax { get; set; }
    public long? WriteLatencyMax { get; set; }

    public long? ReallocatedSectors { get; set; }
    public long? PendingSectors { get; set; }
    public long? PowerCycleCount { get; set; }
    public long? TotalBytesWritten { get; set; }
    public long? TotalBytesRead { get; set; }
    public int? NvmeAvailableSpare { get; set; }
    public long? NvmeMediaErrors { get; set; }
    public long? NvmeUnsafeShutdowns { get; set; }
    public long? NvmeControllerBusyMinutes { get; set; }
    public long? NvmeErrorLogEntries { get; set; }
    public byte? NvmeCriticalWarning { get; set; }

    /// <summary>Highest temperature the drive has ever recorded, from the ATA Device Statistics log.</summary>
    public int? AtaHighestTemperature { get; set; }

    public List<SmartAttribute> AllAttributes { get; set; } = new();
    public string MetadataVersion => SmartAttributeMetadataService.MetadataVersion;
    public IReadOnlyList<SmartAdvisory> Advisories => SmartAttributeMetadataService.BuildAdvisories(this);

    /// <summary>English flag names, kept for pp.exe and the HTML report. The window shows <see cref="CriticalWarningFlagsDisplay"/>.</summary>
    public List<string> CriticalWarningFlags => CriticalWarningKeys().Select(key => CoreStrings.English(key)).ToList();

    [JsonIgnore]
    public List<string> CriticalWarningFlagsDisplay => CriticalWarningKeys().Select(CoreStrings.Get).ToList();

    private List<string> CriticalWarningKeys()
    {
        var keys = new List<string>();
        if (NvmeCriticalWarning is null or 0) return keys;
        var w = NvmeCriticalWarning.Value;
        if ((w & 0x01) != 0) keys.Add("NvmeWarningSpareLow");
        if ((w & 0x02) != 0) keys.Add("NvmeWarningTemperature");
        if ((w & 0x04) != 0) keys.Add("NvmeWarningReliability");
        if ((w & 0x08) != 0) keys.Add("NvmeWarningReadOnly");
        if ((w & 0x10) != 0) keys.Add("NvmeWarningVolatileBackup");
        return keys;
    }

    public HealthStatus Health
    {
        get
        {
            if (Wear is not null && Wear >= 95) return HealthStatus.Critical;
            if (Temperature is not null && Temperature >= 65) return HealthStatus.Critical;
            if (ReallocatedSectors is not null && ReallocatedSectors > 100) return HealthStatus.Critical;
            if (NvmeAvailableSpare is not null && NvmeAvailableSpare <= 5) return HealthStatus.Critical;
            if (Wear is not null && Wear >= 85) return HealthStatus.Warning;
            if (Temperature is not null && Temperature >= 55) return HealthStatus.Warning;
            if (ReallocatedSectors is not null && ReallocatedSectors > 0) return HealthStatus.Warning;
            if (PendingSectors is not null && PendingSectors > 0) return HealthStatus.Warning;
            if (NvmeAvailableSpare is not null && NvmeAvailableSpare <= 20) return HealthStatus.Warning;
            if (NvmeMediaErrors is not null && NvmeMediaErrors > 0) return HealthStatus.Warning;
            if (ReadErrorsTotal is not null && ReadErrorsTotal > 0 && ReadErrorsCorrected != ReadErrorsTotal)
                return HealthStatus.Warning;
            if (WriteErrorsTotal is not null && WriteErrorsTotal > 0 && WriteErrorsCorrected != WriteErrorsTotal)
                return HealthStatus.Warning;
            if (Temperature is null && Wear is null && PowerOnHours is null)
                return HealthStatus.Unknown;
            return HealthStatus.Good;
        }
    }

    /// <summary>English reason, kept for pp.exe and the HTML report. The window shows <see cref="HealthReasonDisplay"/>.</summary>
    public string HealthReason
    {
        get
        {
            var (key, args) = HealthReasonParts();
            return CoreStrings.English(key, args);
        }
    }

    [JsonIgnore]
    public string HealthReasonDisplay
    {
        get
        {
            var (key, args) = HealthReasonParts();
            return CoreStrings.Format(key, args);
        }
    }

    private (string Key, object?[] Args) HealthReasonParts()
    {
        if (Wear is not null && Wear >= 95) return ("HealthReasonWearCritical", [Wear]);
        if (Temperature is not null && Temperature >= 65) return ("HealthReasonTemperatureCritical", [Temperature]);
        if (ReallocatedSectors is not null && ReallocatedSectors > 100) return ("HealthReasonReallocatedCritical", [ReallocatedSectors]);
        if (NvmeAvailableSpare is not null && NvmeAvailableSpare <= 5) return ("HealthReasonSpareCritical", [NvmeAvailableSpare]);
        if (Wear is not null && Wear >= 85) return ("HealthReasonWearWarning", [Wear]);
        if (Temperature is not null && Temperature >= 55) return ("HealthReasonTemperatureWarning", [Temperature]);
        if (ReallocatedSectors is not null && ReallocatedSectors > 0) return ("HealthReasonReallocatedWarning", [ReallocatedSectors]);
        if (PendingSectors is not null && PendingSectors > 0) return ("HealthReasonPendingWarning", [PendingSectors]);
        if (NvmeAvailableSpare is not null && NvmeAvailableSpare <= 20) return ("HealthReasonSpareWarning", [NvmeAvailableSpare]);
        if (NvmeMediaErrors is not null && NvmeMediaErrors > 0) return ("HealthReasonMediaErrors", [NvmeMediaErrors]);
        if (ReadErrorsTotal is not null && ReadErrorsTotal > 0 && ReadErrorsCorrected != ReadErrorsTotal)
            return ("HealthReasonReadErrors", [ReadErrorsTotal - (ReadErrorsCorrected ?? 0)]);
        if (WriteErrorsTotal is not null && WriteErrorsTotal > 0 && WriteErrorsCorrected != WriteErrorsTotal)
            return ("HealthReasonWriteErrors", [WriteErrorsTotal - (WriteErrorsCorrected ?? 0)]);
        if (Health == HealthStatus.Unknown) return ("HealthReasonNoSmart", []);
        return ("HealthReasonNormal", []);
    }
}
