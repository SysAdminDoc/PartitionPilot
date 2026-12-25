using System.Globalization;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PartitionPilot;

/// <summary>A person who performed or validated an erase. The app leaves every field blank for them to fill in.</summary>
public sealed class EraseReportPerson
{
    public string Name { get; set; } = "";
    public string Title { get; set; } = "";
    public string Date { get; set; } = "";
    public string Location { get; set; } = "";
    public string Contact { get; set; } = "";
    public string Signature { get; set; } = "";
}

/// <summary>
/// A record of one wipe or NVMe sanitize with the fields NIST SP 800-88r2 Sec. 4.6 says a sanitization
/// certificate should record at least: the media's manufacturer, model, serial number, type and source, the
/// sanitization method (Clear, Purge) and technique, the tool and its version, the verification method and
/// result, and the people who performed and validated it.
/// <para>
/// The level is only claimed when the erase checked out: an overwrite whose read-back found nothing but
/// zeros is Clear, and an NVMe sanitize the drive's status log reports as completed is Purge. Anything else
/// records the result with an empty method. Like the other files saved for support, it stays in English.
/// </para>
/// </summary>
public sealed class EraseReport
{
    public const string ResultVerified = "Verified";
    public const string ResultCompleted = "Completed";
    public const string ResultFailed = "Failed";
    public const string ResultNotConfirmed = "Not confirmed";

    public string ReportVersion { get; set; } = "1";
    public int DiskNumber { get; set; }
    public string Manufacturer { get; set; } = "";
    public string Model { get; set; } = "";
    public string SerialNumber { get; set; } = "";
    public string MediaType { get; set; } = "";
    public string BusType { get; set; } = "";
    public long CapacityBytes { get; set; }

    /// <summary>Where the media came from (the computer or owner). Only the person knows; left blank.</summary>
    public string MediaSource { get; set; } = "";

    /// <summary>"Clear" or "Purge", or empty when the erase didn't check out.</summary>
    public string SanitizationMethod { get; set; } = "";
    public string Technique { get; set; } = "";
    public int? Passes { get; set; }
    public string Tool { get; set; } = "PartitionPilot";
    public string ToolVersion { get; set; } = "";
    public DateTimeOffset Started { get; set; }
    public DateTimeOffset Finished { get; set; }
    public long? BytesWritten { get; set; }
    public string VerificationMethod { get; set; } = "";
    public string Result { get; set; } = "";
    public string ResultDetail { get; set; } = "";
    public List<string> Errors { get; set; } = new();
    public EraseReportPerson PerformedBy { get; set; } = new();
    public EraseReportPerson ValidatedBy { get; set; } = new();

    private static EraseReport ForDisk(DiskInfo disk, PhysicalDiskInfo? physical, DateTimeOffset started, DateTimeOffset finished) => new()
    {
        DiskNumber = disk.Number,
        Manufacturer = disk.Manufacturer,
        Model = !string.IsNullOrWhiteSpace(disk.Model) ? disk.Model : disk.FriendlyName,
        SerialNumber = !string.IsNullOrWhiteSpace(disk.SerialNumber) ? disk.SerialNumber.Trim() : physical?.SerialNumber.Trim() ?? "",
        MediaType = physical?.MediaType ?? "Unknown",
        BusType = !string.IsNullOrWhiteSpace(disk.BusType) ? disk.BusType : physical?.BusType ?? "",
        CapacityBytes = disk.Size,
        ToolVersion = UpdateService.GetCurrentVersion(),
        Started = started,
        Finished = finished
    };

