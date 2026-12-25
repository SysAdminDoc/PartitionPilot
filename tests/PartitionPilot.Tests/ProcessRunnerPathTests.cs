using System.Security.AccessControl;
using System.Security.Principal;

namespace PartitionPilot.Tests;

public class ProcessRunnerPathTests
{
    [Theory]
    [InlineData("bcdboot")]
    [InlineData("chkdsk.exe")]
    [InlineData("cipher")]
    [InlineData("convert.exe")]
    [InlineData("diskpart")]
    [InlineData("dism.exe")]
    [InlineData("fsutil")]
    [InlineData("mbr2gpt")]
    [InlineData("powershell.exe")]
    [InlineData("reagentc")]
    [InlineData("robocopy")]
    [InlineData("vssadmin")]
    [InlineData("where.exe")]
    public void WindowsTools_StartFromTheirPlaceUnderSystem32(string name)
    {
        var start = ProcessRunner.BuildStartInfo(name, "/?");

        Assert.True(Path.IsPathFullyQualified(start.FileName), start.FileName);
        Assert.StartsWith(Environment.SystemDirectory + Path.DirectorySeparatorChar, start.FileName, StringComparison.OrdinalIgnoreCase);
        Assert.True(File.Exists(start.FileName), start.FileName);
        Assert.False(start.UseShellExecute);
    }

    [Theory]
    [InlineData("smartctl")]
    [InlineData("diskspd.exe")]
    [InlineData(@"tools\diskpart.exe")]
    public void AnyOtherBareOrRelativeName_IsRefused(string name)
    {
        Assert.Throws<ArgumentException>(() => ProcessRunner.BuildStartInfo(name, ""));
    }

    [Fact]
    public void AFullPath_StartsAsGiven()
    {
        const string smartctl = @"C:\Program Files\smartmontools\bin\smartctl.exe";

        Assert.Equal(smartctl, ProcessRunner.BuildStartInfo(smartctl, "--version").FileName);
    }

    [Fact]
    public void DiskpartScripts_AreAdminOnlyFilesInWindowsTemp()
    {
        Assert.Equal(
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Temp"),
            ProcessRunner.DiskpartScriptDirectory);

        var directory = Directory.CreateTempSubdirectory("pp_script_").FullName;
        try
        {
            var script = ProcessRunner.WriteAdminOnlyScript(directory, "list disk", elevated: true);

            var security = new FileInfo(script).GetAccessControl();
            Assert.True(security.AreAccessRulesProtected);
            Assert.Equal(
                new[] { "S-1-5-18", "S-1-5-32-544" },
                security.GetAccessRules(true, true, typeof(SecurityIdentifier))
                    .Cast<FileSystemAccessRule>()
                    .Select(rule => rule.IdentityReference.Value)
                    .Order(StringComparer.Ordinal));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void Smartctl_ComesFromProgramFilesOrNotAtAll()
    {
        string[] programFiles = [@"C:\Program Files"];
        const string installed = @"C:\Program Files\smartmontools\bin\smartctl.exe";
        const string planted = @"C:\Users\me\tools\smartctl.exe";
        const string searchPath = @"C:\Users\me\tools;C:\Windows\System32";

        var found = SmartctlLocator.Locate(null, programFiles, searchPath, path => path is installed or planted);
        var onlyPlanted = SmartctlLocator.Locate(null, programFiles, searchPath, path => path == planted);

        Assert.Equal(new SmartctlLocation(installed), found);
        Assert.Equal(new SmartctlLocation(null, planted), onlyPlanted);
    }
}
