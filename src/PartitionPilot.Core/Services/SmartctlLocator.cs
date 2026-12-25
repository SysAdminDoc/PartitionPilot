using System.IO;
using System.Security;
using Microsoft.Win32;

namespace PartitionPilot;

/// <param name="Path">The smartctl.exe to start, or null when there is none that may be started.</param>
/// <param name="RefusedPath">A smartctl.exe found on PATH outside Program Files. It is never started.</param>
public sealed record SmartctlLocation(string? Path, string? RefusedPath = null);

/// <summary>
/// Finds smartctl.exe in a place only administrators can write to. The app starts it with administrator
/// rights, and smartmontools up to 7.5 adds itself to the user's PATH, so a bare-name lookup would run
/// whatever a standard user put first on that PATH.
/// </summary>
public static class SmartctlLocator
{
    public const string PolicySubKey = @"SOFTWARE\Policies\SysAdminDoc\PartitionPilot";

    /// <summary>A machine policy string naming the smartctl.exe to use, for installs outside Program Files.</summary>
    public const string PolicyValueName = "SmartctlPath";

    public static SmartctlLocation Locate() =>
        Locate(ReadPolicyPath(), ProgramFilesFolders(), Environment.GetEnvironmentVariable("PATH"), File.Exists);

    /// <summary>
    /// The policy path wins. Then smartmontools' default folder under Program Files, then PATH folders, of
    /// which only those under Program Files count.
    /// </summary>
    internal static SmartctlLocation Locate(
        string? policyPath, IReadOnlyList<string> programFiles, string? searchPath, Func<string, bool> exists)
    {
        if (!string.IsNullOrWhiteSpace(policyPath))
            return new SmartctlLocation(Path.IsPathFullyQualified(policyPath) && exists(policyPath) ? policyPath : null);

        foreach (var folder in programFiles)
        {
            var installed = Path.Combine(folder, "smartmontools", "bin", "smartctl.exe");
            if (exists(installed))
                return new SmartctlLocation(installed);
        }

        string? refused = null;
        var entries = (searchPath ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var entry in entries)
        {
            var directory = entry.Trim('"');
            if (!Path.IsPathFullyQualified(directory))
                continue;

            var candidate = Path.GetFullPath(Path.Combine(directory, "smartctl.exe"));
            if (!exists(candidate))
                continue;
            if (programFiles.Any(folder => IsUnder(candidate, folder)))
                return new SmartctlLocation(candidate);
            refused ??= candidate;
        }

        return new SmartctlLocation(null, refused);
    }

    private static bool IsUnder(string path, string folder) =>
        path.StartsWith(Path.TrimEndingDirectorySeparator(folder) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    private static string[] ProgramFilesFolders() =>
        new[]
            {
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86)
            }
            .Where(folder => !string.IsNullOrWhiteSpace(folder))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

    /// <summary>Read from HKLM only: a value a standard user could set would defeat the point.</summary>
    private static string? ReadPolicyPath()
    {
        try
        {
            using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var key = machine.OpenSubKey(PolicySubKey);
            return key?.GetValue(PolicyValueName) as string;
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException)
        {
            return null;
        }
    }
}
