namespace PartitionPilot;

public sealed record SmartAttributeMetadataView(
    string Name,
    string Severity,
    string Explanation,
    string Recommendation,
    bool HasCuratedMetadata);

/// <summary>
/// Curated SMART attribute names and advice. The text lives in CoreStrings: <see cref="DescribeAttribute"/> and
/// <see cref="BuildAdvisories"/> give English for pp.exe's JSON and the HTML report, and the window reads the
/// interface-language twins (<see cref="DescribeAttributeDisplay"/>, the <c>*Display</c> members).
/// </summary>
public static class SmartAttributeMetadataService
{
    public const string MetadataVersion = "2026.06";

    private const string Info = "Info";
    private const string Warning = "Warning";
    private const string Critical = "Critical";
    private const string Unknown = "Unknown";

    /// <summary>A curated attribute: its text comes from the keys <c>{Key}Name</c>, <c>{Key}Detail</c> and <c>{Key}Advice</c>.</summary>
    private sealed record AttributeRule(string Key, Func<long, string> Severity);

    private static readonly IReadOnlyDictionary<byte, AttributeRule> AtaRules =
        new Dictionary<byte, AttributeRule>
        {
            [5] = new("SmartAttr5", raw => raw > 100 ? Critical : raw > 0 ? Warning : Info),
            [9] = new("SmartAttr9", _ => Info),
            [12] = new("SmartAttr12", _ => Info),
            [194] = new("SmartAttr194", raw => raw >= 65 ? Critical : raw >= 55 ? Warning : Info),
            [197] = new("SmartAttr197", raw => raw > 0 ? Warning : Info),
            [198] = new("SmartAttr198", raw => raw > 0 ? Warning : Info),
            [199] = new("SmartAttr199", raw => raw > 0 ? Warning : Info),
            [202] = new("SmartAttr202", raw => raw >= 95 ? Critical : raw >= 85 ? Warning : Info),
            [233] = new("SmartAttr233", raw => raw <= 5 ? Critical : raw <= 15 ? Warning : Info),
            [241] = new("SmartAttr241", _ => Info),
            [242] = new("SmartAttr242", _ => Info)
        };

    /// <summary>English metadata, for pp.exe and the HTML report. <see cref="SmartAttributeMetadataView.Severity"/> is the level name.</summary>
    public static SmartAttributeMetadataView DescribeAttribute(SmartAttribute attribute) =>
        Describe(attribute, CoreStrings.English);

    /// <summary>The same metadata in the interface language, severity included, for the window.</summary>
    public static SmartAttributeMetadataView DescribeAttributeDisplay(SmartAttribute attribute)
    {
        var view = Describe(attribute, CoreStrings.Format);
        return view with { Severity = SeverityDisplay(view.Severity) };
    }

    /// <summary>Translates a severity level name (Info, Warning, Critical, Unknown) for the window.</summary>
    public static string SeverityDisplay(string severity) => severity switch
    {
        Info or Warning or Critical or Unknown => CoreStrings.Get("SmartSeverity" + severity),
        _ => severity
    };

    private static SmartAttributeMetadataView Describe(SmartAttribute attribute, Func<string, object?[], string> text)
    {
        if (AtaRules.TryGetValue(attribute.Id, out var rule))
        {
            return new SmartAttributeMetadataView(
                text(rule.Key + "Name", []),
                rule.Severity(attribute.RawValue),
                text(rule.Key + "Detail", []),
                text(rule.Key + "Advice", []),
                true);
        }

        var fallbackName = string.IsNullOrWhiteSpace(attribute.Name)
            ? text("SmartVendorAttribute", [attribute.Id])
            : attribute.Name;
        return new SmartAttributeMetadataView(
            fallbackName,
            Unknown,
            text("SmartNoMetadataDetail", []),
            text("SmartNoMetadataAdvice", []),
            false);
    }

