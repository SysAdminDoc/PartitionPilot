using System.Globalization;
using System.IO;
using System.Text.Json;

namespace PartitionPilot.Tests;

/// <summary>
/// Covers language files dropped into the Languages folder: their text wins for the keys they hold, every
/// other key keeps the compiled text, a text with the wrong placeholders is refused, and the selector lists
/// the new language.
/// </summary>
[Collection(LocalizationCollection.Name)]
public sealed class TranslationFilesTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "pp-languages-" + Guid.NewGuid().ToString("N"));
    private readonly string _originalFolder = TranslationFiles.Folder;
    private readonly Action<string>? _originalLog = TranslationFiles.Log;
    private readonly AppLanguage _originalLanguage = LanguageService.Current;
    private readonly CultureInfo _originalUiCulture = CultureInfo.CurrentUICulture;
    private readonly List<string> _logged = [];

    private static readonly AppLanguage BrazilianPortuguese = new("pt-BR", "Português (Brasil)");

    public TranslationFilesTests()
    {
        Directory.CreateDirectory(_folder);
        File.WriteAllText(Path.Combine(_folder, "pt-BR.json"), """
            {
              // Two keys from the app and one from Core translated; the rest fall through.
              "Refresh": "Atualizar",
              "NvmeSanitizeFailedBody": "Falha na limpeza NVMe.",
              "CapacityCheckRunsWindows": "O disco {0} executa o Windows em uso e não pode ser verificado.",
              "CapacityCheckGenuine": "O disco {0} guarda dados em todos os {1}.",
            }
            """);
        TranslationFiles.Folder = _folder;
        TranslationFiles.Log = _logged.Add;
    }

    [Fact]
    public void ALanguageFile_GivesItsTextForItsKeys_AndTheCompiledTextForTheRest()
    {
        LanguageService.Apply(BrazilianPortuguese);

        Assert.Equal("Atualizar", LocExtension.Get("Refresh"));
        Assert.Equal("Capacity check", LocExtension.Get("Xaml_CapacityCheck"));
        Assert.Equal("O disco 3 executa o Windows em uso e não pode ser verificado.",
            CoreStrings.Format("CapacityCheckRunsWindows", 3));
        Assert.Equal("Disk 3 reports no usable size.", CoreStrings.Format("CapacityCheckNoSize", 3));

        // English stays English: the file only answers for its own culture.
        LanguageService.Apply(LanguageService.Available[0]);
        Assert.Equal("Refresh", LocExtension.Get("Refresh"));
    }

    [Fact]
    public void ATextWithDifferentPlaceholders_FallsBackToEnglish_AndIsLogged()
    {
        LanguageService.Apply(BrazilianPortuguese);

        // The file's version drops {0}, which carries the error that explains the failure.
        Assert.Equal("NVMe sanitize failed:\n{0}", LocExtension.Get("NvmeSanitizeFailedBody"));
        // This one drops {2}.
        Assert.StartsWith("Disk 3 keeps data across its full 64 GB.", CoreStrings.Format("CapacityCheckGenuine", 3, "64 GB", 576));

        Assert.Contains(_logged, m => m.Contains("NvmeSanitizeFailedBody", StringComparison.Ordinal));
        Assert.Contains(_logged, m => m.Contains("CapacityCheckGenuine", StringComparison.Ordinal));
    }

    [Fact]
    public void TheSelectorListsTheFilesLanguage_AndTheStarterFileHoldsEveryCoreKey()
    {
        var languages = LanguageService.WithLanguageFiles(TranslationFiles.FindCultures());
        var added = Assert.Single(languages, l => l.Code == "pt-BR");
        Assert.StartsWith("Português", added.DisplayName);

        var starter = Path.Combine(_folder, "starter", "en.json");
        using (var core = TranslationFiles.OpenCoreEnglish())
            Assert.True(TranslationFiles.WriteStarterFile(starter, [core]) > 300);
        var written = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(starter))!;
        Assert.Equal("Disk {0} holds the running Windows, so it can't be checked.", written["CapacityCheckRunsWindows"]);
    }

    public void Dispose()
    {
        LanguageService.Apply(_originalLanguage);
        CultureInfo.CurrentUICulture = _originalUiCulture;
        TranslationFiles.Folder = _originalFolder;
        TranslationFiles.Log = _originalLog;
        Directory.Delete(_folder, recursive: true);
    }
}
