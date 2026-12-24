@echo off
setlocal
echo Lade Sprachmodell und Stimmen fuer Kerbal Mission Control herunter...
"%~dp0PluginData\Companion\KspMissionControl.Companion.exe" --setup --models-dir "%~dp0PluginData\Companion\models" --cache-dir "%~dp0PluginData\Companion\ov_cache"
if errorlevel 1 (
    echo Fehler beim Herunterladen der Modelle. Bitte Internetverbindung und .NET 8 Runtime pruefen.
    pause
    exit /b 1
)
echo Fertig. Du kannst KSP jetzt starten.
pause
