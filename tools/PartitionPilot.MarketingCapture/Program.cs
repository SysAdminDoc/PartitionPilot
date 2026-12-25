using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PartitionPilot;
using PartitionPilot.Dialogs;

namespace PartitionPilot.MarketingCapture;

internal static class Program
{
    private const uint DesktopCreateWindow = 0x0002;
    private const uint DesktopReadObjects = 0x0001;
    private const uint DesktopWriteObjects = 0x0080;
    private const uint CreateUnicodeEnvironment = 0x00000400;
    private const uint WaitTimeout = 0x00000102;
    private const int UoiName = 2;

    private static int s_windowWidth = 1454;

    private static readonly (int Tab, string FileName)[] Views =
    [
        (0, "01-partition-workspace.png"),
        (2, "02-disk-health.png"),
        (3, "03-maintenance-tools.png"),
        (6, "04-imaging-and-cloning.png")
    ];

    [STAThread]
    private static int Main(string[] args)
    {
        SetBestDpiAwareness();
        var output = Path.GetFullPath(GetOption(args, "--output") ??
            Path.Combine(Environment.CurrentDirectory, "assets", "screenshots"));
        var language = GetOption(args, "--language") ?? string.Empty;
        if (LanguageService.Resolve(language) is null)
        {
            var known = string.Join(", ", LanguageService.Available.Select(l => l.Code.Length == 0 ? "en" : l.Code));
            Console.Error.WriteLine($"Unknown language '{language}'. Use one of: {known}.");
            return 3;
        }

        // Review mode is for translators and layout checks: every tab and every dialog in the chosen
        // language, written beside the four marketing views instead of replacing them.
        var review = args.Contains("--review", StringComparer.OrdinalIgnoreCase);

        // dark (the marketing default), light, or contrast: the contrast theme drawn in this PC's
        // current system colours, which shows its layout without switching Windows to a contrast theme.
        var theme = (GetOption(args, "--theme") ?? "dark").ToLowerInvariant();
        if (theme is not ("dark" or "light" or "contrast"))
        {
            Console.Error.WriteLine($"Unknown theme '{theme}'. Use dark, light or contrast.");
            return 3;
        }

        // Window width for layout checks; the marketing captures keep the default.
        var widthOption = GetOption(args, "--width");
        if (widthOption is not null)
        {
            if (!int.TryParse(widthOption, NumberStyles.None, CultureInfo.InvariantCulture, out var width) ||
                width is < 1000 or > 3840)
            {
                Console.Error.WriteLine($"Unknown width '{widthOption}'. Use a number of pixels from 1000 to 3840.");
                return 3;
            }
            s_windowWidth = width;
        }

        return args.Contains("--worker", StringComparer.OrdinalIgnoreCase)
            ? RunWorker(output, language, review, theme)
            : RunOnPrivateDesktop(output, language, review, theme);
    }

