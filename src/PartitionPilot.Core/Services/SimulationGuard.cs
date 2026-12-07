namespace PartitionPilot;

/// <summary>
/// Simulation mode promises that nothing real is touched. The GUI turns this on for <c>--simulate</c>, and
/// every process start, raw disk or volume handle and shadow copy checks it right before acting, so an
/// action that never checks the mode itself still refuses instead of reaching a real disk.
/// </summary>
public static class SimulationGuard
{
    public static bool IsActive { get; set; }

    public static void ThrowIfActive()
    {
        if (IsActive)
            throw new SimulationModeException();
    }
}

/// <summary>Thrown instead of running anything real while <see cref="SimulationGuard.IsActive"/>.</summary>
public sealed class SimulationModeException : InvalidOperationException
{
    public SimulationModeException() : base(CoreStrings.Get("SimulationRefused")) { }
}
