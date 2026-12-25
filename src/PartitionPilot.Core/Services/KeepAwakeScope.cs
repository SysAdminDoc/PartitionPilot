using System.Runtime.InteropServices;

namespace PartitionPilot;

/// <summary>The power-request calls <see cref="KeepAwakeScope"/> makes, so a test can stand in for them.</summary>
public interface IPowerRequests
{
    /// <summary>A request handle, or <see cref="IntPtr.Zero"/> or -1 when Windows refused one.</summary>
    IntPtr Create(string reason);
    bool SetSystemRequired(IntPtr request);
    bool ClearSystemRequired(IntPtr request);
    void Close(IntPtr request);
}

/// <summary>
/// Keeps Windows from sleeping while a long disk job runs. Windows doesn't count disk activity as use, so
/// without this the sleep timer can suspend a clone or wipe partway. It's a power request, not
/// SetThreadExecutionState, because that one belongs to a thread and an async job moves between threads.
/// The request shows in <c>powercfg /requests</c> under SYSTEM with the job's reason.
/// </summary>
public sealed class KeepAwakeScope : IDisposable
{
    private static readonly AsyncLocal<IPowerRequests?> PowerOverride = new();
    private static readonly IPowerRequests WindowsPower = new WindowsPowerRequests();

    private readonly IPowerRequests _power;
    private IntPtr _request;

    private KeepAwakeScope(IPowerRequests power, IntPtr request)
    {
        _power = power;
        _request = request;
    }

    /// <summary>Stands in for Windows' power requests for the calling flow, tasks it starts included.</summary>
    internal static IPowerRequests? Override
    {
        get => PowerOverride.Value;
        set => PowerOverride.Value = value;
    }

    public bool IsHeld => IsValid(_request);

    /// <summary>
    /// Asks Windows to stay awake for <paramref name="reason"/>. A refusal is logged and the job goes on
    /// without it: losing the request mustn't stop a wipe or clone.
    /// </summary>
    public static KeepAwakeScope Begin(string reason, IActivityLog? log = null)
    {
        var power = Override ?? WindowsPower;
        var request = IntPtr.Zero;
        try
        {
            request = power.Create($"PartitionPilot: {reason}");
            if (IsValid(request) && power.SetSystemRequired(request))
                return new KeepAwakeScope(power, request);

            log?.Log($"Windows didn't take the request to stay awake for {reason} (error {Marshal.GetLastPInvokeError()}); a sleep timer can still interrupt it.");
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            log?.Log($"Couldn't ask Windows to stay awake for {reason}: {ex.Message}");
        }

        if (IsValid(request))
            power.Close(request);
        return new KeepAwakeScope(power, IntPtr.Zero);
    }

    public void Dispose()
    {
        var request = Interlocked.Exchange(ref _request, IntPtr.Zero);
        if (!IsValid(request))
            return;

        _power.ClearSystemRequired(request);
        _power.Close(request);
    }

    private static bool IsValid(IntPtr request) => request != IntPtr.Zero && request != new IntPtr(-1);

    private sealed class WindowsPowerRequests : IPowerRequests
    {
        private const uint PowerRequestContextVersion = 0;
        private const uint PowerRequestContextSimpleString = 0x1;
        private const int PowerRequestSystemRequired = 1;

        [StructLayout(LayoutKind.Sequential)]
        private struct ReasonContext
        {
            public uint Version;
            public uint Flags;
            public IntPtr SimpleReasonString;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr PowerCreateRequest(ref ReasonContext context);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool PowerSetRequest(IntPtr request, int requestType);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool PowerClearRequest(IntPtr request, int requestType);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CloseHandle(IntPtr handle);

        public IntPtr Create(string reason)
        {
            // Windows copies the reason when it creates the request, so the string can go right after.
            var text = Marshal.StringToHGlobalUni(reason);
            try
            {
                var context = new ReasonContext
                {
                    Version = PowerRequestContextVersion,
                    Flags = PowerRequestContextSimpleString,
                    SimpleReasonString = text
                };
                return PowerCreateRequest(ref context);
            }
            finally
            {
                Marshal.FreeHGlobal(text);
            }
        }

        public bool SetSystemRequired(IntPtr request) => PowerSetRequest(request, PowerRequestSystemRequired);

        public bool ClearSystemRequired(IntPtr request) => PowerClearRequest(request, PowerRequestSystemRequired);

        public void Close(IntPtr request) => CloseHandle(request);
    }
}
