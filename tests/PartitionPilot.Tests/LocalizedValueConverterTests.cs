using System.Windows;

namespace PartitionPilot.Tests;

/// <summary>
/// Model values shown as words (the operation type under each queued entry, the Aligned column, the tags in
/// the summary before Apply All) were printed with ToString(), so a translated window still read
/// "Format", "Yes" and "Destructive".
/// </summary>
[Collection(LocalizationCollection.Name)]
public class LocalizedValueConverterTests : IDisposable
{
    private readonly AppLanguage _original = LanguageService.Current;

    [Fact]
    public void Translate_KeepsTheEnglishWordsInEnglish()
    {
        LanguageService.Apply(English);

        Assert.Equal("Yes", LocalizedValueConverter.Translate(true));
        Assert.Equal("No", LocalizedValueConverter.Translate(false));
        Assert.Equal("Format", LocalizedValueConverter.Translate(PendingOperationType.Format));
        Assert.Equal("Change Letter", LocalizedValueConverter.Translate(PendingOperationType.ChangeLetter));
    }

    [Fact]
    public void Translate_FollowsTheInterfaceLanguage()
    {
        LanguageService.Apply(German);

        Assert.Equal("Ja", LocalizedValueConverter.Translate(true));
        Assert.Equal("Nein", LocalizedValueConverter.Translate(false));
        Assert.Equal("Formatieren", LocalizedValueConverter.Translate(PendingOperationType.Format));
    }

    [Fact]
    public void Convert_ReadsTheFirstValueAndIgnoresTheLanguageTrigger()
    {
        LanguageService.Apply(German);
        var converter = new LocalizedValueConverter();

        Assert.Equal("Ja", converter.Convert([true, "Bereit"], typeof(string), null!, System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal("", converter.Convert([DependencyProperty.UnsetValue, "Bereit"], typeof(string), null!, System.Globalization.CultureInfo.InvariantCulture));
    }

    [Fact]
    public void ImpactPreview_TagsEachOperationInTheInterfaceLanguage()
    {
        var partitions = new PartitionsViewModel(
            new SimulatedDiskService(), new ProcessRunner(), new ActivityLog(), new SilentDialog(), action => action());
        partitions.Queue.Enqueue(new PendingOperation
        {
            Type = PendingOperationType.Format,
            Description = "E:",
            RiskLevel = "Destructive"
        });

        LanguageService.Apply(English);
        Assert.Contains("1. [Format] [Destructive] E:", partitions.BuildImpactPreview());

        LanguageService.Apply(German);
        var german = partitions.BuildImpactPreview();
        Assert.Contains("1. [Formatieren] [Destruktiv] E:", german);
        Assert.DoesNotContain("[Destructive]", german);
    }

    private static AppLanguage English => LanguageService.Resolve("")!;
    private static AppLanguage German => LanguageService.Resolve("de")!;

    private sealed class SilentDialog : IDialogService
    {
        public void ShowInfo(string message, string title) { }
        public void ShowWarning(string message, string title) { }
        public void ShowError(string message, string title) { }
        public bool Confirm(string message, string title) => true;
        public bool ConfirmWarning(string message, string title) => true;
        public bool ConfirmDanger(string message, string title) => true;
    }

    public void Dispose()
    {
        LanguageService.Apply(_original);
        GC.SuppressFinalize(this);
    }
}
