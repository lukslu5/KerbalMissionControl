using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Xunit.Sdk;

namespace KspMissionControl.E2ETests.Infrastructure;

public sealed record CliExecutionResult(
    int ExitCode,
    string Stdout,
    string Stderr,
    TimeSpan Elapsed);

public sealed record WatchdogKillResult(
    int DummyParentPid,
    int CompanionPid,
    bool CompanionExitedWithinTimeout,
    TimeSpan ExitLatency,
    string CompanionStdout,
    string CompanionStderr);

public sealed class CompanionHarness : IAsyncDisposable
{
    private readonly ConcurrentQueue<string> _stdout = new();
    private readonly ConcurrentQueue<string> _stderr = new();
    private readonly bool _deleteScratchOnDispose;
    private Process? _process;

    public string ScratchDir { get; }
    public string WavOutDir { get; }
    public string CacheDir { get; }
    public string ModelsDir { get; }
    public int Port { get; }
    public Uri BaseUri { get; }
    public HttpContractClient Client { get; }
    public int? ProcessId => _process?.HasExited == false ? _process.Id : _process?.Id;
    public bool HasExited => _process?.HasExited ?? true;

    public string StdoutText => string.Join(Environment.NewLine, _stdout);
    public string StderrText => string.Join(Environment.NewLine, _stderr);
    public string CombinedOutput => StdoutText + Environment.NewLine + StderrText;

    private CompanionHarness(
        string scratchDir,
        string wavOutDir,
        string cacheDir,
        string modelsDir,
        int port,
        bool deleteScratchOnDispose)
    {
        ScratchDir = scratchDir;
        WavOutDir = wavOutDir;
        CacheDir = cacheDir;
        ModelsDir = modelsDir;
        Port = port;
        BaseUri = new Uri($"http://127.0.0.1:{port}");
        Client = new HttpContractClient(BaseUri);
        _deleteScratchOnDispose = deleteScratchOnDispose;
    }

    public static int AllocateFreeLoopbackPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    public static async Task<CompanionHarness> StartServeAsync(
        string? modelsDir = null,
        string? cacheDir = null,
        string? wavOutDir = null,
        int? port = null,
        int? parentPid = null,
        bool noAudioDevice = true,
        TimeSpan? readyTimeout = null,
        bool deleteScratchOnDispose = true,
        bool waitUntilReady = true)
    {
        var companionExe = TestEnvironment.RequireCompanionExe();
        var resolvedModels = modelsDir ?? TestEnvironment.RequireModelsDir();
        var scratch = TestEnvironment.CreateRunScratchDir("comp");
        var resolvedWav = wavOutDir ?? Path.Combine(scratch, "wav");
        var resolvedCache = cacheDir ?? Path.Combine(scratch, "npu_cache");
        Directory.CreateDirectory(resolvedWav);
        Directory.CreateDirectory(resolvedCache);

        var resolvedPort = port ?? AllocateFreeLoopbackPort();
        var resolvedParentPid = parentPid ?? Environment.ProcessId;

        var harness = new CompanionHarness(
            scratch,
            resolvedWav,
            resolvedCache,
            resolvedModels,
            resolvedPort,
            deleteScratchOnDispose);

        var args = new List<string>
        {
            "--serve",
            "--port", resolvedPort.ToString(),
            "--parent-pid", resolvedParentPid.ToString(),
            "--models-dir", resolvedModels,
            "--cache-dir", resolvedCache,
            "--wav-out-dir", resolvedWav
        };
        if (noAudioDevice)
            args.Add("--no-audio-device");

        var psi = new ProcessStartInfo
        {
            FileName = companionExe,
            WorkingDirectory = Path.GetDirectoryName(companionExe) ?? scratch,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (var a in args)
            psi.ArgumentList.Add(a);

        var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
        proc.OutputDataReceived += (_, e) =>
        {
            if (e.Data is not null)
                harness._stdout.Enqueue(e.Data);
        };
        proc.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is not null)
                harness._stderr.Enqueue(e.Data);
        };

