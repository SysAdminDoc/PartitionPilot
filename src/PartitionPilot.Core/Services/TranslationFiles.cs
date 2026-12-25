using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PartitionPilot;

/// <summary>
/// Translations kept as plain files in a <c>Languages</c> folder next to the exe, so a new language needs
/// no build. Each <c>&lt;culture&gt;.json</c> maps resource keys to text, for the app's strings and Core's
/// alike. A lookup tries the file for the culture, then the file for its parent (pt-BR, then pt), and
/// returns null when neither has the key, so the caller falls through to the compiled resources and then
/// English.
/// <para>
/// A text whose <c>{0}</c>-style placeholders differ from the English one is skipped and reported once,
/// the same rule the compiled translations are held to: most of these strings report failures, and a
/// missing placeholder would hide the detail that explains one.
/// </para>
/// </summary>
public static partial class TranslationFiles
{
    private static readonly ConcurrentDictionary<string, IReadOnlyDictionary<string, string>> Loaded =
        new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, byte> Reported = new(StringComparer.Ordinal);
    private static string _folder = Path.Combine(AppContext.BaseDirectory, "Languages");

    /// <summary>The folder searched for language files. Changing it forgets what was loaded.</summary>
    public static string Folder
    {
        get => _folder;
        set
        {
            _folder = value;
            Loaded.Clear();
            Reported.Clear();
        }
    }

    private static readonly ConcurrentQueue<string> Pending = new();
    private static Action<string>? _log;

    /// <summary>
    /// Hears about files that can't be read and texts that are skipped. The app points it at its log once
    /// that exists; whatever was reported before then is passed on when it's set.
    /// </summary>
    public static Action<string>? Log
    {
        get => _log;
        set
        {
            _log = value;
            while (value is not null && Pending.TryDequeue(out var message))
                value(message);
        }
    }

    /// <summary>The cultures that have a file in <see cref="Folder"/>, by culture name.</summary>
    public static IReadOnlyList<CultureInfo> FindCultures()
    {
        if (!Directory.Exists(Folder))
            return [];

        var cultures = new List<CultureInfo>();
        foreach (var path in Directory.EnumerateFiles(Folder, "*.json"))
        {
            var name = Path.GetFileNameWithoutExtension(path);
            try
            {
                var culture = CultureInfo.GetCultureInfo(name);
                if (!string.IsNullOrEmpty(culture.Name) &&
                    string.Equals(culture.Name, name, StringComparison.OrdinalIgnoreCase))
                    cultures.Add(culture);
            }
            catch (CultureNotFoundException)
            {
                Report($"file:{path}", $"Language file {path} isn't named after a culture (for example pt-BR.json), so it's ignored.");
            }
        }
        return [.. cultures.OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase)];
    }

    /// <summary>
    /// The file's text for <paramref name="key"/> in <paramref name="culture"/>, or null to fall through.
    /// <paramref name="english"/> gives the English text the placeholders are checked against.
    /// </summary>
    public static string? Lookup(string key, CultureInfo? culture, Func<string?> english)
    {
        for (var current = culture; current is not null && !string.IsNullOrEmpty(current.Name); current = current.Parent)
        {
            var table = Loaded.GetOrAdd(current.Name, Load);
            if (!table.TryGetValue(key, out var text))
                continue;

            var englishText = english();
            if (englishText is not null && !SamePlaceholders(text, englishText))
            {
                Report($"{current.Name}:{key}",
                    $"Language file {current.Name}.json: \"{key}\" doesn't use the same {{0}}-style placeholders as the English text, so the built-in text is shown instead.");
                return null;
            }
            return text;
        }
        return null;
    }

    /// <summary>Opens Core's compiled English strings, for <see cref="WriteStarterFile"/>.</summary>
    public static Stream OpenCoreEnglish() =>
        typeof(TranslationFiles).Assembly.GetManifestResourceStream("PartitionPilot.Properties.CoreStrings.resources")
        ?? throw new InvalidOperationException("Core's English strings aren't embedded in this build.");

    /// <summary>
    /// Writes every key and English text from the given compiled <c>.resources</c> streams to one JSON file,
    /// sorted by key: the starting point for a new language file. Returns how many keys were written.
    /// </summary>
    public static int WriteStarterFile(string path, IEnumerable<Stream> resources)
    {
        var texts = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var stream in resources)
        {
            using var reader = new System.Resources.ResourceReader(stream);
            foreach (System.Collections.DictionaryEntry entry in reader)
            {
                if (entry.Key is string key && entry.Value is string text)
                    texts[key] = text;
            }
        }

        var folder = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(folder))
            Directory.CreateDirectory(folder);

        using var output = File.Create(path);
        JsonSerializer.Serialize(output, texts, new JsonSerializerOptions
        {
            WriteIndented = true,
            // The file is for people to edit, so accents, quotes and angle brackets stay as typed.
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        });
        return texts.Count;
    }

    internal static bool SamePlaceholders(string text, string english) =>
        PlaceholderIndexes(text).SetEquals(PlaceholderIndexes(english));

    private static HashSet<int> PlaceholderIndexes(string value) =>
        PlaceholderPattern().Matches(value).Select(m => int.Parse(m.Groups["index"].Value, CultureInfo.InvariantCulture)).ToHashSet();

    [GeneratedRegex(@"\{(?<index>\d+)(?:[,:][^}]*)?\}")]
    private static partial Regex PlaceholderPattern();

    private static IReadOnlyDictionary<string, string> Load(string cultureName)
    {
        var path = Path.Combine(Folder, cultureName + ".json");
        if (!File.Exists(path))
            return new Dictionary<string, string>();

        try
        {
            using var stream = File.OpenRead(path);
            var table = JsonSerializer.Deserialize<Dictionary<string, string>>(stream,
                new JsonSerializerOptions { ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            return table ?? new Dictionary<string, string>();
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            Report($"file:{path}", $"Language file {path} can't be read ({ex.Message}), so the built-in text is shown.");
            return new Dictionary<string, string>();
        }
    }

    private static void Report(string id, string message)
    {
        if (!Reported.TryAdd(id, 0))
            return;
        if (_log is { } log)
            log(message);
        else
            Pending.Enqueue(message);
    }
}
