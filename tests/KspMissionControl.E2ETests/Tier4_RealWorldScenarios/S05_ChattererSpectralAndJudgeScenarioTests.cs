using System.Text.RegularExpressions;
using KspMissionControl.E2ETests.Infrastructure;
using Xunit;

namespace KspMissionControl.E2ETests.Tier4_RealWorldScenarios;

[Trait("Tier", "Tier4")]
[Trait("Feature", "F16")]
public sealed class S05_ChattererSpectralAndJudgeScenarioTests
{
    [Fact]
    public async Task T4_S05_ChattererParity_SpectralComparisonAndEvidenceBundleExport()
    {
        var refDir = TestEnvironment.RequireReferenceAudioDir();
        var refFiles = new (string Rel, string Cat)[]
        {
            (@"chatter\quindar_01.ogg", "QuindarIntro"),
            (@"chatter\quindar_02.ogg", "QuindarOutro"),
            (@"chatter\voidnoise.ogg", "RadioStatic"),
            (@"chatter\apollo11\capcom\capcom_01.ogg", "CapCom"),
            (@"chatter\apollo11\capsule\capsule_01.ogg", "CapsuleMale"),
            (@"chatter\valentina\capsuleF\capsule_01.ogg", "CapsuleFemale"),
            (@"beeps\3beeps.ogg", "ProbeBeeps"),
            (@"sstv\sstv_01.ogg", "ProbeSstv"),
            (@"AAE\background\ch0cchi__alien-ship-idle.ogg", "SpacecraftAmbience")
        };

        var referenceClips = new List<EvidenceReferenceClip>();
        foreach (var (rel, cat) in refFiles)
        {
            var m = await SpectralAnalyzer.AnalyzeFileAsync(Path.Combine(refDir, rel));
            referenceClips.Add(new EvidenceReferenceClip { File = rel, Category = cat, Metrics = m });
        }

        await using var companion = await CompanionHarness.StartServeAsync();
        var health = await companion.Client.GetHealthAsync();
        Assert.Equal("NPU", health.LlmDevice, ignoreCase: true);

        await companion.Client.PostConfigAsync(new CompanionConfigUpdateDto
        {
            Language = "de",
            IdleChatterEnabled = false,
            AmbienceEnabled = false,
            MasterVolume = 1.0f,
            VoiceVolume = 1.0f
        });

        var scenarios = new (string Tag, string Event, TelemetrySnapshotDto Snap)[]
        {
            ("CapCom_Orbit", "OrbitAchieved", ContractValidator.CreateSampleTelemetry(isManned: false, crewNames: [], situation: "ORBITING")),
            ("Jeb_Launch", "Launch", ContractValidator.CreateSampleTelemetry(isManned: true, crewNames: ["Jebediah Kerman"], situation: "FLYING")),
            ("Valentina_Orbit", "OrbitAchieved", ContractValidator.CreateSampleTelemetry(isManned: true, crewNames: ["Valentina Kerman"], situation: "ORBITING", altitudeM: 92000)),
            ("Jeb_Orange_Reentry", "LowFuel", ContractValidator.CreateSampleTelemetry(isManned: true, crewNames: ["Jebediah Kerman"], commNetState: "Orange", signalStrength: 0.2)),
            ("Probe_Ping", "ScienceTransmission", ContractValidator.CreateSampleTelemetry(isManned: false, crewNames: [], bodyName: "Duna", commNetState: "Green"))
        };

        var generatedClips = new List<EvidenceGeneratedClip>();
        long cursor = 0;
        int wavCursor = 0;

        foreach (var sc in scenarios)
        {
            await companion.Client.PostTelemetryAsync(sc.Snap);
            await companion.Client.PostEventAsync(new FlightEventRequestDto
            {
                EventType = sc.Event,
                TelemetrySnapshot = sc.Snap,
                Details = sc.Tag
            });

            var subs = await companion.Client.WaitForNewSubtitlesAsync(cursor, 1, TimeSpan.FromSeconds(45));
            cursor = subs[^1].Id;
            AssertSubtitleClean(subs[^1], sc.Tag);
            var wavs = await companion.WaitForWavFilesAsync(wavCursor + 1, TimeSpan.FromSeconds(15));
            var latestWav = wavs[^1];
            wavCursor = wavs.Count;

            var rep = await SpectralAnalyzer.AnalyzeFileAsync(latestWav);
            generatedClips.Add(new EvidenceGeneratedClip
            {
                ScenarioTag = sc.Tag,
                WavPath = latestWav,
                Speaker = subs[^1].Speaker,
                SpeakerRole = subs[^1].SpeakerRole,
                CommNetState = subs[^1].CommNetState,
                DisplayLanguage = subs[^1].DisplayLanguage,
                TextDe = subs[^1].TextDe,
                TextEn = subs[^1].TextEn,
                SpanishText = subs[^1].SpanishText,
                TtsDevice = health.TtsDevice,
                Metrics = rep
            });

            await Task.Delay(3200);
        }

        var capClip = generatedClips.Single(c => c.ScenarioTag == "CapCom_Orbit");
        var jebClip = generatedClips.Single(c => c.ScenarioTag == "Jeb_Launch");
        var valClip = generatedClips.Single(c => c.ScenarioTag == "Valentina_Orbit");
        var probeClip = generatedClips.Single(c => c.ScenarioTag == "Probe_Ping");

        Assert.Equal("MissionControl", capClip.SpeakerRole, ignoreCase: true);
        Assert.Equal("Jebediah Kerman", jebClip.Speaker);
        Assert.Equal("Valentina Kerman", valClip.Speaker);
        Assert.Equal("Probe", probeClip.SpeakerRole, ignoreCase: true);
        Assert.True(
            Math.Abs(valClip.Metrics.EstimatedF0Hz - jebClip.Metrics.EstimatedF0Hz) >= 10.0 ||
            Math.Abs(valClip.Metrics.SpectralCentroidHz - jebClip.Metrics.SpectralCentroidHz) >= 50.0,
            $"Jeb ({jebClip.Metrics.EstimatedF0Hz:F1} Hz / {jebClip.Metrics.SpectralCentroidHz:F0} Hz) and Valentina ({valClip.Metrics.EstimatedF0Hz:F1} Hz / {valClip.Metrics.SpectralCentroidHz:F0} Hz) should differ in pitch/timbre.");

        var speechClips = generatedClips.Where(c => c.ScenarioTag is "CapCom_Orbit" or "Jeb_Launch" or "Valentina_Orbit").ToArray();
        double minPassband = speechClips.Min(c => c.Metrics.BandEnergy300To3000);
        double maxSub300 = speechClips.Max(c => c.Metrics.BandEnergyLt300);
        double minRolloff = speechClips.Min(c => c.Metrics.HighFreqRolloffDb);
        bool allQuindarOk = speechClips.All(c =>
            c.Metrics.IntroQuindar.Detected &&
            c.Metrics.OutroQuindar.Detected &&
            (c.Metrics.IntroQuindar.PeakHz - c.Metrics.OutroQuindar.PeakHz >= 25.0));

        var rows = new List<EvidenceComparisonRow>
        {
            new()
            {
                Dimension = "Bandpass_300_3000Hz_Ratio",
                ChattererBaseline = "0.862 - 0.996",
                KmcMeasured = minPassband,
                Threshold = ">= 0.80",
                Passed = minPassband >= 0.80
            },
            new()
            {
                Dimension = "Sub300Hz_Attenuation_Ratio",
                ChattererBaseline = "< 0.030",
                KmcMeasured = maxSub300,
                Threshold = "< 0.05",
                Passed = maxSub300 < 0.05
            },
            new()
            {
                Dimension = "HighFreq_Rolloff_Gt3500Hz_dB",
                ChattererBaseline = ">= 15.0 dB",
                KmcMeasured = minRolloff,
                Threshold = ">= 12.0 dB",
                Passed = minRolloff >= 12.0
            },
            new()
            {
                Dimension = "Quindar_Intro_Outro_Detected",
                ChattererBaseline = "2524 / 2475 Hz",
                KmcMeasured = allQuindarOk ? 1.0 : 0.0,
                Threshold = "== 1.0 (all speech clips)",
                Passed = allQuindarOk
            }
        };

        bool allPassed = rows.All(r => r.Passed);
        var manifest = new EvidenceManifest
        {
            FfprobeVersion = await SpectralAnalyzer.GetFfprobeVersionAsync(),
            ReferenceClips = referenceClips,
            GeneratedClips = generatedClips,
            ReferenceComparisonTable = rows,
            AllChecksPassed = allPassed
        };

        var (mPath, rPath) = EvidenceBundleWriter.WriteBundle(TestEnvironment.EvidenceDir, manifest);
        Assert.True(File.Exists(mPath));
        Assert.True(File.Exists(rPath));
        Assert.True(allPassed, $"One or more Chatterer spectral parity gates failed. Inspect '{rPath}'.");
    }

