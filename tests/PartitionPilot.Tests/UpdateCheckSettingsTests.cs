using System.Net;
using Microsoft.Win32;

namespace PartitionPilot.Tests;

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ShellSettingsFileCollection
{
    // ShellSettingsService.DirectoryOverride, UpdateChoiceStore.SubKey and UpdateService.NetworkAllowed are
    // process-wide, so these tests run alone.
    public const string Name = "Shell settings file";
}

[Collection(ShellSettingsFileCollection.Name)]
public sealed class UpdateCheckSettingsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"pp_updatecheck_{Guid.NewGuid():N}");
    private readonly string _policyKey = $@"Software\PartitionPilotTests_{Guid.NewGuid():N}";
    private readonly string _storeKey = $@"Software\PartitionPilotTests_{Guid.NewGuid():N}";
    private readonly ActivityLog _log = new();
    private int _checks;

    public UpdateCheckSettingsTests()
    {
        Directory.CreateDirectory(_dir);
        ShellSettingsService.DirectoryOverride = _dir;
        UpdateChoiceStore.SubKey = _storeKey;
        UpdateService.NetworkAllowed = false;
    }

    public void Dispose()
    {
        ShellSettingsService.DirectoryOverride = null;
        UpdateChoiceStore.SubKey = UpdateChoiceStore.DefaultSubKey;
        UpdateService.NetworkAllowed = false;
        UpdateService.HandlerOverride = null;
        Registry.CurrentUser.DeleteSubKeyTree(_policyKey, throwOnMissingSubKey: false);
        Registry.CurrentUser.DeleteSubKeyTree(_storeKey, throwOnMissingSubKey: false);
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

    [Theory]
    [InlineData(false, true, false)]
    [InlineData(true, false, true)]
    public void Current_ReadsTheMachinePolicyBeforeTheUsers(bool machine, bool user, bool expected)
    {
        var state = UpdateCheckSettings.Current(storedChoice: null,
            hive => hive == RegistryHive.LocalMachine ? machine : user);

        Assert.Equal(new UpdateCheckState(expected, SetByPolicy: true, NeedsChoice: false), state);
    }

    [Fact]
    public void Current_UsesThisUsersStoredChoice()
    {
        Assert.True(UpdateCheckSettings.Current().NeedsChoice || UpdateCheckSettings.Current().SetByPolicy);

        UpdateChoiceStore.Save(false);

        // A PC with a CheckForUpdates policy shows the policy instead, which the test above covers.
        Assert.SkipWhen(UpdateCheckSettings.Current().SetByPolicy, "This PC has a CheckForUpdates policy value.");
        Assert.Equal(new UpdateCheckState(false, SetByPolicy: false, NeedsChoice: false), UpdateCheckSettings.Current());
    }

    [Fact]
    public void TheChoice_IsADwordUnderTheUsersOwnKey()
    {
        Assert.Null(UpdateChoiceStore.Load());

        Assert.True(UpdateChoiceStore.Save(false));
        using (var key = Registry.CurrentUser.OpenSubKey(_storeKey))
        {
            Assert.Equal(RegistryValueKind.DWord, key!.GetValueKind(UpdateChoiceStore.ValueName));
            Assert.Equal(0, key.GetValue(UpdateChoiceStore.ValueName));
        }

        Assert.True(UpdateChoiceStore.Save(true));
        Assert.True(UpdateChoiceStore.Load());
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
        Assert.True(UpdateChoiceStore.Load());
    }

    [Fact]
    public void NoAnswerYet_TurningItOffStoresOffAndStaysOffline()
    {
        var updates = Switch(stored: null);

        updates.Start();
        updates.TurnOffCommand.Execute(null);

        Assert.Equal(0, _checks);
        Assert.False(updates.ShowNotice);
        Assert.False(UpdateChoiceStore.Load());
    }

    [Fact]
    public void UntickingTheSwitch_StoresOff()
    {
        var updates = Switch(stored: true);

        updates.IsOn = false;

        Assert.False(updates.IsOn);
        Assert.False(UpdateChoiceStore.Load());
    }

    [Fact]
    public void AChoiceThatCannotBeSaved_SaysSoAndStillHoldsForTheSession()
    {
        var warnings = new List<string>();
        var updates = new UpdateCheckViewModel(UpdateCheckSettings.Resolve(null, null, null), false, _log,
            () => { _checks++; return Task.CompletedTask; },
            warn: warnings.Add, saveChoice: (_, _) => false);

        updates.Start();
        updates.TurnOffCommand.Execute(null);

        Assert.Equal(new[] { LocExtension.Get("UpdateChoiceNotSaved") }, warnings);
        Assert.False(updates.IsOn);
        Assert.False(updates.ShowNotice);
        Assert.Equal(0, _checks);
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
        Assert.Null(UpdateChoiceStore.Load());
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
        Assert.False(UpdateService.NetworkAllowed);
    }

    // The switch also shuts the service itself, so a caller that skips the switch still can't reach GitHub.
    [Fact]
    public async Task ReleaseCheck_SendsNothingUntilTheSwitchIsOn()
    {
        var handler = new CountingHandler();
        UpdateService.HandlerOverride = handler;
        var lines = new Lines();

        Assert.Null(await UpdateService.CheckForUpdateAsync(lines));
        Switch(stored: false).Start();
        Assert.Null(await UpdateService.CheckForUpdateAsync(lines));
        Assert.Equal(0, handler.Requests);
        Assert.Contains("Release check skipped: the update check is off.", lines.Logged);

        var updates = Switch(stored: true);
        updates.Start();
        Assert.NotNull(await UpdateService.CheckForUpdateAsync(lines));
        Assert.Equal(1, handler.Requests);

        updates.IsOn = false;
        Assert.Null(await UpdateService.CheckForUpdateAsync(lines));
        Assert.Equal(1, handler.Requests);
    }

    [Fact]
    public async Task VelopackCheck_IsSkippedWhileTheSwitchIsOff()
    {
        var lines = new Lines();

        Assert.Null(await UpdateService.CheckForVelopackUpdateAsync(lines));

        Assert.Equal(new[] { "Velopack update check skipped: the update check is off." }, lines.Logged);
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
        Assert.Null(UpdateChoiceStore.Load());

        Assert.True(UpdateCheckSettings.ApplyStartupArguments(["--simulate", "--No-Update-Check"]));
        Assert.False(UpdateChoiceStore.Load());
    }

    [Fact]
    public void SavingTheWindowLayout_LeavesTheUpdateChoiceAlone()
    {
        UpdateChoiceStore.Save(false);

        // A whole new settings file, the way a layout save that forgot the other values would write it.
        ShellSettingsService.Save(new ShellSettings { WindowWidth = 900 });

        Assert.False(UpdateChoiceStore.Load());
        Assert.Equal(900, ShellSettingsService.Load().WindowWidth);
    }

    private sealed class Lines : IActivityLog
    {
        public List<string> Logged { get; } = new();
        public void Log(string message) => Logged.Add(message);
    }

    /// <summary>Answers the release check with an old release and counts the requests.</summary>
    private sealed class CountingHandler : HttpMessageHandler
    {
        public int Requests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"tag_name":"v0.0.1","html_url":"https://github.com/SysAdminDoc/PartitionPilot/releases/tag/v0.0.1"}""")
            });
        }
    }
}
