using System.Globalization;
using System.Text.Json;

namespace PartitionPilot.Tests;

/// <summary>
/// Core models and services produce two kinds of text. pp.exe output, its JSON, the log and the HTML report
/// stay English so scripts and support can read them on any machine. Everything the window shows follows
/// the interface language. Each test builds the same thing in English and in a shipped language and checks
/// both halves: the English text doesn't move, and the display text does.
/// </summary>
// Changes the process-wide UI culture, so it shares the collection with the other localization tests.
[Collection(LocalizationCollection.Name)]
public class CoreDisplayLocalizationTests : IDisposable
{
    private const long Mb = 1024L * 1024L;
    private readonly CultureInfo _previous = CultureInfo.CurrentUICulture;
    private readonly AppLanguage _originalLanguage = LanguageService.Current;

    public static TheoryData<string> Cultures => new() { "de-DE", "es-ES", "fr-FR", "ja-JP" };

    [Theory]
    [MemberData(nameof(Cultures))]
    public void SmartHealthReason_StaysEnglishForTheCliAndTranslatesForTheWindow(string culture)
    {
        var smart = new SmartData { Wear = 96, NvmeCriticalWarning = 0x05 };

        var english = In("en-US", () => (smart.HealthReason, smart.HealthReasonDisplay,
            Flags: smart.CriticalWarningFlags, FlagsDisplay: smart.CriticalWarningFlagsDisplay,
            Json: JsonSerializer.Serialize(smart)));
        var translated = In(culture, () => (smart.HealthReason, smart.HealthReasonDisplay,
            Flags: smart.CriticalWarningFlags, FlagsDisplay: smart.CriticalWarningFlagsDisplay,
            Json: JsonSerializer.Serialize(smart)));

        Assert.Equal(english.HealthReason, translated.HealthReason);
        Assert.Equal(english.HealthReason, english.HealthReasonDisplay);
        Assert.NotEqual(english.HealthReasonDisplay, translated.HealthReasonDisplay);
        Assert.Contains("96", translated.HealthReasonDisplay);

        Assert.Equal(2, english.Flags.Count);
        Assert.Equal(english.Flags, translated.Flags);
        Assert.Equal(english.Flags.Count, translated.FlagsDisplay.Count);
        for (var i = 0; i < english.Flags.Count; i++)
            Assert.NotEqual(english.Flags[i], translated.FlagsDisplay[i]);

        // pp.exe serializes SmartData members, so the window-only twins must never reach its JSON.
        Assert.Equal(english.Json, translated.Json);
        Assert.DoesNotContain("HealthReasonDisplay", translated.Json);
        Assert.DoesNotContain("CriticalWarningFlagsDisplay", translated.Json);
    }

    [Theory]
    [MemberData(nameof(Cultures))]
    public void DiskPickerText_FollowsTheInterfaceLanguage(string culture)
    {
        var disk = new DiskInfo { Number = 2, FriendlyName = "Contoso NVMe", Size = 512L * 1024 * Mb, PartitionStyle = "GPT" };

        var english = In("en-US", () => disk.DisplayText);
        var translated = In(culture, () => (disk.DisplayText, Shown: disk.ToString()));

        Assert.NotEqual(english, translated.DisplayText);
        Assert.Contains("Contoso NVMe", translated.DisplayText);
        // The pickers render the item through ToString, so it has to be the same translated text.
        Assert.Equal(translated.DisplayText, translated.Shown);
    }

    [Theory]
    [MemberData(nameof(Cultures))]
    public void DiskIdentityMismatch_IsTranslated(string culture)
    {
        var recorded = new DiskIdentitySnapshot { DiskNumber = 1, Size = 256L * 1024 * Mb, SerialNumber = "SN-ALPHA" };
        var current = new DiskInfo { Number = 2, Size = 256L * 1024 * Mb, SerialNumber = "SN-BETA" };

        var english = In("en-US", () => recorded.Matches(current, out var why) ? "" : why);
        var translated = In(culture, () => recorded.Matches(current, out var why) ? "" : why);

        Assert.NotEqual("", english);
        Assert.NotEqual(english, translated);
        Assert.Contains("SN-BETA", translated);
    }

