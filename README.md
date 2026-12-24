# Kerbal Mission Control

Eine Mod für Kerbal Space Program, die Chatterer komplett ersetzt und Funksprüche live über die Intel NPU generiert.

Ein kleiner Begleitprozess startet und schließt automatisch zusammen mit KSP. Während des Flugs liest die Mod Telemetriedaten wie Höhe, Geschwindigkeit, G Kraft, Treibstoff, Crew und CommNet Signal aus. Auf der Intel NPU erzeugt ein lokales Sprachmodell daraus passende Funksprüche auf Deutsch oder Englisch sowie einen spanischen Satz für die Sprachausgabe. Über einen Audiofilter mit Rückwärtssprache, Pitch, Funkbandpass, Rauschen und Quindar Piepton klingt das Ergebnis genau wie die Kerbals aus Chatterer. Unbemannte Sonden senden stattdessen Telemetrie Pings.

Die Oberfläche passt optisch zu ZTheme, bleibt kompakt und lässt sich über die Toolbar öffnen. Untertitel können jederzeit ein oder ausgeblendet und zwischen Deutsch und Englisch umgeschaltet werden.

## Voraussetzungen

1. Kerbal Space Program 1.12.5 oder KSP Retooled 1.13 auf Windows x64
2. Intel Prozessor mit Intel NPU und aktuellem OpenVINO NPU Treiber
3. Installierte `.NET 8` Desktop Runtime
4. Die KSP Mods Harmony, ClickThroughBlocker und ToolbarControl im Ordner `GameData`

## Installation

Unter Releases gibt es zwei Pakete zum Herunterladen.

### Komplettpaket mit Modellen

1. `KerbalMissionControl_v1.0.0_Full.zip` herunterladen
2. Den enthaltenen Ordner `GameData\KerbalMissionControl` direkt in dein KSP Verzeichnis entpacken
3. Falls `GameData\Chatterer` noch vorhanden ist, diesen Ordner löschen
4. KSP starten

### Schlankes Paket ohne Modelle

1. `KerbalMissionControl_v1.0.0_Slim.zip` herunterladen
2. Den enthaltenen Ordner `GameData\KerbalMissionControl` in dein KSP Verzeichnis entpacken
3. Falls `GameData\Chatterer` noch vorhanden ist, diesen Ordner löschen
4. Einmalig `GameData\KerbalMissionControl\SetupModels.cmd` per Doppelklick starten und warten, bis Sprachmodell und Stimmen geladen sind
5. KSP starten

## Nutzung im Spiel

Über das neue Symbol in der Toolbar öffnet sich das Menü. Dort kannst du die Sprache zwischen `DE` und `EN` wechseln, Untertitel ausblenden, Hintergrundfunk sowie Kabinenatmosphäre schalten, die Lautstärke anpassen und das Funkprotokoll aufklappen.

## Selbst bauen

Mit installiertem `.NET 8` SDK lässt sich das Projekt im Hauptordner direkt über `dotnet build KspMissionControl.sln` kompilieren.

## Lizenz

MIT