        if (!proc.Start())
            throw new XunitException($"Failed to start Companion process '{companionExe}'.");

        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();
        harness._process = proc;

        if (waitUntilReady)
        {
            using var exitCts = new CancellationTokenSource();
            proc.Exited += (_, _) =>
            {
                try { exitCts.Cancel(); } catch { /* ignore */ }
            };
            if (proc.HasExited)
                exitCts.Cancel();

            try
            {
                await harness.Client.WaitUntilReadyAsync(
                    readyTimeout ?? TimeSpan.FromSeconds(90),
                    exitCts.Token,
                    () => proc.HasExited);
            }
            catch (Exception ex)
            {
                var diag = $"Exit={(proc.HasExited ? proc.ExitCode.ToString() : "running")}\nSTDOUT:\n{harness.StdoutText}\nSTDERR:\n{harness.StderrText}";
                await harness.DisposeAsync();
                throw new XunitException($"Companion failed to become ready: {ex.Message}\n{diag}");
            }
        }

        return harness;
    }

    public static async Task<CliExecutionResult> RunCliAsync(
        IEnumerable<string> args,
        TimeSpan? timeout = null,
        string? workingDirectory = null)
    {
        var companionExe = TestEnvironment.RequireCompanionExe();
        var psi = new ProcessStartInfo
        {
            FileName = companionExe,
            WorkingDirectory = workingDirectory ?? Path.GetDirectoryName(companionExe) ?? AppContext.BaseDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (var a in args)
            psi.ArgumentList.Add(a);

        var sw = Stopwatch.StartNew();
        using var proc = new Process { StartInfo = psi };
        if (!proc.Start())
            throw new XunitException($"Failed to launch '{companionExe}'.");

        var stdoutTask = proc.StandardOutput.ReadToEndAsync();
        var stderrTask = proc.StandardError.ReadToEndAsync();

        var effectiveTimeout = timeout ?? TimeSpan.FromMinutes(3);
        using var cts = new CancellationTokenSource(effectiveTimeout);
        try
        {
            await proc.WaitForExitAsync(cts.Token);
        }
        catch (OperationCanceledException)
        {
            try { proc.Kill(entireProcessTree: true); } catch { /* best-effort */ }
            var partialOut = await stdoutTask;
            var partialErr = await stderrTask;
            throw new XunitException(
                $"CLI command '{companionExe} {string.Join(" ", args)}' timed out after {effectiveTimeout.TotalSeconds:F1}s.\nSTDOUT:\n{partialOut}\nSTDERR:\n{partialErr}");
        }

        sw.Stop();
        return new CliExecutionResult(proc.ExitCode, await stdoutTask, await stderrTask, sw.Elapsed);
    }

    public static async Task<WatchdogKillResult> RunParentKillWatchdogAsync(
        string? modelsDir = null,
        TimeSpan? readyTimeout = null,
        TimeSpan? watchdogTimeout = null,
        Func<HttpContractClient, string, Task>? beforeKillAsync = null,
        Func<string, Task>? afterExitBeforeCleanupAsync = null)
    {
        var companionExe = TestEnvironment.RequireCompanionExe();
        var resolvedModels = modelsDir ?? TestEnvironment.RequireModelsDir();
        var scratch = TestEnvironment.CreateRunScratchDir("watchdog");
        var wavDir = Path.Combine(scratch, "wav");
        var cacheDir = Path.Combine(scratch, "cache");
        Directory.CreateDirectory(wavDir);
        Directory.CreateDirectory(cacheDir);
        var port = AllocateFreeLoopbackPort();

        // Spawn an isolated dummy parent (powershell.exe) that starts Companion with --parent-pid $PID
        // and prints COMPANION_PID=<id>. Then kill ONLY the dummy parent (entireProcessTree: false)
        // to test Companion's own --parent-pid watchdog.
        var script =
            $"$p = Start-Process -FilePath '{EscapeSingleQuotes(companionExe)}' " +
            $"-ArgumentList @('--serve','--port','{port}','--parent-pid',$PID,'--models-dir','{EscapeSingleQuotes(resolvedModels)}','--cache-dir','{EscapeSingleQuotes(cacheDir)}','--wav-out-dir','{EscapeSingleQuotes(wavDir)}','--no-audio-device') " +
            $"-PassThru -NoNewWindow -RedirectStandardOutput '{EscapeSingleQuotes(Path.Combine(scratch, "c_out.txt"))}' -RedirectStandardError '{EscapeSingleQuotes(Path.Combine(scratch, "c_err.txt"))}'; " +
            "Write-Output \"COMPANION_PID=$($p.Id)\"; " +
            "[Console]::Out.Flush(); " +
            "Start-Sleep -Seconds 180";

        var psi = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            WorkingDirectory = scratch,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add("-NoProfile");
        psi.ArgumentList.Add("-NonInteractive");
        psi.ArgumentList.Add("-Command");
        psi.ArgumentList.Add(script);

        using var dummyParent = new Process { StartInfo = psi };
        if (!dummyParent.Start())
            throw new XunitException("Failed to start dummy parent powershell.exe process.");

        int companionPid = 0;
        try
        {
            using var pidCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            while (!pidCts.IsCancellationRequested)
            {
                string? line;
                try
                {
                    line = await dummyParent.StandardOutput.ReadLineAsync(pidCts.Token);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                if (line is null)
                    break;
                if (line.StartsWith("COMPANION_PID=", StringComparison.Ordinal) &&
                    int.TryParse(line["COMPANION_PID=".Length..].Trim(), out companionPid))
                {
                    break;
                }
            }

            if (companionPid <= 0)
            {
                var err = await dummyParent.StandardError.ReadToEndAsync();
                throw new XunitException($"Dummy parent did not report COMPANION_PID. stderr: {err}");
            }

            using var client = new HttpContractClient(new Uri($"http://127.0.0.1:{port}"));
            await client.WaitUntilReadyAsync(readyTimeout ?? TimeSpan.FromSeconds(90));

            if (beforeKillAsync is not null)
                await beforeKillAsync(client, wavDir);

            // Kill ONLY dummy parent (NOT process tree) so Companion must exit via its own --parent-pid watchdog.
            var sw = Stopwatch.StartNew();
            dummyParent.Kill(entireProcessTree: false);
            await dummyParent.WaitForExitAsync();

            var exited = false;
            var wdTimeout = watchdogTimeout ?? TimeSpan.FromSeconds(10);
            var deadline = DateTime.UtcNow + wdTimeout;
            while (DateTime.UtcNow < deadline)
            {
                if (!IsProcessAlive(companionPid))
                {
                    exited = true;
                    break;
                }
                await Task.Delay(150);
            }
            sw.Stop();

            if (!exited)
            {
                TryKillPid(companionPid);
            }

            // Brief pause to allow log/WAV file handles to release
            await Task.Delay(150);

            if (exited && afterExitBeforeCleanupAsync is not null)
                await afterExitBeforeCleanupAsync(wavDir);
            var cOut = File.Exists(Path.Combine(scratch, "c_out.txt"))
                ? await File.ReadAllTextAsync(Path.Combine(scratch, "c_out.txt"))
                : string.Empty;
            var cErr = File.Exists(Path.Combine(scratch, "c_err.txt"))
                ? await File.ReadAllTextAsync(Path.Combine(scratch, "c_err.txt"))
                : string.Empty;

            return new WatchdogKillResult(
                dummyParent.Id,
                companionPid,
                exited,
                sw.Elapsed,
                cOut,
                cErr);
        }
        finally
        {
            if (!dummyParent.HasExited)
            {
                try { dummyParent.Kill(entireProcessTree: true); } catch { /* ignore */ }
            }
            if (companionPid > 0 && IsProcessAlive(companionPid))
            {
                TryKillPid(companionPid);
            }
            await TestEnvironment.DeleteDirectoryRecursiveAsync(scratch);
        }
    }

    public async Task<int> GracefulShutdownAsync(TimeSpan? timeout = null)
    {
        if (_process is null)
            throw new XunitException("Companion process was not started.");

        await Client.PostShutdownAsync();

        var waitTimeout = timeout ?? TimeSpan.FromSeconds(10);
        using var cts = new CancellationTokenSource(waitTimeout);
        try
        {
            await _process.WaitForExitAsync(cts.Token);
        }
        catch (OperationCanceledException)
        {
            throw new XunitException($"Companion did not exit within {waitTimeout.TotalSeconds:F1}s after POST /shutdown.");
        }

        return _process.ExitCode;
    }

    public string AmbienceWavPath => Path.Combine(WavOutDir, "ambience", "ambience_bed.wav");

    public IReadOnlyList<string> ListWavFiles()
    {
        if (!Directory.Exists(WavOutDir))
            return [];

        return Directory.GetFiles(WavOutDir, "*.wav", SearchOption.AllDirectories)
            .Where(p => !string.Equals(Path.GetFileName(p), "ambience_bed.wav", StringComparison.OrdinalIgnoreCase))
            .OrderBy(p => File.GetCreationTimeUtc(p))
            .ThenBy(p => p, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public async Task<string> WaitForAmbienceWavAsync(TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (File.Exists(AmbienceWavPath) && CanReadFileExclusive(AmbienceWavPath))
            {
                return AmbienceWavPath;
            }
            await Task.Delay(150);
        }

        throw new XunitException($"Expected readable ambience WAV at '{AmbienceWavPath}' within {timeout.TotalSeconds:F1}s.");
    }

    public async Task<IReadOnlyList<string>> WaitForWavFilesAsync(int minCount, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            var files = ListWavFiles();
            if (files.Count >= minCount)
            {
                var allReadable = true;
                foreach (var f in files)
                {
                    if (!CanReadFileExclusive(f))
                    {
                        allReadable = false;
                        break;
                    }
                }
                if (allReadable)
                    return files;
            }
            await Task.Delay(200);
        }

        var found = ListWavFiles();
        throw new XunitException($"Expected at least {minCount} readable WAV file(s) in '{WavOutDir}' within {timeout.TotalSeconds:F1}s, found {found.Count}.");
    }

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();

        if (_process is not null)
        {
            try
            {
                if (!_process.HasExited)
                {
                    try
                    {
                        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                        using var quickClient = new HttpContractClient(BaseUri, TimeSpan.FromSeconds(2));
                        await quickClient.PostShutdownAsync(cts.Token);
                        await _process.WaitForExitAsync(cts.Token);
                    }
                    catch
                    {
                        // Fall through to Kill
                    }

                    if (!_process.HasExited)
                    {
                        _process.Kill(entireProcessTree: true);
                        await _process.WaitForExitAsync(new CancellationTokenSource(TimeSpan.FromSeconds(5)).Token);
                    }
                }
            }
            catch
            {
                // Ensure disposal never throws on cleanup
            }
            finally
            {
                _process.Dispose();
                _process = null;
            }
        }

        if (_deleteScratchOnDispose)
        {
            await TestEnvironment.DeleteDirectoryRecursiveAsync(ScratchDir);
        }
    }

    private static bool CanReadFileExclusive(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            return fs.Length > 44;
        }
        catch (IOException)
        {
            return false;
        }
    }

    private static bool IsProcessAlive(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            return !p.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static void TryKillPid(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            if (!p.HasExited)
                p.Kill(entireProcessTree: true);
        }
        catch
        {
            // Ignore
        }
    }

    private static string EscapeSingleQuotes(string s) => s.Replace("'", "''");
}
