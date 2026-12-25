namespace PartitionPilot;

/// <summary>
/// Where PartitionPilot keeps its files. With a <c>portable.txt</c> next to the exe, everything lives beside
/// the exe, as portable mode promises. Otherwise it lives under <c>ProgramData\PartitionPilot</c>, which the
/// normal and the elevated session share.
/// <para>
/// Every data path comes from here. Each feature used to build its own ProgramData path, and the ones that
/// forgot the marker kept writing into ProgramData from a portable copy, the test host included, so test
/// runs left journals and SMART history on the real machine.
/// </para>
/// <para>
/// The optional <c>exeDirectory</c> parameters exist for tests: callers pass nothing and get the running
/// exe's folder. A parameter rather than a settable property, because several callers cache their folder on
/// first use and a process-wide override would leak a test's folder into them.
/// </para>
/// </summary>
public static class AppDataPaths
{
    public const string PortableMarker = "portable.txt";

    /// <summary><c>ProgramData\PartitionPilot</c>, whatever mode the app runs in.</summary>
    public static string MachineRoot =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "PartitionPilot");

    public static bool IsPortable(string? exeDirectory = null) =>
        File.Exists(Path.Combine(exeDirectory ?? AppContext.BaseDirectory, PortableMarker));

    /// <summary>The folder all data lives under: the exe's folder in portable mode, else <see cref="MachineRoot"/>.</summary>
    public static string Root(string? exeDirectory = null)
    {
        var exe = exeDirectory ?? AppContext.BaseDirectory;
        return IsPortable(exe) ? exe : MachineRoot;
    }

    /// <summary>A file or folder path under <see cref="Root"/>. Nothing is created.</summary>
    public static string PathFor(string name, string? exeDirectory = null) => Path.Combine(Root(exeDirectory), name);

    /// <summary>
    /// A folder under <see cref="Root"/>, created if needed. When it can't be created (a read-only portable
    /// folder, or ProgramData locked down), the same folder under <c>%TEMP%\PartitionPilot</c> is used, so
    /// the feature keeps working and says where its files went.
    /// </summary>
    public static string Folder(string name, string? exeDirectory = null)
    {
        var folder = PathFor(name, exeDirectory);
        try
        {
            Directory.CreateDirectory(folder);
            return folder;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            var fallback = Path.Combine(Path.GetTempPath(), "PartitionPilot", name);
            Directory.CreateDirectory(fallback);
            return fallback;
        }
    }
}
