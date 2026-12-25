using System.Security.AccessControl;
using System.Security.Principal;

namespace PartitionPilot;

/// <summary>A folder only Administrators and SYSTEM can open, for copies of data a user shouldn't read.</summary>
internal static class AdminOnlyDirectory
{
    /// <summary>Creates the folder with that access, or puts that access on it when it already exists.</summary>
    public static string Ensure(string folder)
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

        if (Directory.Exists(folder))
        {
            new DirectoryInfo(folder).SetAccessControl(security);
        }
        else
        {
            Directory.CreateDirectory(Path.GetDirectoryName(folder)!);
            security.CreateDirectory(folder);
        }
        return folder;
    }
}
