using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using KspMissionControl.Bridge.Core;
using Debug = UnityEngine.Debug;

namespace KspMissionControl.Bridge
{
    public sealed class CompanionLauncher : IDisposable
    {
        private readonly object _gate = new object();
        private Process _process;
        private SafeJobHandle _jobHandle;
        private int _port;
        private int _shutdownCalled;

        public int Port
        {
            get
            {
                lock (_gate)
                {
                    return _port;
                }
            }
        }

        public bool IsRunning
        {
            get
            {
                lock (_gate)
                {
                    return _process != null && !_process.HasExited;
                }
            }
        }

        public bool Start(out int allocatedPort)
        {
            lock (_gate)
            {
                if (_process != null && !_process.HasExited)
                {
                    allocatedPort = _port;
                    return true;
                }

                _shutdownCalled = 0;
                allocatedPort = 0;

                string kspRoot = KSPUtil.ApplicationRootPath;
                CompanionLaunchPaths paths = CompanionProcessSupport.ResolvePaths(kspRoot);

                if (!File.Exists(paths.CompanionExePath))
                {
                    Debug.LogError("[KspMissionControl] Companion executable missing at: " + paths.CompanionExePath);
                    return false;
                }

                try
                {
                    int port = CompanionProcessSupport.AllocateFreeLoopbackPort();
                    int parentPid = Process.GetCurrentProcess().Id;
                    string args = CompanionProcessSupport.BuildCompanionArguments(
                        port,
                        parentPid,
                        paths.ModelsDir,
                        paths.CacheDir);

                    int jobError;
                    SafeJobHandle jobHandle = JobObjectNative.CreateKillOnCloseJob(out jobError);
                    if (jobHandle == null)
                    {
                        Debug.LogWarning("[KspMissionControl] CreateJobObject/SetInformationJobObject failed (Win32 error " + jobError + "); relying on parent PID watchdog.");
                    }
                    _jobHandle = jobHandle;

                    var startInfo = new ProcessStartInfo
                    {
                        FileName = paths.CompanionExePath,
                        Arguments = args,
                        WorkingDirectory = paths.CompanionDirectory,
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true
                    };

                    var process = new Process
                    {
                        StartInfo = startInfo,
                        EnableRaisingEvents = true
                    };

                    process.OutputDataReceived += OnCompanionStdout;
                    process.ErrorDataReceived += OnCompanionStderr;
                    _process = process;

                    if (!process.Start())
                    {
                        Debug.LogError("[KspMissionControl] Failed to start Companion process.");
                        CleanupProcessHandles();
                        return false;
                    }

                    process.BeginOutputReadLine();
                    process.BeginErrorReadLine();

                    if (jobHandle != null)
                    {
                        if (!JobObjectNative.AssignProcessToJobObject(jobHandle, process.Handle))
                        {
                            int assignErr = System.Runtime.InteropServices.Marshal.GetLastWin32Error();
                            Debug.LogWarning("[KspMissionControl] AssignProcessToJobObject failed (Win32 error " + assignErr + ").");
                        }
                    }

                    _port = port;
                    allocatedPort = port;

                    Debug.Log(string.Format(
                        "[KspMissionControl] Companion started (PID={0}, Port={1}, Exe={2})",
                        process.Id,
                        port,
                        paths.CompanionExePath));
                    return true;
                }
                catch (Exception ex)
                {
                    Debug.LogError("[KspMissionControl] Exception starting Companion: " + ex);
                    CleanupProcessHandles();
                    return false;
                }
            }
        }

        public void Shutdown(LocalhostClient client)
        {
            if (Interlocked.Exchange(ref _shutdownCalled, 1) != 0)
            {
                return;
            }

            Process process;
            lock (_gate)
            {
                process = _process;
            }

            if (process != null)
            {
                try
                {
                    if (!process.HasExited && client != null)
                    {
                        client.PostShutdown();
                        if (!process.WaitForExit(2000))
                        {
                            Debug.LogWarning("[KspMissionControl] Companion did not exit within 2000ms after /shutdown; terminating.");
                            try
                            {
                                process.Kill();
                                process.WaitForExit(500);
                            }
                            catch (Exception killEx)
                            {
                                Debug.LogWarning("[KspMissionControl] Companion kill warning: " + killEx.Message);
                            }
                        }
                        else
                        {
                            // Wait without timeout so redirected async stdout/stderr flush to EOF.
                            process.WaitForExit();
                        }
                    }
                }
                catch (Exception ex)
                {
                    Debug.LogWarning("[KspMissionControl] Companion shutdown warning: " + ex.Message);
                }
            }

            lock (_gate)
            {
                CleanupProcessHandles();
            }

            Debug.Log("[KspMissionControl] Companion shutdown complete.");
        }

        private void CleanupProcessHandles()
        {
            if (_process != null)
            {
                try
                {
                    _process.OutputDataReceived -= OnCompanionStdout;
                    _process.ErrorDataReceived -= OnCompanionStderr;
                    _process.Dispose();
                }
                catch
                {
                    // Ignore process disposal error.
                }
                _process = null;
            }

            if (_jobHandle != null)
            {
                try
                {
                    _jobHandle.Dispose();
                }
                catch
                {
                    // Ignore job handle disposal error.
                }
                _jobHandle = null;
            }

            _port = 0;
        }

        private static void OnCompanionStdout(object sender, DataReceivedEventArgs e)
        {
            if (!string.IsNullOrEmpty(e.Data))
            {
                Debug.Log("[KspMissionControl][Companion] " + e.Data);
            }
        }

        private static void OnCompanionStderr(object sender, DataReceivedEventArgs e)
        {
            if (!string.IsNullOrEmpty(e.Data))
            {
                Debug.LogWarning("[KspMissionControl][Companion] " + e.Data);
            }
        }

        public void Dispose()
        {
            Shutdown(null);
        }
    }
}
