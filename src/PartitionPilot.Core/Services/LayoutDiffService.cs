using System.Globalization;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace PartitionPilot;

public class LayoutDiffEntry
{
    private string? _descriptionDisplay;

    public string Action { get; set; } = "";
    /// <summary>English step text for pp.exe JSON, the console and the log.</summary>
    public string Description { get; set; } = "";
    /// <summary>The same step in the interface language, for the window.</summary>
    [JsonIgnore]
    public string DescriptionDisplay
    {
        get => _descriptionDisplay ?? Description;
        set => _descriptionDisplay = value;
    }
    public string DiskpartScript { get; set; } = "";
    public string RiskLevel { get; set; } = "Normal";
}

public static class LayoutDiffService
{
    private static readonly Regex SizeMbPattern = new(@"^[0-9]+$", RegexOptions.Compiled);

    public static List<LayoutDiffEntry> ComputeDiff(
        PartitionLayoutSpec spec,
        DiskInfo disk,
        List<PartitionInfo> currentPartitions,
        bool allowDestructiveReplace = false)
    {
        var normalized = ValidateAndNormalize(spec);
        var diff = new List<LayoutDiffEntry>();

        var hasPartitions = currentPartitions.Count > 0;
        var createStartIndex = hasPartitions && !allowDestructiveReplace
            ? currentPartitions.Count
            : 0;

        // Checked before any step is planned, so a refused file system never follows a "clean".
        if (normalized.Partitions.Skip(createStartIndex).Any(part =>
                FilesystemCapabilityService.IsRefsOnRemovableBus(part.FileSystem, disk.BusType)))
        {
            diff.Add(Describe(new LayoutDiffEntry { Action = "Blocked", RiskLevel = "Blocked" },
                "RefsRemovableBlocked", disk.BusType.Trim()));
            return diff;
        }

        var styleMatches = disk.PartitionStyle.Equals(normalized.Style, StringComparison.OrdinalIgnoreCase);
        var needsInitialize = normalized.Partitions.Count > 0 &&
            (disk.PartitionStyle.Equals("RAW", StringComparison.OrdinalIgnoreCase) || (!styleMatches && !hasPartitions));

        // When a destructive replace is requested, every partition is recreated from index 0 below, so
        // the disk must be cleared first even if its current layout already looks like the spec.
        // Otherwise the plan issues bare "create partition" steps against partitions that still exist.
        Mismatch? mismatch = null;
        var layoutAlreadyMatches = hasPartitions &&
            LayoutMatches(normalized, disk, currentPartitions, out mismatch);

        if (hasPartitions && (!layoutAlreadyMatches || allowDestructiveReplace))
        {
            if (!allowDestructiveReplace)
            {
                var blocked = new LayoutDiffEntry { Action = "Blocked", RiskLevel = "Blocked" };
                if (mismatch is not null)
                {
                    blocked.Description = CoreStrings.English("PlanLayoutDiffers", CoreStrings.English(mismatch.Key, mismatch.Args));
                    blocked.DescriptionDisplay = CoreStrings.Format("PlanLayoutDiffers", CoreStrings.Format(mismatch.Key, mismatch.Args));
                }
                diff.Add(blocked);
                return diff;
            }

            diff.Add(Describe(new LayoutDiffEntry
            {
                Action = "Clear",
                DiskpartScript = $"select disk {disk.Number}\nclean",
                RiskLevel = "Destructive"
            }, "PlanClearDisk", disk.Number, currentPartitions.Count));

            diff.Add(Describe(new LayoutDiffEntry
            {
                Action = "Initialize",
                DiskpartScript = $"select disk {disk.Number}\nconvert {normalized.Style.ToLowerInvariant()}"
            }, "PlanInitializeDisk", disk.Number, normalized.Style));
        }
        else if (needsInitialize)
        {
            diff.Add(Describe(new LayoutDiffEntry
            {
                Action = "Initialize",
                DiskpartScript = $"select disk {disk.Number}\nconvert {normalized.Style.ToLowerInvariant()}"
            }, "PlanInitializeRawDisk", disk.Number, normalized.Style));
        }

        for (int i = createStartIndex; i < normalized.Partitions.Count; i++)
        {
            var part = normalized.Partitions[i];
            var sizeClause = part.UseMaximumSize ? "" : $" size={part.SizeMB!.Value.ToString(CultureInfo.InvariantCulture)}";
            var offsetClause = part.OffsetKB.HasValue ? $" offset={part.OffsetKB.Value.ToString(CultureInfo.InvariantCulture)}" : "";
            var letterClause = part.DriveLetter.HasValue ? $"\nassign letter={part.DriveLetter.Value}" : "\nassign";

            var create = new LayoutDiffEntry
            {
                Action = "Create",
                DiskpartScript = $"select disk {disk.Number}\ncreate partition primary{sizeClause}{offsetClause}\nformat fs={part.FileSystem}{(part.Label.Length > 0 ? $" label=\"{part.Label}\"" : "")} quick{letterClause}"
            };
            if (part.UseMaximumSize)
                Describe(create, "PlanCreateMaxSize", part.FileSystem);
            else
                Describe(create, "PlanCreateSized", part.SizeMB, part.FileSystem);

