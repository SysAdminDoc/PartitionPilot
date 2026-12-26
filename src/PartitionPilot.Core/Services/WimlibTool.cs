using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace PartitionPilot;

/// <summary>
/// wimlib-imagex, shipped unmodified in the <c>wimlib</c> folder beside the app. It copies a volume file by
/// file, keeping what a plain file copy loses (hard links, short names, security descriptors, named
/// streams, reparse points, object IDs), from a VSS snapshot of the source, so the source can be the running
/// Windows. Both files are checked against pinned hashes before every start, because the app runs elevated.
/// </summary>
public static class WimlibTool
{
    public const string Version = "1.14.5";
    internal const string ExeName = "wimlib-imagex.exe";

    internal static readonly IReadOnlyDictionary<string, string> PinnedHashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        [ExeName] = "34c0c4165591ad1f592837ed99d08273c58d6ed3fe0ed6360cf34e7b0739b353",
        ["libwim-15.dll"] = "ba853ee1e3fc5f5798581f02e8e066ba07a0a2375f0bf444fe981431fd508495",
    };

    public static string DefaultFolder => Path.Combine(AppContext.BaseDirectory, "wimlib");

    /// <summary>The full path of wimlib-imagex.exe in <paramref name="folder"/>, once both files match their pinned hashes.</summary>
    public static string Locate(string? folder = null)
    {
        folder ??= DefaultFolder;
        foreach (var (name, expected) in PinnedHashes)
        {
            var path = Path.Combine(folder, name);
            if (!File.Exists(path))
                throw new InvalidOperationException(CoreStrings.Format("WimlibMissing", path));

            string actual;
            using (var stream = File.OpenRead(path))
                actual = Convert.ToHexStringLower(SHA256.HashData(stream));
            if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException(CoreStrings.Format("WimlibChanged", path));
        }

        return Path.Combine(folder, ExeName);
    }

    /// <summary>Capture the whole volume from a VSS snapshot as a pipable WIM on stdout, uncompressed since it only crosses a pipe.</summary>
    internal static IReadOnlyList<string> CaptureArguments(char sourceLetter) =>
        ["capture", $"{ProcessRunner.ValidateDriveLetter(sourceLetter)}:\\", "-", "PartitionPilot clone", "--snapshot", "--compress=none"];

    /// <summary>
    /// Apply the piped image onto the target volume. <paramref name="compactFormat"/> (xpress4k, xpress8k, xpress16k
    /// or lzx) compresses the copy with System Compression the way Compact OS does; wimlib leaves the files the boot
    /// loader has to read uncompressed.
    /// </summary>
    internal static IReadOnlyList<string> ApplyArguments(char targetLetter, string? compactFormat = null)
    {
        var arguments = new List<string> { "apply", "-", "1", $"{ProcessRunner.ValidateDriveLetter(targetLetter)}:\\" };
        if (compactFormat is not null)
        {
            if (!CompactFormats.Contains(compactFormat))
                throw new ArgumentOutOfRangeException(nameof(compactFormat), compactFormat, null);
            arguments.Add($"--compact={compactFormat}");
        }
        return arguments;
    }

    private static readonly string[] CompactFormats = ["xpress4k", "lzx", "xpress8k", "xpress16k"];

    [System.Runtime.InteropServices.DllImport("wofutil.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern int WofIsExternalFile(string filePath, out int isExternalFile, out uint provider,
        out FileProviderExternalInfo info, ref uint bufferLength);

    // What WofIsExternalFile hands back for a System Compression file: 8 bytes, the algorithm first (checked on
    // Windows 11 26300 with xpress4k, lzx and xpress16k files), not the versioned struct FSCTL_GET_EXTERNAL_BACKING uses.
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct FileProviderExternalInfo
    {
        public uint Algorithm;
        public uint Flags;
    }

    private const uint WOF_PROVIDER_FILE = 2;

    /// <summary>
    /// The System Compression format Windows on <paramref name="letter"/> keeps its files in (Compact OS), or null when
    /// it isn't compressed. wimlib reads every file through the compression, so without this the copy of a Compact OS
    /// install is written out in full and needs several GB more than the source uses. It samples System32's DLLs: on a
    /// Compact OS install nearly all of them are compressed, while a few compressed files elsewhere don't count.
    /// </summary>
    internal static string? DetectCompactOs(char letter) =>
        DetectSystemCompression($"{ProcessRunner.ValidateDriveLetter(letter)}:\\Windows\\System32");

    /// <summary>The System Compression format most of the DLLs in <paramref name="system32"/> carry, or null when fewer than half are compressed.</summary>
    internal static string? DetectSystemCompression(string system32, int sample = 64)
    {
        try
        {
            if (!Directory.Exists(system32))
                return null;
            var formats = new List<uint>();
            var looked = 0;
            foreach (var file in Directory.EnumerateFiles(system32, "*.dll").Take(sample))
            {
                looked++;
                uint length = (uint)System.Runtime.InteropServices.Marshal.SizeOf<FileProviderExternalInfo>();
                if (WofIsExternalFile(file, out var external, out var provider, out var info, ref length) == 0 &&
                    external != 0 && provider == WOF_PROVIDER_FILE && info.Algorithm < CompactFormats.Length)
                    formats.Add(info.Algorithm);
            }
            if (looked == 0 || formats.Count * 2 < looked)
                return null;
            return CompactFormats[formats.GroupBy(f => f).OrderByDescending(g => g.Count()).First().Key];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }
    }

    /// <summary>
    /// Copies every file of the volume at <paramref name="sourceLetter"/> onto the empty NTFS volume at
    /// <paramref name="targetLetter"/>: wimlib captures a snapshot of the source into a pipe and applies it on
    /// the other end, so nothing is stored in between. wimlib leaves out the page file, hibernation file, swap
    /// file, shadow copy storage and Recycle Bin, and checks each file's hash as it writes it.
    /// Returns the bytes that crossed the pipe.
    /// </summary>
    public static async Task<long> StreamVolumeAsync(
        string exe, char sourceLetter, char targetLetter, IActivityLog log,
        Action<long>? progress = null, CancellationToken ct = default)
    {
        SimulationGuard.ThrowIfActive();
        log.Log($"Copying the files of {sourceLetter}: to {targetLetter}: with wimlib {Version}. It reads every file once to hash it before the first byte crosses the pipe, so expect a quiet stretch first.");
        var compact = DetectCompactOs(sourceLetter);
        if (compact is not null)
            log.Log($"Windows on {sourceLetter}: is in the Compact OS state, so the copy is compressed the same way ({compact}).");

        using var capture = Start(exe, CaptureArguments(sourceLetter), redirectInput: false);
        using var apply = Start(exe, ApplyArguments(targetLetter, compact), redirectInput: true);
        await using var stop = ct.Register(() =>
        {
            Kill(capture);
            Kill(apply);
        });

        var captureErrors = TailAsync(capture.StandardError);
        var applyErrors = TailAsync(apply.StandardError);
        var applyOutput = TailAsync(apply.StandardOutput);

        long copied;
        try
        {
            copied = await PumpAsync(capture.StandardOutput.BaseStream, apply.StandardInput.BaseStream, progress, ct);
        }
        finally
        {
            try { apply.StandardInput.Close(); } catch (IOException) { }
        }

        await Task.WhenAll(capture.WaitForExitAsync(ct), apply.WaitForExitAsync(ct));
        ct.ThrowIfCancellationRequested();
        var captureTail = await captureErrors;
        var applyTail = (await applyErrors + "\n" + await applyOutput).Trim();

        // The exit codes decide, not the pipe: apply leaves early on success too (see PumpAsync), and since the
        // capture side is always drained, a capture failure is its own and an apply failure is the apply's.
        if (capture.ExitCode != 0 || apply.ExitCode != 0)
        {
            var detail = capture.ExitCode != 0 ? captureTail : applyTail;
            if (string.IsNullOrWhiteSpace(detail))
                detail = $"exit codes {capture.ExitCode} and {apply.ExitCode}";
            log.Log($"wimlib capture exited {capture.ExitCode}, apply exited {apply.ExitCode}: {detail}");
            throw new InvalidOperationException(CoreStrings.Format("CloneSmallerFileCopyFailed", $"{sourceLetter}:", LastLines(detail, 3)));
        }

        log.Log($"wimlib finished {sourceLetter}: -> {targetLetter}: ({SizeUtil.Format(copied)} through the pipe). {LastLines(applyTail, 2)}");
        return copied;
    }

    /// <summary>
    /// Moves the capture side's output into the apply side's input until the capture side ends, and returns the
    /// bytes the apply side took. wimlib's apply exits as soon as every file is written, without reading the blob
    /// table and XML the capture side still sends after the file data, so a write can fail on a clone that worked.
    /// From then on the rest is read and dropped: a capture side left with nobody reading its pipe blocks forever,
    /// and so would the wait for it to exit.
    /// </summary>
    internal static async Task<long> PumpAsync(Stream source, Stream target, Action<long>? progress, CancellationToken ct)
    {
        var buffer = new byte[1024 * 1024];
        long copied = 0;
        var targetOpen = true;
        try
        {
            int read;
            while ((read = await source.ReadAsync(buffer, ct)) > 0)
            {
                if (!targetOpen)
                    continue;
                try
                {
                    await target.WriteAsync(buffer.AsMemory(0, read), ct);
                    copied += read;
                    progress?.Invoke(copied);
                }
                catch (IOException)
                {
                    targetOpen = false;
                }
            }
        }
        catch (IOException)
        {
            // The capture side went away; its exit code says why.
        }

        return copied;
    }

    private static Process Start(string exe, IReadOnlyList<string> arguments, bool redirectInput)
    {
        var info = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = redirectInput,
            WorkingDirectory = Path.GetDirectoryName(exe)!,
        };
        foreach (var argument in arguments)
            info.ArgumentList.Add(argument);

        return Process.Start(info) ?? throw new InvalidOperationException(CoreStrings.Format("WimlibMissing", exe));
    }

    private static void Kill(Process process)
    {
        try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { } catch (System.ComponentModel.Win32Exception) { }
    }

    /// <summary>The last few KB a stream printed. wimlib redraws its progress line with carriage returns, so those end lines too.</summary>
    private static async Task<string> TailAsync(StreamReader reader)
    {
        const int keep = 8192;
        var tail = new StringBuilder();
        var buffer = new char[4096];
        int read;
        while ((read = await reader.ReadAsync(buffer)) > 0)
        {
            tail.Append(buffer, 0, read);
            if (tail.Length > 2 * keep)
                tail.Remove(0, tail.Length - keep);
        }

        return tail.Replace('\r', '\n').ToString();
    }

    private static string LastLines(string text, int count) =>
        string.Join(" ", text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).TakeLast(count));
}
