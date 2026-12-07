using System.Xml;
using System.Xml.Linq;

namespace PartitionPilot.Tests;

/// <summary>
/// Guards against translated text being cut off. The merge dialog had a fixed height and
/// buttons with a fixed width sized for the English strings, so in Japanese its data-loss
/// warning showed one clipped line and the queue button lost the end of its label. A button
/// that shows a translated string takes MinWidth and grows with the text, and a dialog sizes
/// to its content.
/// </summary>
public class LocalizedLayoutConventionTests
{
    [Fact]
    public void Xaml_ButtonsWithTranslatedText_DoNotFixTheirWidth()
    {
        var root = FindRepoRoot();
        var violations = new List<string>();

        foreach (var file in XamlFiles(root))
        {
            foreach (var button in XDocument.Load(file, LoadOptions.SetLineInfo).Descendants()
                         .Where(element => element.Name.LocalName == "Button"))
            {
                var content = button.Attribute("Content")?.Value.TrimStart() ?? "";
                if (!content.StartsWith("{local:Loc ", StringComparison.Ordinal)) continue;
                if (button.Attribute("Width") is not { } width) continue;

                violations.Add(
                    $"{Path.GetRelativePath(root, file)}:{((IXmlLineInfo)button).LineNumber} " +
                    $"Button {content} has Width=\"{width.Value}\"; use MinWidth so longer translations fit");
            }
        }

        Assert.True(violations.Count == 0,
            "Translated button text is clipped by a fixed width: " + string.Join("; ", violations));
    }

    [Fact]
    public void Xaml_Dialogs_SizeToTheirContent()
    {
        var root = FindRepoRoot();
        var dialogs = Directory.GetFiles(Path.Combine(root, "src", "PartitionPilot", "Dialogs"), "*.xaml");
        var violations = new List<string>();

        Assert.NotEmpty(dialogs);
        foreach (var file in dialogs)
        {
            var window = XDocument.Load(file).Root!;
            if (window.Name.LocalName != "Window") continue;

            var sizeToContent = window.Attribute("SizeToContent")?.Value ?? "Manual";
            if (window.Attribute("Height") is not null || sizeToContent is not ("Height" or "WidthAndHeight"))
            {
                violations.Add(
                    $"{Path.GetRelativePath(root, file)} sets a fixed height (SizeToContent=\"{sizeToContent}\")");
            }
        }

        Assert.True(violations.Count == 0,
            "A dialog with a fixed height cuts off translations that wrap onto more lines: " +
            string.Join("; ", violations));
    }

    private static IEnumerable<string> XamlFiles(string root)
    {
        var app = Path.Combine(root, "src", "PartitionPilot");
        return Directory.GetFiles(app, "*.xaml", SearchOption.AllDirectories)
            .Where(file =>
            {
                var relative = Path.GetRelativePath(app, file);
                return !relative.StartsWith("bin" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) &&
                       !relative.StartsWith("obj" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
            });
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
