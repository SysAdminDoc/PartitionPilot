using System.IO;
using System.Windows;
using Microsoft.Win32;

namespace PartitionPilot;

public enum ThemePreference { Dark, Light, System }

public static class ThemeService
{
    private static readonly string SettingsDir = ResolveSettingsDir();
    private static readonly string SettingsFile = Path.Combine(SettingsDir, "settings.txt");
    private static volatile bool _isListeningForSystemChanges;

    public static ThemePreference Preference { get; private set; } = ThemePreference.Dark;
    public static bool IsDarkMode => ResolveIsDark();
    public static event EventHandler? ThemeChanged;

    public static void LoadAndApply()
    {
        Preference = LoadPreference();
        ApplyTheme();
        if (!_isListeningForSystemChanges)
        {
            SystemEvents.UserPreferenceChanged += OnSystemPreferenceChanged;
            SystemParameters.StaticPropertyChanged += OnSystemParameterChanged;
            _isListeningForSystemChanges = true;
        }
    }

    public static void Shutdown()
    {
        if (!_isListeningForSystemChanges)
            return;

        SystemEvents.UserPreferenceChanged -= OnSystemPreferenceChanged;
        SystemParameters.StaticPropertyChanged -= OnSystemParameterChanged;
        _isListeningForSystemChanges = false;
    }

    public static void CycleTheme()
    {
        Preference = Preference switch
        {
            ThemePreference.Dark => ThemePreference.Light,
            ThemePreference.Light => ThemePreference.System,
            _ => ThemePreference.Dark
        };
        SavePreference(Preference);
        ApplyTheme();
    }

    /// <summary>
    /// Label for the toggle, which names the theme the next press will switch to. Resolved on each call
    /// rather than cached so it follows a language change.
    /// </summary>
    public static string GetLabel() => LocExtension.Get(Preference switch
    {
        ThemePreference.Dark => "ThemeLightMode",
        ThemePreference.Light => "ThemeSystemTheme",
        _ => "ThemeDarkMode"
    });

    /// <summary>The key every theme dictionary (Dark, Light, HighContrast) defines, holding its name.</summary>
    public const string ThemeDictionaryKey = "ThemeDictionary";

    /// <summary>A Windows contrast theme is on, so the app is drawn in its colours whatever the preference.</summary>
    public static bool IsHighContrast => ForceHighContrast || SystemParameters.HighContrast;

    /// <summary>Draws the contrast theme with the current system colours; the screenshot tool sets it.</summary>
    public static bool ForceHighContrast { get; private set; }

    private static bool _appliedHighContrast;

    /// <summary>
    /// The application's own theme dictionary is swapped and nothing else. This used to replace whatever
    /// sat first in the merged list, which after the app set <c>Application.ThemeMode</c> was WPF's
    /// Fluent dictionary: the app's dark colours stayed behind it and won every lookup, so Light never
    /// showed, and each switch left one more dictionary behind. The app's look comes from AppStyles.xaml
    /// on WPF's classic control styles, so Fluent isn't turned on either.
    /// </summary>
    private static void ApplyTheme()
    {
        // Named by assembly, so it also resolves when another program hosts the window (the screenshot tool).
        var assembly = typeof(ThemeService).Assembly.GetName().Name;
        var themeDict = new ResourceDictionary
        {
            Source = new Uri($"pack://application:,,,/{assembly};component/{ResolveThemeFile()}", UriKind.Absolute)
        };
        ReplaceThemeDictionary(Application.Current.Resources.MergedDictionaries, themeDict);
        _appliedHighContrast = IsHighContrast;

        ThemeChanged?.Invoke(null, EventArgs.Empty);
    }

    public static string ResolveThemeFile() => ResolveThemeFile(IsHighContrast, ResolveIsDark());

    public static string ResolveThemeFile(bool highContrast, bool dark) =>
        highContrast ? "Themes/HighContrastTheme.xaml" : dark ? "Themes/DarkTheme.xaml" : "Themes/LightTheme.xaml";

    /// <summary>
    /// Puts <paramref name="themeDict"/> where the first theme dictionary was (or first, if there was none)
    /// and removes every theme dictionary, so stale ones can't outrank it. Other dictionaries stay put.
    /// </summary>
    public static void ReplaceThemeDictionary(IList<ResourceDictionary> merged, ResourceDictionary themeDict)
    {
        var index = -1;
        for (var i = merged.Count - 1; i >= 0; i--)
        {
            if (!merged[i].Contains(ThemeDictionaryKey))
                continue;
            merged.RemoveAt(i);
            index = i;
        }

        merged.Insert(index < 0 ? 0 : index, themeDict);
    }

    private static bool ResolveIsDark()
    {
        if (Preference == ThemePreference.Dark) return true;
        if (Preference == ThemePreference.Light) return false;
        return !IsSystemLightTheme();
    }

    private static bool IsSystemLightTheme()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            var value = key?.GetValue("AppsUseLightTheme");
            return value is int i && i == 1;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>WPF raises this once it has read the new value, so it's the signal for contrast on or off.</summary>
    private static void OnSystemParameterChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SystemParameters.HighContrast))
            QueueApplyTheme();
    }

    private static void OnSystemPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        if (!_isListeningForSystemChanges) return;

        // Switching from one contrast theme to another changes the colours but not HighContrast.
        if (e.Category == UserPreferenceCategory.Color && (_appliedHighContrast || IsHighContrast))
            QueueApplyTheme();
        else if (e.Category == UserPreferenceCategory.General && Preference == ThemePreference.System)
            QueueApplyTheme();
    }

    private static void QueueApplyTheme()
    {
        if (!_isListeningForSystemChanges) return;

        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
            return;

        try
        {
            dispatcher.BeginInvoke(() =>
            {
                if (_isListeningForSystemChanges &&
                    Application.Current is not null &&
                    !dispatcher.HasShutdownStarted &&
                    !dispatcher.HasShutdownFinished)
                {
                    ApplyTheme();
                }
            });
        }
        catch (InvalidOperationException)
        {
            // The dispatcher completed shutdown between the state check and queueing.
        }
    }

    private static ThemePreference LoadPreference()
    {
        try
        {
            if (File.Exists(SettingsFile))
            {
                var content = File.ReadAllText(SettingsFile).Trim().ToLowerInvariant();
                return content switch
                {
                    "light" => ThemePreference.Light,
                    "system" => ThemePreference.System,
                    _ => ThemePreference.Dark
                };
            }
        }
        catch { }
        return ThemePreference.Dark;
    }

    private static void SavePreference(ThemePreference preference)
    {
        var value = preference switch
        {
            ThemePreference.Light => "light",
            ThemePreference.System => "system",
            _ => "dark"
        };
        try
        {
            Directory.CreateDirectory(SettingsDir);
            File.WriteAllText(SettingsFile, value);
        }
        catch { }

        // The shared copy lets the elevated session start in the same theme. A portable copy keeps its one
        // settings file next to the exe, which SettingsFile already is.
        if (AppDataPaths.IsPortable())
            return;
        try
        {
            var sharedDir = AppDataPaths.MachineRoot;
            Directory.CreateDirectory(sharedDir);
            File.WriteAllText(Path.Combine(sharedDir, "settings.txt"), value);
        }
        catch { }
    }

    internal static string ResolveSettingsDir(string? exeDirectory = null)
    {
        if (AppDataPaths.IsPortable(exeDirectory))
            return AppDataPaths.Root(exeDirectory);
        if (File.Exists(Path.Combine(AppDataPaths.MachineRoot, "settings.txt")))
            return AppDataPaths.MachineRoot;
        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PartitionPilot");
    }
}
