namespace PartitionPilot;

/// <summary>MBR partition type bytes (MSFT_Partition.MbrType) and what they mean to Windows and MBR2GPT.</summary>
public static class MbrPartitionTypes
{
    public const int Extended = 0x05;
    public const int ExtendedLba = 0x0F;
    public const int WindowsRecovery = 0x27;

    // The FAT and IFS (NTFS, exFAT) types Windows mounts, plus Windows RE. MBR2GPT converts these without a
    // /map: 0x27 becomes the GPT recovery type and the rest become basic data.
    private static readonly HashSet<int> Recognized = [0x01, 0x04, 0x06, 0x07, 0x0B, 0x0C, 0x0E, WindowsRecovery];

    public static bool IsExtended(int? type) => type is Extended or ExtendedLba;

    public static bool IsRecognized(int type) => Recognized.Contains(type);

    /// <summary>The partition list's Type for an MBR partition, in the same words the GPT types use.</summary>
    public static string Map(int? type) => type switch
    {
        0x01 or 0x04 or 0x06 or 0x07 or 0x0B or 0x0C or 0x0E => "Basic",
        WindowsRecovery => "Recovery",
        Extended or ExtendedLba => "Extended",
        0xEF => "System",
        0x42 => "LDM Data",
        0x82 => "Linux Swap",
        0x83 => "Linux",
        0xAF => "HFS+",
        _ => "Unknown"
    };

    /// <summary>Marks the partitions that start inside an extended partition as logical drives.</summary>
    public static void MarkLogical(IReadOnlyList<PartitionInfo> partitions)
    {
        var containers = partitions.Where(p => IsExtended(p.MbrType)).ToList();
        foreach (var partition in partitions)
        {
            partition.IsLogical = !IsExtended(partition.MbrType) &&
                containers.Any(c => partition.Offset >= c.Offset && partition.Offset < c.Offset + c.Size);
        }
    }
}

/// <summary>One reason MBR2GPT refuses a disk, with what to do about it.</summary>
/// <param name="Code">Stable name for scripts: Extended, TooManyPrimaries, MultipleActive, NoActive, UnknownType,
/// NoWindows, NotElevated.</param>
/// <param name="ClearActivePartitions">Partitions whose Active flag the fix clears, when the app can tell which.</param>
public sealed record Mbr2GptFinding(string Code, string Cause, string NextStep, IReadOnlyList<int> ClearActivePartitions);

/// <param name="Passed">MBR2GPT's /validate returned 0.</param>
/// <param name="Output">What MBR2GPT printed.</param>
/// <param name="Findings">Why it refused, from the disk layout and from its own messages. Empty when it passed.</param>
public sealed record Mbr2GptValidation(bool Passed, string Output, IReadOnlyList<Mbr2GptFinding> Findings);

/// <summary>
/// Explains MBR2GPT refusals from the app's own view of the disk, against the prerequisites Microsoft lists for
/// the tool: at most three primary partitions, exactly one Active partition, no extended or logical
/// partitions, and only partition types Windows recognizes. MBR2GPT itself prints a terse line
/// ("ValidateLayout: Wrong boot partition count, expected 1 but found 2.") and exits with code 7.
/// </summary>
public static class Mbr2GptPrecheck
{
    public static IReadOnlyList<Mbr2GptFinding> Check(int diskNumber, IReadOnlyList<PartitionInfo> partitions)
    {
        var findings = new List<Mbr2GptFinding>();

        // Only an MBR partition has a type byte; on a GPT disk these rules don't apply.
        if (!partitions.Any(p => p.MbrType is not null))
            return findings;

        if (partitions.Any(p => p.IsLogical || MbrPartitionTypes.IsExtended(p.MbrType)))
            findings.Add(Extended(diskNumber));

        var primaries = partitions.Count(p => !p.IsLogical);
        if (primaries > 3)
        {
            findings.Add(new Mbr2GptFinding("TooManyPrimaries",
                CoreStrings.Format("Mbr2GptTooManyCause", diskNumber, primaries),
                CoreStrings.Get("Mbr2GptTooManyFix"), []));
        }

        var active = partitions.Where(p => p.IsActive).ToList();
        if (active.Count > 1)
        {
            var withBootFiles = active.FirstOrDefault(p => p.IsSystem) ??
                                (active.Count(p => p.IsBoot) == 1 ? active.First(p => p.IsBoot) : null);
            var cause = CoreStrings.Format("Mbr2GptActiveCause", diskNumber, active.Count,
                string.Join(", ", active.Select(p => p.PartitionNumber)));
            if (withBootFiles is null)
            {
                findings.Add(new Mbr2GptFinding("MultipleActive", cause, CoreStrings.Get("Mbr2GptActiveFixUnknown"), []));
            }
            else
            {
                var others = active.Where(p => p != withBootFiles).Select(p => p.PartitionNumber).ToList();
                findings.Add(new Mbr2GptFinding("MultipleActive", cause,
                    CoreStrings.Format("Mbr2GptActiveFix", withBootFiles.PartitionNumber, string.Join(", ", others)),
                    others));
            }
        }
        else if (active.Count == 0)
        {
            findings.Add(NoActive(diskNumber));
        }

        foreach (var partition in partitions)
        {
            if (partition.MbrType is int type && !MbrPartitionTypes.IsExtended(type) && !MbrPartitionTypes.IsRecognized(type))
            {
                findings.Add(new Mbr2GptFinding("UnknownType",
                    CoreStrings.Format("Mbr2GptUnknownTypeCause", partition.PartitionNumber, type.ToString("X2", System.Globalization.CultureInfo.InvariantCulture)),
                    CoreStrings.Get("Mbr2GptUnknownTypeFix"), []));
            }
        }

        return findings;
    }

