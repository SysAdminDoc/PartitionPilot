namespace PartitionPilot;

public class VolumeInfo
{
    public char? DriveLetter { get; set; }
    public string FileSystemLabel { get; set; } = "";
    public string FileSystemType { get; set; } = "";
    public long Size { get; set; }
    public long SizeRemaining { get; set; }
    public string DriveType { get; set; } = "";
    public string EncryptionStatus { get; set; } = "";

    public string LetterDisplay => DriveLetter.HasValue ? $"{DriveLetter}:" : CoreStrings.Get("VolumeNoLetter");

    public string DisplayText
    {
        get
        {
            var label = string.IsNullOrWhiteSpace(FileSystemLabel) ? CoreStrings.Get("VolumeLocalLabel") : FileSystemLabel;
            var size = Size > 0 ? SizeUtil.Format(Size) : CoreStrings.Get("VolumeUnknownSize");
            var free = SizeRemaining > 0
                ? CoreStrings.Format("VolumeFree", SizeUtil.Format(SizeRemaining))
                : CoreStrings.Get("VolumeFreeUnknown");
            var encryption = string.IsNullOrWhiteSpace(EncryptionStatus) ? "" : $", {EncryptionStatus}";
            return CoreStrings.Format("VolumeDisplay", LetterDisplay, label, free, size, FileSystemType, encryption);
        }
    }

    /// <summary>The volume pickers show this through the localized converter, which reads it again after a language switch.</summary>
    public override string ToString() => DisplayText;
}