    public static IReadOnlyList<SmartAdvisory> BuildAdvisories(SmartData data)
    {
        var advisories = new List<SmartAdvisory>();

        foreach (var attribute in data.AllAttributes)
        {
            var metadata = DescribeAttribute(attribute);
            if (!metadata.HasCuratedMetadata || metadata.Severity is Info or Unknown)
                continue;

            var shown = DescribeAttributeDisplay(attribute);
            advisories.Add(new SmartAdvisory
            {
                Source = attribute.Id == 0 ? "SMART attribute" : $"SMART attribute {attribute.Id}",
                Name = metadata.Name,
                NameDisplay = shown.Name,
                Severity = metadata.Severity,
                Detail = metadata.Explanation,
                DetailDisplay = shown.Explanation,
                Recommendation = metadata.Recommendation,
                RecommendationDisplay = shown.Recommendation,
                RawValue = attribute.RawValue
            });
        }

        AddTopLevel(advisories, "SMART wear", "SmartWear", data.Wear, PercentUsedSeverity);
        AddTopLevel(advisories, "SMART temperature", "SmartTemp", data.Temperature, TemperatureSeverity);
        AddTopLevel(advisories, "NVMe health", "SmartSpare", data.NvmeAvailableSpare, SpareSeverity);
        AddTopLevel(advisories, "NVMe health", "SmartMediaErrors", data.NvmeMediaErrors, AnyNonZeroWarning);
        AddTopLevel(advisories, "NVMe health", "SmartErrorLog", data.NvmeErrorLogEntries, AnyNonZeroWarning);

        foreach (var key in data.CriticalWarningKeys())
        {
            advisories.Add(Advisory("NVMe critical warning", Critical, data.NvmeCriticalWarning,
                name: CoreStrings.English(key), nameDisplay: CoreStrings.Get(key),
                detailKey: "SmartCriticalWarningDetail", adviceKey: "SmartCriticalWarningAdvice"));
        }

        return advisories
            .GroupBy(a => $"{a.Source}|{a.Name}|{a.RawValue}")
            .Select(g => g.First())
            .OrderByDescending(a => SeverityRank(a.Severity))
            .ThenBy(a => a.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// Adds an advisory for a headline reading. Its text comes from <c>{key}Name</c>, <c>{key}Detail</c> and
    /// <c>{key}Advice</c>, except the temperature name, which is the curated attribute's.
    /// </summary>
    private static void AddTopLevel(
        List<SmartAdvisory> advisories,
        string source,
        string key,
        long? value,
        Func<long, string> severity)
    {
        if (value is null) return;
        var level = severity(value.Value);
        if (level is Info or Unknown) return;

        var nameKey = key == "SmartTemp" ? "SmartAttr194Name" : key + "Name";
        advisories.Add(Advisory(source, level, value,
            name: CoreStrings.English(nameKey), nameDisplay: CoreStrings.Get(nameKey),
            detailKey: key + "Detail", adviceKey: key + "Advice"));
    }

    private static SmartAdvisory Advisory(
        string source, string level, long? value, string name, string nameDisplay, string detailKey, string adviceKey) => new()
    {
        Source = source,
        Name = name,
        NameDisplay = nameDisplay,
        Severity = level,
        Detail = CoreStrings.English(detailKey),
        DetailDisplay = CoreStrings.Get(detailKey),
        Recommendation = CoreStrings.English(adviceKey),
        RecommendationDisplay = CoreStrings.Get(adviceKey),
        RawValue = value
    };

    private static string PercentUsedSeverity(long value) =>
        value >= 95 ? Critical : value >= 85 ? Warning : Info;

    private static string TemperatureSeverity(long value) =>
        value >= 65 ? Critical : value >= 55 ? Warning : Info;

    private static string SpareSeverity(long value) =>
        value <= 5 ? Critical : value <= 20 ? Warning : Info;

    private static string AnyNonZeroWarning(long value) => value > 0 ? Warning : Info;

    private static int SeverityRank(string severity) => severity switch
    {
        Critical => 3,
        Warning => 2,
        Info => 1,
        _ => 0
    };
}