            var suffix = (part.Label.Length > 0 ? $" \"{part.Label}\"" : "") +
                (part.DriveLetter.HasValue ? $" ({part.DriveLetter}:)" : "");
            create.Description += suffix;
            create.DescriptionDisplay += suffix;
            diff.Add(create);
        }

        return diff;
    }

    /// <summary>Fills a step's English description and its interface-language twin from one resource key.</summary>
    private static LayoutDiffEntry Describe(LayoutDiffEntry entry, string key, params object?[] args)
    {
        entry.Description = CoreStrings.English(key, args);
        entry.DescriptionDisplay = CoreStrings.Format(key, args);
        return entry;
    }

    public static string FormatPlan(List<LayoutDiffEntry> diff)
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"Plan: {diff.Count} step(s)");
        sb.AppendLine(new string('-', 50));
        if (diff.Count == 0)
        {
            sb.AppendLine("  No changes needed.");
            return sb.ToString();
        }

        for (int i = 0; i < diff.Count; i++)
        {
            var d = diff[i];
            sb.AppendLine($"  {i + 1}. [{d.Action}] {d.Description}");
            if (d.RiskLevel != "Normal")
                sb.AppendLine($"     Risk: {d.RiskLevel}");
        }
        return sb.ToString();
    }

    /// <summary>The plan in the interface language, for the window. <see cref="FormatPlan"/> stays English for pp.exe.</summary>
    public static string FormatPlanDisplay(List<LayoutDiffEntry> diff)
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine(CoreStrings.Format("PlanStepCount", diff.Count));
        sb.AppendLine(new string('-', 50));
        if (diff.Count == 0)
        {
            sb.AppendLine("  " + CoreStrings.Get("PlanNoChanges"));
            return sb.ToString();
        }

        for (int i = 0; i < diff.Count; i++)
        {
            var d = diff[i];
            sb.AppendLine($"  {i + 1}. [{ActionDisplay(d.Action)}] {d.DescriptionDisplay}");
            if (d.RiskLevel != "Normal")
                sb.AppendLine("     " + CoreStrings.Format("PlanRisk", RiskDisplay(d.RiskLevel)));
        }
        return sb.ToString();
    }

    private static string ActionDisplay(string action) => action switch
    {
        "Blocked" => CoreStrings.Get("PlanActionBlocked"),
        "Clear" => CoreStrings.Get("PlanActionClear"),
        "Initialize" => CoreStrings.Get("PlanActionInitialize"),
        "Create" => CoreStrings.Get("PlanActionCreate"),
        _ => action
    };

    private static string RiskDisplay(string risk) => risk switch
    {
        "Blocked" => CoreStrings.Get("PlanRiskBlocked"),
        "Destructive" => CoreStrings.Get("PlanRiskDestructive"),
        _ => risk
    };

    public static void Validate(PartitionLayoutSpec spec) => _ = ValidateAndNormalize(spec);

    private static NormalizedLayoutSpec ValidateAndNormalize(PartitionLayoutSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);

        var style = ValidateStyle(spec.Style);
        if (spec.Partitions is null)
            throw new ArgumentException("Layout spec partitions are required.", nameof(spec));

        var partitions = spec.Partitions
            .Select((partition, index) => ValidateAndNormalizePartition(partition, index))
            .ToList();

        return new NormalizedLayoutSpec(style, partitions);
    }

    private static string ValidateStyle(string? style)
    {
        var normalized = (style ?? "").Trim().ToUpperInvariant();
        if (normalized is not ("GPT" or "MBR"))
            throw new ArgumentException("Layout style must be GPT or MBR.");
        return normalized;
    }

    private static NormalizedPartitionSpec ValidateAndNormalizePartition(PartitionSpec? partition, int index)
    {
        if (partition is null)
            throw new ArgumentException($"Partition {index + 1} is required.");

        var fileSystem = ProcessRunner.ValidateFileSystem((partition.FileSystem ?? "").Trim());
        var createCapability = FilesystemCapabilityService.Evaluate(fileSystem, FilesystemOperation.Create);
        if (!createCapability.IsAllowed)
            throw new ArgumentException($"Partition {index + 1}: {createCapability.Reason}");

        var label = ProcessRunner.SanitizeLabel(partition.Label ?? "");
        var sizeMb = ValidateSizeMb(partition.SizeMB, partition.UseMaximumSize, index);
        var driveLetter = ValidateDriveLetter(partition.DriveLetter, index);
        var offsetKb = ValidateOffsetKb(partition.OffsetKB, index);

        return new NormalizedPartitionSpec(sizeMb, partition.UseMaximumSize, fileSystem, label, driveLetter, offsetKb);
    }

    private static long? ValidateSizeMb(string? sizeMb, bool useMaximumSize, int index)
    {
        if (useMaximumSize)
        {
            if (!string.IsNullOrWhiteSpace(sizeMb))
                throw new ArgumentException($"Partition {index + 1} cannot set SizeMB when UseMaximumSize is true.");
            return null;
        }

        if (string.IsNullOrWhiteSpace(sizeMb))
            throw new ArgumentException($"Partition {index + 1} SizeMB is required unless UseMaximumSize is true.");

        var trimmed = sizeMb.Trim();
        if (!SizeMbPattern.IsMatch(trimmed) ||
            !long.TryParse(trimmed, NumberStyles.None, CultureInfo.InvariantCulture, out var value) ||
            value <= 0 ||
            value > int.MaxValue)
            throw new ArgumentException($"Partition {index + 1} SizeMB must be a positive whole number of megabytes.");

        return value;
    }

    private static long? ValidateOffsetKb(long? offsetKb, int index)
    {
        if (offsetKb is null)
            return null;

        if (offsetKb.Value <= 0)
            throw new ArgumentException($"Partition {index + 1} OffsetKB must be a positive whole number of kilobytes.");

        return offsetKb.Value;
    }

    private static char? ValidateDriveLetter(string? driveLetter, int index)
    {
        if (string.IsNullOrWhiteSpace(driveLetter))
            return null;

        var trimmed = driveLetter.Trim();
        if (trimmed.Length == 2 && trimmed[1] == ':')
            trimmed = trimmed[..1];

        if (trimmed.Length != 1)
            throw new ArgumentException($"Partition {index + 1} DriveLetter must be a single letter A-Z.");

        var letter = char.ToUpperInvariant(trimmed[0]);
        if (letter < 'A' || letter > 'Z')
            throw new ArgumentException($"Partition {index + 1} DriveLetter must be a single letter A-Z.");

        return letter;
    }

    /// <summary>Why the disk doesn't match the spec, as a resource key and its values, so it can be shown in English and translated.</summary>
    private sealed record Mismatch(string Key, params object?[] Args);

    private static bool LayoutMatches(
        NormalizedLayoutSpec spec,
        DiskInfo disk,
        List<PartitionInfo> currentPartitions,
        out Mismatch? mismatch)
    {
        mismatch = null;

        if (!disk.PartitionStyle.Equals(spec.Style, StringComparison.OrdinalIgnoreCase))
        {
            mismatch = new Mismatch("LayoutMismatchStyle", disk.PartitionStyle, spec.Style);
            return false;
        }

        if (currentPartitions.Count > spec.Partitions.Count)
        {
            mismatch = new Mismatch("LayoutMismatchCount", currentPartitions.Count, spec.Partitions.Count);
            return false;
        }

        for (int i = 0; i < currentPartitions.Count; i++)
        {
            if (!PartitionMatches(spec.Partitions[i], currentPartitions[i], i, out mismatch))
                return false;
        }

        return true;
    }

    private static bool PartitionMatches(
        NormalizedPartitionSpec expected,
        PartitionInfo actual,
        int index,
        out Mismatch? mismatch)
    {
        mismatch = null;

        if (!string.Equals(actual.FileSystem, expected.FileSystem, StringComparison.OrdinalIgnoreCase))
        {
            mismatch = new Mismatch("LayoutMismatchFileSystem", index + 1, actual.FileSystemDisplay, expected.FileSystem);
            return false;
        }

        if (!string.Equals(actual.Label ?? "", expected.Label, StringComparison.Ordinal))
        {
            mismatch = new Mismatch("LayoutMismatchLabel", index + 1, actual.Label, expected.Label);
            return false;
        }

        if (expected.DriveLetter.HasValue && actual.DriveLetter != expected.DriveLetter)
        {
            mismatch = new Mismatch("LayoutMismatchLetter", index + 1, actual.LetterDisplay, expected.DriveLetter);
            return false;
        }

        if (!expected.UseMaximumSize)
        {
            var expectedBytes = expected.SizeMB!.Value * 1024L * 1024L;
            var toleranceBytes = 1024L * 1024L;
            if (Math.Abs(actual.Size - expectedBytes) > toleranceBytes)
            {
                // The size text is built once, so the English description and the window show the same number.
                mismatch = new Mismatch("LayoutMismatchSize", index + 1, SizeUtil.Format(actual.Size), expected.SizeMB);
                return false;
            }
        }

        return true;
    }

    private sealed record NormalizedLayoutSpec(string Style, List<NormalizedPartitionSpec> Partitions);

    private sealed record NormalizedPartitionSpec(
        long? SizeMB,
        bool UseMaximumSize,
        string FileSystem,
        string Label,
        char? DriveLetter,
        long? OffsetKB);
}
