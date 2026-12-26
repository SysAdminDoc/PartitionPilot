namespace PartitionPilot.Tests;

public class WmiDiskServiceTests
{
    [Theory]
    [InlineData("", "''")]
    [InlineData("0", "'0'")]
    [InlineData(@"\\?\scsi#disk&ven_o'hara", @"'\\?\scsi#disk&ven_o''hara'")]
    [InlineData(@"C:\Images\Pilot's Disk.vhdx", @"'C:\Images\Pilot''s Disk.vhdx'")]
    public void WqlStringLiteral_EscapesApostrophesWithoutChangingBackslashes(string value, string expected)
    {
        Assert.Equal(expected, WmiDiskService.WqlStringLiteral(value));
    }

    [Fact]
    public async Task BitLockerStatus_LogsNoFailureInAReadOnlySession()
    {
        // Real WMI: without admin rights Windows answers Access denied for the BitLocker namespace, which the
        // read-only session hits on every refresh. It gets one note, never an Error line; with admin rights
        // the query itself has to work.
        var log = new ListLog();
        var wmi = new WmiDiskService(new ProcessRunner(), log);

        await wmi.GetBitLockerStatusAsync();
        await wmi.GetBitLockerStatusAsync();

        Assert.DoesNotContain(log.Messages, message => message.Contains("failed", StringComparison.OrdinalIgnoreCase));
        var elevated = new System.Security.Principal.WindowsPrincipal(System.Security.Principal.WindowsIdentity.GetCurrent())
            .IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
        Assert.Equal(elevated ? 0 : 1, log.Messages.Count(message => message.Contains("administrator session")));
    }

    private sealed class ListLog : IActivityLog
    {
        public List<string> Messages { get; } = new();
        public void Log(string message) => Messages.Add(message);
    }

    [Fact]
    public void WqlStringLiteral_RejectsNull()
    {
        Assert.Throws<ArgumentNullException>(() => WmiDiskService.WqlStringLiteral(null!));
    }

    [Theory]
    [InlineData("0", 0)]
    [InlineData("12", 12)]
    public void ParseDeviceNumber_AcceptsNonNegativeNumbers(string deviceId, int expected)
    {
        Assert.Equal(expected, WmiDiskService.ParseDeviceNumber(deviceId));
    }

    [Theory]
    [InlineData("-1")]
    [InlineData("1; Remove-Item C:\\")]
    [InlineData("")]
    public void ParseDeviceNumber_RejectsInvalidDeviceIds(string deviceId)
    {
        Assert.Throws<ArgumentException>(() => WmiDiskService.ParseDeviceNumber(deviceId));
    }

    [Theory]
    [InlineData(14, "NTFS")]   // what MSFT_Volume reports for every NTFS volume on Windows 11
    [InlineData(6, "FAT32")]
    [InlineData(15, "ReFS")]
    [InlineData(2, "Unknown")] // UFS, which an earlier table mistook for NTFS
    public void MapFileSystemType_FollowsTheMsftVolumeEnumeration(int value, string expected)
    {
        Assert.Equal(expected, WmiDiskService.MapFileSystemType(value));
    }
}
