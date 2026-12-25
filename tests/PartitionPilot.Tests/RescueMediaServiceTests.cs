using System.Text.RegularExpressions;

namespace PartitionPilot.Tests;

// The medium is built by DISM and oscdimg, so a recording runner stands in for both. It plays DISM's
// part: on mount it puts the boot files a real winpe.wim carries into the mount folder, and at commit it
// notes what had been copied into the image.
public sealed partial class RescueMediaServiceTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"pp_rescue_{Guid.NewGuid():N}");

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best-effort */ }
    }

    [Fact]
    public async Task CreateIso_AddsTheComponentsInOrderAndBootsWithThe2023SignedFiles()
    {
        var adk = FakeAdk();
        var source = Write("source/pp.exe", "pp");
        Write("source/wimlib/wimlib-imagex.exe", "wimlib");
        Write("source/wimlib/libwim-15.dll", "libwim");
        Write("source/PartitionPilot.exe", "the window, which WinPE can't run");
        var iso = Path.Combine(_dir, "out", "rescue.iso");
        var work = Path.Combine(_dir, "work");
        var runner = new DismStandIn();

        var result = await RescueMediaService.CreateIsoAsync(
            new RescueMediaRequest(Path.GetDirectoryName(source)!, iso, "9.9.9"), adk, runner, new NullLog(),
            workRoot: work, ct: TestContext.Current.CancellationToken);

        var calls = runner.Calls;
        Assert.Matches(@"^dism\.exe /Mount-Image /ImageFile:"".+\\media\\sources\\boot\.wim"" /Index:1 /MountDir:"".+\\mount""$", calls[0]);
        var packages = calls.Skip(1).TakeWhile(c => c.Contains("/Add-Package")).Select(c => Path.GetFileName(c.TrimEnd('"'))).ToList();
        Assert.Equal(
            RescueMediaService.OptionalComponents.SelectMany(oc => new[] { oc + ".cab", oc + "_en-us.cab" }),
            packages);
        Assert.EndsWith("/Set-ScratchSpace:512", calls[17]);
        Assert.EndsWith("/Commit", calls[18]);
        Assert.Contains("/Export-Image", calls[19]);
        Assert.Matches(
            @"^.+\\oscdimg\.exe -bootdata:2#p0,e,b"".+\\Oscdimg\\etfsboot\.com""#pEF,e,b"".+\\bootbins\\efisys\.bin"" -u1 -udfver102 "".+\\media"" """ +
            Regex.Escape(iso) + @"""$",
            calls[20]);
        Assert.Equal(21, calls.Count);

        // In the image when it was saved: pp and wimlib (not the window), and a startnet that runs the check.
        Assert.Equal(
            [@"PartitionPilot\pp.exe", @"PartitionPilot\wimlib\libwim-15.dll", @"PartitionPilot\wimlib\wimlib-imagex.exe", @"Windows\System32\startnet.cmd"],
            runner.ImageAtCommit);
        Assert.Contains("pp diagnostics --rescue", runner.StartnetAtCommit);
        // Both boot manager copies on the medium and the ISO's EFI image are the 2023-signed ones.
        Assert.Equal(["2023 boot manager", "2023 boot manager", "2023 efisys"], runner.BootFilesAtIso);

        Assert.Equal(iso, result.IsoPath);
        Assert.True(result.IsoBytes > 0);
        Assert.Empty(Directory.EnumerateFileSystemEntries(work));
    }

    [Fact]
    public void SelectFiles_RefusesAPpThatNeedsDotNetInstalled()
    {
        var source = Path.GetDirectoryName(Write("fdd/pp.exe", "apphost"))!;
        Write("fdd/pp.dll", "managed code");

        var ex = Assert.Throws<InvalidOperationException>(() => RescueMediaService.SelectFiles(source));

        Assert.Equal(CoreStrings.Format("RescueMediaNotSelfContained", source), ex.Message);
    }

    private AdkLayout FakeAdk()
    {
        var kits = Path.Combine(_dir, "kits");
        var pe = @"kits\Assessment and Deployment Kit\Windows Preinstallation Environment\amd64";
        Write($@"{pe}\en-us\winpe.wim", "wim");
        Write($@"{pe}\Media\EFI\Boot\bootx64.efi", "old boot manager");
        Write($@"{pe}\Media\EFI\Microsoft\Boot\bootmgfw.efi", "old boot manager");
        Write($@"{pe}\Media\EFI\Microsoft\Boot\BCD", "bcd");
        foreach (var oc in RescueMediaService.OptionalComponents)
        {
            Write($@"{pe}\WinPE_OCs\{oc}.cab", oc);
            Write($@"{pe}\WinPE_OCs\en-us\{oc}_en-us.cab", oc);
        }
        Write(@"kits\Assessment and Deployment Kit\Deployment Tools\amd64\Oscdimg\oscdimg.exe", "oscdimg");
        Write(@"kits\Assessment and Deployment Kit\Deployment Tools\amd64\Oscdimg\etfsboot.com", "etfsboot");
        return Assert.IsType<AdkLayout>(RescueMediaService.FindAdk(kits));
    }

    private string Write(string relative, string text)
    {
        var path = Path.Combine(_dir, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }

    private sealed class NullLog : IActivityLog
    {
        public void Log(string message) { }
    }

    private sealed partial class DismStandIn : IProcessRunner
    {
        private string? _mount;
        public List<string> Calls { get; } = new();
        public List<string> ImageAtCommit { get; } = new();
        public string StartnetAtCommit { get; private set; } = "";
        public List<string> BootFilesAtIso { get; } = new();

        public Task<string> RunExeAsync(string fileName, string arguments, IActivityLog? log = null,
            bool ignoreStderrOnSuccess = false, CancellationToken ct = default)
        {
            Calls.Add($"{fileName} {arguments}");
            if (arguments.StartsWith("/Mount-Image", StringComparison.Ordinal))
            {
                _mount = MountDir().Match(arguments).Groups[1].Value;
                Put(@"Windows\Boot\EFI\bootmgfw.efi", "2011 boot manager");
                Put(@"Windows\Boot\EFI_EX\bootmgfw_EX.efi", "2023 boot manager");
                Put(@"Windows\Boot\DVD\EFI\en-US\efisys.bin", "2011 efisys");
                Put(@"Windows\Boot\DVD_EX\EFI\en-US\efisys_EX.bin", "2023 efisys");
            }
            else if (arguments.EndsWith("/Commit", StringComparison.Ordinal))
            {
                ImageAtCommit.AddRange(Directory.EnumerateFiles(_mount!, "*", SearchOption.AllDirectories)
                    .Select(file => Path.GetRelativePath(_mount!, file))
                    .Where(file => !file.StartsWith(@"Windows\Boot\", StringComparison.Ordinal))
                    .Order(StringComparer.OrdinalIgnoreCase));
                StartnetAtCommit = File.ReadAllText(Path.Combine(_mount!, @"Windows\System32\startnet.cmd"));
            }
            else if (fileName.EndsWith("oscdimg.exe", StringComparison.Ordinal))
            {
                var quoted = Quoted().Matches(arguments).Select(m => m.Groups[1].Value).ToList();
                var media = quoted[^2];
                BootFilesAtIso.Add(File.ReadAllText(Path.Combine(media, @"EFI\Boot\bootx64.efi")));
                BootFilesAtIso.Add(File.ReadAllText(Path.Combine(media, @"EFI\Microsoft\Boot\bootmgfw.efi")));
                BootFilesAtIso.Add(File.ReadAllText(quoted[1]));
                File.WriteAllText(quoted[^1], "iso");
            }
            return Task.FromResult("");
        }

        private void Put(string relative, string text)
        {
            var path = Path.Combine(_mount!, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, text);
        }

        public Task<string> RunDiskpartAsync(string script, IActivityLog? log = null, CancellationToken ct = default) =>
            throw new InvalidOperationException("The medium is built without diskpart.");

        public Task<string> RunPowerShellAsync(string command, IActivityLog? log = null, CancellationToken ct = default) =>
            throw new InvalidOperationException("The medium is built without PowerShell.");

        [GeneratedRegex(@"/MountDir:""([^""]+)""")]
        private static partial Regex MountDir();

        [GeneratedRegex(@"""([^""]+)""")]
        private static partial Regex Quoted();
    }
}
