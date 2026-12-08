using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text.Json;

namespace PartitionPilot.Tests;

/// <summary>
/// Core models and services produce two kinds of text. Display members (disk, partition and volume names,
/// identity text, refusals) follow the interface language, and so does pp.exe's plain output, which takes
/// the Windows language like the confirmations do. pp.exe's JSON and the support files (recovery plan,
/// snapshot comparison, recovery notes) stay English so scripts and support can read them on any machine.
/// Each test builds the same thing in English and in a shipped language and checks both halves.
/// </summary>
// Changes the process-wide UI culture and redirects the console, so it shares the non-parallel collection
// with the other localization tests.
[Collection(LocalizationCollection.Name)]
public class CoreDisplayLocalizationTests : IDisposable
{
    private const long Mb = 1024L * 1024L;
    private readonly CultureInfo _previous = CultureInfo.CurrentUICulture;
    private readonly AppLanguage _originalLanguage = LanguageService.Current;
    private readonly string _backupDir = Path.Combine(Path.GetTempPath(), "pp-loc-" + Guid.NewGuid().ToString("N"));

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

    [Theory]
    [MemberData(nameof(Cultures))]
    public async Task SupportFiles_AreEnglishWhateverTheInterfaceLanguage(string culture)
    {
        var backup = new PartitionTableBackup(new SimulatedDiskService(), new NullLog(), _backupDir);
        // Simulated disk 1 has another serial, so the recovery plan quotes the identity mismatch.
        // Partition 1 grew to a size with a fraction, so the comparison shows which number format it used.
        var current = new List<PartitionInfo>
        {
            new() { PartitionNumber = 1, Size = 1536 * Mb, Offset = 1 * Mb, Type = "System" },
            new() { PartitionNumber = 4, Size = 50 * Mb, Offset = 200L * Mb, Type = "Basic" }
        };

        async Task<(string Plan, string Diff, string Notes)> Build() =>
            (await backup.BuildRecoveryPlanAsync(Snapshot()),
             PartitionTableBackup.BuildDiff(Snapshot(), current),
             PartitionTableBackup.BuildRecoveryCommands(Snapshot()));

        // A translated Windows also has its own number format (1,5 GB in German), so that build gets both.
        async Task<(string Plan, string Diff, string Notes)> BuildOnAWindowsIn(string name)
        {
            var previous = CultureInfo.CurrentCulture;
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(name);
            try { return await InAsync(name, Build); }
            finally { CultureInfo.CurrentCulture = previous; }
        }

        var english = await BuildOnAWindowsIn("en-US");
        var translated = await BuildOnAWindowsIn(culture);

        Assert.Equal(english.Plan, translated.Plan);
        Assert.Equal(english.Diff, translated.Diff);
        Assert.Equal(english.Notes, translated.Notes);
        Assert.Contains("1.5 GB", translated.Diff);

        // The names inside them translate on screen, so without the switch the files would mix languages.
        var englishSummary = In("en-US", () => Snapshot().DiskSummary);
        Assert.NotEqual(englishSummary, In(culture, () => Snapshot().DiskSummary));
        Assert.Contains(englishSummary, translated.Plan);
        Assert.Contains("Disk: " + englishSummary, translated.Diff);
        Assert.Contains(englishSummary, translated.Notes);
        Assert.Contains(In("en-US", () => Snapshot().EffectiveDiskIdentity.StableIdentityText), translated.Notes);

        var simulatedDisk = (await new SimulatedDiskService().GetDisksAsync()).Single(d => d.Number == 1);
        string Mismatch() => Snapshot().EffectiveDiskIdentity.Matches(simulatedDisk, out var why) ? "" : why;
        Assert.NotEqual(In("en-US", Mismatch), In(culture, Mismatch));
        Assert.Contains("# WARNING: " + In("en-US", Mismatch), translated.Plan);
    }

    [Theory]
    [MemberData(nameof(Cultures))]
    public async Task ChangedDiskRefusal_IsTranslated(string culture)
    {
        var recorded = new DiskIdentitySnapshot { DiskNumber = 1, Size = 256L * 1024 * Mb, PartitionStyle = "GPT", SerialNumber = "SN-ALPHA" };

        async Task<string> Refusal() =>
            (await Assert.ThrowsAsync<InvalidOperationException>(() => recorded.VerifyCurrentAsync(new SimulatedDiskService()))).Message;

        var english = await InAsync("en-US", Refusal);
        var translated = await InAsync(culture, Refusal);

        Assert.NotEqual(english, translated);
        Assert.Contains("SIMSN5800001", translated);
    }

