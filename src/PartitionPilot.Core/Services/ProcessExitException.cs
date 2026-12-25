namespace PartitionPilot;

/// <summary>
/// A program the app started ended with an exit code that means failure. It stays an
/// <see cref="InvalidOperationException"/> with the same message as before, and adds the code so a caller
/// can put a tool's documented return codes into words.
/// </summary>
public sealed class ProcessExitException(string fileName, int exitCode, string detail)
    : InvalidOperationException($"{fileName} exited with code {exitCode}: {detail}")
{
    public string FileName { get; } = fileName;
    public int ExitCode { get; } = exitCode;
    public string Detail { get; } = detail;
}