    [Theory]
    [MemberData(nameof(Cultures))]
    public void PhysicalDiskHealthAndMediaType_AreTranslatedButTheRawValuesAreNot(string culture)
    {
        var physical = new PhysicalDiskInfo
        {
            DeviceId = "0", FriendlyName = "Contoso SSD", Size = 1000, MediaType = "Unknown", BusType = "SATA", HealthStatus = "Healthy"
        };

        var english = In("en-US", () => (physical.HealthStatusDisplay, physical.MediaTypeDisplay, physical.DisplayText));
        var translated = In(culture, () => (physical.HealthStatusDisplay, physical.MediaTypeDisplay, physical.DisplayText, Shown: physical.ToString()));

        Assert.Equal("Healthy", physical.HealthStatus);
        Assert.Equal("Unknown", physical.MediaType);
        Assert.NotEqual(english.HealthStatusDisplay, translated.HealthStatusDisplay);
        Assert.NotEqual(english.MediaTypeDisplay, translated.MediaTypeDisplay);
        Assert.NotEqual(english.DisplayText, translated.DisplayText);
        Assert.Equal(translated.DisplayText, translated.Shown);

        // A status Windows reports that the app has no wording for is shown as Windows wrote it.
        physical.HealthStatus = "Degraded";
        Assert.Equal("Degraded", In(culture, () => physical.HealthStatusDisplay));
    }

    [Theory]
    [MemberData(nameof(Cultures))]
    public void VolumeWithoutALetter_IsDescribedInTheInterfaceLanguage(string culture)
    {
        var volume = new VolumeInfo { FileSystemType = "NTFS", Size = 100 * Mb };

        var english = In("en-US", () => (volume.LetterDisplay, volume.DisplayText));
        var translated = In(culture, () => (volume.LetterDisplay, volume.DisplayText, Shown: volume.ToString()));

        Assert.NotEqual(english.LetterDisplay, translated.LetterDisplay);
        Assert.NotEqual(english.DisplayText, translated.DisplayText);
        Assert.Contains("NTFS", translated.DisplayText);
        Assert.Equal(translated.DisplayText, translated.Shown);
    }

    // German and French use the English word, so the expected text comes from each language's resource file.
    [Theory]
    [InlineData("en-US", "Partition 3")]
    [InlineData("de-DE", "Partition 3")]
    [InlineData("es-ES", "Partición 3")]
    [InlineData("fr-FR", "Partition 3")]
    [InlineData("ja-JP", "パーティション 3")]
    public void UnlabeledPartition_FallsBackToTheNameInTheInterfaceLanguage(string culture, string expected)
    {
        var partition = new PartitionInfo { PartitionNumber = 3 };

        var shown = In(culture, () => (partition.PartitionDisplay, Shown: partition.ToString()));

        Assert.Equal(expected, shown.PartitionDisplay);
        Assert.Equal(shown.PartitionDisplay, shown.Shown);
    }

    [Fact]
    public void UnlabeledPartition_FallbackComesFromTheResources()
    {
        // The pseudo-locale brackets every resource value, so a hard-coded fallback would come through bare.
        var partition = new PartitionInfo { PartitionNumber = 3 };

        var pseudo = In("qps-ploc", () => partition.PartitionDisplay);

        Assert.NotEqual(In("en-US", () => partition.PartitionDisplay), pseudo);
        Assert.Contains("3", pseudo);
    }

    [Theory]
    [MemberData(nameof(Cultures))]
    public void ImagePreflightRefusal_IsTranslated(string culture)
    {
        string Refusal() => Assert.Throws<InvalidOperationException>(() =>
            DiskImageWorkflowService.PreflightDestination(
                @"D:\missing\image.wim", 'C', 0,
                directoryExists: dir => dir == @"D:\",
                fileExists: _ => false,
                getAvailableFreeSpace: _ => long.MaxValue)).Message;

        Assert.NotEqual(In("en-US", Refusal), In(culture, Refusal));
    }

