namespace PartitionPilot.Tests;

// Restoring an encrypted image decrypts it to %TEMP%\PartitionPilot first. That copy is the image without
// its encryption, so every way out of the restore has to delete it. These run with the simulation guard
// off (the guard refuses before anything is decrypted), so they share its collection to keep a guard test
// from switching it on halfway. The target is disk 250, which doesn't exist, and the process runner throws,
// so a restore that got further than it should still can't reach a disk.
[Collection(SimulationGuardCollection.Name)]
public sealed class EncryptedImageRestoreTests : IDisposable
{
    private const string Password = "correct horse";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"pp_restore_{Guid.NewGuid():N}");
    private readonly string _name = $"pp37_{Guid.NewGuid():N}";

    public EncryptedImageRestoreTests()
    {
        Directory.CreateDirectory(_dir);
        SimulationGuard.IsActive = false;
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best-effort */ }
        try { File.Delete(DecryptedCopyPath); } catch { /* best-effort */ }
    }

    // Where RestoreImageAsync puts the plaintext for "<name>.vhdx.ppenc".
    private string DecryptedCopyPath => Path.Combine(Path.GetTempPath(), "PartitionPilot", _name + ".vhdx");

    [Fact]
    public void DecliningTheHashPrompt_DeletesTheDecryptedCopy()
    {
        var dialog = new ScriptedDialog(decline: LocExtension.Get("DecryptedImageVerificationTitle"));

        DispatcherThread.Run(async log =>
        {
            var image = await EncryptedImageAsync(log);
            // A manifest that matches the encrypted file but names a different plaintext hash, so the
            // decrypted copy fails its check and the user is asked whether to go on.
            await DiskImageManifestService.RebindManifestToEncryptedImageAsync(
                new DiskImageManifest { ImageSha256 = new string('0', 64) }, image);
            await RestoreAsync(image, dialog, log);
        });

        Assert.Contains(LocExtension.Get("DecryptedImageVerificationTitle"), dialog.Asked);
        Assert.False(File.Exists(DecryptedCopyPath));
    }

    [Fact]
    public void ADecryptThatFailsAfterWritingPlaintext_DeletesWhatItWrote()
    {
        var dialog = new ScriptedDialog();

        DispatcherThread.Run(async log =>
        {
            var image = await EncryptedImageAsync(log);
            // Trailing bytes are only noticed after every chunk has been decrypted and written out.
            await using (var stream = new FileStream(image, FileMode.Append))
                stream.WriteByte(0x42);
            await RestoreAsync(image, dialog, log);
        });

        Assert.Contains(LocExtension.Get("DecryptErrorTitle"), dialog.ErrorTitles);
        Assert.False(File.Exists(DecryptedCopyPath));
    }

    [Fact]
    public void AChangedTarget_DeletesTheDecryptedCopy()
    {
        var dialog = new ScriptedDialog();
        var decrypted = false;

        DispatcherThread.Run(async log =>
        {
            var image = await EncryptedImageAsync(log);
            await RestoreAsync(image, dialog, log);
            decrypted = log.Entries.Any(e => e.Message.StartsWith("Image decrypted", StringComparison.Ordinal));
        });

        Assert.Equal(new[] { LocExtension.Get("RestoreTargetChangedTitle") }, dialog.ErrorTitles);
        Assert.True(decrypted);
        Assert.False(File.Exists(DecryptedCopyPath));
    }

    private async Task<string> EncryptedImageAsync(ActivityLog log)
    {
        var plain = Path.Combine(_dir, _name + ".vhdx");
        await File.WriteAllBytesAsync(plain, System.Security.Cryptography.RandomNumberGenerator.GetBytes(100));
        var image = plain + ".ppenc";
        // Small chunks so the image spans several of them, like a real one.
        await ImageEncryptionService.EncryptFileAsync(plain, image, Password, log, null, CancellationToken.None, chunkSize: 16);
        return image;
    }

    private static async Task RestoreAsync(string image, ScriptedDialog dialog, ActivityLog log)
    {
        var viewModel = new DiskCloningViewModel(new RefusingRunner(), new SimulatedDiskService(), log, dialog)
        {
            SelectedTargetDisk = new DiskInfo
            {
                Number = 250,
                FriendlyName = "Disk that went away",
                Size = 64L * 1024 * 1024 * 1024,
                UniqueId = "PP37-GONE",
                SerialNumber = "PP37GONE"
            },
            RestoreImagePath = image,
            PromptForPassword = (_, _) => Password
        };

        await viewModel.RestoreImageAsync();
    }

    /// <summary>Says yes to everything except the prompt with the given title, and records what it was shown.</summary>
    private sealed class ScriptedDialog(string? decline = null) : IDialogService
    {
        public List<string> Asked { get; } = new();
        public List<string> ErrorTitles { get; } = new();
        public void ShowInfo(string message, string title) { }
        public void ShowWarning(string message, string title) { }
        public void ShowError(string message, string title) => ErrorTitles.Add(title);
        public bool Confirm(string message, string title) => Answer(title);
        public bool ConfirmWarning(string message, string title) => Answer(title);
        public bool ConfirmDanger(string message, string title) => Answer(title);

        private bool Answer(string title)
        {
            Asked.Add(title);
            return title != decline;
        }
    }

    private sealed class RefusingRunner : IProcessRunner
    {
        private static Task<string> Refuse() =>
            throw new InvalidOperationException("No process may start in this test.");

        public Task<string> RunDiskpartAsync(string script, IActivityLog? log = null, CancellationToken ct = default) => Refuse();
        public Task<string> RunPowerShellAsync(string command, IActivityLog? log = null, CancellationToken ct = default) => Refuse();
        public Task<string> RunExeAsync(string fileName, string arguments, IActivityLog? log = null,
            bool ignoreStderrOnSuccess = false, CancellationToken ct = default) => Refuse();
    }
}
