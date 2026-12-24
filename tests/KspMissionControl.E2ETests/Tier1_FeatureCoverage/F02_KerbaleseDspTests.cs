using System.Text.Json;
using KspMissionControl.E2ETests.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace KspMissionControl.E2ETests.Tier1_FeatureCoverage;

[Trait("Tier", "Tier1")]
[Trait("Feature", "F02")]
public sealed class F02_KerbaleseDspTests
{
    private readonly ITestOutputHelper _output;

    public F02_KerbaleseDspTests(ITestOutputHelper output) => _output = output;
    private sealed record ManifestEntry(
        string RelativePath,
        long Length,
        string Sha256,
        string ExpectedRole,
        double MinDurationSec,
        double MaxDurationSec,
        double ExpectedPassbandRatio300To3000);

    [Fact]
    [Trait("Category", "SelfCheck")]
    public async Task T1_F02_ReferenceAudio_MatchesSpectralBaseline()
    {
        var refDir = TestEnvironment.RequireReferenceAudioDir();
        var manifestPath = Path.Combine(refDir, "manifest.json");
        Assert.True(File.Exists(manifestPath), $"Missing manifest.json at '{manifestPath}'.");

        var entries = JsonSerializer.Deserialize<List<ManifestEntry>>(
            await File.ReadAllTextAsync(manifestPath),
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true });

        Assert.NotNull(entries);
        Assert.Equal(9, entries!.Count);

