using System.Security.Cryptography;
using System.Text.Json;
using Xunit;

namespace PartitionPilot.Tests;

public class EraseReportTests
{
    private static DiskInfo TestDisk() => new()
    {
        Number = 3,
        FriendlyName = "Test Drive 500GB",
        Manufacturer = "TestCo",
        Model = "TC500",
        Size = 4096,
        SerialNumber = " SN123 ",
        BusType = "SATA"
    };

    private static DiskWipeResult Wipe(DiskReadBackResult readBack) => new()
    {
        TotalBytes = 4096,
        Passes = 3,
        PassesCompleted = 3,
        BytesWritten = 4096,
        ReadBack = readBack
    };

    [Fact]
    public void VerifiedWipe_ClaimsClear_RecordsEveryCertificateField_AndHtmlCarriesJsonHash()
    {
        var physical = new PhysicalDiskInfo { MediaType = "SSD", SerialNumber = "OTHER" };
        var result = Wipe(new DiskReadBackResult { TotalBytes = 4096, BytesRead = 4096 });
        var started = new DateTimeOffset(2026, 12, 25, 9, 0, 0, TimeSpan.FromHours(-5));

        var report = EraseReport.FromWipe(TestDisk(), physical, 3, result, null, started, started.AddMinutes(5));

        Assert.Equal("Clear", report.SanitizationMethod);
        Assert.Equal(EraseReport.ResultVerified, report.Result);
        Assert.Equal("SN123", report.SerialNumber);
        Assert.Equal("SSD", report.MediaType);
        Assert.Empty(report.Errors);

        var dir = Path.Combine(Path.GetTempPath(), "pp-erase-report-" + Guid.NewGuid().ToString("N"));
        try
        {
            // A folder gets the default name inside it.
            var (jsonPath, htmlPath) = EraseReportWriter.Write(report, dir + Path.DirectorySeparatorChar);
            Assert.Equal(dir, Path.GetDirectoryName(jsonPath));
            Assert.EndsWith(".json", jsonPath);
            Assert.Equal(Path.ChangeExtension(jsonPath, ".html"), htmlPath);

            var bytes = File.ReadAllBytes(jsonPath);
            using var doc = JsonDocument.Parse(bytes);
            var root = doc.RootElement;
            foreach (var field in new[]
                     {
                         "manufacturer", "model", "serialNumber", "mediaType", "mediaSource", "sanitizationMethod",
                         "technique", "tool", "toolVersion", "verificationMethod", "result", "performedBy", "validatedBy"
                     })
            {
                Assert.True(root.TryGetProperty(field, out _), $"missing {field}");
            }
            Assert.Equal("TestCo", root.GetProperty("manufacturer").GetString());
            Assert.Equal("TC500", root.GetProperty("model").GetString());
            Assert.Equal("Clear", root.GetProperty("sanitizationMethod").GetString());
            foreach (var person in new[] { "performedBy", "validatedBy" })
                foreach (var field in new[] { "name", "title", "date", "location", "contact", "signature" })
                    Assert.True(root.GetProperty(person).TryGetProperty(field, out _), $"missing {person}.{field}");

            var hash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
            var html = File.ReadAllText(htmlPath);
            Assert.Contains($"<code>{hash}</code>", html);
            Assert.Contains("TC500", html);
        }
        finally
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void WipeThatFailsReadBack_ClaimsNoMethod_AndRecordsWhy()
    {
        var failedRead = Wipe(new DiskReadBackResult
        {
            TotalBytes = 4096, BytesRead = 2048, ReadFailedOffset = 2048, ReadError = "CRC error"
        });
        var dirty = Wipe(new DiskReadBackResult
        {
            TotalBytes = 4096, BytesRead = 4096, NonZeroBytes = 12, FirstNonZeroOffset = 512
        });

        foreach (var result in new[] { failedRead, dirty })
        {
            var report = EraseReport.FromWipe(TestDisk(), null, 3, result, null, DateTimeOffset.Now, DateTimeOffset.Now);
            Assert.Equal("", report.SanitizationMethod);
            Assert.Equal(EraseReport.ResultFailed, report.Result);
            Assert.Single(report.Errors);
            Assert.Contains("None claimed", EraseReportWriter.BuildHtml(report, "r.json", "00"));
        }

        // A wipe that threw before it returned a result is a failure too.
        var thrown = EraseReport.FromWipe(TestDisk(), null, 1, null, new IOException("device gone"), DateTimeOffset.Now, DateTimeOffset.Now);
        Assert.Equal(EraseReport.ResultFailed, thrown.Result);
        Assert.Equal("", thrown.SanitizationMethod);
        Assert.Equal("device gone", Assert.Single(thrown.Errors));
    }
}