    private static int RunOnPrivateDesktop(string output, string language, bool review, string theme)
    {
        Directory.CreateDirectory(output);
        var desktopName = $"PartitionPilotCapture_{Environment.ProcessId}_{DateTime.UtcNow.Ticks}";
        var desktop = CreateDesktop(
            desktopName,
            IntPtr.Zero,
            IntPtr.Zero,
            0,
            DesktopCreateWindow | DesktopReadObjects | DesktopWriteObjects,
            IntPtr.Zero);
        if (desktop == IntPtr.Zero)
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not create a private capture desktop.");

        try
        {
            var worker = Environment.ProcessPath ??
                throw new InvalidOperationException("Could not resolve the capture executable.");
            var commandLine = new StringBuilder($"\"{worker}\" --worker --output \"{output}\"");
            if (language.Length > 0)
                commandLine.Append($" --language \"{language}\"");
            if (review)
                commandLine.Append(" --review");
            commandLine.Append($" --theme {theme}");
            commandLine.Append(CultureInfo.InvariantCulture, $" --width {s_windowWidth}");
            var startup = new StartupInfo
            {
                Size = Marshal.SizeOf<StartupInfo>(),
                Desktop = $"winsta0\\{desktopName}"
            };
            if (!CreateProcess(
                    worker,
                    commandLine,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    false,
                    CreateUnicodeEnvironment,
                    IntPtr.Zero,
                    AppContext.BaseDirectory,
                    ref startup,
                    out var process))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not start the capture worker.");
            }

            try
            {
                var wait = WaitForSingleObject(process.Process, 180_000);
                if (wait == WaitTimeout)
                {
                    TerminateProcess(process.Process, 124);
                    Console.Error.WriteLine("Capture timed out after 180 seconds.");
                    return 124;
                }
                if (!GetExitCodeProcess(process.Process, out var exitCode))
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not read capture status.");
                return unchecked((int)exitCode);
            }
            finally
            {
                CloseHandle(process.Thread);
                CloseHandle(process.Process);
            }
        }
        finally
        {
            CloseDesktop(desktop);
        }
    }

    private static int RunWorker(string output, string language, bool review, string theme)
    {
        if (string.Equals(GetCurrentDesktopName(), "Default", StringComparison.OrdinalIgnoreCase))
        {
            Console.Error.WriteLine("Capture worker refused to run on the interactive desktop.");
            return 3;
        }

        Directory.CreateDirectory(output);
        File.WriteAllText(Path.Combine(AppContext.BaseDirectory, "portable.txt"), "capture\n");
        File.WriteAllText(Path.Combine(AppContext.BaseDirectory, "settings.txt"), theme == "light" ? "light\n" : "dark\n");
        File.WriteAllText(
            Path.Combine(AppContext.BaseDirectory, "shell.json"),
            $$"""
            {
              "WindowLeft": 0,
              "WindowTop": 0,
              "WindowWidth": 1454,
              "WindowHeight": 900,
              "WindowMaximized": false,
              "SelectedTabIndex": 0,
              "ActivityLogHeight": 184,
              "ActivityLogCollapsed": true,
              "Language": {{JsonSerializer.Serialize(language)}}
            }
            """);

        typeof(App)
            .GetProperty(nameof(App.IsSimulationMode), BindingFlags.Public | BindingFlags.Static)!
            .GetSetMethod(nonPublic: true)!
            .Invoke(null, [true]);

        RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri("pack://application:,,,/PartitionPilot;component/Themes/DarkTheme.xaml")
        });
        app.Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri("pack://application:,,,/PartitionPilot;component/Themes/AppStyles.xaml")
        });
        if (theme == "contrast")
        {
            typeof(ThemeService)
                .GetProperty(nameof(ThemeService.ForceHighContrast), BindingFlags.Public | BindingFlags.Static)!
                .GetSetMethod(nonPublic: true)!
                .Invoke(null, [true]);
        }
        ThemeService.LoadAndApply();
        LanguageService.LoadAndApply(language);

        var exitCode = 0;
        var window = new MainWindow
        {
            Width = s_windowWidth,
            Height = 900,
            Left = 0,
            Top = 0,
            WindowStartupLocation = WindowStartupLocation.Manual,
            ShowInTaskbar = false
        };
        window.ContentRendered += async (_, _) =>
        {
            try
            {
                await CaptureViewsAsync(window, output, review);
            }
            catch (Exception ex)
            {
                exitCode = 1;
                await File.WriteAllTextAsync(Path.Combine(output, "capture-error.txt"), ex.ToString());
            }
            finally
            {
                window.Close();
                app.Shutdown(exitCode);
            }
        };
        app.Run(window);
        return exitCode;
    }

    private static async Task CaptureViewsAsync(MainWindow window, string output, bool review)
    {
        if (window.DataContext is not MainViewModel viewModel)
            throw new InvalidOperationException("The production window did not expose its view model.");

        await WaitUntilAsync(
            () => !viewModel.Partitions.IsBusy && viewModel.Partitions.Disks.Count > 0,
            TimeSpan.FromSeconds(30));

        var results = new List<object>();
        var captureTarget = window.Content as FrameworkElement ?? window;
        foreach (var (tab, fileName) in Views)
        {
            viewModel.SelectedTabIndex = tab;
            await Task.Delay(tab == 2 ? 2200 : 1400);
            var destination = Path.Combine(output, fileName);
            var (width, height, bytes) = Capture(captureTarget, destination);
            results.Add(new { tab, file = fileName, width, height, bytes });
        }

        if (review)
            await CaptureReviewAsync(window, viewModel, captureTarget, output, results);

        var report = JsonSerializer.Serialize(
            new
            {
                version = MainViewModel.GetVersionText(),
                language = LanguageService.Current.Code.Length == 0 ? "en" : LanguageService.Current.Code,
                isolatedDesktop = true,
                simulatedData = true,
                screenshots = results
            },
            new JsonSerializerOptions { WriteIndented = true });
        await File.WriteAllTextAsync(
            Path.Combine(output, "capture-report.json"),
            report.Replace("\r\n", "\n", StringComparison.Ordinal) + "\n");
        File.Delete(Path.Combine(output, "capture-error.txt"));
    }

    private static async Task CaptureReviewAsync(
        MainWindow window,
        MainViewModel viewModel,
        FrameworkElement captureTarget,
        string output,
        List<object> results)
    {
        for (var tab = 0; tab < 8; tab++)
        {
            viewModel.SelectedTabIndex = tab;
            await Task.Delay(tab == 2 ? 2200 : 1400);
            var fileName = $"review-tab-{tab + 1}.png";
            // Sparse tabs compress far below the marketing views, so the blank-image floor is lower here.
            var (width, height, bytes) = Capture(
                captureTarget, Path.Combine(output, fileName), minimumBytes: 20_000);
            results.Add(new { tab, file = fileName, width, height, bytes });

            // Long tabs keep part of their text below the fold, where a reviewer would never see it.
            var scrollers = Descendants<System.Windows.Controls.ScrollViewer>(captureTarget)
                .Where(scroller => scroller.ScrollableHeight > 0)
                .ToList();
            if (scrollers.Count == 0)
                continue;

            foreach (var scroller in scrollers)
                scroller.ScrollToEnd();
            await Task.Delay(500);
            var endName = $"review-tab-{tab + 1}-end.png";
            var end = Capture(captureTarget, Path.Combine(output, endName), minimumBytes: 20_000);
            results.Add(new { tab, file = endName, width = end.Width, height = end.Height, bytes = end.Bytes });
            foreach (var scroller in scrollers)
                scroller.ScrollToHome();
        }

        const long gigabyte = 1L << 30;
        char[] letters = ['E', 'F', 'G'];
        (string Name, Func<Window> Create)[] dialogs =
        [
            ("create", () => new CreatePartitionDialog(120, letters)),
            ("format", () => new FormatPartitionDialog('E', "NTFS", 64 * gigabyte)),
            ("resize", () => new ResizePartitionDialog('E', 64 * gigabyte, 20 * gigabyte, 96 * gigabyte)),
            ("split", () => new SplitPartitionDialog('E', 64 * gigabyte, 20 * gigabyte, 40, letters)),
            ("change-letter", () => new ChangeLetterDialog('E', letters)),
            ("merge", () => new MergePartitionDialog(viewModel.Partitions.Partitions)),
            ("filesystem-support", () => new FilesystemSupportDialog()),
            ("password", () => new PasswordPromptDialog(
                LocExtension.Get("DecryptPasswordPrompt"), LocExtension.Get("Password"))),
            ("lost-partitions", () => CreateLostPartitionsReview(gigabyte))
        ];
        foreach (var (name, create) in dialogs)
        {
            var dialog = create();
            dialog.Owner = window;
            dialog.ShowInTaskbar = false;
            dialog.WindowStartupLocation = WindowStartupLocation.Manual;
            dialog.Left = 40;
            dialog.Top = 40;
            dialog.Show();
            try
            {
                await Task.Delay(600);
                var fileName = $"review-dialog-{name}.png";
                // The window's own root visual, not its content: content carries a margin that would
                // shift the render, and only the root shows what the window bounds actually clip.
                var root = VisualTreeHelper.GetChildrenCount(dialog) > 0
                    ? VisualTreeHelper.GetChild(dialog, 0) as FrameworkElement
                    : null;
                var (width, height, bytes) = Capture(
                    root ?? dialog,
                    Path.Combine(output, fileName),
                    minimumWidth: 200,
                    minimumHeight: 100,
                    minimumBytes: 2_000);
                results.Add(new { dialog = name, file = fileName, width, height, bytes });
            }
            finally
            {
                dialog.Close();
            }
        }

        // The Apply all and Clear all buttons only exist while something is queued. This entry is
        // display only: it is never applied, and it is dropped again right after the shot.
        viewModel.SelectedTabIndex = 0;
        viewModel.Partitions.Queue.Enqueue(new PendingOperation
        {
            Type = PendingOperationType.Format,
            Description = LocExtension.Format("QueueDescFormat", 'E', "NTFS"),
            DiskTarget = LocExtension.Format("VolumeTargetFallback", 'E'),
            RiskLevel = "Destructive"
        });
        try
        {
            await Task.Delay(1400);
            // The queue sits at the bottom of the action rail, below the fold at this window size.
            foreach (var scroller in Descendants<System.Windows.Controls.ScrollViewer>(captureTarget))
            {
                if (scroller.ScrollableHeight > 0)
                    scroller.ScrollToEnd();
            }
            await Task.Delay(500);
            var (width, height, bytes) = Capture(
                captureTarget, Path.Combine(output, "review-queue.png"), minimumBytes: 20_000);
            results.Add(new { tab = 0, file = "review-queue.png", width, height, bytes });
        }
        finally
        {
            viewModel.Partitions.Queue.Clear();
        }

        await CaptureFilledViewsAsync(viewModel, captureTarget, output, results);
    }

    /// <summary>
    /// The simulated disks are healthy and have no snapshots, so the SMART advice, trend, comparison and restore
    /// plan panels would stay empty in review. These shots fill them with display-only data first: nothing is
    /// saved, and the panels go back to the simulated state afterwards.
    /// </summary>
    private static async Task CaptureFilledViewsAsync(
        MainViewModel viewModel, FrameworkElement captureTarget, string output, List<object> results)
    {
        async Task Shot(int tab, string fileName)
        {
            await Task.Delay(1400);
            var (width, height, bytes) = Capture(captureTarget, Path.Combine(output, fileName), minimumBytes: 20_000);
            results.Add(new { tab, file = fileName, width, height, bytes });
            var scrollers = Descendants<System.Windows.Controls.ScrollViewer>(captureTarget)
                .Where(scroller => scroller.ScrollableHeight > 0)
                .ToList();
            if (scrollers.Count == 0)
                return;
            foreach (var scroller in scrollers)
                scroller.ScrollToEnd();
            await Task.Delay(500);
            var endName = Path.GetFileNameWithoutExtension(fileName) + "-end.png";
            var end = Capture(captureTarget, Path.Combine(output, endName), minimumBytes: 20_000);
            results.Add(new { tab, file = endName, width = end.Width, height = end.Height, bytes = end.Bytes });
            foreach (var scroller in scrollers)
                scroller.ScrollToHome();
        }

        // Disk Health: a worn SSD with SMART warnings, its attribute table and three rising trends.
        viewModel.SelectedTabIndex = 2;
        await Task.Delay(2200);
        var health = viewModel.DiskHealth;
        var simulatedSmart = health.Smart;
        health.Smart = new SmartData
        {
            Temperature = 58, Wear = 91, PowerOnHours = 26280, NvmeMediaErrors = 2, NvmeCriticalWarning = 0x01,
            AllAttributes =
            [
                new SmartAttribute { Id = 5, RawValue = 12 },
                new SmartAttribute { Id = 9, RawValue = 26280 },
                new SmartAttribute { Id = 194, RawValue = 58 },
                new SmartAttribute { Id = 199, RawValue = 3 },
                new SmartAttribute { Id = 250, RawValue = 1 }
            ]
        };
        var trends = SmartHistoryService.AnalyzeTrends(
        [
            new SmartReading { ReallocatedSectors = 4, Wear = 84, Temperature = 57 },
            new SmartReading { ReallocatedSectors = 12, Wear = 91, Temperature = 61 }
        ]);
        foreach (var trend in trends)
            health.Trends.Add(trend);
        try
        {
            await Shot(2, "review-health-filled.png");
        }
        finally
        {
            health.Trends.Clear();
            health.Smart = simulatedSmart;
        }

        // Snapshots: an in-memory snapshot of simulated disk 1 that no longer matches it, compared and then
        // turned into a restore plan preview. Neither command writes to a disk in a simulated session.
        viewModel.SelectedTabIndex = 1;
        await Task.Delay(1400);
        var snapshots = viewModel.Snapshots;
        var disk = (await new SimulatedDiskService().GetDisksAsync()).Single(d => d.Number == 1);
        var snapshot = new PartitionSnapshot
        {
            FilePath = Path.Combine(PartitionTableBackup.BackupDirectory, "review-disk1.json"),
            Timestamp = "2026-09-04T12:00:00+00:00",
            DiskNumber = disk.Number,
            DiskName = disk.FriendlyName,
            DiskSize = disk.Size,
            PartitionStyle = disk.PartitionStyle,
            DiskIdentity = disk.ToIdentitySnapshot(),
            Partitions =
            [
                new PartitionSnapshotPartition { PartitionNumber = 1, Label = "SYSTEM", FileSystem = "FAT32", Size = 100L << 20, Offset = 1L << 20, Type = "System", IsSystem = true },
                new PartitionSnapshotPartition { PartitionNumber = 2, Label = "Data", FileSystem = "NTFS", DriveLetter = "E", Size = 40L << 30, Offset = 101L << 20, Type = "Basic" }
            ]
        };
        snapshots.Snapshots.Add(snapshot);
        snapshots.SelectedSnapshot = snapshot;
        try
        {
            snapshots.CompareCommand.Execute(null);
            await WaitUntilAsync(() => snapshots.DiffText.Contains(Environment.NewLine), TimeSpan.FromSeconds(15));
            await Shot(1, "review-snapshot-compare.png");

            var comparison = snapshots.DiffText;
            snapshots.PreviewRestoreCommand.Execute(null);
            await WaitUntilAsync(() => snapshots.DiffText != comparison && !snapshots.IsBusy, TimeSpan.FromSeconds(15));
            await Shot(1, "review-snapshot-plan.png");
        }
        finally
        {
            snapshots.Snapshots.Remove(snapshot);
            snapshots.SelectedSnapshot = null;
        }
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            if (child is T match)
                yield return match;
            foreach (var nested in Descendants<T>(child))
                yield return nested;
        }
    }

    /// <summary>The lost-partition dialog after a quick scan, with sample finds and the first one's root folder.</summary>
    private static LostPartitionsDialog CreateLostPartitionsReview(long gigabyte)
    {
        const long megabyte = 1L << 20;
        var disk = new DiskInfo { Number = 1, PartitionStyle = "GPT", Size = 1000 * gigabyte, Model = "Samsung SSD 870 EVO 1TB" };
        List<PartitionInfo> existing =
        [
            new() { DiskNumber = 1, PartitionNumber = 1, Offset = 800 * gigabyte, Size = 100 * gigabyte, FileSystem = "NTFS" }
        ];
        RootFolderListing listing = new(
        [
            new RootFolderEntry("Documents", true, 0),
            new RootFolderEntry("Family Photos", true, 0),
            new RootFolderEntry("Taxes", true, 0),
            new RootFolderEntry("budget-2026.xlsx", false, 48_200),
            new RootFolderEntry("wedding.mp4", false, 2_400 * megabyte)
        ], false);
        var dialog = new LostPartitionsDialog(disk, existing, new ActivityLog(), _ => listing);
        dialog.ShowScanResult(new RecoveryScanResult
        {
            DiskNumber = 1,
            DiskSize = disk.Size,
            IsComplete = true,
            Candidates =
            [
                new CandidatePartition { Offset = megabyte, EstimatedSize = 500 * gigabyte, FileSystem = "NTFS", Confidence = 95 },
                new CandidatePartition { Offset = 500 * gigabyte + megabyte, EstimatedSize = 64 * gigabyte, FileSystem = "exFAT", Confidence = 90 },
                new CandidatePartition { Offset = 800 * gigabyte, EstimatedSize = 100 * gigabyte, FileSystem = "NTFS", Confidence = 95 }
            ]
        }, deep: false);
        return dialog;
    }

    private static (int Width, int Height, long Bytes) Capture(
        FrameworkElement visual,
        string destination,
        int minimumWidth = 1200,
        int minimumHeight = 760,
        long minimumBytes = 80_000)
    {
        visual.UpdateLayout();
        var width = Math.Max(1, (int)Math.Ceiling(visual.ActualWidth));
        var height = Math.Max(1, (int)Math.Ceiling(visual.ActualHeight));
        if (width < minimumWidth || height < minimumHeight)
            throw new InvalidOperationException($"Unexpected capture size {width}x{height}.");

        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        // The window paints its background itself, outside its content, so rendering the content alone
        // leaves those pixels transparent, and on a light page the pale navigation labels vanish into white.
        var backdrop = new DrawingVisual();
        using (var context = backdrop.RenderOpen())
            context.DrawRectangle(BackdropBrush(visual), null, new Rect(0, 0, width, height));
        bitmap.Render(backdrop);
        bitmap.Render(visual);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using (var stream = File.Create(destination))
            encoder.Save(stream);
        var bytes = new FileInfo(destination).Length;
        if (bytes < minimumBytes)
            throw new InvalidOperationException($"{Path.GetFileName(destination)} appears blank or incomplete.");
        return (width, height, bytes);
    }

    private static Brush BackdropBrush(FrameworkElement visual)
    {
        var brush = (visual as Window ?? Window.GetWindow(visual))?.Background;
        if (brush is not SolidColorBrush { Color.A: 255 })
            brush = visual.TryFindResource("WindowBgBrush") as Brush;
        return brush is SolidColorBrush { Color.A: 255 } ? brush : Brushes.Black;
    }

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var started = DateTime.UtcNow;
        while (!condition())
        {
            if (DateTime.UtcNow - started > timeout)
                throw new TimeoutException("The simulated product state did not finish loading.");
            await Task.Delay(100);
        }
    }

    private static string GetCurrentDesktopName()
    {
        var desktop = GetThreadDesktop(GetCurrentThreadId());
        var required = 0;
        GetUserObjectInformation(desktop, UoiName, IntPtr.Zero, 0, ref required);
        var buffer = Marshal.AllocHGlobal(required);
        try
        {
            if (!GetUserObjectInformation(desktop, UoiName, buffer, required, ref required))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not read the desktop name.");
            return Marshal.PtrToStringUni(buffer) ?? string.Empty;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static string? GetOption(string[] args, string name)
    {
        for (var index = 0; index + 1 < args.Length; index++)
        {
            if (args[index].Equals(name, StringComparison.OrdinalIgnoreCase))
                return args[index + 1];
        }
        return null;
    }

    private static void SetBestDpiAwareness()
    {
        if (!SetProcessDpiAwarenessContext(new IntPtr(-4)))
            SetProcessDpiAware();
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StartupInfo
    {
        public int Size;
        public string? Reserved;
        public string? Desktop;
        public string? Title;
        public int X;
        public int Y;
        public int XSize;
        public int YSize;
        public int XCountChars;
        public int YCountChars;
        public int FillAttribute;
        public int Flags;
        public short ShowWindow;
        public short Reserved2;
        public IntPtr Reserved2Pointer;
        public IntPtr StandardInput;
        public IntPtr StandardOutput;
        public IntPtr StandardError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        public IntPtr Process;
        public IntPtr Thread;
        public uint ProcessId;
        public uint ThreadId;
    }

    [DllImport("user32.dll", EntryPoint = "CreateDesktopW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateDesktop(string desktop, IntPtr device, IntPtr deviceMode, int flags, uint desiredAccess, IntPtr securityAttributes);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseDesktop(IntPtr desktop);

    [DllImport("user32.dll")]
    private static extern IntPtr GetThreadDesktop(uint threadId);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll", EntryPoint = "GetUserObjectInformationW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetUserObjectInformation(IntPtr handle, int index, IntPtr information, int length, ref int needed);

    [DllImport("kernel32.dll", EntryPoint = "CreateProcessW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateProcess(string applicationName, StringBuilder commandLine, IntPtr processAttributes, IntPtr threadAttributes, [MarshalAs(UnmanagedType.Bool)] bool inheritHandles, uint creationFlags, IntPtr environment, string currentDirectory, ref StartupInfo startupInfo, out ProcessInformation processInformation);

    [DllImport("kernel32.dll")]
    private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetExitCodeProcess(IntPtr process, out uint exitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TerminateProcess(IntPtr process, uint exitCode);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetProcessDpiAware();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetProcessDpiAwarenessContext(IntPtr dpiContext);
}