        foreach (var entry in entries)
        {
            var fullPath = Path.Combine(refDir, entry.RelativePath);
            Assert.True(File.Exists(fullPath), $"Missing reference clip '{entry.RelativePath}'.");
            Assert.Equal(entry.Length, new FileInfo(fullPath).Length);
            Assert.Equal(entry.Sha256, ProtectedBaselineVerifier.ComputeSha256Hex(fullPath), ignoreCase: true);

            var meta = await SpectralAnalyzer.ProbeAsync(fullPath);
            Assert.Equal("vorbis", meta.CodecName, ignoreCase: true);
            Assert.InRange(meta.DurationSec, entry.MinDurationSec, entry.MaxDurationSec);

            var report = await SpectralAnalyzer.AnalyzeFileAsync(fullPath);
            if (entry.ExpectedPassbandRatio300To3000 > 0)
            {
                Assert.True(
                    report.BandEnergy300To3000 >= entry.ExpectedPassbandRatio300To3000,
                    $"{entry.RelativePath} passband 300-3000Hz={report.BandEnergy300To3000:P1} < {entry.ExpectedPassbandRatio300To3000:P1}");
            }

            if (entry.ExpectedRole == "QuindarIntro")
                Assert.InRange(report.PeakFrequencyHz, 2300.0, 2650.0);

            if (entry.ExpectedRole is "CapCom" or "CapsuleMale" or "CapsuleFemale")
            {
                Assert.True(
                    report.ReversalAsymmetryRatio >= 0.80,
                    $"{entry.RelativePath} ReversalAsymmetryRatio={report.ReversalAsymmetryRatio:F3} < 0.80");
            }
        }
    }

    [Fact]
    public async Task T1_F02_CapComOutput_MatchesBandpassAndRolloff()
    {
        await using var companion = await CompanionHarness.StartServeAsync();
        var snap = ContractValidator.CreateSampleTelemetry(
            isManned: false,
            crewNames: [],
            situation: "ORBITING",
            altitudeM: 95000);
        await companion.Client.PostTelemetryAsync(snap);
        await companion.Client.PostEventAsync(new FlightEventRequestDto
        {
            EventType = "OrbitAchieved",
            TelemetrySnapshot = snap,
            Details = "Mission Control orbital insertion confirmation"
        });

        await companion.Client.WaitForNewSubtitlesAsync(0, 1, TimeSpan.FromSeconds(45));
        var wavs = await companion.WaitForWavFilesAsync(1, TimeSpan.FromSeconds(15));

        var reports = new List<SpectralReport>();
        foreach (var wav in wavs)
            reports.Add(await SpectralAnalyzer.AnalyzeFileAsync(wav));

        SpectralReport? speechReport = reports.FirstOrDefault(r => r.VoicedFrameRatio >= 0.10 && r.DurationSec >= 1.2);
        string diag = string.Join("; ", reports.Select(r => $"Dur={r.DurationSec:F2}s,Voiced={r.VoicedFrameRatio:F3},F0={r.EstimatedF0Hz:F1},300-3k={r.BandEnergy300To3000:F3}"));
        Assert.True(speechReport != null, $"No CapCom speech report matched (Voiced>=0.10, Dur>=1.2): [{diag}]");
        Assert.True(speechReport!.BandEnergy300To3000 >= 0.85, $"CapCom 300-3000Hz ratio={speechReport.BandEnergy300To3000:P1} < 85%");
        Assert.True(speechReport.BandEnergyLt300 < 0.05, $"CapCom <300Hz energy={speechReport.BandEnergyLt300:P1} >= 5%");
        Assert.True(speechReport.HighFreqRolloffDb >= 15.0, $"CapCom >3500Hz rolloff={speechReport.HighFreqRolloffDb:F1} dB < 15 dB");
        Assert.True(speechReport.BandEnergyGt5k < 0.015, $"CapCom >5kHz energy={speechReport.BandEnergyGt5k:P2} too high");
    }

    [Fact]
    public async Task T1_F02_KerbalVoice_Exhibits3To5SemitoneShiftOverCapCom()
    {
        await using var companion = await CompanionHarness.StartServeAsync();
        await companion.Client.PostConfigAsync(new CompanionConfigUpdateDto
        {
            Language = "de",
            IdleChatterEnabled = false,
            AmbienceEnabled = false,
            MasterVolume = 1.0f,
            VoiceVolume = 1.0f
        });

        long cursor = 0;

        var capComSnap = ContractValidator.CreateSampleTelemetry(isManned: false, crewNames: [], situation: "ORBITING");
        await companion.Client.PostTelemetryAsync(capComSnap);

        var capComSubs = new List<SubtitleItemDto>();
        foreach (var evt in new[] { "MaxQ", "Meco", "OrbitEscaped", "SoiChanged", "Recovery", "Liftoff", "StageSeparation" })
        {
            await companion.Client.PostEventAsync(new FlightEventRequestDto
            {
                EventType = evt,
                TelemetrySnapshot = capComSnap,
                Details = $"CapCom {evt} telemetry check"
            });
            var batch = await companion.Client.WaitForNewSubtitlesAsync(cursor, 1, TimeSpan.FromSeconds(45));
            capComSubs.AddRange(batch);
            cursor = batch[^1].Id;
        }

        var jebSnap = ContractValidator.CreateSampleTelemetry(isManned: true, crewNames: ["Jebediah Kerman"], situation: "FLYING", altitudeM: 18000);
        await companion.Client.PostTelemetryAsync(jebSnap);

        var jebSubs = new List<SubtitleItemDto>();
        foreach (var evt in new[] { "Launch", "OrbitAchieved", "Landing", "Docking", "Undocking" })
        {
            await companion.Client.PostEventAsync(new FlightEventRequestDto
            {
                EventType = evt,
                TelemetrySnapshot = jebSnap,
                Details = $"Jebediah {evt} status report"
            });
            var batch = await companion.Client.WaitForNewSubtitlesAsync(cursor, 1, TimeSpan.FromSeconds(45));
            jebSubs.AddRange(batch);
            cursor = batch[^1].Id;
        }

        Assert.Contains(capComSubs, s => string.Equals(s.SpeakerRole, "MissionControl", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(jebSubs, s => ContractValidator.IsKerbalRole(s.SpeakerRole));

        var allWavs = await companion.WaitForWavFilesAsync(capComSubs.Count + jebSubs.Count, TimeSpan.FromSeconds(30));

        static string? FindWavById(IReadOnlyList<string> wavs, long id)
        {
            string prefix = $"{id:D6}_";
            return wavs.FirstOrDefault(w => Path.GetFileName(w).StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
        }

        // CapCom (~130 Hz male voice + 6th-order 350 Hz Butterworth HPF) has lower baseline YIN voiced ratio than higher-pitched Kerbal voices.
        var capComReports = new List<SpectralReport>();
        var capComAllDiag = new List<string>();
        foreach (var sub in capComSubs)
        {
            if (!string.Equals(sub.SpeakerRole, "MissionControl", StringComparison.OrdinalIgnoreCase))
                continue;
            var wav = FindWavById(allWavs, sub.Id);
            if (wav is null)
                continue;
            var rep = await SpectralAnalyzer.AnalyzeFileAsync(wav);
            capComAllDiag.Add($"{sub.EventType}:V={rep.VoicedFrameRatio:F3}/F0={rep.EstimatedF0Hz:F1}");
            if (rep.VoicedFrameRatio >= 0.06 && rep.EstimatedF0Hz > 0)
                capComReports.Add(rep);
        }

        var jebReports = new List<SpectralReport>();
        var jebAllDiag = new List<string>();
        foreach (var sub in jebSubs)
        {
            if (!ContractValidator.IsKerbalRole(sub.SpeakerRole))
                continue;
            var wav = FindWavById(allWavs, sub.Id);
            if (wav is null)
                continue;
            var rep = await SpectralAnalyzer.AnalyzeFileAsync(wav);
            jebAllDiag.Add($"{sub.EventType}:V={rep.VoicedFrameRatio:F3}/F0={rep.EstimatedF0Hz:F1}");
            if (rep.VoicedFrameRatio >= 0.10 && rep.EstimatedF0Hz > 0)
                jebReports.Add(rep);
        }

        Assert.True(
            capComReports.Count >= 4,
            $"Expected >= 4 voiced CapCom reports (VoicedFrameRatio >= 0.06), got {capComReports.Count} out of {capComSubs.Count} subtitles: [{string.Join(", ", capComAllDiag)}].");
        Assert.True(
            jebReports.Count >= 4,
            $"Expected >= 4 voiced Jeb reports (VoicedFrameRatio >= 0.10), got {jebReports.Count} out of {jebSubs.Count} subtitles: [{string.Join(", ", jebAllDiag)}].");

        static double Median(IEnumerable<double> values)
        {
            var sorted = values.OrderBy(v => v).ToArray();
            int mid = sorted.Length / 2;
            return sorted.Length % 2 == 1
                ? sorted[mid]
                : (sorted[mid - 1] + sorted[mid]) * 0.5;
        }

        double capF0 = Median(capComReports.Select(r => r.EstimatedF0Hz));
        double jebF0 = Median(jebReports.Select(r => r.EstimatedF0Hz));
        double semitoneDelta = 12.0 * Math.Log2(jebF0 / capF0);

        _output.WriteLine(
            $"T1_F02 CapMedianF0={capF0:F1} Hz (n={capComReports.Count}: [{string.Join(", ", capComReports.Select(r => $"{r.EstimatedF0Hz:F1}"))}]), " +
            $"JebMedianF0={jebF0:F1} Hz (n={jebReports.Count}: [{string.Join(", ", jebReports.Select(r => $"{r.EstimatedF0Hz:F1}"))}]), " +
            $"semitoneDelta={semitoneDelta:F2} st");

        Assert.True(
            semitoneDelta is >= 4.6 and <= 8.6,
            $"Expected Kerbal voice median pitch shift (+4.6..+8.6 st) over CapCom. CapMedianF0={capF0:F1} Hz (n={capComReports.Count}), JebMedianF0={jebF0:F1} Hz (n={jebReports.Count}), semitoneDelta={semitoneDelta:F2} st");
    }

    [Fact]
    public async Task T1_F02_KerbalSpeech_ExhibitsReversalEnvelopeAsymmetry()
    {
        await using var companion = await CompanionHarness.StartServeAsync();
        await companion.Client.PostConfigAsync(new CompanionConfigUpdateDto
        {
            Language = "de",
            IdleChatterEnabled = false,
            AmbienceEnabled = false,
            MasterVolume = 1.0f,
            VoiceVolume = 1.0f
        });

        var snap = ContractValidator.CreateSampleTelemetry(isManned: true, crewNames: ["Jebediah Kerman"]);
        await companion.Client.PostTelemetryAsync(snap);

        // StageSeparation on rotationIndex=0 routes to KerbalPilot, and Launch/OrbitAchieved are crew-primary events.
        var kerbalEvents = new (string EventType, string Details)[]
        {
            ("StageSeparation", "Booster stage separation confirmed"),
            ("Launch", "Main engine ignition and liftoff"),
            ("OrbitAchieved", "Orbital insertion burn complete")
        };

        var subs = new List<SubtitleItemDto>();
        long cursor = 0;
        foreach (var (eventType, details) in kerbalEvents)
        {
            await companion.Client.PostEventAsync(new FlightEventRequestDto
            {
                EventType = eventType,
                TelemetrySnapshot = snap,
                Details = details
            });
            var batch = await companion.Client.WaitForNewSubtitlesAsync(cursor, 1, TimeSpan.FromSeconds(45));
            subs.AddRange(batch);
            cursor = batch[^1].Id;
        }

        Assert.Equal(3, subs.Count);
        Assert.All(subs, s => Assert.True(
            ContractValidator.IsKerbalRole(s.SpeakerRole),
            $"Expected Kerbal speaker role for {s.EventType}, got {s.SpeakerRole}."));

        var wavs = await companion.WaitForWavFilesAsync(3, TimeSpan.FromSeconds(30));
        Assert.Equal(3, wavs.Count);

        var speechReports = new List<SpectralReport>();
        foreach (var w in wavs)
        {
            var rep = await SpectralAnalyzer.AnalyzeFileAsync(w);
            Assert.True(
                rep.VoicedFrameRatio >= 0.10 && rep.DurationSec >= 1.2,
                $"Expected voiced Kerbal speech clip '{Path.GetFileName(w)}' (Voiced={rep.VoicedFrameRatio:F3}, Dur={rep.DurationSec:F2}s).");
            Assert.True(
                rep.ReversalAsymmetryRatio >= 0.80,
                $"Expected every Kerbal speech clip '{Path.GetFileName(w)}' to meet Chatterer baseline reversal asymmetry >= 0.80, got {rep.ReversalAsymmetryRatio:F3}");
            speechReports.Add(rep);
        }

        double maxAsymmetry = speechReports.Max(r => r.ReversalAsymmetryRatio);
        _output.WriteLine(
            $"T1_F02 ReversalAsymmetry ratios=[{string.Join(", ", speechReports.Select(r => $"{r.ReversalAsymmetryRatio:F3}"))}], max={maxAsymmetry:F3}");
        Assert.True(
            maxAsymmetry >= 1.05,
            $"Expected at least one Kerbalese clip to exhibit clear reversal syllable envelope asymmetry >= 1.05, got max={maxAsymmetry:F3} ([{string.Join(", ", speechReports.Select(r => $"{r.ReversalAsymmetryRatio:F3}"))}]).");

        var refCapcom = await SpectralAnalyzer.DecodeMono44100Async(
            Path.Combine(TestEnvironment.RequireReferenceAudioDir(), "chatter", "apollo11", "capcom", "capcom_01.ogg"));
        foreach (var w in wavs)
        {
            var genSamples = await SpectralAnalyzer.DecodeMono44100Async(w);
            double xcorr = SpectralAnalyzer.CrossCorrelationMax(genSamples, refCapcom);
            Assert.True(xcorr < 0.25, $"Generated clip '{Path.GetFileName(w)}' cross-correlation against raw reference should be < 0.25, got {xcorr:F3}");
        }
    }

    [Fact]
    public async Task T1_F02_SpeechRmsAndPeak_MatchChattererLoudness()
    {
        await using var companion = await CompanionHarness.StartServeAsync();
        var snap = ContractValidator.CreateSampleTelemetry(isManned: true, crewNames: ["Jebediah Kerman"]);
        await companion.Client.PostTelemetryAsync(snap);
        await companion.Client.PostEventAsync(new FlightEventRequestDto
        {
            EventType = "Meco",
            TelemetrySnapshot = snap,
            Details = "Main engine cutoff"
        });

        await companion.Client.WaitForNewSubtitlesAsync(0, 1, TimeSpan.FromSeconds(45));
        var wavs = await companion.WaitForWavFilesAsync(1, TimeSpan.FromSeconds(15));
        var report = await SpectralAnalyzer.AnalyzeFileAsync(wavs[0]);

        Assert.InRange(report.ActiveRmsDbfs, -25.0, -14.0);
        Assert.True(report.PeakDbfs <= 0.0, $"Peak exceeded 0 dBFS: {report.PeakDbfs:F2} dBFS");
        Assert.Equal(0, report.ClippedSampleRuns);
        Assert.InRange(report.ActiveDutyCycle, 0.30, 0.98);
    }

    [Fact]
    public async Task T1_F02_CrewedClip_HasIntro2524AndOutro2475QuindarTones()
    {
        await using var companion = await CompanionHarness.StartServeAsync();
        var snap = ContractValidator.CreateSampleTelemetry(isManned: true, crewNames: ["Jebediah Kerman"]);
        await companion.Client.PostTelemetryAsync(snap);
        await companion.Client.PostEventAsync(new FlightEventRequestDto
        {
            EventType = "Launch",
            TelemetrySnapshot = snap,
            Details = "Launch clearance confirmed"
        });

        await companion.Client.WaitForNewSubtitlesAsync(0, 1, TimeSpan.FromSeconds(45));
        var wavs = await companion.WaitForWavFilesAsync(1, TimeSpan.FromSeconds(15));
        var report = await SpectralAnalyzer.AnalyzeFileAsync(wavs[0]);

        Assert.True(report.IntroQuindar.Detected, $"Intro Quindar tone (~2524 Hz) not detected. Peak={report.IntroQuindar.PeakHz:F1} Hz, Conc={report.IntroQuindar.ConcentrationRatio:F2}");
        Assert.InRange(report.IntroQuindar.PeakHz, 2470.0, 2560.0);
        Assert.True(report.IntroQuindar.ConcentrationRatio >= 0.65, $"Intro Quindar concentration {report.IntroQuindar.ConcentrationRatio:F2} < 0.65");

        Assert.True(report.OutroQuindar.Detected, $"Outro Quindar tone (~2475 Hz) not detected. Peak={report.OutroQuindar.PeakHz:F1} Hz, Conc={report.OutroQuindar.ConcentrationRatio:F2}");
        Assert.InRange(report.OutroQuindar.PeakHz, 2420.0, 2510.0);
        Assert.True(report.OutroQuindar.ConcentrationRatio >= 0.65, $"Outro Quindar concentration {report.OutroQuindar.ConcentrationRatio:F2} < 0.65");

        Assert.True(
            report.IntroQuindar.PeakHz - report.OutroQuindar.PeakHz >= 25.0,
            $"Expected Intro ({report.IntroQuindar.PeakHz:F1} Hz) > Outro ({report.OutroQuindar.PeakHz:F1} Hz) by >= 25 Hz");
    }
}
