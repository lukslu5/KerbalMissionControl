[CmdletBinding()]
param(
    [string]$TargetGameDataDir = "",
    [string]$KspRootDir = "C:\Program Files (x86)\Steam\steamapps\common\Kerbal Space Program",
    [switch]$RemoveChatterer,
    [string]$VerifyProtectedBaseline = "",
    [string]$Configuration = "Release",
    [switch]$SkipBuild,
    [switch]$EnsureModels
)

$ErrorActionPreference = "Stop"
$ProgressPreference = "SilentlyContinue"

$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path

$KspRootDir = [System.IO.Path]::GetFullPath($ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($KspRootDir))

if ([string]::IsNullOrWhiteSpace($TargetGameDataDir)) {
    $TargetGameDataDir = Join-Path $KspRootDir "GameData"
}
else {
    $TargetGameDataDir = [System.IO.Path]::GetFullPath($ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($TargetGameDataDir))
    if (-not $PSBoundParameters.ContainsKey("KspRootDir")) {
        $KspRootDir = Split-Path -Parent $TargetGameDataDir
    }
}

if (-not [string]::IsNullOrWhiteSpace($VerifyProtectedBaseline)) {
    $VerifyProtectedBaseline = [System.IO.Path]::GetFullPath($ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($VerifyProtectedBaseline))
}

$KspReferenceRoot = "C:\Program Files (x86)\Steam\steamapps\common\Kerbal Space Program"
if (-not (Test-Path (Join-Path $KspRootDir "KSP_x64_Data\Managed\Assembly-CSharp.dll")) -and (Test-Path $KspReferenceRoot)) {
    $KspBuildDir = $KspReferenceRoot
}
else {
    $KspBuildDir = $KspRootDir
}

# Pre-flight check: do not overwrite live KSP binaries while KSP_x64 is running
if ($TargetGameDataDir.StartsWith($KspReferenceRoot, [System.StringComparison]::OrdinalIgnoreCase)) {
    $runningKsp = Get-Process -Name "KSP_x64" -ErrorAction SilentlyContinue
    if ($runningKsp) {
        throw "KSP_x64 is currently running. Close Kerbal Space Program before installing KerbalMissionControl."
    }
}

$BridgeCsproj = Join-Path $RepoRoot "src\KspMissionControl.Bridge\KspMissionControl.Bridge.csproj"
$CompanionCsproj = Join-Path $RepoRoot "src\KspMissionControl.Companion\KspMissionControl.Companion.csproj"
$NuGetConfig = Join-Path $RepoRoot "nuget.config"

$BridgeBinDir = Join-Path $RepoRoot "src\KspMissionControl.Bridge\bin\$Configuration\net472"
$CompanionPublishDir = Join-Path $RepoRoot "src\KspMissionControl.Companion\bin\$Configuration\net8.0\win-x64\publish"
$SourceTexturesDir = Join-Path $RepoRoot "assets\Textures"

