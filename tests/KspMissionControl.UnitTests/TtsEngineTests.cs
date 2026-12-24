using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using KspMissionControl.Companion.Inference;
using KspMissionControl.Companion.Setup;
using KspMissionControl.Contracts;
using Xunit;

namespace KspMissionControl.UnitTests;

public sealed class TtsEngineTests : IDisposable
{
    private readonly string _tempRoot;

    public TtsEngineTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "kmc_tts_tests_" + Guid.NewGuid().ToString("N"));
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
            // Best-effort cleanup.
        }
    }

    [Fact]
    public void ValidateVoiceDirectoryOrThrow_RejectsMissingOrCorruptAssetsBeforeNativeCall()
    {
        string voiceDir = Path.Combine(_tempRoot, "voice");
        Assert.Throws<DirectoryNotFoundException>(() =>
            TtsEngine.ValidateVoiceDirectoryOrThrow(voiceDir, "model.onnx"));

        Directory.CreateDirectory(voiceDir);
        Assert.Throws<FileNotFoundException>(() =>
            TtsEngine.ValidateVoiceDirectoryOrThrow(voiceDir, "model.onnx"));

        // 0-byte onnx must be rejected
        string onnxPath = Path.Combine(voiceDir, "model.onnx");
        File.WriteAllBytes(onnxPath, Array.Empty<byte>());
        Assert.Throws<FileNotFoundException>(() =>
            TtsEngine.ValidateVoiceDirectoryOrThrow(voiceDir, "model.onnx"));

        // Non-empty onnx, missing tokens.txt
        File.WriteAllBytes(onnxPath, [1, 2, 3]);
        Assert.Throws<FileNotFoundException>(() =>
            TtsEngine.ValidateVoiceDirectoryOrThrow(voiceDir, "model.onnx"));

        // Valid tokens.txt, missing espeak-ng-data
        File.WriteAllText(Path.Combine(voiceDir, "tokens.txt"), "a 1\n");
        Assert.Throws<DirectoryNotFoundException>(() =>
            TtsEngine.ValidateVoiceDirectoryOrThrow(voiceDir, "model.onnx"));

        // espeak-ng-data missing required file
        string espeakDir = Path.Combine(voiceDir, "espeak-ng-data");
        Directory.CreateDirectory(espeakDir);
        Assert.Throws<FileNotFoundException>(() =>
            TtsEngine.ValidateVoiceDirectoryOrThrow(voiceDir, "model.onnx"));

        // Populate all required espeak files
        foreach (string req in ModelManifest.RequiredEspeakFiles)
        {
            File.WriteAllBytes(Path.Combine(espeakDir, req), [1]);
        }

        // Now valid
        TtsEngine.ValidateVoiceDirectoryOrThrow(voiceDir, "model.onnx");
    }

    [Fact]
    public void SanitizeSpeechText_PreventsEmptyOrControlOnlyNativeInputs()
    {
        Assert.Equal("Entendido, control de misión.", TtsEngine.SanitizeSpeechText(null));
        Assert.Equal("Entendido, control de misión.", TtsEngine.SanitizeSpeechText("   \t\r\n  "));
        Assert.Equal("Entendido, control de misión.", TtsEngine.SanitizeSpeechText("... !!! ??? ---"));
        Assert.Equal("¡Atención! ¿Confirmamos 12 kilómetros?", TtsEngine.SanitizeSpeechText("  ¡Atención!\r\n¿Confirmamos\t12 kilómetros?  "));
    }

    [Fact]
    public void VoiceSelector_MapsCapComAndAllKerbalCharactersDistinctly()
    {
        TtsVoiceProfile capCom = VoiceSelector.SelectProfile(SpeakerRole.MissionControl, "CapCom");
        TtsVoiceProfile jeb = VoiceSelector.SelectProfile(SpeakerRole.KerbalPilot, "Jebediah Kerman");
        TtsVoiceProfile val = VoiceSelector.SelectProfile(SpeakerRole.KerbalPilot, "Valentina Kerman");
        TtsVoiceProfile bill = VoiceSelector.SelectProfile(SpeakerRole.KerbalEngineer, "Bill Kerman");
        TtsVoiceProfile bob = VoiceSelector.SelectProfile(SpeakerRole.KerbalScientist, "Bob Kerman");
        TtsVoiceProfile unknown = VoiceSelector.SelectProfile(SpeakerRole.KerbalPilot, "Custom Kerbal");

        Assert.Equal(VoiceSelector.CapComVoiceId, capCom.VoiceId);
        Assert.Equal(VoiceSelector.JebVoiceId, jeb.VoiceId);
        Assert.Equal(VoiceSelector.ValVoiceId, val.VoiceId);
        Assert.Equal(VoiceSelector.SharvardVoiceId, bill.VoiceId);
        Assert.Equal(0, bill.SpeakerId);
        Assert.Equal(VoiceSelector.SharvardVoiceId, bob.VoiceId);
        Assert.Equal(1, bob.SpeakerId);
        Assert.False(string.IsNullOrWhiteSpace(unknown.VoiceId));
        Assert.NotEqual(jeb.VoiceId, val.VoiceId);
        Assert.NotEqual(capCom.VoiceId, jeb.VoiceId);
    }

    [Fact]
    public void TtsEngine_MissingModelsDir_FailsGracefullyWithoutCrash()
    {
        string missingModels = Path.Combine(_tempRoot, "no_models");
        using var engine = new TtsEngine(new TtsOptions(missingModels));
        bool ok = engine.Initialize();

        Assert.False(ok);
        Assert.False(engine.IsReady);
        Assert.False(string.IsNullOrWhiteSpace(engine.InitError));
    }

    [Fact]
    public void OpenVinoTtsNpuProbe_MissingOnnxPath_ReturnsCpuWithReason()
    {
        var probe = new OpenVinoTtsNpuProbe();
        TtsNpuProbeResult res = probe.Probe(Path.Combine(_tempRoot, "missing.onnx"));

        Assert.False(res.NpuSupported);
        Assert.Equal("CPU", res.Device);
        Assert.Contains("not found", res.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void FakeNpuProbe_DocumentsBothNpuSuccessAndCpuFallbackContracts()
    {
        ITtsNpuProbe npuSuccess = new StubProbe(new TtsNpuProbeResult(true, "NPU", string.Empty));
        ITtsNpuProbe cpuFallback = new StubProbe(new TtsNpuProbeResult(false, "CPU", "Dynamic shapes unsupported on NPU"));

        TtsNpuProbeResult r1 = npuSuccess.Probe("dummy.onnx");
        Assert.True(r1.NpuSupported);
        Assert.Equal("NPU", r1.Device);
        Assert.Equal(string.Empty, r1.Reason);

        TtsNpuProbeResult r2 = cpuFallback.Probe("dummy.onnx");
        Assert.False(r2.NpuSupported);
        Assert.Equal("CPU", r2.Device);
        Assert.False(string.IsNullOrWhiteSpace(r2.Reason));
    }

    [Fact]
    public async Task TtsEngine_ConcurrentDisposeVsInitialize_NeverLeaksSemaphoreSlimObjectDisposed()
    {
        string missingModels = Path.Combine(_tempRoot, "no_models_concurrent");

        for (int round = 0; round < 20; round++)
        {
            var engine = new TtsEngine(new TtsOptions(missingModels));
            using var gate = new ManualResetEventSlim(false);
            var tasks = new List<Task>();

            for (int w = 0; w < 4; w++)
            {
                tasks.Add(Task.Run(async () =>
                {
                    gate.Wait();
                    try
                    {
                        await engine.InitializeAsync();
                    }
                    catch (OperationCanceledException)
                    {
                        // Expected on concurrent disposal.
                    }
                    catch (ObjectDisposedException ex)
                    {
                        Assert.NotEqual("System.Threading.SemaphoreSlim", ex.ObjectName);
                        Assert.Equal(typeof(TtsEngine).FullName, ex.ObjectName);
                    }
                }));
            }

            tasks.Add(Task.Run(() =>
            {
                gate.Wait();
                engine.Dispose();
            }));

            gate.Set();
            await Task.WhenAll(tasks);
        }
    }

    private sealed class StubProbe : ITtsNpuProbe
    {
        private readonly TtsNpuProbeResult _result;
        public StubProbe(TtsNpuProbeResult result) => _result = result;
        public TtsNpuProbeResult Probe(string onnxModelPath) => _result;
    }
}
