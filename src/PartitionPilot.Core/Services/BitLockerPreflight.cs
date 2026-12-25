namespace PartitionPilot;

public static class BitLockerPreflight
{
    public static string MapStatus(int protectionStatus, int? lockStatus,
        int? conversionStatus = null, int? encryptionMethod = null)
    {
        var status = protectionStatus switch
        {
            0 => "BitLocker: Off",
            1 => "BitLocker: On",
            2 => "BitLocker: Unknown",
            _ => "BitLocker: Unknown"
        };

        if (status == "BitLocker: Off" && conversionStatus is not (2 or 3 or 4 or 5))
            return status;

        if (conversionStatus is 2 or 3 or 4 or 5)
        {
            status = conversionStatus switch
            {
                2 => "BitLocker: Encrypting",
                3 => "BitLocker: Decrypting",
                4 => "BitLocker: Encryption Paused",
                5 => "BitLocker: Decryption Paused",
                _ => status
            };
        }

        var details = new List<string>();

        var methodText = MapEncryptionMethod(encryptionMethod);
        if (methodText is not null)
            details.Add(methodText);

        if (lockStatus is not null)
        {
            var lockText = lockStatus switch
            {
                0 => "Unlocked",
                1 => "Locked",
                _ => (string?)null
            };
            if (lockText is not null)
                details.Add(lockText);
        }

        return details.Count > 0 ? $"{status} ({string.Join(", ", details)})" : status;
    }

    public static string? MapEncryptionMethod(int? method) => method switch
    {
        3 => "AES-128",
        4 => "AES-256",
        5 => "Hardware",
        6 => "XTS-AES-128",
        7 => "XTS-AES-256",
        _ => null
    };

    public static bool IsProtected(string? encryptionStatus)
    {
        if (string.IsNullOrWhiteSpace(encryptionStatus))
            return false;

        return encryptionStatus.Contains("BitLocker: On", StringComparison.OrdinalIgnoreCase) ||
               encryptionStatus.Contains("BitLocker: Unknown", StringComparison.OrdinalIgnoreCase) ||
               encryptionStatus.Contains("BitLocker: Encrypting", StringComparison.OrdinalIgnoreCase) ||
               encryptionStatus.Contains("BitLocker: Decrypting", StringComparison.OrdinalIgnoreCase) ||
               encryptionStatus.Contains("BitLocker: Encryption Paused", StringComparison.OrdinalIgnoreCase) ||
               encryptionStatus.Contains("BitLocker: Decryption Paused", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsLocked(string? encryptionStatus)
    {
        return !string.IsNullOrWhiteSpace(encryptionStatus) &&
               encryptionStatus.Contains("Locked", StringComparison.OrdinalIgnoreCase) &&
               !encryptionStatus.Contains("Unlocked", StringComparison.OrdinalIgnoreCase);
    }

    public static bool RequiresSuspensionForMutation(string? encryptionStatus) => IsProtected(encryptionStatus);

    public static bool RequiresUnlockForRead(string? encryptionStatus)
    {
        return IsLocked(encryptionStatus) ||
               (!string.IsNullOrWhiteSpace(encryptionStatus) &&
                encryptionStatus.Contains("Unknown", StringComparison.OrdinalIgnoreCase));
    }

    public static string Describe(string? encryptionStatus)
    {
        return string.IsNullOrWhiteSpace(encryptionStatus)
            ? CoreStrings.Get("BitLockerNotReported")
            : encryptionStatus;
    }

    public static string BuildMutationBlockedMessage(string operation, string target, string? encryptionStatus)
    {
        return CoreStrings.Format("BitLockerMutationBlockedBody",
            operation, target, Describe(encryptionStatus));
    }

    /// <summary>
    /// The refusal for an action that changes what BitLocker measures at startup (the boot files or the
    /// partition table) while protection is on. Each target reads like "C: BitLocker: On (Unlocked)".
    /// </summary>
    public static string BuildBootChangeBlockedMessage(string operation, IEnumerable<string> protectedTargets)
    {
        var targets = string.Join("\n", protectedTargets
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .Select(t => CoreStrings.Format("BitLockerTargetLine", t)));

        return CoreStrings.Format("BitLockerBootChangeBlockedBody", operation, targets);
    }

    public static string BuildUnlockRequiredMessage(string operation, string target, string? encryptionStatus)
    {
        return CoreStrings.Format("BitLockerUnlockRequiredBody",
            operation, target, Describe(encryptionStatus));
    }

    public static string BuildDestructiveConfirmation(string operation, IEnumerable<string> protectedTargets)
    {
        var targets = protectedTargets.Where(t => !string.IsNullOrWhiteSpace(t)).ToList();
        var targetText = targets.Count == 0
            ? CoreStrings.Get("BitLockerDestructiveFallbackTarget")
            : string.Join("\n", targets.Select(t => CoreStrings.Format("BitLockerTargetLine", t)));

        return CoreStrings.Format("BitLockerDestructiveBody", operation, targetText);
    }

    public static string DescribePartitionTarget(PartitionInfo partition)
    {
        var label = partition.DriveLetter.HasValue
            ? $"{partition.DriveLetter}:"
            : CoreStrings.Format("BitLockerPartitionLabel", partition.PartitionNumber);

        return $"{label} {Describe(partition.EncryptionStatus)}";
    }
}