if (-not $SkipBuild) {
    Write-Host "[KMC Install] Building KspMissionControl.Bridge ($Configuration)..."
    $bridgeAssets = Join-Path $RepoRoot "src\KspMissionControl.Bridge\obj\project.assets.json"
    $companionAssets = Join-Path $RepoRoot "src\KspMissionControl.Companion\obj\project.assets.json"

    if (-not (Test-Path $bridgeAssets) -or -not (Test-Path $companionAssets)) {
        $tempAppData = Join-Path $RepoRoot "artifacts\nuget_appdata"
        New-Item -ItemType Directory -Force -Path $tempAppData | Out-Null
        $prevAppData = $env:APPDATA
        try {
            $env:APPDATA = $tempAppData
            $localNuGetCache = Join-Path $env:USERPROFILE ".nuget\packages"
            $restoreArgs = @("restore", (Join-Path $RepoRoot "KspMissionControl.sln"), "--configfile", $NuGetConfig, "-p:NuGetAudit=false")
            if (Test-Path $localNuGetCache) {
                $restoreArgs += @("--source", $localNuGetCache)
            }
            & dotnet @restoreArgs
            if ($LASTEXITCODE -ne 0) {
                throw "dotnet restore failed with exit code $LASTEXITCODE"
            }
        }
        finally {
            $env:APPDATA = $prevAppData
            if (Test-Path $tempAppData) {
                Remove-Item -Recurse -Force $tempAppData -ErrorAction SilentlyContinue
            }
        }
    }

    & dotnet build $BridgeCsproj -c $Configuration "--no-restore" "-m:1" "--disable-build-servers" "-p:UseSharedCompilation=false" "-p:NuGetAudit=false" "-p:KspDir=$KspBuildDir"
    if ($LASTEXITCODE -ne 0) {
        throw "Building KspMissionControl.Bridge failed with exit code $LASTEXITCODE"
    }

    Write-Host "[KMC Install] Publishing KspMissionControl.Companion ($Configuration, win-x64)..."
    & dotnet publish $CompanionCsproj -c $Configuration -r win-x64 --self-contained false "--no-restore" "-m:1" "--disable-build-servers" "-p:UseSharedCompilation=false" "-p:NuGetAudit=false"
    if ($LASTEXITCODE -ne 0) {
        throw "Publishing KspMissionControl.Companion failed with exit code $LASTEXITCODE"
    }
}

$BridgeDll = Join-Path $BridgeBinDir "KspMissionControl.Bridge.dll"
$ContractsDll = Join-Path $BridgeBinDir "KspMissionControl.Contracts.dll"
$CompanionExe = Join-Path $CompanionPublishDir "KspMissionControl.Companion.exe"

if (-not (Test-Path $BridgeDll)) { throw "Missing Bridge DLL: $BridgeDll" }
if (-not (Test-Path $ContractsDll)) { throw "Missing Contracts DLL: $ContractsDll" }
if (-not (Test-Path $CompanionExe)) { throw "Missing Companion EXE: $CompanionExe" }
if (-not (Test-Path (Join-Path $SourceTexturesDir "kmc_icon_38.png"))) { throw "Missing icon kmc_icon_38.png" }
if (-not (Test-Path (Join-Path $SourceTexturesDir "kmc_icon_24.png"))) { throw "Missing icon kmc_icon_24.png" }

$ModRoot = Join-Path $TargetGameDataDir "KerbalMissionControl"
$PluginsDest = Join-Path $ModRoot "Plugins"
$ForbiddenTopLevelCompanion = Join-Path $ModRoot "Companion"
$CompanionDest = Join-Path $ModRoot "PluginData\Companion"
$LegacyTexturesDir = Join-Path $ModRoot "Textures"
$TexturesDest = Join-Path $ModRoot "PluginData\Textures"

New-Item -ItemType Directory -Force -Path $TargetGameDataDir | Out-Null

# Ensure clean staging layout (and remove any stale top-level Companion or Textures folder)
if (Test-Path $ForbiddenTopLevelCompanion) {
    Remove-Item -Recurse -Force $ForbiddenTopLevelCompanion
}
if (Test-Path $LegacyTexturesDir) {
    Remove-Item -Recurse -Force $LegacyTexturesDir
}
if (Test-Path $PluginsDest) {
    Remove-Item -Recurse -Force $PluginsDest
}
if (Test-Path $CompanionDest) {
    Get-ChildItem -LiteralPath $CompanionDest -Force |
        Where-Object { $_.Name -notin @("models", "ov_cache") } |
        Remove-Item -Recurse -Force
}
else {
    New-Item -ItemType Directory -Force -Path $CompanionDest | Out-Null
}
if (Test-Path $TexturesDest) {
    Remove-Item -Recurse -Force $TexturesDest
}