    /// <summary>
    /// The report for an overwrite. <paramref name="result"/> is null when the wipe stopped with
    /// <paramref name="error"/> before it returned one.
    /// </summary>
    public static EraseReport FromWipe(
        DiskInfo disk, PhysicalDiskInfo? physical, int passes, DiskWipeResult? result, Exception? error,
        DateTimeOffset started, DateTimeOffset finished)
    {
        var report = ForDisk(disk, physical, started, finished);
        report.Technique = passes == 1
            ? "Overwrite, 1 pass of zeros"
            : $"Overwrite, {passes} passes (random data, then zeros on the last pass)";
        report.Passes = passes;
        report.VerificationMethod = "Full read-back through a read-only handle, every byte checked for zero";
        report.BytesWritten = result?.BytesWritten;

        if (result is { Wiped: true })
        {
            report.SanitizationMethod = "Clear";
            report.Result = ResultVerified;
        }
        else
        {
            report.Result = ResultFailed;
        }

        report.ResultDetail = result?.Summary(disk.Number) ?? "";
        if (error is not null)
            report.Errors.Add(error.Message);
        if (result?.ReadBack is { ReadFailedOffset: { } failedAt } readBack)
            report.Errors.Add($"Read-back failed at byte offset {failedAt}: {readBack.ReadError}");
        else if (result?.ReadBack is { NonZeroBytes: > 0 } dirty)
            report.Errors.Add($"Read-back found {dirty.NonZeroBytes} bytes that are not zero, the first at byte offset {dirty.FirstNonZeroOffset}");
        return report;
    }

    /// <summary>The report for an NVMe sanitize; Purge only when the drive's status log says it completed.</summary>
    public static EraseReport FromSanitize(
        DiskInfo disk, PhysicalDiskInfo? physical, SecureEraseService.SanitizeMethod method, SanitizeResult? result,
        Exception? error, DateTimeOffset started, DateTimeOffset finished)
    {
        var report = ForDisk(disk, physical, started, finished);
        report.Technique = method == SecureEraseService.SanitizeMethod.CryptoErase
            ? "NVMe Sanitize, crypto erase"
            : "NVMe Sanitize, block erase";
        report.VerificationMethod = "The drive's Sanitize Status log page (NVMe log 81h), read after the command";

        if (result is { Completed: true })
        {
            report.SanitizationMethod = "Purge";
            report.Result = ResultCompleted;
        }
        else
        {
            report.Result = result?.Status?.State == SanitizeState.Failed || error is not null
                ? ResultFailed
                : ResultNotConfirmed;
        }

        report.ResultDetail = result?.Summary(disk.Number) ?? "";
        if (error is not null)
            report.Errors.Add(error.Message);
        return report;
    }
}

