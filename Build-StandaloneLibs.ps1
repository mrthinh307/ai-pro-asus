<#
.SYNOPSIS
    End-to-end self-contained build, IL preprocessing, PEVerify check, self-test, and portable packaging script.
    Works 100% out-of-the-box on any clean git clone without hardcoded machine paths.
#>
param(
    [string]$ReleaseBootstrapUrl = "https://github.com/mrthinh307/ai-pro-asus/releases/download/v1.0.0/GeminiBenefitTool_Portable_x64.zip",
    [switch]$ForceReleaseBootstrap
)

$ErrorActionPreference = 'Stop'
[System.Net.ServicePointManager]::SecurityProtocol = [System.Net.SecurityProtocolType]::Tls12

# ---------------------------------------------------------------------------
# Step 0: Zero-Environment SDK Auto-Install (if machine has no .NET SDK / NetFX 4.8 DevPack)
# ---------------------------------------------------------------------------
$installedSdks = if (Get-Command dotnet -ErrorAction SilentlyContinue) { dotnet --list-sdks }
if (-not ($installedSdks -match '^(8|9|[1-9][0-9])\.')) {
    Write-Host "=== [Env 1/2] Installing Microsoft .NET 8 SDK via winget ===" -ForegroundColor Yellow
    winget install --id Microsoft.DotNet.SDK.8 -e --accept-source-agreements --accept-package-agreements
    if ($LASTEXITCODE -ne 0) { throw "Failed to install .NET SDK 8." }
    $env:Path = [System.Environment]::GetEnvironmentVariable("Path","Machine") + ";" + [System.Environment]::GetEnvironmentVariable("Path","User")
}

$net48Ref = "C:\Program Files (x86)\Reference Assemblies\Microsoft\Framework\.NETFramework\v4.8\mscorlib.dll"
if (-not (Test-Path $net48Ref)) {
    Write-Host "=== [Env 2/2] Installing .NET Framework 4.8 Developer Pack via winget ===" -ForegroundColor Yellow
    winget install --id Microsoft.DotNet.Framework.DeveloperPack_4 -e --version 4.8 --force --accept-source-agreements --accept-package-agreements
    if ($LASTEXITCODE -ne 0) { throw "Failed to install .NET Framework 4.8 Developer Pack." }
}

$projRoot   = $PSScriptRoot
$rawDir     = Join-Path $projRoot "lib_raw"
$patchedDir = Join-Path $projRoot "lib_patched"
$distAppDir = Join-Path $projRoot "dist\GeminiBenefitTool"

New-Item -ItemType Directory -Force -Path $rawDir, $patchedDir, $distAppDir | Out-Null

$requiredDlls = @(
    'AsusAPI.dll',
    'AsusSSO.dll',
    'BouncyCastle.Cryptography.dll',
    'Newtonsoft.Json.dll',
    'Microsoft.Web.WebView2.Core.dll',
    'Microsoft.Web.WebView2.Wpf.dll',
    'Microsoft.Web.WebView2.WinForms.dll',
    'WebView2Loader.dll',
    'System.Text.Json.dll',
    'System.Memory.dll',
    'System.Buffers.dll',
    'System.Runtime.CompilerServices.Unsafe.dll',
    'System.Text.Encodings.Web.dll',
    'System.Threading.Tasks.Extensions.dll',
    'Microsoft.Bcl.AsyncInterfaces.dll',
    'System.Numerics.Vectors.dll',
    'System.ValueTuple.dll'
)

# ---------------------------------------------------------------------------
# Step 1: 4-Tier Automatic Runtime Dependency Bootstrap (Zero Hardcoded Paths)
# ---------------------------------------------------------------------------
$extraPreloadDir = $rawDir
$extraMyAsusDir  = $rawDir