New-Item -ItemType Directory -Force -Path $PluginsDest | Out-Null
New-Item -ItemType Directory -Force -Path $TexturesDest | Out-Null

# 1. Stage ONLY Bridge + Contracts DLLs into Plugins\
Copy-Item -Path $BridgeDll -Destination (Join-Path $PluginsDest "KspMissionControl.Bridge.dll") -Force
Copy-Item -Path $ContractsDll -Destination (Join-Path $PluginsDest "KspMissionControl.Contracts.dll") -Force

# 2. Stage published Companion into PluginData\Companion\ (isolated from KSP AssemblyLoader)
Copy-Item -Path (Join-Path $CompanionPublishDir "*") -Destination $CompanionDest -Recurse -Force

# 3. Stage PNG textures into PluginData\Textures\ (isolated from KSP Retooled TexturePipeline)
Copy-Item -Path (Join-Path $SourceTexturesDir "kmc_icon_38.png") -Destination (Join-Path $TexturesDest "kmc_icon_38.png") -Force
Copy-Item -Path (Join-Path $SourceTexturesDir "kmc_icon_24.png") -Destination (Join-Path $TexturesDest "kmc_icon_24.png") -Force

# 4. Validate staged layout & zero duplicate/forbidden DLLs
if (Test-Path $ForbiddenTopLevelCompanion) {
    throw "Staging invariant violated: top-level Companion directory must not exist at $ForbiddenTopLevelCompanion"
}
if (Test-Path $LegacyTexturesDir) {
    throw "Staging invariant violated: Textures directory outside PluginData must not exist at $LegacyTexturesDir"
}

$pluginDlls = Get-ChildItem -Path $PluginsDest -Filter "*.dll" -File | Select-Object -ExpandProperty Name | Sort-Object
$expectedPlugins = @("KspMissionControl.Bridge.dll", "KspMissionControl.Contracts.dll")
if (($pluginDlls -join ",") -ne ($expectedPlugins -join ",")) {
    throw "Plugins directory contains unexpected DLLs: [$($pluginDlls -join ', ')]. Expected ONLY [$($expectedPlugins -join ', ')]."
}

