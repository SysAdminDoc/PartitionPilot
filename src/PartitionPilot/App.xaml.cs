using System.Windows;

namespace PartitionPilot;

public partial class App : Application
{
    // Backed by the Core guard, so every process start and raw disk handle refuses in a simulated session.
    public static bool IsSimulationMode
    {
        get => SimulationGuard.IsActive;
        private set => SimulationGuard.IsActive = value;
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        IsSimulationMode = e.Args.Contains("--simulate", StringComparer.OrdinalIgnoreCase);
        UpdateCheckSettings.ApplyStartupArguments(e.Args);

        // Before the first window is built, so the shell's XAML resolves in the right language rather
        // than rendering in English and switching a moment later.
        LanguageService.LoadAndApply(ShellSettingsService.Load().Language);
        ThemeService.LoadAndApply();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        ThemeService.Shutdown();
        base.OnExit(e);
    }
}
