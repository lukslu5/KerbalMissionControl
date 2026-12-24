using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using KspMissionControl.Companion.Server;
using KspMissionControl.Companion.Setup;
using KspMissionControl.Contracts;
using Xunit;

namespace KspMissionControl.IntegrationTests;

public sealed class CompanionProcessLifecycleTests : IDisposable
{
    private readonly string _tempRoot;

    public CompanionProcessLifecycleTests()
    {
        _tempRoot = Path.Combine(AppContext.BaseDirectory, "it_proc_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch
        {
            // Ignore cleanup errors.
        }
    }

    [Theory]
    [InlineData("--unknown-flag")]
    [InlineData("--port 0")]
    [InlineData("--port 70000")]
    [InlineData("--parent-pid 0")]
    [InlineData("--setup --self-test-npu")]
    [InlineData("--setup --serve")]
    public async Task InvalidCliArgs_ExitWithCode1(string rawArgs)
    {
        string[] args = rawArgs.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        ProcessResult res = await RunCompanionAsync(args, timeoutMs: 10000);
        Assert.Equal(1, res.ExitCode);
        Assert.False(string.IsNullOrWhiteSpace(res.CombinedOutput));
    }

    [Fact]
    public async Task EmptyModelsDir_ServeAndSelfTestNpu_ExitCleanlyWithActionableMessage()
    {
        string emptyModels = Path.Combine(_tempRoot, "empty_models");
        Directory.CreateDirectory(emptyModels);
        string cacheDir = Path.Combine(_tempRoot, "cache");

        ProcessResult serveRes = await RunCompanionAsync(
            ["--serve", "--models-dir", emptyModels, "--cache-dir", cacheDir, "--no-audio-device"],
            timeoutMs: 15000);
        Assert.NotEqual(0, serveRes.ExitCode);
        Assert.NotEqual(-1073741819, serveRes.ExitCode);
        Assert.True(
            serveRes.CombinedOutput.Contains("model", StringComparison.OrdinalIgnoreCase) ||
            serveRes.CombinedOutput.Contains("setup", StringComparison.OrdinalIgnoreCase),
            serveRes.CombinedOutput);

        ProcessResult testRes = await RunCompanionAsync(
            ["--self-test-npu", "--models-dir", emptyModels, "--cache-dir", cacheDir],
            timeoutMs: 15000);
        Assert.NotEqual(0, testRes.ExitCode);
        Assert.NotEqual(-1073741819, testRes.ExitCode);
        Assert.True(
            testRes.CombinedOutput.Contains("model", StringComparison.OrdinalIgnoreCase) ||
            testRes.CombinedOutput.Contains("setup", StringComparison.OrdinalIgnoreCase),
            testRes.CombinedOutput);
    }

    [Fact]
    public async Task TruncatedLlmBinFile_SelfTestNpu_FailsSafelyWithoutNativeCrash()
    {
        string modelsDir = Path.Combine(_tempRoot, "corrupt_llm_models");
        string llmDir = ModelPaths.GetLlmDir(modelsDir);
        Directory.CreateDirectory(llmDir);
        await File.WriteAllBytesAsync(Path.Combine(llmDir, "openvino_model.bin"), new byte[1024]);
        await File.WriteAllTextAsync(Path.Combine(llmDir, "openvino_model.xml"), "<net/>");

        ProcessResult res = await RunCompanionAsync(
            ["--self-test-npu", "--models-dir", modelsDir, "--cache-dir", Path.Combine(_tempRoot, "cache")],
            timeoutMs: 15000);

        Assert.NotEqual(0, res.ExitCode);
        Assert.NotEqual(-1073741819, res.ExitCode);
        Assert.Contains("setup", res.CombinedOutput, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task MissingEspeakData_SelfTestNpu_ExitsCleanlyWithActionableError()
    {
        string modelsDir = Path.Combine(_tempRoot, "missing_espeak_models");
        string voiceDir = Path.Combine(modelsDir, "tts", "vits-piper-es_ES-davefx-medium");
        Directory.CreateDirectory(voiceDir);
        await File.WriteAllBytesAsync(Path.Combine(voiceDir, "es_ES-davefx-medium.onnx"), new byte[64]);
        await File.WriteAllTextAsync(Path.Combine(voiceDir, "tokens.txt"), "a 0\n");

        ProcessResult res = await RunCompanionAsync(
            ["--self-test-npu", "--models-dir", modelsDir, "--cache-dir", Path.Combine(_tempRoot, "cache")],
            timeoutMs: 15000);

        Assert.NotEqual(0, res.ExitCode);
        Assert.NotEqual(-1073741819, res.ExitCode);
        Assert.True(
            res.CombinedOutput.Contains("espeak", StringComparison.OrdinalIgnoreCase) ||
            res.CombinedOutput.Contains("tts", StringComparison.OrdinalIgnoreCase) ||
            res.CombinedOutput.Contains("model", StringComparison.OrdinalIgnoreCase),
            res.CombinedOutput);
    }

    [Fact]
    public void TryParseArgs_ParsesDefaultsAllFlagsAndHelp()
    {
        Assert.True(Program.TryParseArgs([], out CompanionCliOptions? defOpts, out _));
        Assert.Equal(CompanionRunMode.Serve, defOpts!.Mode);
        Assert.Equal(Program.DefaultPort, defOpts.Port);
        Assert.False(defOpts.NoAudioDevice);

        Assert.True(Program.TryParseArgs(
            ["--serve", "--port", "50555", "--parent-pid", "1234", "--models-dir", "C:\\My Models", "--cache-dir", "C:\\My Cache", "--wav-out-dir", "C:\\Wav Out", "--no-audio-device"],
            out CompanionCliOptions? fullOpts,
            out _));
        Assert.Equal(CompanionRunMode.Serve, fullOpts!.Mode);
        Assert.Equal(50555, fullOpts.Port);
        Assert.Equal(1234, fullOpts.ParentPid);
        Assert.Equal("C:\\My Models", fullOpts.ModelsDir);
        Assert.Equal("C:\\My Cache", fullOpts.CacheDir);
        Assert.Equal("C:\\Wav Out", fullOpts.WavOutDir);
        Assert.True(fullOpts.NoAudioDevice);

        Assert.True(Program.TryParseArgs(["--setup"], out CompanionCliOptions? setupOpts, out _));
        Assert.Equal(CompanionRunMode.Setup, setupOpts!.Mode);

        Assert.True(Program.TryParseArgs(["--self-test-npu"], out CompanionCliOptions? testOpts, out _));
        Assert.Equal(CompanionRunMode.SelfTestNpu, testOpts!.Mode);

        Assert.True(Program.TryParseArgs(["--help"], out CompanionCliOptions? helpOpts, out _));
        Assert.True(helpOpts!.ShowHelp);
    }

    [Fact]
    public async Task InvalidParentPid_Serve_ExitsPromptlyBeforeLoadingModels()
    {
        string modelsDir = Path.Combine(_tempRoot, "unused_models");
        Directory.CreateDirectory(modelsDir);

        var sw = Stopwatch.StartNew();
        ProcessResult res = await RunCompanionAsync(
            ["--serve", "--parent-pid", "9999999", "--models-dir", modelsDir, "--no-audio-device"],
            timeoutMs: 10000);
        sw.Stop();

        Assert.NotEqual(0, res.ExitCode);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"Expected prompt exit, took {sw.Elapsed}");
        Assert.Contains("9999999", res.CombinedOutput, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Category", "LiveNpu")]
    public async Task LiveNpu_SelfTestNpu_RunsOnNpuAndLogsBilingualLines()
    {
        string modelsDir = ModelPaths.ResolveModelsDir();
        string cacheDir = ModelPaths.ResolveCacheDir();

        ProcessResult res = await RunCompanionAsync(
            ["--self-test-npu", "--models-dir", modelsDir, "--cache-dir", cacheDir],
            timeoutMs: 120000);

        Assert.True(res.ExitCode == 0, $"--self-test-npu failed ({res.ExitCode}):\n{res.CombinedOutput}");
        Assert.Contains("NPU", res.CombinedOutput, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("DE:", res.CombinedOutput, StringComparison.Ordinal);
        Assert.Contains("EN:", res.CombinedOutput, StringComparison.Ordinal);
        Assert.Contains("ES:", res.CombinedOutput, StringComparison.Ordinal);
        Assert.Contains("TtsDevice=", res.CombinedOutput, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Category", "LiveNpu")]
    public async Task LiveNpu_ServeLifecycle_EventsCommNetLanguageWavAndGracefulShutdown()
    {
        string modelsDir = ModelPaths.ResolveModelsDir();
        string cacheDir = ModelPaths.ResolveCacheDir();
        string wavDir = Path.Combine(_tempRoot, "live_wavs");
        int port = AllocateFreePort();

        using Process proc = StartCompanionServe(port, Environment.ProcessId, modelsDir, cacheDir, wavDir, noAudioDevice: true);
        try
        {
            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}"), Timeout = TimeSpan.FromSeconds(10) };
            HealthStatus health = await WaitForHealthReadyAsync(http, proc, TimeSpan.FromSeconds(90));
            Assert.True(health.Ready);
            Assert.Equal("NPU", health.LlmDevice);

            var snap = new TelemetrySnapshot
            {
                VesselName = "Mun Explorer",
                BodyName = "Kerbin",
                Situation = "FLYING",
                AltitudeM = 8500,
                SpeedMps = 410,
                IsManned = true,
                CrewNames = ["Jebediah Kerman"],
                CommNetState = CommNetState.Green,
                InFlight = true,
                MasterVolume = 1.0f,
                VoiceVolume = 0.8f
            };
            await http.PostAsync("/telemetry", JsonContent(snap));
            await http.PostAsync("/event", JsonContent(new FlightEventRequest
            {
                EventType = FlightEventType.Launch,
                TelemetrySnapshot = snap,
                Details = "Live NPU integration test"
            }));

            List<SubtitleItem> items = await WaitForSubtitlesAsync(http, 0, 1, TimeSpan.FromSeconds(30));
            Assert.Single(items);
            Assert.Equal(FlightEventType.Launch, items[0].EventType);

            HttpResponseMessage shutdownResp = await http.PostAsync("/shutdown", new StringContent("{}", Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.OK, shutdownResp.StatusCode);

            bool exited = proc.WaitForExit(10000);
            Assert.True(exited, "Companion did not exit cleanly within 10s of POST /shutdown.");
            Assert.Equal(0, proc.ExitCode);

            string[] wavs = Directory.GetFiles(wavDir, "*.wav");
            Assert.NotEmpty(wavs);
            using var fs = new FileStream(wavs[0], FileMode.Open, FileAccess.Read, FileShare.None);
            Assert.True(fs.Length > 44);
        }
        finally
        {
            if (!proc.HasExited)
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
            }
        }
    }

    [Fact]
    [Trait("Category", "LiveNpu")]
    public async Task LiveNpu_ParentProcessKilled_CompanionExitsAndReleasesWavLocks()
    {
        string modelsDir = ModelPaths.ResolveModelsDir();
        string cacheDir = ModelPaths.ResolveCacheDir();
        string wavDir = Path.Combine(_tempRoot, "watchdog_wavs");
        int port = AllocateFreePort();

        using Process dummyParent = Process.Start(new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = "-NoProfile -Command \"Start-Sleep -Seconds 60\"",
            UseShellExecute = false,
            CreateNoWindow = true
        })!;

        using Process companion = StartCompanionServe(port, dummyParent.Id, modelsDir, cacheDir, wavDir, noAudioDevice: true);
        try
        {
            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}"), Timeout = TimeSpan.FromSeconds(10) };
            await WaitForHealthReadyAsync(http, companion, TimeSpan.FromSeconds(90));

            var snap = new TelemetrySnapshot
            {
                VesselName = "Watchdog Craft",
                IsManned = true,
                CrewNames = ["Valentina Kerman"],
                CommNetState = CommNetState.Green,
                InFlight = true
            };
            await http.PostAsync("/event", JsonContent(new FlightEventRequest
            {
                EventType = FlightEventType.Launch,
                TelemetrySnapshot = snap
            }));
            await WaitForSubtitlesAsync(http, 0, 1, TimeSpan.FromSeconds(30));

            dummyParent.Kill(entireProcessTree: true);
            dummyParent.WaitForExit(5000);

            bool exited = companion.WaitForExit(10000);
            Assert.True(exited, "Companion did not exit within 10s after parent process termination.");

            foreach (string wav in Directory.GetFiles(wavDir, "*.wav"))
            {
                using var fs = new FileStream(wav, FileMode.Open, FileAccess.Read, FileShare.None);
                Assert.True(fs.Length > 44);
            }
        }
        finally
        {
            if (!dummyParent.HasExited)
            {
                try { dummyParent.Kill(entireProcessTree: true); } catch { }
            }
            if (!companion.HasExited)
            {
                try { companion.Kill(entireProcessTree: true); } catch { }
            }
        }
    }

    private static string ResolveCompanionExePath()
    {
        string candidate = Path.Combine(AppContext.BaseDirectory, "KspMissionControl.Companion.exe");
        if (File.Exists(candidate))
        {
            return candidate;
        }

        throw new FileNotFoundException($"Could not locate KspMissionControl.Companion.exe at '{candidate}'.");
    }

    private static Process StartCompanionServe(
        int port,
        int parentPid,
        string modelsDir,
        string cacheDir,
        string wavDir,
        bool noAudioDevice)
    {
        var psi = new ProcessStartInfo
        {
            FileName = ResolveCompanionExePath(),
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add("--serve");
        psi.ArgumentList.Add("--port");
        psi.ArgumentList.Add(port.ToString());
        psi.ArgumentList.Add("--parent-pid");
        psi.ArgumentList.Add(parentPid.ToString());
        psi.ArgumentList.Add("--models-dir");
        psi.ArgumentList.Add(modelsDir);
        psi.ArgumentList.Add("--cache-dir");
        psi.ArgumentList.Add(cacheDir);
        psi.ArgumentList.Add("--wav-out-dir");
        psi.ArgumentList.Add(wavDir);
        if (noAudioDevice)
        {
            psi.ArgumentList.Add("--no-audio-device");
        }

        var proc = new Process { StartInfo = psi };
        proc.Start();
        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();
        return proc;
    }

    private static async Task<ProcessResult> RunCompanionAsync(string[] args, int timeoutMs)
    {
        var psi = new ProcessStartInfo
        {
            FileName = ResolveCompanionExePath(),
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (string arg in args)
        {
            psi.ArgumentList.Add(arg);
        }

        using var proc = new Process { StartInfo = psi };
        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        proc.OutputDataReceived += (_, e) => { if (e.Data != null) stdout.AppendLine(e.Data); };
        proc.ErrorDataReceived += (_, e) => { if (e.Data != null) stderr.AppendLine(e.Data); };

        proc.Start();
        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();

        bool exited = await Task.Run(() => proc.WaitForExit(timeoutMs));
        if (!exited)
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            throw new TimeoutException($"Companion timed out after {timeoutMs}ms. Output:\n{stdout}\n{stderr}");
        }

        // Wait briefly for async output readers to flush
        proc.WaitForExit();
        return new ProcessResult(proc.ExitCode, stdout.ToString(), stderr.ToString());
    }

    private static int AllocateFreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static StringContent JsonContent<T>(T value)
    {
        return new StringContent(JsonSerializer.Serialize(value, CompanionServer.JsonOptions), Encoding.UTF8, "application/json");
    }

    private static async Task<HealthStatus> WaitForHealthReadyAsync(HttpClient http, Process proc, TimeSpan timeout)
    {
        DateTime deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (proc.HasExited)
            {
                throw new InvalidOperationException($"Companion exited prematurely with code {proc.ExitCode}.");
            }

            try
            {
                string json = await http.GetStringAsync("/health");
                HealthStatus? health = JsonSerializer.Deserialize<HealthStatus>(json, CompanionServer.JsonOptions);
                if (health != null && health.Ready)
                {
                    return health;
                }
            }
            catch
            {
                // Retry until ready.
            }

            await Task.Delay(250);
        }

        throw new TimeoutException("Timed out waiting for live Companion /health Ready=true.");
    }

    private static async Task<List<SubtitleItem>> WaitForSubtitlesAsync(HttpClient http, long afterId, int minCount, TimeSpan timeout)
    {
        DateTime deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            string json = await http.GetStringAsync($"/chatter/poll?afterId={afterId}");
            ChatterPollResponse? poll = JsonSerializer.Deserialize<ChatterPollResponse>(json, CompanionServer.JsonOptions);
            if (poll != null && poll.Items.Count >= minCount)
            {
                return poll.Items;
            }
            await Task.Delay(250);
        }

        throw new TimeoutException($"Timed out waiting for {minCount} subtitles.");
    }

    private sealed record ProcessResult(int ExitCode, string Stdout, string Stderr)
    {
        public string CombinedOutput => Stdout + Environment.NewLine + Stderr;
    }
}
