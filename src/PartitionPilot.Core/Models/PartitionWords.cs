namespace PartitionPilot;

/// <summary>
/// Window text for the English partition words the models keep (type, flags, BitLocker state). The
/// English stays on the models for pp, its JSON and the recovery notes; the window binds the *Display
/// members, which come through here in the interface language. A word with no entry (Linux, LDM Data,
/// HFS+, an encryption method) is a name and shows as it is.
/// </summary>
public static class PartitionWords
{
    private static readonly Dictionary<string, string> TypeKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Basic"] = "PartitionTypeBasic",
        ["System"] = "PartitionTypeSystem",
        ["Recovery"] = "PartitionTypeRecovery",
        ["Reserved"] = "PartitionTypeReserved",
        ["Extended"] = "PartitionTypeExtended",
        ["Unknown"] = "PartitionTypeUnknown",
        ["Unallocated"] = "PartitionTypeUnallocated"
    };

    private static readonly Dictionary<string, string> FlagKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Boot"] = "RestoreRoleBoot",
        ["System"] = "RestoreRoleSystem",
        ["Active"] = "PartitionFlagActive",
        ["Hidden"] = "PartitionFlagHidden",
        ["Pagefile"] = "PartitionFlagPagefile"
    };

    private static readonly Dictionary<string, string> BitLockerKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Off"] = "BitLockerStateOff",
        ["On"] = "BitLockerStateOn",
        ["Unknown"] = "BitLockerStateUnknown",
        ["Encrypting"] = "BitLockerStateEncrypting",
        ["Decrypting"] = "BitLockerStateDecrypting",
        ["Encryption Paused"] = "BitLockerStateEncryptionPaused",
        ["Decryption Paused"] = "BitLockerStateDecryptionPaused",
        ["Hardware"] = "BitLockerDetailHardware",
        ["Unlocked"] = "BitLockerDetailUnlocked",
        ["Locked"] = "BitLockerDetailLocked"
    };

    private const string BitLockerPrefix = "BitLocker: ";

    public static string Type(string? type) => Translate(TypeKeys, type);

    public static string Flag(string? flag) => Translate(FlagKeys, flag);

    /// <summary>
    /// The window text for <see cref="BitLockerPreflight.MapStatus"/>'s "BitLocker: On (XTS-AES-128, Unlocked)"
    /// shape. Anything else comes back unchanged.
    /// </summary>
    public static string BitLocker(string? status)
    {
        if (string.IsNullOrEmpty(status) || !status.StartsWith(BitLockerPrefix, StringComparison.Ordinal))
            return status ?? "";

        var rest = status[BitLockerPrefix.Length..];
        var open = rest.IndexOf(" (", StringComparison.Ordinal);
        if (open < 0)
            return CoreStrings.Format("BitLockerStatusShort", Translate(BitLockerKeys, rest));
        if (!rest.EndsWith(')'))
            return status;

        var state = Translate(BitLockerKeys, rest[..open]);
        var details = rest[(open + 2)..^1]
            .Split(", ", StringSplitOptions.RemoveEmptyEntries)
            .Select(detail => Translate(BitLockerKeys, detail));
        return CoreStrings.Format("BitLockerStatusWithDetails", state, string.Join(", ", details));
    }

    private static string Translate(Dictionary<string, string> keys, string? word) =>
        word is not null && keys.TryGetValue(word, out var key) ? CoreStrings.Get(key) : word ?? "";
}
