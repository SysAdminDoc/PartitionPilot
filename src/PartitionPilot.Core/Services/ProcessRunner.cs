using System.Diagnostics;
using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.RegularExpressions;

namespace PartitionPilot;

public class ProcessRunner : IProcessRunner
{
    private static readonly Regex DiskpartErrorPattern = new(
        @"\b(error|failed|cannot|unable to|not found|access is denied|the specified .+ does not exist)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// Windows tools the app starts, by the name callers use, and where each one lives under System32.
    /// They never start by bare name: CreateProcess would then look in the app's folder and the current
    /// directory before System32, and this app runs with administrator rights.
    /// </summary>
    private static readonly Dictionary<string, string> SystemTools = new(StringComparer.OrdinalIgnoreCase)
    {
        ["bcdboot"] = "bcdboot.exe",
        ["chkdsk"] = "chkdsk.exe",
        ["cipher"] = "cipher.exe",
        ["convert"] = "convert.exe",
        ["diskpart"] = "diskpart.exe",
        ["dism"] = "dism.exe",
        ["fsutil"] = "fsutil.exe",
        ["manage-bde"] = "manage-bde.exe",
        ["mbr2gpt"] = "mbr2gpt.exe",
        ["powershell"] = @"WindowsPowerShell\v1.0\powershell.exe",
        ["reagentc"] = "reagentc.exe",
        ["reg"] = "reg.exe",
        ["robocopy"] = "robocopy.exe",
        ["vssadmin"] = "vssadmin.exe",
        ["where"] = "where.exe",
    };

    /// <summary>
    /// The full path <see cref="RunExeAsync"/> starts for <paramref name="fileName"/>: a known Windows
    /// tool's place under System32, or the path itself when the caller already gave a full one. Any other
    /// bare or relative name is refused.
    /// </summary>
    public static string ResolveExecutable(string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
            throw new ArgumentException("A program name is required.", nameof(fileName));

        if (Path.IsPathFullyQualified(fileName))
            return fileName;

        var name = fileName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? fileName[..^4] : fileName;
        if (SystemTools.TryGetValue(name, out var relativePath))
            return Path.Combine(Environment.SystemDirectory, relativePath);

        throw new ArgumentException(
            $"'{fileName}' is not a Windows tool PartitionPilot knows. Other programs start by full path only.",
            nameof(fileName));
    }

    /// <summary>
    /// Where a diskpart script waits to be read: Windows' own Temp folder. A standard user can add files
    /// there but can't replace someone else's. The user's %TEMP% is writable by every unelevated program
    /// of that user, which could swap the script before the elevated diskpart opened it.
    /// </summary>
    internal static string DiskpartScriptDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Temp");

    /// <summary>
    /// Writes <paramref name="script"/> to a new file that only administrators and SYSTEM can open. The
    /// script stays a file because diskpart stops at the first failed command, and returns an error code,
    /// only in /s mode; fed through stdin it carries on and exits 0. An unelevated caller keeps access to
    /// its own file so it can delete it again; diskpart won't start for that caller anyway.
    /// </summary>
    internal static string WriteAdminOnlyScript(string directory, string script, bool elevated)
    {
        var security = new FileSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        var owners = new List<SecurityIdentifier>
        {
            new(WellKnownSidType.BuiltinAdministratorsSid, null),
            new(WellKnownSidType.LocalSystemSid, null)
        };
        using (var identity = WindowsIdentity.GetCurrent())
        {
            if (!elevated && identity.User is { } user)
                owners.Add(user);
        }
        foreach (var sid in owners)
            security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl, AccessControlType.Allow));