    [Theory]
    [MemberData(nameof(Cultures))]
    public void IdentitySummaryAndPooledDiskName_FollowTheInterfaceLanguage(string culture)
    {
        var identity = Snapshot().DiskIdentity!;
        var pooled = new DiskInfo
        {
            Number = 5, FriendlyName = "Contoso HDD", Size = 4L * 1024 * 1024 * Mb, PartitionStyle = "GPT", StoragePoolName = "Archive pool"
        };

        var english = In("en-US", () => (identity.Summary, pooled.DisplayText));
        var translated = In(culture, () => (identity.Summary, pooled.DisplayText));

        Assert.NotEqual(english.Summary, translated.Summary);
        Assert.Contains("Contoso NVMe", translated.Summary);
        Assert.NotEqual(english.DisplayText, translated.DisplayText);
        Assert.Contains("Archive pool", translated.DisplayText);
    }

    [Fact]
    public void LetteredPartitionFallback_ComesFromTheResources()
    {
        // German and French also say "Volume", so the pseudo-locale is what shows a hard-coded fallback.
        var partition = new PartitionInfo { PartitionNumber = 2, DriveLetter = 'E' };

        var pseudo = In("qps-ploc", () => partition.PartitionDisplay);

        Assert.NotEqual(In("en-US", () => partition.PartitionDisplay), pseudo);
        Assert.Contains("E:", pseudo);
    }

    [Theory]
    [MemberData(nameof(Cultures))]
    public void SimulatedReadPastTheEnd_IsTranslated(string culture)
    {
        var disk = new DiskInfo { Number = 1, Size = Mb, PartitionStyle = "GPT" };

        string Refusal() => Assert.Throws<IOException>(() => SimulatedDiskService.ReadSector(disk, 4096, 512)).Message;

        Assert.NotEqual(In("en-US", Refusal), In(culture, Refusal));
    }

    [Theory]
    [MemberData(nameof(Cultures))]
    public async Task WipeWithoutADriveLetter_IsTranslated(string culture)
    {
        // The fake runner answers every command with nothing, so the wipe stops at the drive-letter check
        // without touching a disk.
        async Task<string> Refusal() => (await Assert.ThrowsAsync<InvalidOperationException>(() =>
            SecureEraseService.ExecuteMultiPassWipeAsync(250, 3, new SilentRunner(), new NullLog(), TestContext.Current.CancellationToken))).Message;

        var english = await InAsync("en-US", Refusal);
        var translated = await InAsync(culture, Refusal);

        Assert.Equal(CoreStrings.English("WipeNoDriveLetter"), english);
        Assert.Equal(In(culture, () => CoreStrings.Get("WipeNoDriveLetter")), translated);
        Assert.NotEqual(english, translated);
    }

    [Fact]
    public async Task Cli_JsonIsEnglishWhilePlainOutputFollowsTheWindowsLanguage()
    {
        // A clone of disk 0 onto itself is refused before anything is opened, which gives a translated refusal
        // to read back. pp runs in-process here and only lists the disks.
        var json = await RunCliAsync("de-DE", "clone", "--source", "0", "--dest", "0", "--json");
        using var document = JsonDocument.Parse(json.Out);
        var error = document.RootElement.GetProperty("Error");
        var code = error.GetProperty("Code").GetString();
        Assert.SkipWhen(code == "not_found", "This machine reported no disk 0 to refuse a clone onto.");

        var german = In("de-DE", () => CoreStrings.Get("CloneSameDisk"));
        Assert.NotEqual(CoreStrings.English("CloneSameDisk"), german);

        Assert.Equal("blocked_by_guard", code);
        Assert.Equal("Clone blocked: " + CoreStrings.English("CloneSameDisk"), error.GetProperty("Message").GetString());

        var plain = await RunCliAsync("de-DE", "clone", "--source", "0", "--dest", "0");
        Assert.Equal(json.Exit, plain.Exit);
        Assert.Contains(german, plain.Err);
    }

    [Fact]
    public async Task Cli_JsonSizeTextIgnoresTheWindowsNumberFormat()
    {
        // German Windows writes 465,66 GB. A script reading pp's JSON gets the same text on every PC.
        var json = await RunCliAsync("de-DE", "disks", "--json");
        Assert.Equal(0, json.Exit);
        using var document = JsonDocument.Parse(json.Out);
        var disks = document.RootElement.EnumerateArray().ToList();
        Assert.SkipWhen(disks.Count == 0, "This machine reported no disks.");

        foreach (var disk in disks)
            Assert.Equal(InvariantSizeText(disk.GetProperty("Size").GetInt64()), disk.GetProperty("SizeText").GetString());

        static string InvariantSizeText(long size)
        {
            var previous = CultureInfo.CurrentCulture;
            CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
            try { return SizeUtil.Format(size); }
            finally { CultureInfo.CurrentCulture = previous; }
        }
    }