$forbiddenModDlls = @("ClickThroughBlocker.dll", "ToolbarControl.dll", "0Harmony.dll")
$allModDlls = Get-ChildItem -Path $ModRoot -Filter "*.dll" -Recurse -File
foreach ($dll in $allModDlls) {
    if ($forbiddenModDlls -contains $dll.Name) {
        throw "Forbidden duplicate mod DLL staged inside KerbalMissionControl: $($dll.FullName)"
    }

    $relative = $dll.FullName.Substring($ModRoot.Length).TrimStart('\', '/')
    $segments = $relative -split '[\\/]'
    if ($segments -notcontains "PluginData") {
        if ($dll.Name -notin $expectedPlugins) {
            throw "Unexpected DLL outside PluginData: $($dll.FullName)"
        }
    }
}

$ddsFiles = Get-ChildItem -Path $TexturesDest -Filter "*.dds" -Recurse -File
if ($ddsFiles.Count -gt 0) {
    throw "Forbidden .dds texture files found in $TexturesDest"
}

Write-Host "[KMC Install] Staged KerbalMissionControl cleanly to $ModRoot"

if ($EnsureModels) {
    $stagedExe    = Join-Path $CompanionDest "KspMissionControl.Companion.exe"
    $stagedModels = Join-Path $CompanionDest "models"
    $stagedCache  = Join-Path $CompanionDest "ov_cache"
    Write-Host "[KMC Install] Ensuring models & NPU cache inside $CompanionDest ..."
    & $stagedExe --setup --models-dir $stagedModels --cache-dir $stagedCache
    if ($LASTEXITCODE -ne 0) {
        throw "Companion --setup failed with exit code $LASTEXITCODE"
    }
}

# 5. Optional Chatterer removal (idempotent)
if ($RemoveChatterer) {
    $chattererDir = Join-Path $TargetGameDataDir "Chatterer"
    if (Test-Path $chattererDir) {
        Remove-Item -Recurse -Force $chattererDir
        Write-Host "[KMC Install] Removed $chattererDir"
    }

    $leftoverItems = Get-ChildItem -Path $TargetGameDataDir -Filter "*Chatterer*" -Recurse -Force -ErrorAction SilentlyContinue
    foreach ($item in $leftoverItems) {
        if (Test-Path $item.FullName) {
            Remove-Item -Recurse -Force $item.FullName
            Write-Host "[KMC Install] Removed Chatterer leftover: $($item.FullName)"
        }
    }

    Write-Host "[KMC Install] Chatterer removal check complete."
}

# 6. Optional Protected Baseline Verification
if (-not [string]::IsNullOrWhiteSpace($VerifyProtectedBaseline)) {
    if (-not (Test-Path $VerifyProtectedBaseline)) {
        throw "Protected baseline manifest not found: $VerifyProtectedBaseline"
    }

    Write-Host "[KMC Install] Verifying protected baseline against $KspRootDir ..."
    $baselineEntries = Get-Content -Path $VerifyProtectedBaseline -Raw -Encoding UTF8 | ConvertFrom-Json
    $expectedMap = @{}
    foreach ($entry in $baselineEntries) {
        $normRel = ($entry.RelativePath -replace '/', '\').TrimStart('\')
        $expectedMap[$normRel.ToLowerInvariant()] = $entry
    }

    $protectedGroups = @("saves", ".retooled", "PluginData\TextureCache")
    $actualKeys = New-Object System.Collections.Generic.HashSet[string]([System.StringComparer]::OrdinalIgnoreCase)
    $normalizedRoot = $KspRootDir.TrimEnd('\', '/') + "\"

    foreach ($group in $protectedGroups) {
        $groupDir = Join-Path $KspRootDir $group
        if (-not (Test-Path $groupDir)) {
            throw "Protected folder missing: $groupDir"
        }

        $files = Get-ChildItem -Path $groupDir -File -Force -Recurse
        foreach ($file in $files) {
            $rel = ($file.FullName.Substring($normalizedRoot.Length) -replace '/', '\').TrimStart('\')
            $key = $rel.ToLowerInvariant()
            [void]$actualKeys.Add($key)

            if (-not $expectedMap.ContainsKey($key)) {
                throw "Protected baseline violation: unexpected extra file '$rel'"
            }

            $expected = $expectedMap[$key]
            if ($file.Length -ne [long]$expected.Length) {
                throw "Protected baseline violation (length mismatch) on '$rel': expected $($expected.Length), got $($file.Length)"
            }

            $expectedUtc = [DateTime]::Parse($expected.LastWriteTimeUtc, [System.Globalization.CultureInfo]::InvariantCulture, [System.Globalization.DateTimeStyles]::RoundtripKind).ToUniversalTime()
            $diffMs = [Math]::Abs(($file.LastWriteTimeUtc - $expectedUtc).TotalMilliseconds)
            if ($diffMs -ge 2.0) {
                throw "Protected baseline violation (timestamp drift ${diffMs}ms) on '$rel'"
            }

            $actualHash = (Get-FileHash -Path $file.FullName -Algorithm SHA256).Hash
            if (-not $actualHash.Equals($expected.Sha256, [System.StringComparison]::OrdinalIgnoreCase)) {
                throw "Protected baseline violation (SHA256 mismatch) on '$rel': expected $($expected.Sha256), got $actualHash"
            }
        }
    }

    foreach ($expectedKey in $expectedMap.Keys) {
        if (-not $actualKeys.Contains($expectedKey)) {
            throw "Protected baseline violation: missing file '$expectedKey'"
        }
    }

    Write-Host "[KMC Install] Protected baseline verified CLEAN ($($expectedMap.Count) files)."
}

exit 0
