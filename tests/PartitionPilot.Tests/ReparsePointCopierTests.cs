using System.Diagnostics;
using System.IO;

namespace PartitionPilot.Tests;

[Collection(SimulationGuardCollection.Name)]
public sealed class ReparsePointCopierTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"pp_links_{Guid.NewGuid():N}");

    public ReparsePointCopierTests() => SimulationGuard.IsActive = false;

    [Fact]
    public void Junctions_ComeBackAsJunctions_WithoutFollowingALoop()
    {
        // The VM found a VHDX capture had dropped the volume's junction: robocopy runs with /XJ.
        var source = Path.Combine(_root, "src");
        var destination = Path.Combine(_root, "dst");
        Directory.CreateDirectory(Path.Combine(source, "data", "target"));
        Directory.CreateDirectory(Path.Combine(source, "System Volume Information"));
        Directory.CreateDirectory(Path.Combine(destination, "data", "target"));
        MakeJunction(Path.Combine(source, "data", "junction"), Path.Combine(source, "data", "target"));
        MakeJunction(Path.Combine(source, "data", "loop"), Path.Combine(source, "data"));
        MakeJunction(Path.Combine(source, "System Volume Information", "skipped"), Path.Combine(source, "data"));

        var links = ReparsePointCopier.FindLinks(source, CloneWorkflowService.VhdxCaptureExcludedDirectories);
        var made = ReparsePointCopier.Recreate(source, destination, links, new NullLog());

        Assert.Equal([Path.Combine("data", "junction"), Path.Combine("data", "loop")], links.Select(l => l.RelativePath).Order());
        Assert.Equal(2, made);
        var copied = new DirectoryInfo(Path.Combine(destination, "data", "junction"));
        Assert.True(copied.Attributes.HasFlag(FileAttributes.ReparsePoint));
        Assert.Equal(Path.Combine(source, "data", "target"), copied.LinkTarget);
        Assert.Equal(Path.Combine(source, "data"), new DirectoryInfo(Path.Combine(destination, "data", "loop")).LinkTarget);
    }

    public void Dispose()
    {
        // rmdir removes a junction without touching what it points at.
        try { Run("cmd.exe", $"/c rmdir /s /q \"{_root}\""); } catch { /* best effort */ }
    }

    private static void MakeJunction(string link, string target) => Run("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"");

    private static void Run(string file, string arguments)
    {
        using var process = Process.Start(new ProcessStartInfo(file, arguments)
        {
            CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true
        })!;
        process.StandardOutput.ReadToEnd();
        process.WaitForExit();
    }

    private sealed class NullLog : IActivityLog
    {
        public void Log(string message) { }
    }
}