    [Theory]
    [MemberData(nameof(Cultures))]
    public void SanitizeRefusal_IsTranslatedAndStillNamesTheBus(string culture)
    {
        var disk = new DiskInfo { Number = 1, FriendlyName = "SATA SSD", Size = 1000 };
        var physical = new[] { new PhysicalDiskInfo { DeviceId = "1", FriendlyName = "SATA SSD", Size = 1000, BusType = "SATA" } };

        string Reason()
        {
            Assert.False(SecureEraseService.CanSanitizeDisk(disk, physical, osSupportsNvmeSanitize: true, out var reason));
            return reason;
        }

        var translated = In(culture, Reason);
        Assert.NotEqual(In("en-US", Reason), translated);
        Assert.Contains("SATA", translated);
    }

    [Theory]
    [MemberData(nameof(Cultures))]
    public void CloneRefusal_IsTranslated(string culture)
    {
        var disk = new DiskInfo { Number = 1, Size = 1000 };

        string Refusal() => Assert.Throws<InvalidOperationException>(() => SectorCloneService.ValidateClone(disk, disk)).Message;

        Assert.NotEqual(In("en-US", Refusal), In(culture, Refusal));
    }

    [Theory]
    [MemberData(nameof(Cultures))]
    public void LayoutPlan_KeepsEnglishForTheCliAndTranslatesTheWindowCopy(string culture)
    {
        var spec = new PartitionLayoutSpec
        {
            Style = "GPT",
            Partitions = [new PartitionSpec { UseMaximumSize = true, FileSystem = "NTFS", Label = "Data", DriveLetter = "E" }]
        };
        var disk = new DiskInfo { Number = 4, Size = 64L * 1024 * Mb, PartitionStyle = "RAW" };

        var english = In("en-US", () => LayoutDiffService.ComputeDiff(spec, disk, []));
        var translated = In(culture, () =>
        {
            var steps = LayoutDiffService.ComputeDiff(spec, disk, []);
            return (Steps: steps, Plan: LayoutDiffService.FormatPlan(steps), Display: LayoutDiffService.FormatPlanDisplay(steps));
        });

        Assert.Equal(["Initialize", "Create"], english.Select(s => s.Action).ToArray());
        Assert.Equal(english.Select(s => s.Description), translated.Steps.Select(s => s.Description));
        Assert.Equal(In("en-US", () => LayoutDiffService.FormatPlan(english)), translated.Plan);
        for (var i = 0; i < english.Count; i++)
            Assert.NotEqual(english[i].Description, translated.Steps[i].DescriptionDisplay);

        Assert.NotEqual(translated.Plan, translated.Display);
        // The label and letter are the operator's own text and reach the window untouched.
        Assert.Contains("\"Data\" (E:)", translated.Display);
        Assert.DoesNotContain("DescriptionDisplay", JsonSerializer.Serialize(translated.Steps));
    }

    [Theory]
    [MemberData(nameof(Cultures))]
    public void SnapshotRestorePlan_KeepsEnglishForTheCliAndTranslatesTheWindowCopy(string culture)
    {
        var english = In("en-US", () => SnapshotRestoreService.BuildPlan(Snapshot(), Disk(), CurrentPartitions()));
        var translated = In(culture, () =>
        {
            var plan = SnapshotRestoreService.BuildPlan(Snapshot(), Disk(), CurrentPartitions());
            return (plan.SkippedPartitions, plan.SkippedPartitionsDisplay, Plan: plan.FormatPlan(), Display: plan.FormatPlanDisplay());
        });

        // The ESP (System) and the Windows partition (Boot) come back empty, and the plan says so.
        Assert.Equal(2, english.SkippedPartitions.Count);
        Assert.Equal(english.SkippedPartitions, translated.SkippedPartitions);
        Assert.Equal(In("en-US", english.FormatPlan), translated.Plan);

        Assert.Equal(english.SkippedPartitions.Count, translated.SkippedPartitionsDisplay.Count);
        for (var i = 0; i < english.SkippedPartitions.Count; i++)
            Assert.NotEqual(english.SkippedPartitions[i], translated.SkippedPartitionsDisplay[i]);
        Assert.NotEqual(translated.Plan, translated.Display);
        foreach (var skipped in translated.SkippedPartitionsDisplay)
            Assert.Contains(skipped, translated.Display);
    }

