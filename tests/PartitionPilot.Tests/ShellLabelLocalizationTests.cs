using System.Text.RegularExpressions;

namespace PartitionPilot.Tests;

/// <summary>
/// The XAML localization gate only sees strings declared in markup, so user-visible text assigned from a
/// view model went untranslated for as long as there was no way to change language. These cover the
/// shell labels that come from code.
/// </summary>
[Collection(LocalizationCollection.Name)]
public class ShellLabelLocalizationTests : IDisposable
{
    private readonly AppLanguage _original = LanguageService.Current;

    [Theory]
    [InlineData("ThemeLightMode")]
    [InlineData("ThemeSystemTheme")]
    [InlineData("ThemeDarkMode")]
    [InlineData("SessionStateLabel")]
    [InlineData("AdminSession")]
    [InlineData("ReadOnlySession")]
    [InlineData("AdminSessionDetail")]
    [InlineData("ReadOnlySessionDetail")]
    [InlineData("ElevationStandard")]
    [InlineData("ElevationAdminProtection")]
    [InlineData("ElevationLegacyUac")]
    public void EveryShellLabelKey_TranslatesInEveryShippedLanguage(string key)
    {
        foreach (var language in LanguageService.Available)
        {
            LanguageService.Apply(language);
            var value = LocExtension.Get(key);

            Assert.False(string.IsNullOrWhiteSpace(value));
            // LocExtension returns "[Key]" when a key is missing from a locale's resources.
            Assert.NotEqual($"[{key}]", value);
        }
    }

    [Fact]
    public void ThemeLabel_FollowsTheInterfaceLanguage()
    {
        // This is the label sitting directly beside the language selector, so leaving it in English is
        // the most visible way the feature could look broken.
        LanguageService.Apply(English);
        var english = ThemeService.GetLabel();

        LanguageService.Apply(German);
        var german = ThemeService.GetLabel();

        Assert.False(string.IsNullOrWhiteSpace(english));
        Assert.NotEqual(english, german);
    }

    [Theory]
    [InlineData(true, "ElevationAdminProtection", "ElevationLegacyUac")]
    [InlineData(false, "ElevationStandard", "ElevationStandard")]
    public void ElevationContext_ResolvesToAKeyRatherThanAnEnglishLiteral(
        bool isAdmin, string firstAcceptable, string secondAcceptable)
    {
        var key = MainViewModel.DetectElevationContextKey(isAdmin);

        Assert.Contains(key, new[] { firstAcceptable, secondAcceptable });
        Assert.NotEqual($"[{key}]", LocExtension.Get(key));
    }

    [Fact]
    public void NoShellLabelIsAssignedAsAnEnglishLiteral()
    {
        // Guards the regression this item fixed: a future label assigned as a bare string would be
        // invisible to the XAML gate and would silently stay English for every translated user.
        var source = File.ReadAllText(Path.Combine(RepoRoot(), "src", "PartitionPilot", "ViewModels", "MainViewModel.cs"));

        var offenders = Regex.Matches(source, @"(?<prop>AdminSessionText|AdminSessionDetail|SessionStateText|ElevationContextText)\s*=\s*""")
            .Select(m => m.Groups["prop"].Value)
            .Distinct()
            .ToList();

        Assert.Empty(offenders);
    }

    [Fact]
    public void PendingOperationCount_FollowsTheInterfaceLanguage()
    {
        // The counter above the queue was built in the core library, so every translated window still
        // read "1 pending operation".
        var partitions = new PartitionsViewModel(
            new SimulatedDiskService(), new ProcessRunner(), new ActivityLog(), new SilentDialog(), action => action());

        LanguageService.Apply(English);
        Assert.Equal("No pending operations", partitions.PendingCountText);
        partitions.Queue.Enqueue(new PendingOperation { Type = PendingOperationType.Format });
        Assert.Equal("1 pending operation", partitions.PendingCountText);
        partitions.Queue.Enqueue(new PendingOperation { Type = PendingOperationType.Delete });
        Assert.Equal("2 pending operations", partitions.PendingCountText);

        foreach (var language in Translations)
        {
            LanguageService.Apply(language);

            Assert.NotEqual("2 pending operations", partitions.PendingCountText);
            Assert.Contains("2", partitions.PendingCountText);
        }

        partitions.Queue.Remove(partitions.Queue.Pending[0]);
        foreach (var language in Translations)
        {
            LanguageService.Apply(language);

            Assert.NotEqual("1 pending operation", partitions.PendingCountText);
            Assert.Contains("1", partitions.PendingCountText);
        }
    }

    [Fact]
    public void LogEntryCount_FollowsTheInterfaceLanguage()
    {
        var log = new ActivityLog();

        LanguageService.Apply(English);
        log.Log("first");
        Assert.Equal("1 entry", log.EntryCountText);
        log.Log("second");
        Assert.Equal("2 entries", log.EntryCountText);

        foreach (var language in Translations)
        {
            LanguageService.Apply(language);

            Assert.NotEqual("2 entries", log.EntryCountText);
            Assert.Contains("2", log.EntryCountText);
        }
    }

    [Fact]
    public void EveryQueuedOperationType_HasALabelInEveryShippedLanguage()
    {
        // The queue shows the operation type under each entry and in the summary before Apply All. The
        // label is looked up by the enum member's name, so a new member needs a resource of that name.
        foreach (var language in LanguageService.Available)
        {
            LanguageService.Apply(language);

            foreach (var type in Enum.GetValues<PendingOperationType>())
                Assert.NotEqual($"[{type}]", LocExtension.Get(type.ToString()));
        }
    }

    private static AppLanguage English => LanguageService.Resolve("")!;
    private static AppLanguage German => LanguageService.Resolve("de")!;

    /// <summary>Every shipped language that is not the built-in English.</summary>
    private static IEnumerable<AppLanguage> Translations =>
        LanguageService.Available.Where(language => language.Code.Length > 0);

    private sealed class SilentDialog : IDialogService
    {
        public void ShowInfo(string message, string title) { }
        public void ShowWarning(string message, string title) { }
        public void ShowError(string message, string title) { }
        public bool Confirm(string message, string title) => true;
        public bool ConfirmWarning(string message, string title) => true;
        public bool ConfirmDanger(string message, string title) => true;
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "LICENSE")))
            dir = dir.Parent;

        return dir?.FullName ?? throw new InvalidOperationException("Repository root not found.");
    }

    public void Dispose()
    {
        LanguageService.Apply(_original);
        GC.SuppressFinalize(this);
    }
}
