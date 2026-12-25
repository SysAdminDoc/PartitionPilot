using System.IO;

namespace PartitionPilot;

/// <summary>Where the Windows ADK keeps the WinPE files and oscdimg on this PC.</summary>
public sealed record AdkLayout(string WinPeRoot, string OscdimgPath)
{
    /// <summary>The BIOS boot sector for the ISO, beside oscdimg.</summary>
    public string EtfsbootPath => Path.Combine(Path.GetDirectoryName(OscdimgPath)!, "etfsboot.com");
}

/// <param name="SourceDirectory">Folder holding a self-contained pp.exe, and the wimlib folder beside it.</param>
/// <param name="Signing2011">
/// Use the boot files signed with the 2011 Microsoft certificate. Only for PCs that never received the
/// 2023 certificate; a PC with the 2011 boot manager revoked refuses media made this way.
/// </param>
public sealed record RescueMediaRequest(string SourceDirectory, string IsoPath, string AppVersion, bool Signing2011 = false);

public sealed record RescueMediaResult(string IsoPath, long IsoBytes, IReadOnlyList<string> AddedComponents, IReadOnlyList<string> CopiedFiles);

/// <summary>
/// Builds a bootable WinPE ISO that starts straight into <c>pp</c>. It does what the ADK's copype and
/// MakeWinPEMedia scripts do, step by step: copy the media files and winpe.wim, mount it, add the optional
/// components pp needs, put pp.exe inside, set startnet.cmd, then write the ISO with oscdimg.
/// </summary>
public static class RescueMediaService
{
    public const string ImageFolder = "PartitionPilot";

    /// <summary>
    /// Added in this order because each needs the ones before it: WMI comes before NetFx, and Scripting,
    /// WMI and NetFx come before PowerShell. StorageWMI gives the disk and partition classes pp reads,
    /// SecureStartup the BitLocker provider and manage-bde, and DismCmdlets the PowerShell DISM module.
    /// </summary>
    public static readonly IReadOnlyList<string> OptionalComponents =
    [
        "WinPE-WMI",
        "WinPE-NetFx",
        "WinPE-Scripting",
        "WinPE-PowerShell",
        "WinPE-StorageWMI",
        "WinPE-DismCmdlets",
        "WinPE-SecureStartup",
        "WinPE-EnhancedStorage"
    ];

    // The RAM disk WinPE runs from. Its 32 MB default runs out quickly once programs write temp files.
    internal const int ScratchSpaceMegabytes = 512;

    public static AdkLayout? FindAdk(string? kitsRoot = null)
    {
        kitsRoot ??= ReadKitsRoot() ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Windows Kits", "10");
        var adk = Path.Combine(kitsRoot, "Assessment and Deployment Kit");
        var layout = new AdkLayout(
            Path.Combine(adk, "Windows Preinstallation Environment", "amd64"),
            Path.Combine(adk, "Deployment Tools", "amd64", "Oscdimg", "oscdimg.exe"));
        return File.Exists(Path.Combine(layout.WinPeRoot, "en-us", "winpe.wim")) && File.Exists(layout.OscdimgPath)
            ? layout
            : null;
    }

    /// <summary>The files from <paramref name="sourceDirectory"/> that go onto the medium, relative to it.</summary>
    public static IReadOnlyList<string> SelectFiles(string sourceDirectory)
    {
        var pp = Path.Combine(sourceDirectory, "pp.exe");
        if (!File.Exists(pp))
            throw new InvalidOperationException(CoreStrings.Format("RescueMediaNoCli", sourceDirectory));
        // A framework-dependent pp.exe needs .NET installed, and WinPE has none.
        if (File.Exists(Path.Combine(sourceDirectory, "pp.dll")))
            throw new InvalidOperationException(CoreStrings.Format("RescueMediaNotSelfContained", sourceDirectory));

        var files = new List<string> { "pp.exe" };
        foreach (var name in new[] { "LICENSE", "LICENSE.txt", "THIRD_PARTY_NOTICES.md" })
        {
            if (File.Exists(Path.Combine(sourceDirectory, name)))
                files.Add(name);
        }
        foreach (var folder in new[] { "wimlib", "licenses" })
        {
            var full = Path.Combine(sourceDirectory, folder);
            if (Directory.Exists(full))
                files.AddRange(Directory.EnumerateFiles(full, "*", SearchOption.AllDirectories)
                    .Select(file => Path.GetRelativePath(sourceDirectory, file))
                    .Order(StringComparer.OrdinalIgnoreCase));
        }
        return files;
    }

