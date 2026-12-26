param(
    [switch]$SkipRestart,
    [int]$CpuThreads = 8,
    [switch]$SetActive,
    [switch]$PackageOnly
)
$ErrorActionPreference = "Stop"

$repoRoot = $PSScriptRoot
$pluginId = "com.local.gigaam-v4"
$pluginVersion = "1.0.0"
$packageGuid = "4f8e91c7d3b24a6e91c0f4d8b2a5e701" # Stable 32-hex GUID for clean upgrades

$buildOut = Join-Path $repoRoot "bin\Release\net11.0"
$stageDir = Join-Path $repoRoot "dist\$pluginId"
$zipPath = Join-Path $repoRoot "dist\$pluginId-$pluginVersion-win-x64.zip"

Write-Host "Building $pluginId v$pluginVersion (Release)..."
dotnet build (Join-Path $repoRoot "TypeWhisper.Plugin.GigaAmV4.csproj") -c Release
if ($LASTEXITCODE -ne 0) { throw "Build failed." }

# Stage clean portable package (exclude host-supplied TypeWhisper.PluginSDK.dll and debug symbols)
if (Test-Path $stageDir) { Remove-Item $stageDir -Recurse -Force }
New-Item -ItemType Directory -Path $stageDir -Force | Out-Null

$rootFiles = Get-ChildItem $buildOut -File | Where-Object {
    $_.Name -ne "TypeWhisper.PluginSDK.dll" -and
    $_.Name -ne "TypeWhisper.PluginSDK.xml" -and
    ($_.Extension -in ".dll", ".json", ".md" -or $_.Name -eq "LICENSE")
}
foreach ($f in $rootFiles) {
    Copy-Item $f.FullName -Destination $stageDir -Force
}

$nativeSrc = Join-Path $buildOut "runtimes\win-x64\native"
$nativeDst = Join-Path $stageDir "runtimes\win-x64\native"
if (-not (Test-Path (Join-Path $nativeSrc "onnxruntime.dll"))) {
    throw "onnxruntime.dll not found at $nativeSrc"
}
New-Item -ItemType Directory -Path $nativeDst -Force | Out-Null
Copy-Item (Join-Path $nativeSrc "*.dll") -Destination $nativeDst -Force

if (Test-Path $zipPath) { Remove-Item $zipPath -Force }
Compress-Archive -Path (Join-Path $stageDir "*") -DestinationPath $zipPath -CompressionLevel Optimal
$zipHash = (Get-FileHash -Path $zipPath -Algorithm SHA256).Hash.ToLowerInvariant()
Set-Content -Path "$zipPath.sha256" -Value "$zipHash  $(Split-Path $zipPath -Leaf)" -Encoding utf8NoBOM
Write-Host "Packaged: $zipPath (SHA-256: $zipHash)"

if ($PackageOnly) { return }

# Install into TypeWhisper PluginPackages
$twDataRoot = Join-Path $env:LOCALAPPDATA "TypeWhisper-WinUI"
$packagesRoot = Join-Path $twDataRoot "PluginPackages"
$targetPkgDir = Join-Path $packagesRoot "packages\$packageGuid"
$installedIndex = Join-Path $packagesRoot "installed.json"

$wasRunning = $null -ne (Get-Process -Name "TypeWhisper" -ErrorAction SilentlyContinue)
if ($wasRunning -and -not $SkipRestart) {
    Write-Host "Stopping TypeWhisper..."
    Get-Process -Name "TypeWhisper" -ErrorAction SilentlyContinue | Stop-Process -Force
    Start-Sleep -Milliseconds 1200
}

if (Test-Path $targetPkgDir) { Remove-Item $targetPkgDir -Recurse -Force }
New-Item -ItemType Directory -Path $targetPkgDir -Force | Out-Null
Copy-Item (Join-Path $stageDir "*") -Destination $targetPkgDir -Recurse -Force

# Update installed.json atomically (preserving all other plugins)
$index = if (Test-Path $installedIndex) {
    Get-Content $installedIndex -Raw | ConvertFrom-Json -AsHashtable
} else {
    @{}
}
$index[$pluginId] = @{
    directory = $packageGuid
    version = $pluginVersion
    pendingDirectory = $null
    pendingVersion = $null
    updateWarning = $null
}
$tmpIndex = "$installedIndex.tmp"
$index | ConvertTo-Json -Depth 6 | Set-Content -Path $tmpIndex -Encoding utf8NoBOM
Move-Item -Path $tmpIndex -Destination $installedIndex -Force

# Seed plugin settings
$pluginDataDir = Join-Path $twDataRoot "PluginData\$pluginId"
New-Item -ItemType Directory -Path $pluginDataDir -Force | Out-Null
$settingsFile = Join-Path $pluginDataDir "settings.json"
$settings = if (Test-Path $settingsFile) {
    Get-Content $settingsFile -Raw | ConvertFrom-Json -AsHashtable
} else {
    @{}
}
$settings["Enabled"] = $true
$settings["selectedModel"] = "gigaam-v4-e2e-rnnt"
$settings["cpuThreads"] = "$CpuThreads"
$settings | ConvertTo-Json -Depth 4 | Set-Content -Path $settingsFile -Encoding utf8NoBOM

if ($SetActive) {
    $dictSettings = Join-Path $twDataRoot "Dictation\settings.json"
    $dict = @{
        Provider = $pluginId
        ProviderPluginId = $pluginId
        ProviderName = "GigaAM v4 (Local CPU)"
    }
    $dict | ConvertTo-Json -Depth 4 | Set-Content -Path $dictSettings -Encoding utf8NoBOM
    Write-Host "Set $pluginId as active dictation provider."
}

Write-Host "Installed $pluginId v$pluginVersion into $targetPkgDir"

if ($wasRunning -and -not $SkipRestart) {
    $exe = Join-Path $env:LOCALAPPDATA "TypeWhisper\TypeWhisper.exe"
    Write-Host "Restarting TypeWhisper..."
    Start-Process -FilePath $exe
}
