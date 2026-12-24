using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace KspMissionControl.Companion.Server;

public sealed class ParentWatchdog : IDisposable
{
    private readonly int _parentPid;
    private readonly Action _onParentExited;
    private readonly Action<string> _log;
    private readonly TimeSpan _pollInterval;
    private readonly CancellationTokenSource _cts = new();

    private Process? _parentProcess;
    private DateTime? _capturedStartTimeUtc;
    private Task? _monitorTask;
    private int _exitTriggered;
    private int _disposed;

    public ParentWatchdog(
        int parentPid,
        Action onParentExited,
        Action<string>? log = null,
        TimeSpan? pollInterval = null)
    {
        _parentPid = parentPid;
        _onParentExited = onParentExited ?? throw new ArgumentNullException(nameof(onParentExited));
        _log = log ?? (_ => { });
        _pollInterval = pollInterval ?? TimeSpan.FromMilliseconds(250);
    }

    public int ParentPid => _parentPid;

    public bool ValidateAndStart()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return false;
        }

        if (_parentPid <= 0)
        {
            _log($"[Watchdog] Invalid parent PID {_parentPid}.");
            return false;
        }

        Process proc;
        try
        {
            proc = Process.GetProcessById(_parentPid);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            _log($"[Watchdog] Parent process PID {_parentPid} does not exist: {ex.Message}");
            return false;
        }

        try
        {
            if (proc.HasExited)
            {
                _log($"[Watchdog] Parent process PID {_parentPid} has already exited.");
                proc.Dispose();
                return false;
            }
        }
        catch (Win32Exception ex)
        {
            _log($"[Watchdog] Warning: unable to query HasExited directly for PID {_parentPid}: {ex.Message}");
        }
        catch (InvalidOperationException ex)
        {
            _log($"[Watchdog] Parent process PID {_parentPid} is no longer running: {ex.Message}");
            proc.Dispose();
            return false;
        }

        try
        {
            _capturedStartTimeUtc = proc.StartTime.ToUniversalTime();
        }
        catch (Win32Exception ex)
        {
            _capturedStartTimeUtc = null;
            _log($"[Watchdog] Warning: unable to capture StartTime for PID {_parentPid}: {ex.Message}");
        }
        catch (InvalidOperationException ex)
        {
            _log($"[Watchdog] Parent process PID {_parentPid} exited while inspecting StartTime: {ex.Message}");
            proc.Dispose();
            return false;
        }

        _parentProcess = proc;
        _monitorTask = Task.Run(() => MonitorLoopAsync(_cts.Token));
        _log($"[Watchdog] Monitoring parent PID {_parentPid} (poll={_pollInterval.TotalMilliseconds:F0}ms).");
        return true;
    }

    private async Task MonitorLoopAsync(CancellationToken ct)
    {
        Process? proc = _parentProcess;
        if (proc == null)
        {
            TriggerExitOnce();
            return;
        }

        Task? waitForExitTask = null;
        try
        {
            waitForExitTask = proc.WaitForExitAsync(ct);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or NotSupportedException)
        {
            _log($"[Watchdog] WaitForExitAsync unavailable for PID {_parentPid} ({ex.Message}); relying on polling.");
        }

        try
        {
            while (!ct.IsCancellationRequested)
            {
                if (!IsProcessAlive(_parentPid, _capturedStartTimeUtc, proc))
                {
                    _log($"[Watchdog] Detected parent PID {_parentPid} exit.");
                    TriggerExitOnce();
                    return;
                }

                Task delayTask = Task.Delay(_pollInterval, ct);
                if (waitForExitTask != null)
                {
                    Task completed = await Task.WhenAny(waitForExitTask, delayTask).ConfigureAwait(false);
                    if (completed == waitForExitTask)
                    {
                        if (!ct.IsCancellationRequested)
                        {
                            _log($"[Watchdog] Parent PID {_parentPid} signaled exit.");
                            TriggerExitOnce();
                        }
                        return;
                    }
                }
                else
                {
                    await delayTask.ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Normal watchdog disposal.
        }
        catch (Exception ex)
        {
            _log($"[Watchdog] Monitor loop error for PID {_parentPid}: {ex.Message}");
            if (!ct.IsCancellationRequested)
            {
                TriggerExitOnce();
            }
        }
    }

    internal static bool IsProcessAlive(int pid, DateTime? expectedStartTimeUtc, Process? cachedProcess = null)
    {
        if (cachedProcess != null)
        {
            try
            {
                if (cachedProcess.HasExited)
                {
                    return false;
                }
            }
            catch (Win32Exception)
            {
                // Fall back to fresh lookup below.
            }
            catch (InvalidOperationException)
            {
                return false;
            }
        }

        Process? fresh = null;
        try
        {
            fresh = Process.GetProcessById(pid);
            try
            {
                if (fresh.HasExited)
                {
                    return false;
                }
            }
            catch (Win32Exception)
            {
                return true;
            }

            if (expectedStartTimeUtc.HasValue)
            {
                try
                {
                    DateTime currentStartUtc = fresh.StartTime.ToUniversalTime();
                    if (Math.Abs((currentStartUtc - expectedStartTimeUtc.Value).TotalSeconds) > 1.0)
                    {
                        return false;
                    }
                }
                catch (Win32Exception)
                {
                    // StartTime inaccessible; HasExited was false so treat as alive.
                }
            }

            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            return false;
        }
        finally
        {
            fresh?.Dispose();
        }
    }

    private void TriggerExitOnce()
    {
        if (Interlocked.Exchange(ref _exitTriggered, 1) == 0)
        {
            try
            {
                _onParentExited();
            }
            catch (Exception ex)
            {
                _log($"[Watchdog] onParentExited callback failed: {ex.Message}");
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try
        {
            _cts.Cancel();
        }
        catch
        {
            // Ignore.
        }

        if (_monitorTask != null)
        {
            try
            {
                _monitorTask.Wait(TimeSpan.FromSeconds(1));
            }
            catch
            {
                // Bounded wait on shutdown.
            }
        }

        _parentProcess?.Dispose();
        _parentProcess = null;
        _cts.Dispose();
    }
}
