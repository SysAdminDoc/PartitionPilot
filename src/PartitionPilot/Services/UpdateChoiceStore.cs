using System.IO;
using System.Security;
using Microsoft.Win32;

namespace PartitionPilot;

/// <summary>
/// The user's own answer to "check for updates when PartitionPilot starts", kept under HKCU. Each Windows
/// user is asked once and answers for themselves; an elevated and a normal session of the same user share
/// the answer; and another user's file permissions can't stop it from being saved, which they could while
/// it lived in the machine-wide settings file.
/// </summary>
public static class UpdateChoiceStore
{
    public const string DefaultSubKey = @"Software\SysAdminDoc\PartitionPilot";

    public const string ValueName = "CheckForUpdates";

    /// <summary>The key under HKCU. Tests point it at a throwaway key.</summary>
    internal static string SubKey { get; set; } = DefaultSubKey;

    /// <summary>The stored answer, or null when the user hasn't answered (or it can't be read).</summary>
    public static bool? Load()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(SubKey);
            return key?.GetValue(ValueName) is int dword ? dword != 0 : null;
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException)
        {
            return null;
        }
    }

    /// <summary>Stores the answer. Returns false, after logging why, when it couldn't be written.</summary>
    public static bool Save(bool enabled, IActivityLog? log = null)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(SubKey, writable: true);
            key.SetValue(ValueName, enabled ? 1 : 0, RegistryValueKind.DWord);
            return true;
        }
        catch (Exception ex)
        {
            log?.Log($"Update check choice could not be saved: {ex.Message}");
            return false;
        }
    }
}
