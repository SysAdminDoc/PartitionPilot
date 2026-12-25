using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace PartitionPilot;

/// <summary>A storage driver's start settings in an offline Windows: Start, and any StartOverride values.</summary>
public sealed record StorageDriverStart(string Driver, int? Start, IReadOnlyDictionary<string, int> StartOverrides)
{
    /// <summary>Loaded by the boot loader: Start is 0 and no StartOverride value turns it back off.</summary>
    public bool LoadsAtBoot => Start == 0 && StartOverrides.Values.All(value => value == 0);
}

/// <summary>What the bootability audit reads from a copied Windows' SYSTEM hive.</summary>
public sealed record OfflineSystemHiveFacts(
    string ControlSet,
    IReadOnlyList<StorageDriverStart> Drivers,
    byte[]? SystemDriveMapping);

public interface IOfflineSystemHiveReader
{
    /// <summary>
    /// Reads the SYSTEM hive of the Windows on <paramref name="windowsDrive"/>. Throws when the hive can't be
    /// copied or loaded; the audit reports that as a note.
    /// </summary>
    OfflineSystemHiveFacts Read(char windowsDrive, IReadOnlyList<string> drivers, IActivityLog log);
}

/// <summary>
/// Reads an offline SYSTEM hive without touching the target: the hive and its transaction logs are copied to a
/// folder only administrators can open, the copy is loaded under HKLM with a one-off name, read, unloaded, and
/// the folder is deleted. The SYSTEM hive holds the key that protects the SAM, which is why the copy never sits
/// anywhere a standard user can read. (RegLoadAppKey would keep the hive private to the process, but it refuses
/// a full SYSTEM hive with ERROR_BADDB.)
/// </summary>
public sealed class OfflineSystemHiveReader : IOfflineSystemHiveReader
{
    public static readonly OfflineSystemHiveReader Default = new();

    private const int SE_PRIVILEGE_ENABLED = 0x2;
    private const int TOKEN_ADJUST_PRIVILEGES = 0x20;
    private const int TOKEN_QUERY = 0x8;
    private const int ERROR_NOT_ALL_ASSIGNED = 1300;

    // TOKEN_PRIVILEGES with one entry. LUID is two 32-bit halves, so the 64-bit field sits at offset 4, not 8.
    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct TokenPrivilege
    {
        public int Count;
        public long Luid;
        public int Attributes;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegLoadKey(SafeRegistryHandle hKey, string lpSubKey, string lpFile);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegUnLoadKey(SafeRegistryHandle hKey, string lpSubKey);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr process, int access, out SafeAccessTokenHandle token);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool LookupPrivilegeValue(string? system, string name, out long luid);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool AdjustTokenPrivileges(SafeAccessTokenHandle token, bool disableAll, ref TokenPrivilege state,
        int length, IntPtr previous, IntPtr returnLength);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    public OfflineSystemHiveFacts Read(char windowsDrive, IReadOnlyList<string> drivers, IActivityLog log)
    {
        var config = $@"{char.ToUpperInvariant(windowsDrive)}:\Windows\System32\config";
        var folder = CreateAdminOnlyFolder();
        var mount = "PP_OFFLINE_" + Guid.NewGuid().ToString("N")[..12];
        var loaded = false;
        try
        {
            var hive = Path.Combine(folder, "SYSTEM");
            File.Copy(Path.Combine(config, "SYSTEM"), hive);
            // The logs hold changes not yet written into the hive; loading applies them to the copy.
            foreach (var logFile in new[] { "SYSTEM.LOG1", "SYSTEM.LOG2" })
            {
                var source = Path.Combine(config, logFile);
                if (File.Exists(source))
                    File.Copy(source, Path.Combine(folder, logFile));
            }

            // Loading and unloading a hive takes the restore and backup privileges, which administrators hold
            // but don't have switched on.
            EnablePrivilege("SeRestorePrivilege");
            EnablePrivilege("SeBackupPrivilege");
            var status = RegLoadKey(Registry.LocalMachine.Handle, mount, hive);
            if (status != 0)
                throw new Win32Exception(status);
            loaded = true;

            using var root = Registry.LocalMachine.OpenSubKey(mount)
                ?? throw new IOException(CoreStrings.Format("OfflineHiveNotOpened", mount));
            return ReadFacts(root, drivers, config, log);
        }
        finally
        {
            if (loaded)
                Unload(mount, log);
            try
            {
                Directory.Delete(folder, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                log.Log($"Warning: the temporary hive copy in {folder} couldn't be deleted: {ex.Message}");
            }
        }
    }

    private static OfflineSystemHiveFacts ReadFacts(RegistryKey root, IReadOnlyList<string> drivers, string config, IActivityLog log)
    {
        int current;
        using (var select = root.OpenSubKey("Select"))
            current = select?.GetValue("Current") is int number ? number : 1;
        var controlSet = $"ControlSet{current.ToString("D3", CultureInfo.InvariantCulture)}";

        var starts = new List<StorageDriverStart>();
        foreach (var driver in drivers)
        {
            using var service = root.OpenSubKey($@"{controlSet}\Services\{driver}");
            var start = service?.GetValue("Start") is int value ? value : (int?)null;
            var overrides = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            using (var startOverride = service?.OpenSubKey("StartOverride"))
            {
                foreach (var name in startOverride?.GetValueNames() ?? [])
                {
                    if (startOverride!.GetValue(name) is int overrideValue)
                        overrides[name] = overrideValue;
                }
            }
            starts.Add(new StorageDriverStart(driver, start, overrides));
        }

        byte[]? mapping;
        using (var mounted = root.OpenSubKey("MountedDevices"))
            mapping = mounted?.GetValue(@"\DosDevices\C:") as byte[];
        log.Log($"Read the offline SYSTEM hive from {config} ({controlSet}).");
        return new OfflineSystemHiveFacts(controlSet, starts, mapping);
    }

    /// <summary>
    /// Unloads the hive. Windows refuses while any handle into it is open, and the registry API can hold one a
    /// moment after the key objects are disposed, so it's retried briefly before giving up with a log line.
    /// </summary>
    private static void Unload(string mount, IActivityLog log)
    {
        var status = 0;
        for (var attempt = 0; attempt < 10; attempt++)
        {
            status = RegUnLoadKey(Registry.LocalMachine.Handle, mount);
            if (status == 0)
                return;
            GC.Collect();
            GC.WaitForPendingFinalizers();
            Thread.Sleep(200);
        }
        log.Log($"Warning: the hive copy loaded at HKLM\\{mount} couldn't be unloaded ({new Win32Exception(status).Message}). Run: reg unload HKLM\\{mount}");
    }

    private static void EnablePrivilege(string name)
    {
        if (!OpenProcessToken(GetCurrentProcess(), TOKEN_ADJUST_PRIVILEGES | TOKEN_QUERY, out var token))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        using (token)
        {
            if (!LookupPrivilegeValue(null, name, out var luid))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            var state = new TokenPrivilege { Count = 1, Luid = luid, Attributes = SE_PRIVILEGE_ENABLED };
            // AdjustTokenPrivileges succeeds without granting a privilege the token doesn't hold; only the last
            // error says so.
            if (!AdjustTokenPrivileges(token, false, ref state, 0, IntPtr.Zero, IntPtr.Zero) ||
                Marshal.GetLastWin32Error() == ERROR_NOT_ALL_ASSIGNED)
                throw new UnauthorizedAccessException(CoreStrings.Format("OfflineHiveNeedsPrivilege", name));
        }
    }

    private static string CreateAdminOnlyFolder()
    {
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        foreach (var sid in new[] { WellKnownSidType.BuiltinAdministratorsSid, WellKnownSidType.LocalSystemSid })
        {
            security.AddAccessRule(new FileSystemAccessRule(
                new SecurityIdentifier(sid, null), FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None,
                AccessControlType.Allow));
        }

        var parent = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "PartitionPilot");
        Directory.CreateDirectory(parent);
        var folder = Path.Combine(parent, "hive-" + Guid.NewGuid().ToString("N"));
        security.CreateDirectory(folder);
        return folder;
    }
}

