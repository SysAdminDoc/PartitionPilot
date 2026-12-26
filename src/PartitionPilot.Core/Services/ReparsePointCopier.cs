using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace PartitionPilot;

/// <summary>
/// Puts back the junctions and symbolic links a robocopy copy leaves out. robocopy has to run with <c>/XJ</c>:
/// without it, it follows a junction like <c>Documents and Settings</c> or a profile's <c>Application Data</c>,
/// which point back up the tree, and copies until the path is too long. <c>/SL</c> doesn't help with junctions.
/// So after the copy this walks the source without following any link and gives each link the same reparse
/// data on the destination: a junction stays a junction and points where it pointed before.
/// </summary>
public static class ReparsePointCopier
{
    public sealed record Link(string RelativePath, bool IsDirectory);

    // Only the two name-surrogate tags. Other reparse points (WOF compression, dedup, cloud placeholders) are
    // file contents, and robocopy already copied those.
    private const uint IO_REPARSE_TAG_MOUNT_POINT = 0xA0000003;
    private const uint IO_REPARSE_TAG_SYMLINK = 0xA000000C;

    private const uint FSCTL_GET_REPARSE_POINT = 0x000900A8;
    private const uint FSCTL_SET_REPARSE_POINT = 0x000900A4;
    private const int MaximumReparseDataBufferSize = 16 * 1024;
    private const uint GENERIC_WRITE = 0x40000000;
    private const uint FILE_READ_ATTRIBUTES = 0x80;
    private const uint FILE_SHARE_ALL = 0x07;
    private const uint OPEN_EXISTING = 3;
    private const uint FILE_FLAG_OPEN_REPARSE_POINT = 0x00200000;
    private const uint FILE_FLAG_BACKUP_SEMANTICS = 0x02000000;

    /// <summary>
    /// Every junction and symbolic link under <paramref name="sourceRoot"/>, without going into any of them.
    /// Folders named in <paramref name="excludedDirectoryNames"/> are skipped at any depth, as robocopy's /XD does.
    /// A missing root gives an empty list.
    /// </summary>
    public static List<Link> FindLinks(string sourceRoot, IEnumerable<string> excludedDirectoryNames)
    {
        var links = new List<Link>();
        if (!Directory.Exists(sourceRoot))
            return links;

        var excluded = new HashSet<string>(excludedDirectoryNames, StringComparer.OrdinalIgnoreCase);
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = false,
            AttributesToSkip = 0,
            IgnoreInaccessible = true,
            ReturnSpecialDirectories = false
        };
        var root = new DirectoryInfo(sourceRoot);
        var pending = new Stack<DirectoryInfo>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            var folder = pending.Pop();
            IEnumerable<FileSystemInfo> entries;
            try { entries = folder.EnumerateFileSystemInfos("*", options).ToList(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }

            foreach (var entry in entries)
            {
                var isDirectory = entry.Attributes.HasFlag(FileAttributes.Directory);
                if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint) && entry.LinkTarget is not null)
                {
                    links.Add(new Link(Path.GetRelativePath(root.FullName, entry.FullName), isDirectory));
                    continue;
                }

                if (isDirectory && !excluded.Contains(entry.Name))
                    pending.Push((DirectoryInfo)entry);
            }
        }

        return links;
    }

    /// <summary>
    /// Gives each link in <paramref name="links"/> its source's reparse data under <paramref name="destinationRoot"/>.
    /// A link that can't be made is logged and skipped; the count made is returned.
    /// </summary>
    public static int Recreate(string sourceRoot, string destinationRoot, IReadOnlyList<Link> links, IActivityLog log)
    {
        var made = 0;
        foreach (var link in links)
        {
            var source = Path.Combine(sourceRoot, link.RelativePath);
            var destination = Path.Combine(destinationRoot, link.RelativePath);
            var created = false;
            try
            {
                var data = ReadReparseData(source);
                var tag = BitConverter.ToUInt32(data, 0);
                if (tag is not (IO_REPARSE_TAG_MOUNT_POINT or IO_REPARSE_TAG_SYMLINK))
                    continue;

                if (Directory.Exists(destination) || File.Exists(destination))
                {
                    log.Log($"Warning: {link.RelativePath} is a link on the source, but the copy already has something there, so it was left as copied.");
                    continue;
                }

                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                if (link.IsDirectory)
                    Directory.CreateDirectory(destination);
                else
                    File.Create(destination).Dispose();
                created = true;

                WriteReparseData(destination, data);
                made++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception)
            {
                log.Log($"Warning: couldn't recreate the link {link.RelativePath} in the copy ({ex.Message}).");
                if (created)
                {
                    try
                    {
                        if (link.IsDirectory) Directory.Delete(destination);
                        else File.Delete(destination);
                    }
                    catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException) { }
                }
            }
        }

        return made;
    }

    /// <summary>Finds and recreates the links in one step, logging how many came back.</summary>
    public static void CopyLinks(string sourceRoot, string destinationRoot, IEnumerable<string> excludedDirectoryNames, IActivityLog log)
    {
        // Simulated runs have no real source or destination, and a real drive could sit at a simulated letter.
        if (SimulationGuard.IsActive)
            return;

        var links = FindLinks(sourceRoot, excludedDirectoryNames);
        if (links.Count == 0)
            return;

        var made = Recreate(sourceRoot, destinationRoot, links, log);
        log.Log($"Recreated {made} of {links.Count} junctions and symbolic links in the copy.");
    }

    private static byte[] ReadReparseData(string path)
    {
        using var handle = Open(path, FILE_READ_ATTRIBUTES);
        var buffer = new byte[MaximumReparseDataBufferSize];
        if (!DeviceIoControl(handle, FSCTL_GET_REPARSE_POINT, null, 0, buffer, (uint)buffer.Length, out var returned, 0))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        return buffer.AsSpan(0, (int)returned).ToArray();
    }

    private static void WriteReparseData(string path, byte[] data)
    {
        using var handle = Open(path, GENERIC_WRITE);
        if (!DeviceIoControl(handle, FSCTL_SET_REPARSE_POINT, data, (uint)data.Length, null, 0, out _, 0))
            throw new Win32Exception(Marshal.GetLastWin32Error());
    }

    private static SafeFileHandle Open(string path, uint access)
    {
        var full = Path.GetFullPath(path);
        var native = full.StartsWith(@"\\", StringComparison.Ordinal) ? full : @"\\?\" + full;
        var handle = CreateFileW(native, access, FILE_SHARE_ALL, 0, OPEN_EXISTING,
            FILE_FLAG_OPEN_REPARSE_POINT | FILE_FLAG_BACKUP_SEMANTICS, 0);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastWin32Error();
            handle.Dispose();
            throw new Win32Exception(error);
        }

        return handle;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFileW(
        string lpFileName, uint dwDesiredAccess, uint dwShareMode, nint lpSecurityAttributes,
        uint dwCreationDisposition, uint dwFlagsAndAttributes, nint hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(
        SafeFileHandle hDevice, uint dwIoControlCode, byte[]? lpInBuffer, uint nInBufferSize,
        byte[]? lpOutBuffer, uint nOutBufferSize, out uint lpBytesReturned, nint lpOverlapped);
}