    private static readonly Regex SnakeCaseTokenRegex = new(
        @"(?:^|\s)[\p{L}\p{N}]+(?:_[\p{L}\p{N}]+)+(?:\p{P}*)?(?=\s|$)",
        RegexOptions.Compiled);

    private static readonly Regex PromptLeakageRegex = new(
        @"(?:^|[\s,;|]+)(?:(?:Body|Vessel|Speaker|Situation|Telemetry)\s*:|CommNet\s*=)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex InlineLanguageTagRegex = new(
        @"\b(?:DE|EN|ES)\s*:",
        RegexOptions.Compiled);

    private static readonly HashSet<string> GermanDriftWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "der", "das", "den", "dem", "ein", "eine", "und", "oder", "aber", "nicht", "ist", "sind",
        "auf", "mit", "von", "vom", "zum", "zur", "über", "für", "erreicht", "beträgt",
        "geschwindigkeit", "triebwerke", "stufentrennung", "umlaufbahn", "bodenkontrolle",
        "treibstoff", "wiedereintritt", "bestätigt", "abgeschlossen", "flugkörper", "orbitale", "stationierung"
    };

    private static void AssertSubtitleClean(SubtitleItemDto sub, string scenarioTag)
    {
        bool requireSpanish = !sub.IsProbePing;
        var fields = new List<(string Name, string Value)>
        {
            ("TextDe", sub.TextDe),
            ("TextEn", sub.TextEn)
        };
        if (requireSpanish)
            fields.Add(("SpanishText", sub.SpanishText));

        foreach (var (name, value) in fields)
        {
            Assert.False(string.IsNullOrWhiteSpace(value), $"[{scenarioTag}] {name} must not be empty.");
            Assert.DoesNotContain("\",", value);
            Assert.DoesNotContain(",\"", value);
            Assert.DoesNotContain("**", value);
            Assert.False(
                value.Contains("<br", StringComparison.OrdinalIgnoreCase),
                $"[{scenarioTag}] {name} contains HTML <br> tag: '{value}'");
            Assert.False(
                InlineLanguageTagRegex.IsMatch(value),
                $"[{scenarioTag}] {name} contains inline language tag: '{value}'");
            Assert.False(
                PromptLeakageRegex.IsMatch(value),
                $"[{scenarioTag}] {name} contains prompt-field leakage: '{value}'");
            Assert.False(
                SnakeCaseTokenRegex.IsMatch(value),
                $"[{scenarioTag}] {name} contains snake_case identifier token: '{value}'");
            Assert.True(
                value.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length >= 2,
                $"[{scenarioTag}] {name} must contain >= 2 words: '{value}'");
        }

        Assert.NotEqual(sub.TextDe.Trim(), sub.TextEn.Trim(), StringComparer.OrdinalIgnoreCase);

        Assert.False(
            sub.TextEn.Any(c => c is 'ä' or 'ö' or 'ü' or 'ß' or 'Ä' or 'Ö' or 'Ü'),
            $"[{scenarioTag}] TextEn contains German diacritics: '{sub.TextEn}'");

        var enTokens = Regex.Split(sub.TextEn, @"[^\p{L}]+").Where(t => !string.IsNullOrEmpty(t)).ToArray();
        Assert.False(
            enTokens.Any(t => GermanDriftWords.Contains(t)),
            $"[{scenarioTag}] TextEn exhibits German language drift: '{sub.TextEn}'");
    }
}