/// <summary>Writes an <see cref="EraseReport"/> as JSON plus a printable HTML page that carries the JSON's SHA-256.</summary>
public static class EraseReportWriter
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never
    };

    /// <summary>Documents\PartitionPilot\Erase reports, where a person looking for the certificate will find it.</summary>
    public static string DefaultDirectory() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "PartitionPilot", "Erase reports");

    public static string DefaultFileName(EraseReport report) =>
        $"erase-report-disk{report.DiskNumber}-{report.Finished.LocalDateTime.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)}.json";

    /// <summary>
    /// Writes the JSON to <paramref name="jsonPath"/> and the HTML next to it with the same name, and returns
    /// both paths. The HTML's hash is taken from the JSON file's bytes as written.
    /// </summary>
    public static (string JsonPath, string HtmlPath) Write(EraseReport report, string jsonPath)
    {
        jsonPath = ResolveJsonPath(report, jsonPath);
        Directory.CreateDirectory(Path.GetDirectoryName(jsonPath)!);
        var json = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(report, JsonOptions) + "\n");
        File.WriteAllBytes(jsonPath, json);

        var hash = Convert.ToHexString(SHA256.HashData(json)).ToLowerInvariant();
        var htmlPath = Path.ChangeExtension(jsonPath, ".html");
        File.WriteAllText(htmlPath, BuildHtml(report, Path.GetFileName(jsonPath), hash), new UTF8Encoding(false));
        return (jsonPath, htmlPath);
    }

    /// <summary>
    /// A folder gets the default file name inside it, and a name ending in .html or .htm becomes the .json
    /// beside it, so the JSON and the page never land on the same file.
    /// </summary>
    internal static string ResolveJsonPath(EraseReport report, string path)
    {
        var full = Path.GetFullPath(path);
        if (Directory.Exists(full) || path.EndsWith(Path.DirectorySeparatorChar) || path.EndsWith(Path.AltDirectorySeparatorChar))
            return Path.Combine(full, DefaultFileName(report));
        var extension = Path.GetExtension(full);
        return extension.Equals(".html", StringComparison.OrdinalIgnoreCase) || extension.Equals(".htm", StringComparison.OrdinalIgnoreCase)
            ? Path.ChangeExtension(full, ".json")
            : full;
    }

    /// <summary>Writes to <see cref="DefaultDirectory"/> under <see cref="DefaultFileName"/>.</summary>
    public static (string JsonPath, string HtmlPath) Save(EraseReport report) =>
        Write(report, Path.Combine(DefaultDirectory(), DefaultFileName(report)));

    internal static string BuildHtml(EraseReport report, string jsonFileName, string sha256)
    {
        static string E(string? value) => WebUtility.HtmlEncode(value ?? "");
        static string When(DateTimeOffset value) => value == default ? "" : value.ToString("yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture);

        var rows = new (string Label, string Value)[]
        {
            ("Manufacturer", report.Manufacturer),
            ("Model", report.Model),
            ("Serial number", report.SerialNumber),
            ("Media type", report.MediaType),
            ("Interface", report.BusType),
            ("Capacity", $"{report.CapacityBytes.ToString("N0", CultureInfo.InvariantCulture)} bytes"),
            ("Media source", report.MediaSource),
            ("Sanitization method", report.SanitizationMethod.Length > 0 ? report.SanitizationMethod : "None claimed"),
            ("Technique", report.Technique),
            ("Tool", $"{report.Tool} {report.ToolVersion}".Trim()),
            ("Started", When(report.Started)),
            ("Finished", When(report.Finished)),
            ("Bytes written", report.BytesWritten?.ToString("N0", CultureInfo.InvariantCulture) ?? ""),
            ("Verification method", report.VerificationMethod),
            ("Result", report.Result),
            ("Result detail", report.ResultDetail),
            ("Errors", string.Join("\n", report.Errors))
        };

        var html = new StringBuilder();
        html.Append("<!DOCTYPE html>\n<html lang=\"en\">\n<head>\n<meta charset=\"utf-8\">\n")
            .Append("<title>Media sanitization record, Disk ").Append(report.DiskNumber).Append("</title>\n")
            .Append("<style>\nbody{font-family:Segoe UI,Arial,sans-serif;color:#111;margin:32px;max-width:820px}")
            .Append("h1{font-size:22px;margin:0 0 4px}p.note{color:#444;font-size:13px;margin:0 0 20px}")
            .Append("table{border-collapse:collapse;width:100%;margin-bottom:24px}")
            .Append("th,td{border:1px solid #999;padding:6px 8px;text-align:left;vertical-align:top;font-size:14px;white-space:pre-wrap}")
            .Append("th{width:32%;background:#f0f0f0}td.blank{height:28px}")
            .Append("code{font-family:Consolas,monospace;font-size:12px;word-break:break-all}\n</style>\n</head>\n<body>\n")
            .Append("<h1>Media sanitization record</h1>\n")
            .Append("<p class=\"note\">Fields follow NIST SP 800-88r2, section 4.6. The method is only filled in when the erase was verified.</p>\n")
            .Append("<table>\n");
        foreach (var (label, value) in rows)
            html.Append("<tr><th>").Append(E(label)).Append("</th><td>").Append(E(value)).Append("</td></tr>\n");
        html.Append("</table>\n");

        foreach (var (heading, person) in new[] { ("Performed by", report.PerformedBy), ("Validated by", report.ValidatedBy) })
        {
            html.Append("<h2 style=\"font-size:16px\">").Append(E(heading)).Append("</h2>\n<table>\n");
            foreach (var (label, value) in new[]
                     {
                         ("Name", person.Name), ("Title", person.Title), ("Date", person.Date),
                         ("Location", person.Location), ("Contact", person.Contact), ("Signature", person.Signature)
                     })
            {
                html.Append("<tr><th>").Append(E(label)).Append("</th><td class=\"blank\">").Append(E(value)).Append("</td></tr>\n");
            }
            html.Append("</table>\n");
        }

        html.Append("<p class=\"note\">SHA-256 of ").Append(E(jsonFileName)).Append(": <code>")
            .Append(E(sha256)).Append("</code></p>\n</body>\n</html>\n");
        return html.ToString();
    }
}