    [Theory]
    [MemberData(nameof(Cultures))]
    public void HealthBanner_ColorFollowsTheLevelInEveryLanguage(string culture)
    {
        // The banner style used to compare the translated status with "Critical", so a failing disk showed
        // the neutral color in every other language. The style lives in AppStyles so it can be loaded here.
        LanguageService.Apply(LanguageService.Resolve(culture[..2])!);

        var shown = RunOnStaThread(() =>
        {
            var viewModel = new DiskHealthViewModel(new SimulatedDiskService(), new ProcessRunner(), new ActivityLog());
            try
            {
                var banner = new System.Windows.Controls.Border { DataContext = viewModel };
                banner.Resources.MergedDictionaries.Add(Theme("DarkTheme.xaml"));
                banner.Resources.MergedDictionaries.Add(Theme("AppStyles.xaml"));
                banner.Style = (System.Windows.Style)banner.FindResource("HealthBannerPanel");

                var levels = new List<(HealthStatus Level, object Background, object Expected)>();
                foreach (var (wear, brush) in new[] { (96, "DangerSoftBrush"), (90, "WarningSoftBrush"), (5, "SuccessSoftBrush") })
                {
                    viewModel.Smart = new SmartData { Wear = wear };
                    levels.Add((viewModel.HealthLevel, banner.Background, banner.FindResource(brush)));
                }
                return levels;
            }
            finally
            {
                viewModel.Dispose();
            }
        });

        Assert.Equal(new[] { HealthStatus.Critical, HealthStatus.Warning, HealthStatus.Good }, shown.Select(s => s.Level));
        Assert.All(shown, s => Assert.Same(s.Expected, s.Background));
    }

    private static System.Windows.ResourceDictionary Theme(string file) =>
        (System.Windows.ResourceDictionary)System.Windows.Application.LoadComponent(
            new Uri($"/PartitionPilot;component/Themes/{file}", UriKind.Relative));

    /// <summary>
    /// Runs pp's entry point in this process with the given Windows language and number format and captures
    /// what it prints.
    /// </summary>
    private static async Task<(int Exit, string Out, string Err)> RunCliAsync(string culture, params string[] args)
    {
        var entry = Assembly.Load(new AssemblyName("pp")).EntryPoint!;
        var previousOut = Console.Out;
        var previousError = Console.Error;
        var previousDefaultUi = CultureInfo.DefaultThreadCurrentUICulture;
        var previousDefault = CultureInfo.DefaultThreadCurrentCulture;
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        Console.SetOut(stdout);
        Console.SetError(stderr);
        try
        {
            var exit = await Task.Run(() =>
            {
                CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(culture);
                CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
                var result = entry.Invoke(null, [args]);
                return result is Task<int> task ? task.GetAwaiter().GetResult() : (int)result!;
            }, TestContext.Current.CancellationToken);
            return (exit, stdout.ToString(), stderr.ToString());
        }
        finally
        {
            Console.SetOut(previousOut);
            Console.SetError(previousError);
            CultureInfo.DefaultThreadCurrentUICulture = previousDefaultUi;
            CultureInfo.DefaultThreadCurrentCulture = previousDefault;
        }
    }

    /// <summary>WPF elements have thread affinity and require an STA apartment.</summary>
    private static T RunOnStaThread<T>(Func<T> action)
    {
        T result = default!;
        Exception? failure = null;

        var thread = new Thread(() =>
        {
            try { result = action(); }
            catch (Exception ex) { failure = ex; }
        });

        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (failure is not null)
            throw new InvalidOperationException("STA thread failed.", failure);

        return result;
    }

    private static async Task<T> InAsync<T>(string culture, Func<Task<T>> action)
    {
        var previous = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(culture);
        try
        {
            return await action();
        }
        finally
        {
            CultureInfo.CurrentUICulture = previous;
        }
    }

    private sealed class NullLog : IActivityLog
    {
        public void Log(string message) { }
    }

    /// <summary>Answers every command with empty output and runs nothing.</summary>
    private sealed class SilentRunner : IProcessRunner
    {
        public Task<string> RunDiskpartAsync(string script, IActivityLog? log = null, CancellationToken ct = default) => Task.FromResult("");
        public Task<string> RunPowerShellAsync(string command, IActivityLog? log = null, CancellationToken ct = default) => Task.FromResult("");
        public Task<string> RunExeAsync(string fileName, string arguments, IActivityLog? log = null,
            bool ignoreStderrOnSuccess = false, CancellationToken ct = default) => Task.FromResult("");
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
        if (Directory.Exists(_backupDir))
            Directory.Delete(_backupDir, recursive: true);
    }
}