if (-not (Test-Path (Join-Path $rawDir "AsusAPI.dll"))) {
    Write-Host "=== [Bootstrap] Searching for official MyASUS runtime dependencies ===" -ForegroundColor Cyan

    # Tier 1: Installed Microsoft Store MyASUS package on current Windows machine
    $candidateRoots = @()
    if (-not $ForceReleaseBootstrap) {
        $storePkg = Get-AppxPackage -Name "B9ECED6F.ASUSPCAssistant" -ErrorAction SilentlyContinue | Select-Object -First 1
        if ($storePkg -and (Test-Path $storePkg.InstallLocation)) {
            $candidateRoots += $storePkg.InstallLocation
        }
        # Tier 2: Sibling or local unpacked directory if present
        $siblingUnpacked = Join-Path (Split-Path $projRoot -Parent) "myasus-lab\02_x64_unpacked"
        if (Test-Path $siblingUnpacked) {
            $candidateRoots += $siblingUnpacked
        }
    }

    $copiedFromLocal = $false
    foreach ($root in $candidateRoots) {
        $pDir = Join-Path $root "ModuleDll\Preload"
        $mDir = Join-Path $root "MyASUS"
        if (Test-Path (Join-Path $pDir "AsusAPI.dll")) {
            Write-Host "  Found local MyASUS package at: $root"
            $extraPreloadDir = $pDir
            $extraMyAsusDir  = $mDir
            foreach ($name in $requiredDlls) {
                $src = Join-Path $pDir $name
                if (-not (Test-Path $src)) { $src = Join-Path $mDir $name }
                if (Test-Path $src) {
                    Copy-Item -Path $src -Destination (Join-Path $rawDir $name) -Force
                    if ($name -notin @('AsusAPI.dll', 'AsusSSO.dll')) {
                        Copy-Item -Path $src -Destination (Join-Path $patchedDir $name) -Force
                    }
                }
            }
            $copiedFromLocal = $true
            break
        }
    }

    # Tier 3: Automatic download from this repository's GitHub Release asset on a clean non-ASUS PC
    if (-not $copiedFromLocal) {
        Write-Host "  No local MyASUS installation found. Bootstrapping runtime libraries from GitHub Release..." -ForegroundColor Yellow
        $tmpZip = Join-Path $projRoot "scratch_bootstrap.zip"
        $tmpExt = Join-Path $projRoot "scratch_bootstrap_ext"
        if (Test-Path $tmpExt) { Remove-Item -Recurse -Force $tmpExt }
        Invoke-WebRequest -Uri $ReleaseBootstrapUrl -OutFile $tmpZip -UseBasicParsing
        Expand-Archive -Path $tmpZip -DestinationPath $tmpExt -Force
        Get-ChildItem $tmpExt -Filter "*.dll" | ForEach-Object {
            Copy-Item -Path $_.FullName -Destination (Join-Path $rawDir $_.Name) -Force
            Copy-Item -Path $_.FullName -Destination (Join-Path $patchedDir $_.Name) -Force
        }
        Remove-Item -Force $tmpZip -ErrorAction SilentlyContinue
        Remove-Item -Recurse -Force $tmpExt -ErrorAction SilentlyContinue
        Write-Host "  Successfully bootstrapped runtime DLLs from GitHub Release." -ForegroundColor Green
    }
} else {
    # Ensure non-patched support DLLs are mirrored in lib_patched
    foreach ($name in $requiredDlls) {
        $rawFile = Join-Path $rawDir $name
        $patFile = Join-Path $patchedDir $name
        if ((Test-Path $rawFile) -and ($name -notin @('AsusAPI.dll', 'AsusSSO.dll')) -and (-not (Test-Path $patFile))) {
            Copy-Item -Path $rawFile -Destination $patFile -Force
        }
    }
}

# ---------------------------------------------------------------------------
# Step 2: Run Mono.Cecil Standalone Preprocessor
# ---------------------------------------------------------------------------
Write-Host "`n=== [Build 1/3] Running Mono.Cecil Standalone Preprocessor ===" -ForegroundColor Cyan
dotnet run --project "$projRoot\src\AsusApiStandalonePatcher\AsusApiStandalonePatcher.csproj" -c Release -- $projRoot $extraPreloadDir $extraMyAsusDir
if ($LASTEXITCODE -ne 0) { throw "AsusApiStandalonePatcher failed with exit code: $LASTEXITCODE" }

# ---------------------------------------------------------------------------
# Step 3: Optional PEVerify Static Verification (if .NETFX 4.8 SDK is installed)
# ---------------------------------------------------------------------------
$peverifyItem = Get-ChildItem 'C:\Program Files (x86)\Microsoft SDKs\Windows\v10.0A\bin\*\PEVerify.exe' -Recurse -ErrorAction SilentlyContinue |
    Where-Object { $_.FullName -match 'x64' } |
    Sort-Object FullName -Descending |
    Select-Object -First 1

