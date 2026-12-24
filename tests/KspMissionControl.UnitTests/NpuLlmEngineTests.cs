using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using KspMissionControl.Companion.Inference;
using KspMissionControl.Contracts;
using Xunit;

namespace KspMissionControl.UnitTests;

public sealed class NpuLlmEngineTests : IDisposable
{
    private readonly string _tempRoot;

    public NpuLlmEngineTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "kmc_llm_tests_" + Guid.NewGuid().ToString("N"));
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
            // Ignore temp cleanup errors.
        }
    }

    [Fact]
    public void BuildPrompt_IncludesAllTelemetryContextAndChatMlDelimiters()
    {
        var snap = new TelemetrySnapshot
        {
            VesselName = "Mun Explorer IV",
            BodyName = "Mun",
            Situation = "ORBITING",
            AltitudeM = 45200,
            SpeedMps = 542.3,
            GeeForce = 1.45,
            DynamicPressureKpa = 0.0,
            FuelFraction = 0.62,
            IsManned = true,
            CrewNames = ["Jebediah Kerman", "Bob Kerman"],
            CommNetState = CommNetState.Orange
        };

        string prompt = NpuLlmEngine.BuildPrompt(
            FlightEventType.OrbitAchieved,
            snap,
            SpeakerRole.KerbalPilot,
            "Jebediah Kerman",
            "Circularization burn complete");

        Assert.Contains("<|im_start|>system", prompt);
        Assert.Contains("<|im_start|>user", prompt);
        Assert.EndsWith("<|im_start|>assistant\n", prompt);
        Assert.Contains("Mun Explorer IV", prompt);
        Assert.Contains("Mun", prompt);
        Assert.Contains("ORBITING", prompt);
        Assert.Contains("45200", prompt);
        Assert.Contains("542.3", prompt);
        Assert.Contains("1.45", prompt);
        Assert.Contains("62%", prompt);
        Assert.Contains("Orange", prompt);
        Assert.Contains("Jebediah Kerman", prompt);
        Assert.Contains("Circularization burn complete", prompt);
    }

    [Fact]
    public void LlmResponseParser_ParsesCanonicalThreeLineOutput()
    {
        var snap = new TelemetrySnapshot { VesselName = "Kerbal X", BodyName = "Kerbin" };
        string raw = """
            ```text
            DE: "Booster-Trennung bestätigt, zweite Stufe brennt nominal."
            EN: "Booster separation confirmed, second stage burning nominal."
            ES: "Separación de propulsores confirmada, segunda etapa funcionando perfectamente."
            ```
            <|im_end|>
            """;

        LlmChatterResult parsed = LlmResponseParser.Parse(
            raw,
            DisplayLanguage.De,
            FlightEventType.StageSeparation,
            snap,
            SpeakerRole.MissionControl,
            "CapCom",
            null,
            "NPU",
            cacheHit: true);

        Assert.False(parsed.UsedFallback);
        Assert.Equal("Booster-Trennung bestätigt, zweite Stufe brennt nominal.", parsed.TextDe);
        Assert.Equal("Booster separation confirmed, second stage burning nominal.", parsed.TextEn);
        Assert.Equal("Separación de propulsores confirmada, segunda etapa funcionando perfectamente.", parsed.SpanishText);
        Assert.Equal("NPU", parsed.DeviceUsed);
        Assert.True(parsed.CacheHit);
    }

    [Fact]
    public void LlmResponseParser_SupportsTwoLineFallbackWithoutEmptyFields()
    {
        var snap = new TelemetrySnapshot { VesselName = "Kerbal X", BodyName = "Duna" };
        string raw = "DISPLAY: Orbit achieved around Duna.\nES: Órbita lograda alrededor de Duna, sistemas nominales.";

        LlmChatterResult parsed = LlmResponseParser.Parse(
            raw,
            DisplayLanguage.En,
            FlightEventType.OrbitAchieved,
            snap,
            SpeakerRole.KerbalPilot,
            "Valentina Kerman",
            null,
            "NPU",
            cacheHit: false);

        Assert.True(parsed.UsedFallback);
        Assert.Equal("Orbit achieved around Duna.", parsed.TextEn);
        Assert.False(string.IsNullOrWhiteSpace(parsed.TextDe));
        Assert.NotEqual(parsed.TextEn, parsed.TextDe);
        Assert.Equal("Órbita lograda alrededor de Duna, sistemas nominales.", parsed.SpanishText);
    }

    [Fact]
    public void LlmResponseParser_CapsExcessivelyLongLinesCleanly()
    {
        var snap = new TelemetrySnapshot { VesselName = "Kerbal X", BodyName = "Kerbin" };
        string longText = new string('A', 60) + " " + new string('B', 60) + " " + new string('C', 60);
        string raw = $"DE: {longText}\nEN: Short English line.\nES: Transmisión corta en español para la prueba.";

        LlmChatterResult parsed = LlmResponseParser.Parse(
            raw,
            DisplayLanguage.De,
            FlightEventType.ManualTest,
            snap,
            SpeakerRole.MissionControl,
            "CapCom",
            null,
            "NPU",
            false);

        Assert.True(parsed.TextDe.Length <= LlmResponseParser.MaxLineLength);
    }

    [Fact]
    public void LlmFallbackTemplates_CoversAll24ActiveFlightEvents()
    {
        var snap = new TelemetrySnapshot
        {
            VesselName = "Kerman-7",
            BodyName = "Laythe",
            AltitudeM = 14000,
            GeeForce = 3.2,
            DynamicPressureKpa = 28.5,
            FuelFraction = 0.14
        };

        foreach (FlightEventType evt in Enum.GetValues<FlightEventType>())
        {
            if (evt == FlightEventType.None)
            {
                continue;
            }

            LlmChatterResult res = LlmFallbackTemplates.Generate(evt, snap, SpeakerRole.MissionControl, "CapCom", null);
            Assert.False(string.IsNullOrWhiteSpace(res.TextDe), $"Empty TextDe for {evt}");
            Assert.False(string.IsNullOrWhiteSpace(res.TextEn), $"Empty TextEn for {evt}");
            Assert.False(string.IsNullOrWhiteSpace(res.SpanishText), $"Empty SpanishText for {evt}");
            Assert.NotEqual(res.TextDe, res.TextEn);
            Assert.NotEqual(res.TextEn, res.SpanishText);
        }
    }

    [Fact]
    public async Task NpuLlmEngine_MissingModelDir_FailsGracefullyAndUsesFallback()
    {
        string missingModelDir = Path.Combine(_tempRoot, "does_not_exist");
        string cacheDir = Path.Combine(_tempRoot, "cache");

        using var engine = new NpuLlmEngine(new NpuLlmOptions(missingModelDir, cacheDir));
        bool ok = engine.Initialize();

        Assert.False(ok);
        Assert.False(engine.IsReady);
        Assert.False(string.IsNullOrWhiteSpace(engine.InitError));

        LlmChatterResult res = await engine.GenerateChatterAsync(
            FlightEventType.Launch,
            new TelemetrySnapshot { VesselName = "Explorer", BodyName = "Kerbin" },
            SpeakerRole.KerbalPilot,
            "Jebediah Kerman",
            "Liftoff",
            DisplayLanguage.De);

        Assert.True(res.UsedFallback);
        Assert.False(string.IsNullOrWhiteSpace(res.TextDe));
        Assert.False(string.IsNullOrWhiteSpace(res.TextEn));
        Assert.False(string.IsNullOrWhiteSpace(res.SpanishText));
    }

    [Fact]
    public void LlmResponseParser_HardenedAgainstMalformedLabelsChatMlFencesAndMetaCommentary()
    {
        var snap = new TelemetrySnapshot { VesselName = "Kerbal X", BodyName = "Kerbin" };

        // 1. Empty ES: must never leak literal "ES:" and must fall back cleanly
        LlmChatterResult emptyEs = LlmResponseParser.Parse(
            "DE: Start bestätigt.\nEN: Launch confirmed.\nES:",
            DisplayLanguage.En,
            FlightEventType.Launch,
            snap,
            SpeakerRole.MissionControl,
            "CapCom",
            null,
            "NPU",
            true);
        Assert.True(emptyEs.UsedFallback);
        Assert.DoesNotContain("ES:", emptyEs.SpanishText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(emptyEs.SpanishText, char.IsLetter);

        // 2. Unstripped <|im_start|>assistant / <|im_start|>system / <|im_end|> tokens
        LlmChatterResult chatMlLeak = LlmResponseParser.Parse(
            "<|im_start|>system\nDE: Start bestätigt.\nEN: Launch confirmed.\n<|im_start|>assistant\n<|endoftext|>",
            DisplayLanguage.En,
            FlightEventType.Launch,
            snap,
            SpeakerRole.MissionControl,
            "CapCom",
            null,
            "NPU",
            true);
        Assert.True(chatMlLeak.UsedFallback);
        Assert.DoesNotContain("im_start", chatMlLeak.SpanishText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("assistant", chatMlLeak.SpanishText, StringComparison.OrdinalIgnoreCase);

        // 3. Punctuation-only ES: must be rejected and fall back
        LlmChatterResult punctEs = LlmResponseParser.Parse(
            "DE: Start bestätigt.\nEN: Launch confirmed.\nES: ... !!! ??? ---",
            DisplayLanguage.En,
            FlightEventType.Launch,
            snap,
            SpeakerRole.MissionControl,
            "CapCom",
            null,
            "NPU",
            true);
        Assert.True(punctEs.UsedFallback);
        Assert.Contains(punctEs.SpanishText, char.IsLetter);
        Assert.NotEqual("... !!! ??? ---", punctEs.SpanishText);

        // 4. Markdown bold & numbered/bulleted labels must parse as labeled lines
        LlmChatterResult boldParsed = LlmResponseParser.Parse(
            "**DE:** Booster-Trennung bestätigt, zweite Stufe zündet.\n**EN:** Booster separation confirmed, second stage igniting.\n**ES:** Separación de propulsores confirmada, segunda etapa encendida.",
            DisplayLanguage.De,
            FlightEventType.StageSeparation,
            snap,
            SpeakerRole.MissionControl,
            "CapCom",
            null,
            "NPU",
            true);
        Assert.False(boldParsed.UsedFallback);
        Assert.Equal("Booster-Trennung bestätigt, zweite Stufe zündet.", boldParsed.TextDe);
        Assert.Equal("Booster separation confirmed, second stage igniting.", boldParsed.TextEn);
        Assert.Equal("Separación de propulsores confirmada, segunda etapa encendida.", boldParsed.SpanishText);

        LlmChatterResult numberedParsed = LlmResponseParser.Parse(
            "1. DE: Booster-Trennung bestätigt, zweite Stufe zündet.\n2. EN: Booster separation confirmed, second stage igniting.\n3. ES: Separación de propulsores confirmada, segunda etapa encendida.",
            DisplayLanguage.En,
            FlightEventType.StageSeparation,
            snap,
            SpeakerRole.MissionControl,
            "CapCom",
            null,
            "NPU",
            true);
        Assert.False(numberedParsed.UsedFallback);
        Assert.Equal("Booster-Trennung bestätigt, zweite Stufe zündet.", numberedParsed.TextDe);
        Assert.Equal("Booster separation confirmed, second stage igniting.", numberedParsed.TextEn);
        Assert.Equal("Separación de propulsores confirmada, segunda etapa encendida.", numberedParsed.SpanishText);

        LlmChatterResult parenBoldParsed = LlmResponseParser.Parse(
            "1) **DE**: Booster-Trennung bestätigt.\n2) **EN**: Booster separation confirmed.\n3) **ES**: Separación de etapa confirmada ahora mismo.",
            DisplayLanguage.En,
            FlightEventType.StageSeparation,
            snap,
            SpeakerRole.MissionControl,
            "CapCom",
            null,
            "NPU",
            true);
        Assert.False(parenBoldParsed.UsedFallback);
        Assert.Equal("Booster-Trennung bestätigt.", parenBoldParsed.TextDe);
        Assert.Equal("Booster separation confirmed.", parenBoldParsed.TextEn);

        // 5. Fence language tag (```text) must not leak into SpanishText when ES: omitted
        LlmChatterResult fenceTag = LlmResponseParser.Parse(
            "```text\nDE: Start bestätigt.\nEN: Launch confirmed.\n```",
            DisplayLanguage.En,
            FlightEventType.Launch,
            snap,
            SpeakerRole.MissionControl,
            "CapCom",
            null,
            "NPU",
            true);
        Assert.True(fenceTag.UsedFallback);
        Assert.NotEqual("text", fenceTag.SpanishText);

        // 6. English meta-commentary must never leak into SpanishText
        foreach (string meta in new[] { "Note: Telemetry looks good!", "Explanation: Nominal ascent.", "Translation: Launch confirmed." })
        {
            LlmChatterResult metaRes = LlmResponseParser.Parse(
                $"DE: Start bestätigt.\nEN: Launch confirmed.\n{meta}",
                DisplayLanguage.En,
                FlightEventType.Launch,
                snap,
                SpeakerRole.MissionControl,
                "CapCom",
                null,
                "NPU",
                true);
            Assert.True(metaRes.UsedFallback);
            Assert.NotEqual(meta, metaRes.SpanishText);
        }

        // 7. All-empty labels must fall back cleanly
        LlmChatterResult allEmpty = LlmResponseParser.Parse(
            "DE:\nEN:\nES:",
            DisplayLanguage.De,
            FlightEventType.Launch,
            snap,
            SpeakerRole.MissionControl,
            "CapCom",
            null,
            "NPU",
            true);
        Assert.True(allEmpty.UsedFallback);
        Assert.False(string.IsNullOrWhiteSpace(allEmpty.TextDe));
        Assert.False(string.IsNullOrWhiteSpace(allEmpty.TextEn));
        Assert.False(string.IsNullOrWhiteSpace(allEmpty.SpanishText));
    }

    [Fact]
    public void LlmFallbackTemplates_UnderGermanLocale_UsesDotDecimalInEnglishText()
    {
        CultureInfo original = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
            var snap = new TelemetrySnapshot
            {
                VesselName = "Mun Explorer",
                BodyName = "Mun",
                AltitudeM = 45200,
                GeeForce = 6.4
            };

            LlmChatterResult meco = LlmFallbackTemplates.Generate(
                FlightEventType.Meco, snap, SpeakerRole.MissionControl, "CapCom", null);
            Assert.Contains("45.2 km", meco.TextEn);
            Assert.DoesNotContain("45,2", meco.TextEn);

            LlmChatterResult reentry = LlmFallbackTemplates.Generate(
                FlightEventType.HardReentry, snap, SpeakerRole.MissionControl, "CapCom", null);
            Assert.Contains("6.4 Gs", reentry.TextEn);
            Assert.DoesNotContain("6,4", reentry.TextEn);
        }
        finally
        {
            CultureInfo.CurrentCulture = original;
        }
    }

    [Fact]
    public async Task NpuLlmEngine_ConcurrentDisposeVsGenerate_NeverLeaksSemaphoreSlimObjectDisposed()
    {
        string missingModelDir = Path.Combine(_tempRoot, "missing_concurrent");
        string cacheDir = Path.Combine(_tempRoot, "cache_concurrent");
        var snap = new TelemetrySnapshot { VesselName = "Explorer", BodyName = "Kerbin" };

        for (int round = 0; round < 20; round++)
        {
            var engine = new NpuLlmEngine(new NpuLlmOptions(missingModelDir, cacheDir));
            using var gate = new ManualResetEventSlim(false);
            var tasks = new List<Task>();

            for (int w = 0; w < 4; w++)
            {
                tasks.Add(Task.Run(async () =>
                {
                    gate.Wait();
                    try
                    {
                        await engine.GenerateChatterAsync(
                            FlightEventType.Launch,
                            snap,
                            SpeakerRole.MissionControl,
                            "CapCom",
                            null,
                            DisplayLanguage.En);
                    }
                    catch (OperationCanceledException)
                    {
                        // Expected on concurrent disposal.
                    }
                    catch (ObjectDisposedException ex)
                    {
                        Assert.NotEqual("System.Threading.SemaphoreSlim", ex.ObjectName);
                        Assert.Equal(typeof(NpuLlmEngine).FullName, ex.ObjectName);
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

    [Fact]
    public void LlmResponseParser_StripsUnmatchedMarkdownAndStrayQuotePunctuation()
    {
        var snap = new TelemetrySnapshot { VesselName = "Kerbal X", BodyName = "Kerbin" };
        string raw =
            "DE: \"Start bestätigt\",\n" +
            "EN: No worries, all good\",\n" +
            "ES: **Separación de etapa confirmada ahora.**";

        LlmChatterResult r1 = LlmResponseParser.Parse(
            raw, DisplayLanguage.De, FlightEventType.StageSeparation, snap,
            SpeakerRole.MissionControl, "CapCom", null, "NPU", true);

        Assert.DoesNotContain("\"", r1.TextDe);
        Assert.DoesNotContain("\",", r1.TextDe);
        Assert.DoesNotContain("\",", r1.TextEn);
        Assert.DoesNotContain("**", r1.SpanishText);
        Assert.Equal("Start bestätigt", r1.TextDe);
        Assert.Equal("No worries, all good", r1.TextEn);
        Assert.Equal("Separación de etapa confirmada ahora.", r1.SpanishText);

        string raw2 =
            "DE: Start bestätigt**\n" +
            "EN: **Launch confirmed.\n" +
            "ES: __Encendido de motores completamente nominal.__";

        LlmChatterResult r2 = LlmResponseParser.Parse(
            raw2, DisplayLanguage.En, FlightEventType.Launch, snap,
            SpeakerRole.MissionControl, "CapCom", null, "NPU", true);

        Assert.Equal("Start bestätigt", r2.TextDe);
        Assert.Equal("Launch confirmed.", r2.TextEn);
        Assert.Equal("Encendido de motores completamente nominal.", r2.SpanishText);

        // Inline markdown bold/italics emitted by live NPU must also be stripped cleanly
        string rawInline =
            "DE: *Jebediah*, **Höhe** bei 92000m, **Geschwindigkeit** stabil.\n" +
            "EN: *Jebediah*, **Alt** = 92000m, **Speed** = 2265 m/s.\n" +
            "ES: *Jebediah* confirma **órbita** estable a gran altitud.";

        LlmChatterResult r3 = LlmResponseParser.Parse(
            rawInline, DisplayLanguage.De, FlightEventType.IdleChatter, snap,
            SpeakerRole.KerbalPilot, "Jebediah Kerman", null, "NPU", true);

        Assert.DoesNotContain("*", r3.TextDe);
        Assert.DoesNotContain("*", r3.TextEn);
        Assert.DoesNotContain("*", r3.SpanishText);
        Assert.Equal("Jebediah, Höhe bei 92000m, Geschwindigkeit stabil.", r3.TextDe);
        Assert.Equal("Jebediah, Alt = 92000m, Speed = 2265 m/s.", r3.TextEn);
    }

    [Fact]
    public void LlmResponseParser_RejectsPurelyEnglishInDeLabel_WhileKeepingGermanWithKspTerms()
    {
        var snap = new TelemetrySnapshot { VesselName = "Kerbal X", BodyName = "Kerbin" };

        // Purely English DE line differing from EN must fall back to German template
        string driftedRaw =
            "DE: Kept busy with orbital maneuvers, fuel efficiency high.\n" +
            "EN: Mission control confirms stable orbit, performance optimal.\n" +
            "ES: Control de misión confirma órbita estable sobre el planeta.";

        LlmChatterResult drifted = LlmResponseParser.Parse(
            driftedRaw, DisplayLanguage.De, FlightEventType.IdleChatter, snap,
            SpeakerRole.KerbalPilot, "Jebediah Kerman", null, "NPU", true);

        Assert.True(drifted.UsedFallback);
        Assert.NotEqual("Kept busy with orbital maneuvers, fuel efficiency high.", drifted.TextDe);

        // Legitimate German with KSP terms/vessel names must NOT be rejected
        string legitimateDe =
            "DE: Max-Q auf Kerbal X, Status stabil.\n" +
            "EN: Passing Max-Q on Kerbal X, status stable.\n" +
            "ES: Atravesando máxima presión dinámica en Kerbal X sin problemas.";

        LlmChatterResult kept = LlmResponseParser.Parse(
            legitimateDe, DisplayLanguage.De, FlightEventType.MaxQ, snap,
            SpeakerRole.MissionControl, "CapCom", null, "NPU", true);

        Assert.False(kept.UsedFallback);
        Assert.Equal("Max-Q auf Kerbal X, Status stabil.", kept.TextDe);
    }

    [Fact]
    public void BuildPrompt_IdleChatterVariation_RotatesTopicsAndIncludesAvoidanceHint()
    {
        var snap = new TelemetrySnapshot { VesselName = "Kerbal X", BodyName = "Kerbin", Situation = "ORBITING" };
        string p0 = NpuLlmEngine.BuildPrompt(FlightEventType.IdleChatter, snap, SpeakerRole.KerbalPilot, "Jebediah Kerman", null, variationIndex: 0, recentUtteranceHint: null);
        string p1 = NpuLlmEngine.BuildPrompt(FlightEventType.IdleChatter, snap, SpeakerRole.KerbalPilot, "Jebediah Kerman", null, variationIndex: 1, recentUtteranceHint: "Cabin check nominal");

        Assert.NotEqual(p0, p1);
        Assert.Contains("Topic Focus #1", p0);
        Assert.Contains("Topic Focus #2", p1);
        Assert.Contains("Cabin check nominal", p1);
    }

    [Fact]
    public void LlmResponseParser_ReproducesAndFixesEvidenceManifestDefects_ValentinaCapComJeb()
    {
        // Case 1: Valentina_Orbit (evidence_manifest.json:581-583) — mid-line ", pairs + trailing Body: prompt leakage
        var valSnap = new TelemetrySnapshot { VesselName = "Kerbal X", BodyName = "Kerbin", Situation = "ORBITING", AltitudeM = 92000 };
        string valentinaRaw =
            "DE: Gefangen im Orbit!\", Verwundete Flugkörper\", Body: Valentina Kerman\n" +
            "EN: Caught in orbit!\", Wounded spacecraft\", Body: Valentina Kerman\n" +
            "ES: Rescatado en órbita!\", Creado por accidente\", Body: Valentina Kerman";

        LlmChatterResult valRes = LlmResponseParser.Parse(
            valentinaRaw, DisplayLanguage.De, FlightEventType.OrbitAchieved, valSnap,
            SpeakerRole.KerbalPilot, "Valentina Kerman", null, "NPU", true);

        Assert.DoesNotContain("\",", valRes.TextDe);
        Assert.DoesNotContain("\",", valRes.TextEn);
        Assert.DoesNotContain("\",", valRes.SpanishText);
        Assert.DoesNotContain("Body:", valRes.TextDe, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Body:", valRes.TextEn, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Body:", valRes.SpanishText, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("Gefangen im Orbit! Verwundete Flugkörper", valRes.TextDe);
        Assert.Equal("Caught in orbit! Wounded spacecraft", valRes.TextEn);
        Assert.Equal("Rescatado en órbita! Creado por accidente", valRes.SpanishText);

        // Case 2: CapCom_Orbit (evidence_manifest.json:466) — German text emitted under EN:
        var capSnap = new TelemetrySnapshot { VesselName = "Proxima", BodyName = "Kerbin", Situation = "ORBITING", AltitudeM = 12000, SpeedMps = 620 };
        string capComRaw =
            "DE: CapCom: Stabiler Orbit um Kerbin in 12 km Höhe erfolgreich erreicht.\n" +
            "EN: Probe erreicht orbitale Stationierung, Geschwindigkeit beträgt 620 m/s.\n" +
            "ES: Proxima alcanzó la órbita y su velocidad es de 620 m/s.";

        LlmChatterResult capRes = LlmResponseParser.Parse(
            capComRaw, DisplayLanguage.De, FlightEventType.OrbitAchieved, capSnap,
            SpeakerRole.MissionControl, "CapCom", null, "NPU", true);

        Assert.True(capRes.UsedFallback);
        Assert.Equal("CapCom: Stabiler Orbit um Kerbin in 12 km Höhe erfolgreich erreicht.", capRes.TextDe);
        Assert.Equal("Proxima alcanzó la órbita y su velocidad es de 620 m/s.", capRes.SpanishText);
        Assert.DoesNotContain("erreicht", capRes.TextEn, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("beträgt", capRes.TextEn, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Geschwindigkeit", capRes.TextEn, StringComparison.OrdinalIgnoreCase);

        // Case 3: Jeb_Launch (evidence_manifest.json:524) — single-token snake_case identifier in EN:
        var jebSnap = new TelemetrySnapshot { VesselName = "Kerbal X", BodyName = "Kerbin", Situation = "FLYING" };
        string jebRaw =
            "DE: Jebediah Kerman: Startsequenz auf Kerbal X aktiv, Triebwerke auf vollem Schub.\n" +
            "EN: Jeb_KerbalX_Flying\n" +
            "ES: El Kerbal X está volando con Jebediah Kerman en el control.";

        LlmChatterResult jebRes = LlmResponseParser.Parse(
            jebRaw, DisplayLanguage.De, FlightEventType.Launch, jebSnap,
            SpeakerRole.KerbalPilot, "Jebediah Kerman", null, "NPU", true);

        Assert.True(jebRes.UsedFallback);
        Assert.NotEqual("Jeb_KerbalX_Flying", jebRes.TextEn);
        Assert.DoesNotContain("_", jebRes.TextEn);
        Assert.True(jebRes.TextEn.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length >= 2);
        Assert.Equal("Jebediah Kerman: Startsequenz auf Kerbal X aktiv, Triebwerke auf vollem Schub.", jebRes.TextDe);
        Assert.Equal("El Kerbal X está volando con Jebediah Kerman en el control.", jebRes.SpanishText);
    }

    [Fact]
    public void LlmResponseParser_SanitizesPromptLeakageRejectsDriftAndPreservesLegitimateKspTerms()
    {
        var snap = new TelemetrySnapshot { VesselName = "Kerbal X", BodyName = "Minmus", Situation = "ORBITING" };

        // Full-line prompt leakage & CommNet= leakage must fall back or strip cleanly
        string promptLeakRaw =
            "DE: Body: Minmus, Situation: ORBITING\n" +
            "EN: Vessel: Kerbal X, Speaker: Jebediah Kerman\n" +
            "ES: Telemetry: Alt=15000m, CommNet=Green";

        LlmChatterResult leaked = LlmResponseParser.Parse(
            promptLeakRaw, DisplayLanguage.En, FlightEventType.IdleChatter, snap,
            SpeakerRole.KerbalPilot, "Jebediah Kerman", null, "NPU", true);

        Assert.True(leaked.UsedFallback);
        Assert.DoesNotContain("Body:", leaked.TextDe, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Vessel:", leaked.TextEn, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Telemetry:", leaked.SpanishText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("CommNet=", leaked.SpanishText, StringComparison.OrdinalIgnoreCase);

        // English/German drift in ES: and Spanish drift in EN: must fall back cleanly
        string crossLangRaw =
            "DE: Control de misión confirma órbita estable sobre Mun.\n" +
            "EN: Separación de etapa confirmada sin problemas.\n" +
            "ES: Mission control confirms stable orbit, engines nominal.";

        LlmChatterResult drifted = LlmResponseParser.Parse(
            crossLangRaw, DisplayLanguage.En, FlightEventType.OrbitAchieved, snap,
            SpeakerRole.MissionControl, "CapCom", null, "NPU", true);

        Assert.True(drifted.UsedFallback);
        Assert.DoesNotContain("misión", drifted.TextDe, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Separación", drifted.TextEn, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("engines", drifted.SpanishText, StringComparison.OrdinalIgnoreCase);

        // Snake-case & single-word rejection across DE, EN, ES
        string singleTokenRaw =
            "DE: Jeb_Mun_Orbit\n" +
            "EN: Nominal\n" +
            "ES: Valentina_Duna_MECO";

        LlmChatterResult tokens = LlmResponseParser.Parse(
            singleTokenRaw, DisplayLanguage.De, FlightEventType.OrbitAchieved, snap,
            SpeakerRole.KerbalPilot, "Jebediah Kerman", null, "NPU", true);

        Assert.True(tokens.UsedFallback);
        Assert.DoesNotContain("_", tokens.TextDe);
        Assert.DoesNotContain("_", tokens.SpanishText);
        Assert.True(tokens.TextEn.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length >= 2);

        // Legitimate KSP terms & vessel names MUST NOT be false-rejected in DE, EN, or ES
        string legitimateKsp =
            "DE: Jeb und Valentina melden Max-Q und MECO auf Kerbal X über Mun und Minmus.\n" +
            "EN: Jeb and Valentina confirm Max-Q and MECO on Kerbal X en route to Duna.\n" +
            "ES: Jeb y Valentina confirman Max-Q y MECO en Kerbal X rumbo hacia Duna.";

        LlmChatterResult kept = LlmResponseParser.Parse(
            legitimateKsp, DisplayLanguage.En, FlightEventType.MaxQ, snap,
            SpeakerRole.KerbalPilot, "Jebediah Kerman", null, "NPU", true);

        Assert.False(kept.UsedFallback);
        Assert.Equal("Jeb und Valentina melden Max-Q und MECO auf Kerbal X über Mun und Minmus.", kept.TextDe);
        Assert.Equal("Jeb and Valentina confirm Max-Q and MECO on Kerbal X en route to Duna.", kept.TextEn);
        Assert.Equal("Jeb y Valentina confirman Max-Q y MECO en Kerbal X rumbo hacia Duna.", kept.SpanishText);
    }

    [Fact]
    public void LlmResponseParser_SplitsBrTagsAndStripsInlineLabelsAndSimpleHtml()
    {
        var snap = new TelemetrySnapshot { VesselName = "Kerbal X", BodyName = "Kerbin", Situation = "ORBITING", AltitudeM = 92000 };

        // Case 1: Exact residual defect observed in live NPU Valentina_Orbit output
        string rawCase1 = "DE: Stabiler Orbit.\nEN: Mission accomplished, <br>ES: Mission acabado";
        LlmChatterResult res1 = LlmResponseParser.Parse(
            rawCase1, DisplayLanguage.De, FlightEventType.OrbitAchieved, snap,
            SpeakerRole.KerbalPilot, "Valentina Kerman", null, "NPU", true);

        Assert.False(res1.UsedFallback);
        Assert.Equal("Stabiler Orbit.", res1.TextDe);
        Assert.Equal("Mission accomplished", res1.TextEn);
        Assert.Equal("Mission acabado", res1.SpanishText);
        Assert.DoesNotContain("<br", res1.TextDe, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<br", res1.TextEn, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<br", res1.SpanishText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("ES:", res1.TextEn, StringComparison.Ordinal);
        Assert.DoesNotContain("DE:", res1.TextEn, StringComparison.Ordinal);
        Assert.DoesNotContain("EN:", res1.TextEn, StringComparison.Ordinal);

        // Case 2: Inline EN + <br> + ES with missing DE line
        string rawCase2 = "EN: Mission accomplished, <br>ES: Órbita estable.";
        LlmChatterResult res2 = LlmResponseParser.Parse(
            rawCase2, DisplayLanguage.En, FlightEventType.OrbitAchieved, snap,
            SpeakerRole.KerbalPilot, "Valentina Kerman", null, "NPU", true);

        Assert.True(res2.UsedFallback); // DE line was omitted, so DE falls back to template
        Assert.Equal("Mission accomplished", res2.TextEn);
        Assert.Equal("Órbita estable.", res2.SpanishText);
        Assert.DoesNotContain("<br", res2.TextDe, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<br", res2.TextEn, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<br", res2.SpanishText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("ES:", res2.TextEn, StringComparison.Ordinal);
        Assert.DoesNotContain("DE:", res2.TextEn, StringComparison.Ordinal);
        Assert.DoesNotContain("EN:", res2.TextEn, StringComparison.Ordinal);

        // Case 3a: Case-insensitive <BR />, <br/> on a single line with stray simple HTML tags
        string rawCase3 =
            "DE: <b>Stabiler Orbit</b> erreicht.<BR />" +
            "EN: <i>Mission accomplished</i>.<br/>" +
            "ES: <p>Órbita estable</p> sobre el planeta.";
        LlmChatterResult res3 = LlmResponseParser.Parse(
            rawCase3, DisplayLanguage.De, FlightEventType.OrbitAchieved, snap,
            SpeakerRole.KerbalPilot, "Valentina Kerman", null, "NPU", true);

        Assert.False(res3.UsedFallback);
        Assert.Equal("Stabiler Orbit erreicht.", res3.TextDe);
        Assert.Equal("Mission accomplished.", res3.TextEn);
        Assert.Equal("Órbita estable sobre el planeta.", res3.SpanishText);
        Assert.DoesNotContain("<", res3.TextDe);
        Assert.DoesNotContain("<", res3.TextEn);
        Assert.DoesNotContain("<", res3.SpanishText);

        // Case 3b: Trailing inline DE:/EN:/ES: without <br> must be stripped cleanly by SanitizeLine
        string rawCase3b =
            "DE: Stabiler Orbit erreicht, EN: Leaked inline English\n" +
            "EN: Mission accomplished, ES: Leaked inline Spanish\n" +
            "ES: Órbita estable sobre el planeta, DE: Leaked inline German";
        LlmChatterResult res3b = LlmResponseParser.Parse(
            rawCase3b, DisplayLanguage.De, FlightEventType.OrbitAchieved, snap,
            SpeakerRole.KerbalPilot, "Valentina Kerman", null, "NPU", true);

        Assert.False(res3b.UsedFallback);
        Assert.Equal("Stabiler Orbit erreicht", res3b.TextDe);
        Assert.Equal("Mission accomplished", res3b.TextEn);
        Assert.Equal("Órbita estable sobre el planeta", res3b.SpanishText);
        Assert.DoesNotContain("EN:", res3b.TextDe, StringComparison.Ordinal);
        Assert.DoesNotContain("ES:", res3b.TextEn, StringComparison.Ordinal);
        Assert.DoesNotContain("DE:", res3b.SpanishText, StringComparison.Ordinal);
    }
}
