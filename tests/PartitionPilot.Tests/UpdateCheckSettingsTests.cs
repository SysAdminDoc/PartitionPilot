using Microsoft.Win32;

namespace PartitionPilot.Tests;

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ShellSettingsFileCollection
{
    // ShellSettingsService.DirectoryOverride is process-wide, so these tests run alone.
    public const string Name = "Shell settings file";
}

[Collection(ShellSettingsFileCollection.Name)]
public sealed class UpdateCheckSettingsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"pp_updatecheck_{Guid.NewGuid():N}");
    private readonly string _policyKey = $@"Software\PartitionPilotTests_{Guid.NewGuid():N}";
    private readonly ActivityLog _log = new();
    private int _checks;

    public UpdateCheckSettingsTests()
    {
        Directory.CreateDirectory(_dir);
        ShellSettingsService.DirectoryOverride = _dir;
    }

    public void Dispose()
    {
        ShellSettingsService.DirectoryOverride = null;
        Registry.CurrentUser.DeleteSubKeyTree(_policyKey, throwOnMissingSubKey: false);
        try { Directory.Delete(_dir, recursive: true); } catch { /* best-effort */ }
    }

    // The check is a counter here, so a test sees exactly when the app would have gone online.
    private UpdateCheckViewModel Switch(
        bool? stored, bool? machinePolicy = null, bool? userPolicy = null, bool simulation = false) =>
        new(UpdateCheckSettings.Resolve(stored, machinePolicy, userPolicy), simulation, _log,
            () => { _checks++; return Task.CompletedTask; });

    [Theory]
    [InlineData(null, null, null, false, false, true)]
    [InlineData(true, null, null, true, false, false)]
    [InlineData(false, null, null, false, false, false)]
    [InlineData(true, false, null, false, true, false)]
    [InlineData(false, true, null, true, true, false)]
    [InlineData(true, null, false, false, true, false)]
    [InlineData(null, true, false, true, true, false)]
    public void Resolve_PolicyWinsThenTheStoredChoice(
        bool? stored, bool? machine, bool? user, bool enabled, bool setByPolicy, bool needsChoice)
    {
        Assert.Equal(
            new UpdateCheckState(enabled, setByPolicy, needsChoice),
            UpdateCheckSettings.Resolve(stored, machine, user));
    }

    [Fact]
    public void SwitchedOff_NeverGoesOnline()
    {
        var updates = Switch(stored: false);

        updates.Start();

        Assert.Equal(0, _checks);
        Assert.False(updates.IsOn);
        Assert.False(updates.ShowNotice);
        Assert.True(updates.CanChange);
    }

    [Fact]
    public void SwitchedOn_ChecksOnceAtStartup()
    {
        var updates = Switch(stored: true);

        updates.Start();
        updates.Start();

        Assert.Equal(1, _checks);
    }

    [Fact]
    public void NoAnswerYet_AsksBeforeTheFirstCheck()
    {
        var updates = Switch(stored: null);

        updates.Start();
        Assert.Equal(0, _checks);
        Assert.True(updates.ShowNotice);

        updates.KeepCommand.Execute(null);

        Assert.Equal(1, _checks);
        Assert.False(updates.ShowNotice);
        Assert.True(updates.IsOn);
        Assert.True(ShellSettingsService.Load().CheckForUpdates);
    }

    [Fact]
    public void NoAnswerYet_TurningItOffStoresOffAndStaysOffline()
    {
        var updates = Switch(stored: null);

        updates.Start();
        updates.TurnOffCommand.Execute(null);

        Assert.Equal(0, _checks);
        Assert.False(updates.ShowNotice);
        Assert.False(ShellSettingsService.Load().CheckForUpdates);
    }

    [Fact]
    public void UntickingTheSwitch_StoresOff()
    {
        var updates = Switch(stored: true);

        updates.IsOn = false;

        Assert.False(updates.IsOn);
        Assert.False(ShellSettingsService.Load().CheckForUpdates);
    }

    [Fact]
    public void PolicyOff_LocksTheSwitchAndStaysOffline()
    {
        var updates = Switch(stored: true, machinePolicy: false);

        updates.Start();
        updates.IsOn = true;

        Assert.Equal(0, _checks);
        Assert.False(updates.IsOn);
        Assert.False(updates.CanChange);
        Assert.False(updates.ShowNotice);
        Assert.Null(ShellSettingsService.Load().CheckForUpdates);
        Assert.Equal(LocExtension.Get("CheckForUpdatesPolicyTooltip"), updates.ToolTip);
    }

    [Fact]
    public void SimulatedSession_NeverAsksOrChecks()
    {
        var unanswered = Switch(stored: null, simulation: true);
        unanswered.Start();
        Assert.False(unanswered.ShowNotice);
        unanswered.KeepCommand.Execute(null);

        Switch(stored: true, simulation: true).Start();

        Assert.Equal(0, _checks);
    }

    [Fact]
    public void PolicyValue_IsReadAsADword()
    {
        using var key = Registry.CurrentUser.CreateSubKey(_policyKey);
        Assert.Null(UpdateCheckSettings.ReadPolicy(RegistryHive.CurrentUser, _policyKey));

        key.SetValue(UpdateCheckSettings.PolicyValueName, 0, RegistryValueKind.DWord);
        Assert.False(UpdateCheckSettings.ReadPolicy(RegistryHive.CurrentUser, _policyKey));

        key.SetValue(UpdateCheckSettings.PolicyValueName, 1, RegistryValueKind.DWord);
        Assert.True(UpdateCheckSettings.ReadPolicy(RegistryHive.CurrentUser, _policyKey));

        // Group Policy writes a DWORD. A string is somebody's hand edit, so it counts as unset.
        key.SetValue(UpdateCheckSettings.PolicyValueName, "0", RegistryValueKind.String);
        Assert.Null(UpdateCheckSettings.ReadPolicy(RegistryHive.CurrentUser, _policyKey));
    }

    [Fact]
    public void InstallerArgument_StoresOff()
    {
        Assert.False(UpdateCheckSettings.ApplyStartupArguments(["--simulate"]));
        Assert.Null(ShellSettingsService.Load().CheckForUpdates);

        Assert.True(UpdateCheckSettings.ApplyStartupArguments(["--simulate", "--No-Update-Check"]));
        Assert.False(ShellSettingsService.Load().CheckForUpdates);
    }

    [Fact]
    public void SavingTheWindowLayout_KeepsTheUpdateChoice()
    {
        ShellSettingsService.Update(settings => settings.CheckForUpdates = false);

        ShellSettingsService.Update(settings => settings.WindowWidth = 900);

        var loaded = ShellSettingsService.Load();
        Assert.False(loaded.CheckForUpdates);
        Assert.Equal(900, loaded.WindowWidth);
    }
}