    [Theory]
    [MemberData(nameof(Cultures))]
    public void SnapshotRestoreRefusals_AreTranslated(string culture)
    {
        string Empty() => Assert.Throws<ArgumentException>(() =>
            SnapshotRestoreService.ToLayoutSpec(new PartitionSnapshot { PartitionStyle = "GPT" })).Message;

        string WrongDisk()
        {
            var other = Disk();
            other.SerialNumber = "SN-OTHER";
            return Assert.Throws<InvalidOperationException>(() => SnapshotRestoreService.AssertTargetMatches(Snapshot(), other)).Message;
        }

        Assert.NotEqual(In("en-US", Empty), In(culture, Empty));
        Assert.NotEqual(In("en-US", WrongDisk), In(culture, WrongDisk));
    }

    [Theory]
    [MemberData(nameof(Cultures))]
    public void HealthBannerLevel_DoesNotDependOnTheTranslatedStatus(string culture)
    {
        // The banner's color triggers used to compare the translated status text with "Critical", so every
        // non-English window showed a critical disk in the neutral color. They bind the level now.
        LanguageService.Apply(LanguageService.Resolve(culture[..2])!);
        var viewModel = new DiskHealthViewModel(new SimulatedDiskService(), new ProcessRunner(), new ActivityLog());
        try
        {
            viewModel.Smart = new SmartData { Wear = 96 };

            Assert.Equal(HealthStatus.Critical, viewModel.HealthLevel);
            Assert.NotEqual("Critical", viewModel.HealthStatusText);
            Assert.Equal(viewModel.Smart.HealthReasonDisplay, viewModel.HealthReasonText);
        }
        finally
        {
            viewModel.Dispose();
        }
    }

    private static T In<T>(string culture, Func<T> action)
    {
        var previous = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(culture);
        try
        {
            return action();
        }
        finally
        {
            CultureInfo.CurrentUICulture = previous;
        }
    }

    private static PartitionSnapshot Snapshot() => new()
    {
        FilePath = @"C:\ProgramData\PartitionPilot\snapshots\disk1.json",
        Timestamp = "2026-09-04T12:00:00+00:00",
        DiskNumber = 1,
        DiskName = "Contoso NVMe",
        DiskSize = 256L * 1024 * Mb,
        PartitionStyle = "GPT",
        DiskIdentity = new DiskIdentitySnapshot
        {
            DiskNumber = 1,
            FriendlyName = "Contoso NVMe",
            Size = 256L * 1024 * Mb,
            PartitionStyle = "GPT",
            SerialNumber = "SN-ALPHA",
            UniqueId = "UID-ALPHA"
        },
        Partitions =
        [
            new PartitionSnapshotPartition
            {
                PartitionNumber = 1, Label = "SYSTEM", FileSystem = "FAT32",
                Size = 100 * Mb, Offset = 1 * Mb, Type = "System", IsSystem = true
            },
            new PartitionSnapshotPartition
            {
                PartitionNumber = 2, Label = "", FileSystem = "NTFS",
                Size = 16 * Mb, Offset = 101L * Mb, Type = "Reserved"
            },
            new PartitionSnapshotPartition
            {
                PartitionNumber = 3, DriveLetter = "C", Label = "Windows", FileSystem = "NTFS",
                Size = 40960 * Mb, Offset = 117L * Mb, Type = "Basic", IsBoot = true
            }
        ]
    };

    private static DiskInfo Disk() => new()
    {
        Number = 1,
        FriendlyName = "Contoso NVMe",
        Size = 256L * 1024 * Mb,
        PartitionStyle = "GPT",
        SerialNumber = "SN-ALPHA",
        UniqueId = "UID-ALPHA"
    };

    private static List<PartitionInfo> CurrentPartitions() =>
    [
        new PartitionInfo { PartitionNumber = 1, Size = 200 * Mb, Offset = 1 * Mb, FileSystem = "NTFS" }
    ];

    public void Dispose()
    {
        CultureInfo.CurrentUICulture = _previous;
        LanguageService.Apply(_originalLanguage);
    }
}
