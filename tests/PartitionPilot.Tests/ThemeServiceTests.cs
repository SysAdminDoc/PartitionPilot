using System.Windows;
using System.Xml.Linq;

namespace PartitionPilot.Tests;

public class ThemeServiceTests
{
    private static ResourceDictionary Theme(string name)
    {
        var dictionary = new ResourceDictionary();
        dictionary[ThemeService.ThemeDictionaryKey] = name;
        return dictionary;
    }

    [Fact]
    public void ReplaceThemeDictionary_SwapsOnlyTheThemeAndClearsLeftovers()
    {
        var other = new ResourceDictionary();
        var styles = new ResourceDictionary();
        // What earlier switches left behind: a framework dictionary in front, two theme dictionaries, styles.
        var merged = new List<ResourceDictionary> { other, Theme("Light"), Theme("Dark"), styles };

        ThemeService.ReplaceThemeDictionary(merged, Theme("HighContrast"));
        ThemeService.ReplaceThemeDictionary(merged, Theme("Dark"));

        Assert.Equal(3, merged.Count);
        Assert.Same(other, merged[0]);
        Assert.Equal("Dark", merged[1][ThemeService.ThemeDictionaryKey]);
        Assert.Same(styles, merged[2]);
    }

    [Fact]
    public void ContrastTheme_WinsOverThePreference_AndDefinesEveryKeyTheOtherThemesDo()
    {
        Assert.Equal("Themes/HighContrastTheme.xaml", ThemeService.ResolveThemeFile(highContrast: true, dark: true));
        Assert.Equal("Themes/HighContrastTheme.xaml", ThemeService.ResolveThemeFile(highContrast: true, dark: false));
        Assert.Equal("Themes/LightTheme.xaml", ThemeService.ResolveThemeFile(highContrast: false, dark: false));

        var themes = Path.Combine(FindRepoRoot(), "src", "PartitionPilot", "Themes");
        var dark = Keys(Path.Combine(themes, "DarkTheme.xaml"));
        Assert.Contains(ThemeService.ThemeDictionaryKey, dark);
        Assert.Equal(dark, Keys(Path.Combine(themes, "LightTheme.xaml")));
        Assert.Equal(dark, Keys(Path.Combine(themes, "HighContrastTheme.xaml")));
    }

    private static SortedSet<string> Keys(string path)
    {
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        return new SortedSet<string>(XDocument.Load(path).Root!.Elements()
            .Select(element => (string?)element.Attribute(x + "Key"))
            .OfType<string>());
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "README.md")) &&
                Directory.Exists(Path.Combine(dir.FullName, "src", "PartitionPilot")))
                return dir.FullName;
            dir = dir.Parent!;
        }
        throw new InvalidOperationException("Repository root not found from " + AppContext.BaseDirectory);
    }
}
