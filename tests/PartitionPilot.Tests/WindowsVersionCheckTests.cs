namespace PartitionPilot.Tests;

/// <summary>
/// `pp diag` names the Windows edition and says when it sits outside .NET 10's supported list, which for
/// Windows 10 holds only the LTSC editions.
/// </summary>
public class WindowsVersionCheckTests
{
    [Theory]
    [InlineData(19045, "Professional", "Windows 10 Pro", "22H2", "Info", "Windows 10 Pro 22H2")]
    [InlineData(26100, "Professional", "Windows 10 Pro", "24H2", "OK", "Windows 11 Pro 24H2")]
    [InlineData(19044, "EnterpriseS", "Windows 10 Enterprise LTSC 2021", "21H2", "OK", "Windows 10 Enterprise LTSC 2021 21H2")]
    public void NotesAWindows10EditionOutsideDotNetsList(
        int build, string edition, string productName, string displayVersion, string status, string named)
    {
        var check = EnvironmentDiagnostics.CheckWindowsVersion(
            new EnvironmentDiagnostics.WindowsVersionInfo(build, 1234, edition, productName, displayVersion));

        Assert.Equal(status, check.Status);
        Assert.StartsWith(named, check.Detail);
        if (status == "OK")
        {
            Assert.Empty(check.Remediation);
        }
        else
        {
            Assert.Contains("LTSC", check.Remediation);
            Assert.Contains("October 12, 2027", check.Remediation);
        }
    }
}
