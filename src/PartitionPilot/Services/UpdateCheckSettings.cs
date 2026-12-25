using System.IO;
using System.Security;
using Microsoft.Win32;

namespace PartitionPilot;

/// <summary>Whether the startup update check runs, and whether the user still has to be asked.</summary>
/// <param name="Enabled">The check runs at startup.</param>
/// <param name="SetByPolicy">A CheckForUpdates policy value decided it, so the switch in the app is locked.</param>
/// <param name="NeedsChoice">Nobody has chosen yet (no policy and no stored choice), so the app asks first.</param>
public readonly record struct UpdateCheckState(bool Enabled, bool SetByPolicy, bool NeedsChoice);

/// <summary>
/// Resolves the startup update check. A CheckForUpdates policy value wins and locks the switch, the
/// machine's over the user's. Without one, the user's stored choice applies. A user who never chose is
/// asked on the first window (the Velopack installer has no page to ask on), and the check waits until then.
/// </summary>
public static class UpdateCheckSettings
{
    /// <summary>The key the Group Policy template in packaging/policy writes, under HKLM and HKCU.</summary>
    public const string PolicySubKey = @"SOFTWARE\Policies\SysAdminDoc\PartitionPilot";

    public const string PolicyValueName = "CheckForUpdates";

    /// <summary>
    /// Start-up argument that stores "off" as the user's choice. Velopack's Setup passes anything after
    /// <c>--</c> to the app's first launch, so an installer command line can make the choice.
    /// </summary>
    public const string DisableArgument = "--no-update-check";

    public static UpdateCheckState Resolve(bool? storedChoice, bool? machinePolicy, bool? userPolicy)
    {
        if ((machinePolicy ?? userPolicy) is bool pinned)
            return new UpdateCheckState(pinned, SetByPolicy: true, NeedsChoice: false);

        return storedChoice is bool chosen
            ? new UpdateCheckState(chosen, SetByPolicy: false, NeedsChoice: false)
            : new UpdateCheckState(Enabled: false, SetByPolicy: false, NeedsChoice: true);
    }

    /// <summary>Stores "off" as the user's choice when the app was started with <see cref="DisableArgument"/>.</summary>
    public static bool ApplyStartupArguments(IEnumerable<string> args, IActivityLog? log = null)
    {
        if (!args.Contains(DisableArgument, StringComparer.OrdinalIgnoreCase))
            return false;

        UpdateChoiceStore.Save(false, log);
        return true;
    }

    /// <summary>The state for this user: the policy values, then their stored choice.</summary>
    public static UpdateCheckState Current() =>
        Current(UpdateChoiceStore.Load(), hive => ReadPolicy(hive, PolicySubKey));

    /// <summary>Reads the machine's policy before the user's. Tests pass their own policy reader.</summary>
    internal static UpdateCheckState Current(bool? storedChoice, Func<RegistryHive, bool?> readPolicy) =>
        Resolve(
            storedChoice,
            readPolicy(RegistryHive.LocalMachine),
            readPolicy(RegistryHive.CurrentUser));

    /// <summary>The policy value under <paramref name="subKey"/>, or null when it's missing or unreadable.</summary>
    internal static bool? ReadPolicy(RegistryHive hive, string subKey)
    {
        try
        {
            using var root = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
            using var key = root.OpenSubKey(subKey);
            return ParsePolicyValue(key?.GetValue(PolicyValueName));
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException)
        {
            return null;
        }
    }

    /// <summary>Group Policy writes a DWORD: 0 is off, anything else on. Any other type counts as unset.</summary>
    internal static bool? ParsePolicyValue(object? raw) => raw is int dword ? dword != 0 : null;
}
