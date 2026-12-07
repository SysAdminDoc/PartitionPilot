using System.Windows.Input;

namespace PartitionPilot;

/// <summary>
/// The "Check for updates" switch in the top bar and the one-time privacy bar that asks before the first
/// check. Nothing goes online until the switch is on: a stored "off", an off policy value or an unanswered
/// privacy bar all keep the check from starting.
/// </summary>
public sealed class UpdateCheckViewModel : ViewModelBase
{
    private readonly bool _isSimulation;
    private readonly IActivityLog _log;
    private readonly Func<Task> _runCheck;
    private UpdateCheckState _state;
    private bool _started;

    public UpdateCheckViewModel(UpdateCheckState state, bool isSimulation, IActivityLog log, Func<Task> runCheck)
    {
        _state = state;
        _isSimulation = isSimulation;
        _log = log;
        _runCheck = runCheck;
        KeepCommand = new WpfRelayCommand(_ => Choose(true));
        TurnOffCommand = new WpfRelayCommand(_ => Choose(false));
    }

    /// <summary>Bound to the switch. Setting it stores the user's choice, unless a policy value locks it.</summary>
    public bool IsOn
    {
        get => _state.Enabled;
        set => Choose(value);
    }

    public bool CanChange => !_state.SetByPolicy;

    /// <summary>The privacy bar. A simulated session never goes online, so it has nothing to ask.</summary>
    public bool ShowNotice => _state.NeedsChoice && !_isSimulation;

    public string ToolTip => LocExtension.Get(_state.SetByPolicy ? "CheckForUpdatesPolicyTooltip" : "CheckForUpdatesTooltip");

    public ICommand KeepCommand { get; }
    public ICommand TurnOffCommand { get; }

    /// <summary>Runs the startup check when it's allowed, and logs why when it isn't.</summary>
    public void Start()
    {
        if (_isSimulation)
            return;

        if (_state.Enabled)
            RunOnce();
        else
            _log.Log(_state.SetByPolicy ? "Update check is off by policy."
                : _state.NeedsChoice ? "Update check is waiting for an answer in the privacy bar."
                : "Update check is off.");
    }

    internal void Choose(bool enabled)
    {
        if (_state.SetByPolicy || (!_state.NeedsChoice && _state.Enabled == enabled))
        {
            // A locked or unchanged switch: tell the binding to show the real value again.
            OnPropertyChanged(nameof(IsOn));
            return;
        }

        _state = new UpdateCheckState(enabled, SetByPolicy: false, NeedsChoice: false);
        ShellSettingsService.Update(settings => settings.CheckForUpdates = enabled, _log);
        _log.Log(enabled ? "Update check turned on." : "Update check turned off.");
        OnPropertyChanged(nameof(IsOn));
        OnPropertyChanged(nameof(ShowNotice));

        if (enabled && !_isSimulation)
            RunOnce();
    }

    public void RefreshLocalizedText() => OnPropertyChanged(nameof(ToolTip));

    private void RunOnce()
    {
        if (_started)
            return;
        _started = true;
        _ = _runCheck();
    }
}