        var file = new FileInfo(Path.Combine(directory, $"pp_diskpart_{Guid.NewGuid():N}.txt"));
        using (var stream = file.Create(FileMode.CreateNew, FileSystemRights.Write, FileShare.None, 4096, FileOptions.None, security))
        using (var writer = new StreamWriter(stream))
            writer.Write(script);
        return file.FullName;
    }

    private static bool IsElevated()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }

    public async Task<string> RunDiskpartAsync(string script, IActivityLog? log = null, CancellationToken ct = default)
    {
        SimulationGuard.ThrowIfActive();
        var tempFile = WriteAdminOnlyScript(DiskpartScriptDirectory, script, IsElevated());
        var record = new OperationRecord
        {
            CommandKind = "diskpart",
            TargetIdentifier = "script",
            RedactedCommand = OperationRecord.RedactPaths($"diskpart /s \"{tempFile}\"")
        };
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            log?.Log($"diskpart /s \"{tempFile}\"");
            var output = await RunExeAsync("diskpart", $"/s \"{tempFile}\"", log, ct: ct);

            if (DiskpartErrorPattern.IsMatch(output))
            {
                record.ExitCode = -1;
                record.DurationMs = sw.ElapsedMilliseconds;
                log?.Log(record.ToLogLine());
                log?.Log($"Diskpart reported error in output: {output.Trim()}");
                throw new InvalidOperationException($"diskpart error: {output.Trim()}");
            }

            record.ExitCode = 0;
            record.DurationMs = sw.ElapsedMilliseconds;
            log?.Log(record.ToLogLine());
            return output;
        }
        finally
        {
            try { File.Delete(tempFile); } catch { /* best-effort cleanup */ }
        }
    }

    public async Task<string> RunPowerShellAsync(string command, IActivityLog? log = null, CancellationToken ct = default)
    {
        SimulationGuard.ThrowIfActive();
        var record = new OperationRecord
        {
            CommandKind = "powershell",
            TargetIdentifier = ExtractPowerShellTarget(command),
            RedactedCommand = OperationRecord.RedactPaths(command)
        };
        var sw = System.Diagnostics.Stopwatch.StartNew();
        log?.Log($"powershell: {command}");
        var bytes = System.Text.Encoding.Unicode.GetBytes(command);
        var encoded = Convert.ToBase64String(bytes);
        try
        {
            var result = await RunExeAsync("powershell.exe",
                $"-NoProfile -NonInteractive -EncodedCommand {encoded}", log,
                ignoreStderrOnSuccess: true, ct: ct);
            record.ExitCode = 0;
            record.DurationMs = sw.ElapsedMilliseconds;
            log?.Log(record.ToLogLine());
            return result;
        }
        catch
        {
            record.ExitCode = -1;
            record.DurationMs = sw.ElapsedMilliseconds;
            log?.Log(record.ToLogLine());
            throw;
        }
    }

    private static string ExtractPowerShellTarget(string command)
    {
        if (command.Contains("-DriveLetter", StringComparison.OrdinalIgnoreCase))
        {
            var match = Regex.Match(command, @"-DriveLetter\s+'?([A-Z])'?", RegexOptions.IgnoreCase);
            if (match.Success) return $"Volume {match.Groups[1].Value}:";
        }
        if (command.Contains("-DiskNumber", StringComparison.OrdinalIgnoreCase) || command.Contains("-Number", StringComparison.OrdinalIgnoreCase))
        {
            var match = Regex.Match(command, @"-(?:DiskNumber|Number)\s+(\d+)", RegexOptions.IgnoreCase);
            if (match.Success) return $"Disk {match.Groups[1].Value}";
        }
        return "system";
    }

    public async Task<string> RunExeAsync(string fileName, string arguments, IActivityLog? log = null,
        bool ignoreStderrOnSuccess = false, CancellationToken ct = default)
    {
        SimulationGuard.ThrowIfActive();
        log?.Log($"Run: {fileName} {arguments}");

        var psi = BuildStartInfo(fileName, arguments);

        using var process = new Process { StartInfo = psi };
        process.Start();

        await using var reg = ct.Register(() =>
        {
            try { process.Kill(entireProcessTree: true); } catch { /* already exited */ }
        });

        var stdoutTask = process.StandardOutput.ReadToEndAsync(ct);
        var stderrTask = process.StandardError.ReadToEndAsync(ct);

        await process.WaitForExitAsync(ct);

        var stdout = await stdoutTask;
        var stderr = await stderrTask;

        var isRobocopy = Path.GetFileNameWithoutExtension(psi.FileName)
            .Equals("robocopy", StringComparison.OrdinalIgnoreCase);
        var isFatalExit = isRobocopy ? process.ExitCode >= 8 : process.ExitCode != 0;

        if (isFatalExit)
        {
            var detail = !string.IsNullOrWhiteSpace(stderr) ? stderr.Trim() : stdout.Trim();
            log?.Log($"ERROR ({process.ExitCode}): {detail}");
            throw new ProcessExitException(fileName, process.ExitCode, detail);
        }

        if (!ignoreStderrOnSuccess && !string.IsNullOrWhiteSpace(stderr))
            log?.Log($"WARN (stderr): {stderr.Trim()}");

        return stdout;
    }

    internal static ProcessStartInfo BuildStartInfo(string fileName, string arguments) => new()
    {
        FileName = ResolveExecutable(fileName),
        Arguments = arguments,
        UseShellExecute = false,
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        CreateNoWindow = true
    };

    public static string SanitizeLabel(string label)
    {
        var sb = new System.Text.StringBuilder(label.Length);
        foreach (var c in label)
        {
            if (c is '"' or '\r' or '\n' or ';' or '&' or '|' or '$' or '`' or '(' or ')')
                continue;
            sb.Append(c);
        }
        return sb.ToString();
    }

    public static string EscapePowerShellString(string value)
    {
        return "'" + value.Replace("'", "''") + "'";
    }

    public static string ValidateNativePathArgument(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new ArgumentException("Path is required.", nameof(path));

        if (path.IndexOfAny(['"', '\r', '\n', '\0']) >= 0)
            throw new ArgumentException("Path contains unsupported characters for native disk tools.", nameof(path));

        return path;
    }

    public static char ValidateDriveLetter(char letter)
    {
        letter = char.ToUpperInvariant(letter);
        if (letter < 'A' || letter > 'Z')
            throw new ArgumentException($"Invalid drive letter: {letter}");
        return letter;
    }

    public static string ValidateFileSystem(string fs)
        => FilesystemCapabilityService.ValidateFormatTarget(fs);

    private static readonly HashSet<string> AllowedAllocationUnitSizes = new(StringComparer.Ordinal)
        { "512", "1024", "2048", "4096", "8192", "16384", "32768", "65536" };

    public static string? ValidateAllocationUnitSize(string? allocationUnitSize)
    {
        if (string.IsNullOrWhiteSpace(allocationUnitSize))
            return null;

        var normalized = allocationUnitSize.Trim();
        if (!AllowedAllocationUnitSizes.Contains(normalized))
            throw new ArgumentException($"Unsupported allocation unit size: {allocationUnitSize}");

        return normalized;
    }
}
