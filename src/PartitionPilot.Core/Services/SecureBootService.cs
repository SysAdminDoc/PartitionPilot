namespace PartitionPilot;

/// <summary>
/// What this PC's firmware and Windows say about Secure Boot and the move from the 2011 to the 2023
/// certificates. A null value means it couldn't be read: legacy BIOS, no administrator rights, or a
/// firmware that doesn't answer.
/// </summary>
/// <param name="Enabled">Secure Boot is on.</param>
/// <param name="WindowsUefiCa2023InDb">The allowed-signature database (DB) lists Windows UEFI CA 2023.</param>
/// <param name="Pca2011Revoked">The forbidden-signature database (DBX) lists Microsoft Windows Production
/// PCA 2011. With Secure Boot on, boot managers signed by it no longer start on this PC, and formatting
/// the disk doesn't undo that.</param>
/// <param name="UefiCa2023Status">Windows' own rollout state (NotStarted, InProgress or Updated), or "".</param>
public sealed record SecureBootState(
    bool? Enabled, bool? WindowsUefiCa2023InDb, bool? Pca2011Revoked, string UefiCa2023Status)
{
    public static SecureBootState Unknown { get; } = new(null, null, null, "");

    /// <summary>2011-signed boot files and boot media are refused by this PC's firmware.</summary>
    public bool BlocksPca2011BootFiles => Enabled == true && Pca2011Revoked == true;
}

public static class SecureBootService
{
    /// <summary>
    /// One read-only query. The two certificate checks are the ones Microsoft documents in KB5025885;
    /// the status comes from the Servicing key described in KB5068202.
    /// </summary>
    internal const string Query =
        "$e = ''; try { $e = [string](Confirm-SecureBootUEFI -ErrorAction Stop) } catch { }; " +
        "$db = ''; try { $db = [string]([System.Text.Encoding]::ASCII.GetString((Get-SecureBootUEFI -Name db -ErrorAction Stop).Bytes) -match 'Windows UEFI CA 2023') } catch { }; " +
        "$dbx = ''; try { $dbx = [string]([System.Text.Encoding]::ASCII.GetString((Get-SecureBootUEFI -Name dbx -ErrorAction Stop).Bytes) -match 'Microsoft Windows Production PCA 2011') } catch { }; " +
        "$s = Get-ItemProperty -Path 'HKLM:\\SYSTEM\\CurrentControlSet\\Control\\SecureBoot\\Servicing' -ErrorAction SilentlyContinue; " +
        "\"$e|$db|$dbx|$($s.UEFICA2023Status)\"";

    public static async Task<SecureBootState> ReadAsync(
        IProcessRunner runner, IActivityLog? log = null, CancellationToken ct = default)
    {
        try
        {
            return Parse(await runner.RunPowerShellAsync(Query, log, ct));
        }
        catch (InvalidOperationException ex)
        {
            log?.Log($"Secure Boot state couldn't be read: {ex.Message}");
            return SecureBootState.Unknown;
        }
    }

    internal static SecureBootState Parse(string output)
    {
        var parts = output.Trim().Split('|');
        if (parts.Length != 4)
            return SecureBootState.Unknown;

        return new SecureBootState(ParseBool(parts[0]), ParseBool(parts[1]), ParseBool(parts[2]), parts[3].Trim());
    }

    private static bool? ParseBool(string text) =>
        bool.TryParse(text.Trim(), out var value) ? value : null;

    /// <summary>
    /// "yes", "no" or "unknown" in English for logs and JSON-free reports that stay English, or in the
    /// interface language when <paramref name="localized"/> is set.
    /// </summary>
    public static string Describe(bool? value, bool localized)
    {
        var key = value switch { true => "ValueYes", false => "ValueNo", _ => "ValueUnknown" };
        return localized ? CoreStrings.Get(key) : CoreStrings.English(key);
    }

    /// <summary>The four values on one line, as the bootability audit shows them.</summary>
    public static string FormatLine(SecureBootState state, bool localized)
    {
        var status = string.IsNullOrWhiteSpace(state.UefiCa2023Status)
            ? Describe(null, localized)
            : state.UefiCa2023Status;
        object?[] args =
        [
            Describe(state.Enabled, localized),
            Describe(state.WindowsUefiCa2023InDb, localized),
            Describe(state.Pca2011Revoked, localized),
            status
        ];
        return localized
            ? CoreStrings.Format("BootAuditSecureBootLine", args)
            : CoreStrings.English("BootAuditSecureBootLine", args);
    }
}
