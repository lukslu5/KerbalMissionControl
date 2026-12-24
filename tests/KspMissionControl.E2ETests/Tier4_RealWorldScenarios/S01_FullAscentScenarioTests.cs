using KspMissionControl.E2ETests.Infrastructure;
using Xunit;

namespace KspMissionControl.E2ETests.Tier4_RealWorldScenarios;

[Trait("Tier", "Tier4")]
[Trait("Feature", "F16")]
public sealed class S01_FullAscentScenarioTests
{
    [Fact]
    public async Task T4_S01_FullCrewedAscent_LaunchToOrbit_ProducesAuthenticChatterAndSubtitles()
    {
        await using var companion = await CompanionHarness.StartServeAsync();
        var health = await companion.Client.GetHealthAsync();
        Assert.True(health.Ready);
        Assert.Equal("NPU", health.LlmDevice, ignoreCase: true);

        await companion.Client.PostConfigAsync(new CompanionConfigUpdateDto
        {
            Language = "de",
            IdleChatterEnabled = false,
            AmbienceEnabled = false,
            MasterVolume = 1.0f,
            VoiceVolume = 1.0f
        });

        string[] crew = ["Jebediah Kerman", "Valentina Kerman"];
        var phases = new (string Event, string Sit, double Alt, double Speed, double G, double Q)[]
        {
            ("Launch", "FLYING", 250, 85, 1.8, 12.0),
            ("MaxQ", "FLYING", 12500, 460, 2.5, 38.4),
            ("StageSeparation", "FLYING", 34000, 1180, 1.4, 2.1),
            ("Meco", "SUB_ORBITAL", 68000, 2120, 0.2, 0.0),
            ("OrbitAchieved", "ORBITING", 82000, 2285, 0.0, 0.0)
        };

        var allSubs = new List<SubtitleItemDto>();
        long cursor = 0;

        for (int i = 0; i < phases.Length; i++)
        {
            if (i == 3)
            {
                await companion.Client.PostConfigAsync(new CompanionConfigUpdateDto
                {
                    Language = "en",
                    IdleChatterEnabled = false,
                    AmbienceEnabled = false
                });
            }

            var p = phases[i];
            var snap = ContractValidator.CreateSampleTelemetry(
                vesselName: "Kerbal X Ascent",
                bodyName: "Kerbin",
                situation: p.Sit,
                altitudeM: p.Alt,
                speedMps: p.Speed,
                geeForce: p.G,
                dynamicPressureKpa: p.Q,
                isManned: true,
                crewNames: crew,
                commNetState: "Green",
                signalStrength: 0.98);

            await companion.Client.PostTelemetryAsync(snap);
            await companion.Client.PostEventAsync(new FlightEventRequestDto
            {
                EventType = p.Event,
                TelemetrySnapshot = snap,
                Details = $"Ascent phase {p.Event}"
            });

            var subs = await companion.Client.WaitForNewSubtitlesAsync(cursor, 1, TimeSpan.FromSeconds(45));
            allSubs.AddRange(subs);
            cursor = subs[^1].Id;
            await Task.Delay(3200);
        }

        Assert.True(allSubs.Count >= 4, $"Expected >= 4 chronological ascent subtitles, got {allSubs.Count}.");
        Assert.Contains(allSubs, s => s.DisplayLanguage.Equals("de", StringComparison.OrdinalIgnoreCase) && s.TextDisplay == s.TextDe);
        Assert.Contains(allSubs, s => s.DisplayLanguage.Equals("en", StringComparison.OrdinalIgnoreCase) && s.TextDisplay == s.TextEn);
        Assert.All(allSubs, s => Assert.False(string.IsNullOrWhiteSpace(s.SpanishText)));

        var wavs = await companion.WaitForWavFilesAsync(4, TimeSpan.FromSeconds(20));
        var speechReports = new List<SpectralReport>();
        foreach (var wav in wavs)
        {
            var rep = await SpectralAnalyzer.AnalyzeFileAsync(wav);
            if (rep.VoicedFrameRatio < 0.10)
                continue;

            speechReports.Add(rep);
            Assert.True(rep.BandEnergy300To3000 >= 0.80, $"Ascent WAV '{wav}' passband {rep.BandEnergy300To3000:P1} < 80%");
            Assert.InRange(rep.ActiveRmsDbfs, -25.0, -14.0);
            Assert.Equal(0, rep.ClippedSampleRuns);
            Assert.True(rep.IntroQuindar.Detected, $"Missing intro Quindar in '{wav}'");
            Assert.True(rep.OutroQuindar.Detected, $"Missing outro Quindar in '{wav}'");
            Assert.True(
                rep.IntroQuindar.PeakHz - rep.OutroQuindar.PeakHz >= 25.0,
                $"Expected Intro ({rep.IntroQuindar.PeakHz:F1} Hz) > Outro ({rep.OutroQuindar.PeakHz:F1} Hz) by >= 25 Hz in '{wav}'.");
        }
        Assert.True(speechReports.Count >= 4, $"Expected >= 4 voiced speech WAVs during ascent, found {speechReports.Count}.");
    }
}
