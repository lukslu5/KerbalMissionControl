# KerbalMissionControl

## English

Chatterer replacement for Kerbal Space Program that generates local radio chatter on the Intel NPU. Starts and closes automatically with KSP, needs no internet, and keeps everything inside GameData without writing to AppData.

### What it does

A local C# companion process talks to KSP over a local socket, generates short mission control and crew lines with a local Qwen2.5 1.5B model on the Intel NPU, and converts them to reversed Kerbal audio with radio static and beep effects. Flight events like staging, orbit insertion, reentry, landing, or random part failures trigger matching announcements.

### Requirements

* Kerbal Space Program 1.12.x on Windows x64
* Intel Core Ultra with Intel NPU and current NPU driver
* About 1.5 GB free disk space for the full package

### Installation

1. Download KerbalMissionControl_v1.0.0_Full.zip from the Releases page
2. Extract it so the folder `GameData\KerbalMissionControl` sits inside your KSP directory
3. Start KSP

If you downloaded KerbalMissionControl_v1.0.0_Slim.zip instead, extract it into your KSP directory first and then run `GameData\KerbalMissionControl\SetupModels.cmd` before starting KSP to download the OpenVINO models into `GameData\KerbalMissionControl\PluginData\Companion\models`.

### Usage

Click the KMC icon in the stock toolbar during flight or at the Space Center to adjust volume, chatter interval, subtitle language DE or EN, cabin ambience, or trigger a test radio call. Text subtitles can be hidden in the settings.

## Deutsch

Chatterer Ersatz für Kerbal Space Program, der lokalen Funkverkehr auf der Intel NPU erzeugt. Startet und schließt automatisch mit KSP, braucht kein Internet und legt alles komplett in GameData ab, ohne Dateien in AppData zu schreiben.

### Was die Mod macht

Ein lokaler C# Companion Prozess verbindet sich per lokalem Socket mit KSP, erzeugt kurze Funksprüche für Mission Control und Crew über ein lokales Qwen2.5 1.5B Modell auf der Intel NPU und wandelt diese in rückwärts abgespielte Kerbal Sprache mit Funkrauschen und Pieptönen um. Flugereignisse wie Stufentrennung, Orbit, Wiedereintritt, Landung oder zufällige Defekte lösen passende Durchsagen aus.

### Voraussetzungen

* Kerbal Space Program 1.12.x unter Windows x64
* Intel Core Ultra mit Intel NPU und aktuellem NPU Treiber
* Etwa 1.5 GB freier Speicherplatz für das Komplettpaket

### Installation

1. KerbalMissionControl_v1.0.0_Full.zip von der Releases Seite herunterladen
2. So entpacken, dass der Ordner `GameData\KerbalMissionControl` im KSP Hauptverzeichnis liegt
3. KSP starten

Falls stattdessen KerbalMissionControl_v1.0.0_Slim.zip heruntergeladen wurde, nach dem Entpacken und vor dem Start von KSP einmal `GameData\KerbalMissionControl\SetupModels.cmd` ausführen, damit die OpenVINO Modelle nach `GameData\KerbalMissionControl\PluginData\Companion\models` geladen werden.

### Nutzung

Im Flug oder im Space Center auf das KMC Icon in der Toolbar klicken, um Lautstärke, Funkintervall, Untertitelsprache DE oder EN und Kabinenrauschen einzustellen oder einen Testfunkspruch auszulösen. Die Texteinblendung lässt sich in den Einstellungen ausblenden.

## License

MIT