    public static async Task<RescueMediaResult> CreateIsoAsync(
        RescueMediaRequest request,
        AdkLayout adk,
        IProcessRunner runner,
        IActivityLog log,
        Action<string>? status = null,
        string? workRoot = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(adk);
        var source = Path.GetFullPath(request.SourceDirectory);
        var iso = Path.GetFullPath(request.IsoPath);
        if (!iso.EndsWith(".iso", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException(CoreStrings.Get("RescueMediaIsoPath"), nameof(request));
        var files = SelectFiles(source);

        var work = Path.Combine(workRoot ?? Path.Combine(Path.GetTempPath(), "PartitionPilot"), $"rescue-media-{Guid.NewGuid():N}");
        var media = Path.Combine(work, "media");
        var mount = Path.Combine(work, "mount");
        var bootFiles = Path.Combine(work, "bootbins");
        var bootWim = Path.Combine(media, "sources", "boot.wim");
        ProcessRunner.ValidateNativePathArgument(work);
        ProcessRunner.ValidateNativePathArgument(iso);
        using var awake = KeepAwakeScope.Begin("building the rescue medium", log);

        try
        {
            status?.Invoke("Copying the WinPE files...");
            CopyDirectory(Path.Combine(adk.WinPeRoot, "Media"), media);
            Directory.CreateDirectory(Path.GetDirectoryName(bootWim)!);
            File.Copy(Path.Combine(adk.WinPeRoot, "en-us", "winpe.wim"), bootWim);
            File.SetAttributes(bootWim, FileAttributes.Normal);
            Directory.CreateDirectory(mount);

            await using (var cleanup = new OperationCleanupScope(log))
            {
                status?.Invoke("Mounting boot.wim...");
                await runner.RunExeAsync("dism.exe", $"/Mount-Image /ImageFile:\"{bootWim}\" /Index:1 /MountDir:\"{mount}\"", log, ct: ct);
                var unmount = cleanup.Register(
                    $"Discard the mounted rescue image at {mount}",
                    () => runner.RunExeAsync("dism.exe", $"/Unmount-Image /MountDir:\"{mount}\" /Discard", log),
                    $"Run dism /Unmount-Image /MountDir:\"{mount}\" /Discard, then dism /Cleanup-Mountpoints.");

                var added = new List<string>();
                foreach (var component in OptionalComponents)
                {
                    status?.Invoke($"Adding {component}...");
                    foreach (var cab in ComponentPackages(adk, component))
                        await runner.RunExeAsync("dism.exe", $"/Image:\"{mount}\" /Add-Package /PackagePath:\"{cab}\"", log, ct: ct);
                    added.Add(component);
                }
                await runner.RunExeAsync("dism.exe", $"/Image:\"{mount}\" /Set-ScratchSpace:{ScratchSpaceMegabytes}", log, ct: ct);

                status?.Invoke("Copying pp into the image...");
                var target = Path.Combine(mount, ImageFolder);
                foreach (var relative in files)
                {
                    var destination = Path.Combine(target, relative);
                    Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                    File.Copy(Path.Combine(source, relative), destination, overwrite: true);
                }
                var system32 = Path.Combine(mount, "Windows", "System32");
                Directory.CreateDirectory(system32);
                await File.WriteAllTextAsync(Path.Combine(system32, "startnet.cmd"), BuildStartnet(request.AppVersion), ct);

                // The boot manager and the ISO's EFI boot image come from the image itself, so they match its
                // build. It carries one set signed with the 2011 certificate and one signed with the 2023 one.
                var bootManager = Path.Combine(mount, "Windows", "Boot",
                    request.Signing2011 ? Path.Combine("EFI", "bootmgfw.efi") : Path.Combine("EFI_EX", "bootmgfw_EX.efi"));
                var efiImage = Path.Combine(mount, "Windows", "Boot",
                    request.Signing2011 ? Path.Combine("DVD", "EFI", "en-US", "efisys.bin") : Path.Combine("DVD_EX", "EFI", "en-US", "efisys_EX.bin"));
                Directory.CreateDirectory(bootFiles);
                CopyBootFile(bootManager, Path.Combine(bootFiles, "bootmgfw.efi"));
                CopyBootFile(efiImage, Path.Combine(bootFiles, "efisys.bin"));

                status?.Invoke("Saving boot.wim...");
                await runner.RunExeAsync("dism.exe", $"/Unmount-Image /MountDir:\"{mount}\" /Commit", log, ct: ct);
                unmount.Complete();

                // Re-exporting drops what the added packages left behind and makes boot.wim smaller.
                var exported = Path.Combine(work, "boot.wim");
                await runner.RunExeAsync("dism.exe",
                    $"/Export-Image /SourceImageFile:\"{bootWim}\" /SourceIndex:1 /DestinationImageFile:\"{exported}\"", log, ct: ct);
                if (File.Exists(exported))
                    File.Move(exported, bootWim, overwrite: true);

                // What MakeWinPEMedia does: the chosen boot manager replaces both copies on the medium.
                var removableBoot = Path.Combine(media, "EFI", "Boot", "bootx64.efi");
                if (File.Exists(removableBoot))
                    File.Copy(Path.Combine(bootFiles, "bootmgfw.efi"), removableBoot, overwrite: true);
                File.Copy(Path.Combine(bootFiles, "bootmgfw.efi"), Path.Combine(media, "EFI", "Microsoft", "Boot", "bootmgfw.efi"), overwrite: true);

                status?.Invoke("Writing the ISO...");
                Directory.CreateDirectory(Path.GetDirectoryName(iso)!);
                if (File.Exists(iso))
                    File.Delete(iso);
                await runner.RunExeAsync(adk.OscdimgPath,
                    BuildOscdimgArguments(media, iso, adk.EtfsbootPath, Path.Combine(bootFiles, "efisys.bin")), log,
                    ignoreStderrOnSuccess: true, ct: ct);

                var bytes = File.Exists(iso) ? new FileInfo(iso).Length : 0;
                log.Log($"Rescue medium written: {iso} ({SizeUtil.Format(bytes)}).");
                return new RescueMediaResult(iso, bytes, added, files);
            }
        }
        finally
        {
            try { Directory.Delete(work, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                log.Log($"Could not delete the rescue medium's work folder {work}: {ex.Message}");
            }
        }
    }

    internal static IEnumerable<string> ComponentPackages(AdkLayout adk, string component)
    {
        var ocs = Path.Combine(adk.WinPeRoot, "WinPE_OCs");
        var package = Path.Combine(ocs, component + ".cab");
        if (!File.Exists(package))
            throw new InvalidOperationException(CoreStrings.Format("RescueMediaMissingComponent", component, ocs));
        yield return package;
        var language = Path.Combine(ocs, "en-us", $"{component}_en-us.cab");
        if (File.Exists(language))
            yield return language;
    }

    /// <summary>
    /// The same oscdimg call MakeWinPEMedia makes: a BIOS boot entry from etfsboot.com when the ADK has it,
    /// then the UEFI one, and a UDF file system.
    /// </summary>
    internal static string BuildOscdimgArguments(string media, string iso, string etfsboot, string efiImage)
    {
        var efi = $"pEF,e,b\"{efiImage}\"";
        var bootData = File.Exists(etfsboot) ? $"2#p0,e,b\"{etfsboot}\"#{efi}" : $"1#{efi}";
        return $"-bootdata:{bootData} -u1 -udfver102 \"{media}\" \"{iso}\"";
    }

    internal static string BuildStartnet(string appVersion) => $"""
        wpeinit
        @echo off
        set PATH=%PATH%;X:\{ImageFolder}
        cd /d X:\{ImageFolder}
        echo.
        echo PartitionPilot {appVersion} rescue medium
        echo.
        pp diagnostics --rescue
        echo.
        echo Type pp help to list every command. Type wpeutil reboot to restart, or wpeutil shutdown to turn the PC off.
        """;

    private static void CopyBootFile(string source, string destination)
    {
        if (!File.Exists(source))
            throw new InvalidOperationException(CoreStrings.Format("RescueMediaMissingComponent", Path.GetFileName(source), Path.GetDirectoryName(source)));
        File.Copy(source, destination, overwrite: true);
    }

    private static void CopyDirectory(string source, string destination)
    {
        if (!Directory.Exists(source))
            throw new InvalidOperationException(CoreStrings.Format("RescueMediaMissingComponent", "Media", source));
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(destination, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target);
            File.SetAttributes(target, FileAttributes.Normal);
        }
    }

    private static string? ReadKitsRoot()
    {
        using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\WOW6432Node\Microsoft\Windows Kits\Installed Roots");
        return key?.GetValue("KitsRoot10") as string;
    }
}
