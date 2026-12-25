using System.Globalization;
using System.Resources;

namespace PartitionPilot;

/// <summary>
/// Resource lookup for the text Core hands to a human: the confirmations that gate wiping, cloning and
/// overwriting a disk.
/// <para>
/// Core is a plain library shared by the WPF app and <c>pp.exe</c>, so it cannot reach the app's
/// <c>LocExtension</c>. Lookups follow <see cref="CultureInfo.CurrentUICulture"/> instead, which the app sets
/// when the user picks a language and which the CLI leaves at whatever the operating system reports. Both
/// therefore satisfy the lookup without Core knowing which one is calling.
/// </para>
/// <para>
/// Model display members (disk, volume and partition names, identity text) translate in place through
/// these lookups. Text that has to stay English whatever the language is built inside
/// <see cref="InEnglish{T}"/>: pp.exe's JSON, and the files a user saves or copies for support (the
/// recovery plan, the snapshot comparison, the recovery notes).
/// </para>
/// </summary>
public static class CoreStrings
{
    private static readonly ResourceManager Resources =
        new("PartitionPilot.Properties.CoreStrings", typeof(CoreStrings).Assembly);

    /// <summary>
    /// Resolves a key: a language file next to the exe first (<see cref="TranslationFiles"/>), then the
    /// compiled resources, then English. A missing key returns the key in brackets rather than an empty
    /// string, so a typo shows up as obviously wrong text instead of a blank confirmation.
    /// </summary>
    public static string Get(string key) =>
        string.IsNullOrEmpty(key)
            ? ""
            : TranslationFiles.Lookup(key, CultureInfo.CurrentUICulture,
                  () => Resources.GetString(key, CultureInfo.InvariantCulture))
              ?? Resources.GetString(key) ?? $"[{key}]";

    /// <summary>
    /// Resolves a key and substitutes runtime values. Falls back to the unformatted text when a translation's
    /// placeholders do not match the arguments: these strings gate destructive work, so a broken translation
    /// has to leave the warning readable rather than throw on the way to showing it.
    /// </summary>
    public static string Format(string key, params object?[] args)
    {
        var template = Get(key);

        try
        {
            return string.Format(CultureInfo.CurrentCulture, template, args);
        }
        catch (FormatException)
        {
            return template;
        }
    }

    /// <summary>
    /// Runs a synchronous text build with the English resources and invariant number and date formats, then
    /// puts the thread's cultures back. Model display members translate in place, so a support file built
    /// from them would otherwise mix English headings with translated names, and sizes and dates would follow
    /// the PC's format (465,66 GB on a German one). The build must not await: the cultures are only switched
    /// for the code that runs inside the call.
    /// </summary>
    public static T InEnglish<T>(Func<T> build)
    {
        var previousUi = CultureInfo.CurrentUICulture;
        var previous = CultureInfo.CurrentCulture;
        CultureInfo.CurrentUICulture = CultureInfo.InvariantCulture;
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        try
        {
            return build();
        }
        finally
        {
            CultureInfo.CurrentUICulture = previousUi;
            CultureInfo.CurrentCulture = previous;
        }
    }

    /// <summary>
    /// The English text for a key, whatever the interface language. Members that must stay English for
    /// pp.exe and support files use this, while the window shows the localized twin of the same key, so both
    /// come from one resource entry.
    /// </summary>
    public static string English(string key, params object?[] args)
    {
        var template = string.IsNullOrEmpty(key)
            ? ""
            : Resources.GetString(key, CultureInfo.InvariantCulture) ?? $"[{key}]";

        try
        {
            return string.Format(CultureInfo.InvariantCulture, template, args);
        }
        catch (FormatException)
        {
            return template;
        }
    }
}
