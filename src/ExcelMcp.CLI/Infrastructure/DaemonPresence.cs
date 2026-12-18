namespace Sbroenne.ExcelMcp.CLI.Infrastructure;

internal static partial class DaemonAutoStart
{
    internal static bool RecheckStartupAfterDaemonObservation(
        bool startupAlreadyObserved,
        Func<bool> startupMarkerProbe)
    {
        ArgumentNullException.ThrowIfNull(startupMarkerProbe);
        var startupObservedAfterDaemon = startupMarkerProbe();
        return startupAlreadyObserved || startupObservedAfterDaemon;
    }

    /// <summary>
    /// Checks whether a daemon process currently holds the daemon mutex for the given pipe name.
    /// Returns true if a daemon is running (even if temporarily busy).
    /// </summary>
    internal static bool IsDaemonMutexHeld(string pipeName)
    {
        return IsMutexHeld(GetDaemonMutexName(pipeName))
            || DaemonStartupLock.GetLegacyDaemonMutexNames(pipeName)
                .Any(IsMutexHeld);
    }

    /// <summary>
    /// Checks whether a CLI process currently holds the active-startup marker.
    /// </summary>
    internal static bool IsDaemonStartupInProgress(string pipeName)
    {
        return IsMutexHeld(GetDaemonStartingMarkerName(pipeName));
    }

    private static bool IsMutexHeld(string mutexName)
    {
        Mutex? mutex = null;
        try
        {
            mutex = Mutex.OpenExisting(mutexName);
            if (mutex.WaitOne(TimeSpan.Zero))
            {
                mutex.ReleaseMutex();
                return false;
            }

            return true;
        }
        catch (AbandonedMutexException)
        {
            try { mutex?.ReleaseMutex(); }
            catch (ApplicationException ex)
            {
                System.Diagnostics.Trace.TraceWarning("Abandoned startup mutex release failed: {0}", ex.Message);
            }
            return false;
        }
        catch (WaitHandleCannotBeOpenedException)
        {
            return false;
        }
        catch (IOException)
        {
            return false;
        }
        catch (ArgumentException)
        {
            return false;
        }
        finally
        {
            mutex?.Dispose();
        }
    }

    /// <summary>
    /// Gets the OS mutex name for the CLI daemon identified by its pipe name.
    /// Used by both the daemon (to acquire) and the client (to detect a running daemon).
    /// </summary>
    internal static string GetDaemonMutexName(string pipeName) =>
        DaemonStartupLock.GetDaemonMutexName(pipeName);

    internal static string GetDaemonStartupLockName(string pipeName) =>
        DaemonStartupLock.GetStartupMutexName(pipeName);

    internal static string GetDaemonStartingMarkerName(string pipeName) =>
        DaemonStartupLock.GetStartingMarkerName(pipeName);
}

internal static partial class DaemonConnectionPolicy
{
    internal const string RunningState = "running";
    internal const string StartingState = "starting";
    internal const string StoppedState = "stopped";
    internal const string UnresponsiveState = "unresponsive";

    internal static DaemonObservation Observe(string pipeName)
    {
        return Observe(
            () => DaemonAutoStart.IsDaemonStartupInProgress(pipeName),
            () => DaemonAutoStart.IsDaemonMutexHeld(pipeName));
    }

    internal static DaemonObservation Observe(
        Func<bool> startupMarkerProbe,
        Func<bool> daemonProbe)
    {
        ArgumentNullException.ThrowIfNull(startupMarkerProbe);
        ArgumentNullException.ThrowIfNull(daemonProbe);

        var startupInProgress = startupMarkerProbe();
        var daemonRunning = daemonProbe();
        startupInProgress = DaemonAutoStart.RecheckStartupAfterDaemonObservation(
            startupInProgress,
            startupMarkerProbe);
        return new DaemonObservation(daemonRunning, startupInProgress);
    }

    internal static DaemonFailureState ResolveTransportFailure(string pipeName)
    {
        var observation = Observe(pipeName);
        if (observation.StartupInProgress)
        {
            return new DaemonFailureState(StartingState, Running: false);
        }

        if (observation.IsStopped)
        {
            return new DaemonFailureState(StoppedState, Running: false);
        }

        return new DaemonFailureState(UnresponsiveState, Running: true);
    }

    internal readonly record struct DaemonObservation(
        bool DaemonRunning,
        bool StartupInProgress)
    {
        internal bool IsStopped => !DaemonRunning && !StartupInProgress;
    }

    internal readonly record struct DaemonFailureState(string Name, bool Running);
}