if ($peverifyItem -and (Test-Path (Join-Path $extraMyAsusDir "System.IdentityModel.Tokens.Jwt.dll"))) {
    Write-Host "`n=== [Build 2/3] Running PEVerify /IL /MD Static Verification ===" -ForegroundColor Cyan
    $peverify = $peverifyItem.FullName
    $verifyDir = Join-Path $projRoot "scratch_verify"
    if (Test-Path $verifyDir) { Remove-Item -Recurse -Force $verifyDir }
    New-Item -ItemType Directory -Force -Path $verifyDir | Out-Null

    Copy-Item "$extraMyAsusDir\*.dll" -Destination $verifyDir -Force -ErrorAction SilentlyContinue
    Copy-Item "$extraPreloadDir\*.dll" -Destination $verifyDir -Force -ErrorAction SilentlyContinue
    Copy-Item "$patchedDir\*.dll" -Destination $verifyDir -Force

    & $peverify "$verifyDir\AsusSSO.dll" /IL /MD /NOLOGO
    $rcSso = $LASTEXITCODE

    Copy-Item "$extraMyAsusDir\System.IdentityModel.Tokens.Jwt.dll" -Destination $verifyDir -Force -ErrorAction SilentlyContinue
    Copy-Item "$extraMyAsusDir\Microsoft.IdentityModel.*.dll" -Destination $verifyDir -Force -ErrorAction SilentlyContinue
    & $peverify "$verifyDir\AsusAPI.dll" /IL /MD /NOLOGO
    $rcApi = $LASTEXITCODE

    Remove-Item -Recurse -Force $verifyDir
    Write-Host "PEVERIFY_RESULT: AsusSSO=$rcSso AsusAPI=$rcApi"
    if ($rcSso -ne 0 -or $rcApi -ne 0) { throw "PEVerify returned non-zero!" }
}

# ---------------------------------------------------------------------------
# Step 4: Build WPF Desktop Tool, Run SelfTest, and Package dist/
# ---------------------------------------------------------------------------
Write-Host "`n=== [Build 3/3] Compiling GeminiBenefitTool.exe & Packaging Portable Release ===" -ForegroundColor Cyan
dotnet build "$projRoot\src\GeminiBenefitTool\GeminiBenefitTool.csproj" -c Release
if ($LASTEXITCODE -ne 0) { throw "WPF GeminiBenefitTool build failed: $LASTEXITCODE" }

dotnet run --project "$projRoot\tests\RateLimitTests\RateLimitTests.csproj" -c Release
if ($LASTEXITCODE -ne 0) { throw "HTTP rate-limit regression tests failed: $LASTEXITCODE" }

powershell -NoProfile -STA -ExecutionPolicy Bypass -File "$projRoot\tests\Check-RetryLoop.ps1"
if ($LASTEXITCODE -ne 0) { throw "Retry loop regression tests failed: $LASTEXITCODE" }

$binDir = Join-Path $projRoot "src\GeminiBenefitTool\bin\Release\net48"
Remove-Item "$distAppDir\_*" -Force -ErrorAction SilentlyContinue
Get-ChildItem $binDir -File | Where-Object { $_.Extension -in @('.exe', '.dll', '.config') -and ($_.Name -notlike '_*') } | Copy-Item -Destination $distAppDir -Force

$p = Start-Process -FilePath "$distAppDir\GeminiBenefitTool.exe" -ArgumentList '--selftest' -WorkingDirectory $distAppDir -Wait -PassThru -WindowStyle Hidden
if ($p.ExitCode -ne 0) { throw "Self-test failed with exit code $($p.ExitCode)" }
Write-Host "SELFTEST_STATUS=PASS (ExitCode=0)" -ForegroundColor Green

# Package clean portable ZIP strictly from $binDir build outputs (excluding runtime data/ and any scratch files)
$stageZip = Join-Path $projRoot "scratch_zip_stage"
if (Test-Path $stageZip) { Remove-Item -Recurse -Force $stageZip }
New-Item -ItemType Directory -Force -Path $stageZip | Out-Null
Get-ChildItem $binDir -File | Where-Object { $_.Extension -in @('.exe', '.dll', '.config') -and ($_.Name -notlike '_*') } | Copy-Item -Destination $stageZip -Force

Copy-Item -LiteralPath (Join-Path $projRoot "README.md"), (Join-Path $projRoot "LICENSE") -Destination $stageZip -Force

$zipOut = Join-Path $projRoot "dist\GeminiBenefitTool_Portable_x64.zip"
if (Test-Path $zipOut) { Remove-Item -Force $zipOut }
Compress-Archive -Path "$stageZip\*" -DestinationPath $zipOut -Force
Remove-Item -Recurse -Force $stageZip

Write-Host "`n==================================================================" -ForegroundColor Green
Write-Host "Build & Portable Packaging Succeeded!" -ForegroundColor Green
Write-Host "Executable : $distAppDir\GeminiBenefitTool.exe" -ForegroundColor Green
Write-Host "Archive    : $zipOut ($(([Math]::Round((Get-Item $zipOut).Length / 1MB, 2))) MB)" -ForegroundColor Green
Write-Host "==================================================================" -ForegroundColor Green