    /// <summary>Reasons read from MBR2GPT's own messages, for refusals the disk layout didn't predict.</summary>
    public static IReadOnlyList<Mbr2GptFinding> FromOutput(int diskNumber, string output)
    {
        var findings = new List<Mbr2GptFinding>();
        if (string.IsNullOrWhiteSpace(output))
            return findings;

        bool Says(string text) => output.Contains(text, StringComparison.OrdinalIgnoreCase);

        if (Says("elevated privileges") || Says("backup/restore privileges"))
        {
            findings.Add(new Mbr2GptFinding("NotElevated",
                CoreStrings.Get("Mbr2GptNotElevatedCause"), CoreStrings.Get("Mbr2GptNotElevatedFix"), []));
        }
        if (Says("boot partition count"))
        {
            findings.Add(Says("found 0")
                ? NoActive(diskNumber)
                : new Mbr2GptFinding("MultipleActive",
                    CoreStrings.Format("Mbr2GptOutputActiveCause", diskNumber),
                    CoreStrings.Get("Mbr2GptActiveFixUnknown"), []));
        }
        if (Says("too many") || Says("no room"))
        {
            findings.Add(new Mbr2GptFinding("TooManyPrimaries",
                CoreStrings.Format("Mbr2GptOutputNoRoomCause", diskNumber),
                CoreStrings.Get("Mbr2GptTooManyFix"), []));
        }
        if (Says("extended") || Says("logical"))
            findings.Add(Extended(diskNumber));
        if (Says("cannot find os partition"))
        {
            findings.Add(new Mbr2GptFinding("NoWindows",
                CoreStrings.Format("Mbr2GptNoWindowsCause", diskNumber),
                CoreStrings.Get("Mbr2GptNoWindowsFix"), []));
        }

        return findings;
    }

    /// <summary>The layout findings first, then whatever MBR2GPT's output adds that they didn't cover.</summary>
    public static IReadOnlyList<Mbr2GptFinding> Merge(IReadOnlyList<Mbr2GptFinding> fromLayout, IReadOnlyList<Mbr2GptFinding> fromOutput)
    {
        var codes = fromLayout.Select(f => f.Code).ToHashSet(StringComparer.Ordinal);
        return [.. fromLayout, .. fromOutput.Where(f => codes.Add(f.Code))];
    }

    /// <summary>The message shown in the app and by pp when MBR2GPT refused the disk.</summary>
    public static string Describe(int diskNumber, Mbr2GptValidation validation)
    {
        var text = new System.Text.StringBuilder(CoreStrings.Format("Mbr2GptRefused", diskNumber));
        if (validation.Findings.Count == 0)
            text.Append("\n\n").Append(CoreStrings.Get("Mbr2GptNoKnownCause"));
        foreach (var finding in validation.Findings)
            text.Append("\n\n").Append(finding.Cause).Append('\n').Append(finding.NextStep);
        text.Append("\n\n").Append(CoreStrings.Get("Mbr2GptOutputInLog"));
        return text.ToString();
    }

    private static Mbr2GptFinding Extended(int diskNumber) => new("Extended",
        CoreStrings.Format("Mbr2GptExtendedCause", diskNumber), CoreStrings.Get("Mbr2GptExtendedFix"), []);

    private static Mbr2GptFinding NoActive(int diskNumber) => new("NoActive",
        CoreStrings.Format("Mbr2GptNoActiveCause", diskNumber), CoreStrings.Get("Mbr2GptNoActiveFix"), []);
}