/// <summary>Reads and describes MountedDevices values for the two partition styles Windows writes them for.</summary>
public static class MountedDeviceValue
{
    private static readonly byte[] GptPrefix = "DMIO:ID:"u8.ToArray();

    /// <summary>
    /// What MountedDevices holds for a partition: on GPT "DMIO:ID:" and the partition GUID, on MBR the disk
    /// signature and the partition's byte offset. Null when the disk doesn't report what's needed.
    /// </summary>
    public static byte[]? For(DiskInfo disk, PartitionInfo partition)
    {
        if (disk.PartitionStyle.Equals("GPT", StringComparison.OrdinalIgnoreCase) && Guid.TryParse(partition.Guid, out var guid))
            return [.. GptPrefix, .. guid.ToByteArray()];
        if (disk.PartitionStyle.Equals("MBR", StringComparison.OrdinalIgnoreCase) && disk.Signature is { } signature)
            return [.. BitConverter.GetBytes(signature), .. BitConverter.GetBytes(partition.Offset)];
        return null;
    }

    /// <summary>True for the two layouts <see cref="For"/> produces; other values (volume names) aren't compared.</summary>
    public static bool IsPartitionMapping(byte[] value) =>
        value.Length == 12 || (value.Length == 24 && value.AsSpan(0, 8).SequenceEqual(GptPrefix));

    /// <summary>The value in words, in the interface language or, with <paramref name="english"/>, in English.</summary>
    public static string Describe(byte[] value, bool english = false)
    {
        string Text(string key, params object[] args) => english ? CoreStrings.English(key, args) : CoreStrings.Format(key, args);

        if (value.Length == 24 && value.AsSpan(0, 8).SequenceEqual(GptPrefix))
            return Text("MountedDeviceGpt", new Guid(value.AsSpan(8, 16)).ToString("B"));
        if (value.Length == 12)
            return Text("MountedDeviceMbr",
                BitConverter.ToUInt32(value, 0).ToString("X8", CultureInfo.InvariantCulture),
                BitConverter.ToInt64(value, 4).ToString(CultureInfo.InvariantCulture));
        return Encoding.Unicode.GetString(value).TrimEnd('\0');
    }
}
