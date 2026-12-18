param(
    [string]$PlaynitePath = "C:\Software\Playnite"
)

$ErrorActionPreference = "Stop"
$testDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$root = Split-Path -Parent (Split-Path -Parent $testDir)
$helperDll = Join-Path $root "Source\KippixHelper\build\KippixHelper.dll"
$sdk = Join-Path $PlaynitePath "Playnite.SDK.dll"
if (-not (Test-Path $helperDll)) { Write-Host "KippixHelper.dll not built: run Source\KippixHelper\build.ps1 -CompileOnly first"; exit 2 }
if (-not (Test-Path $sdk)) { Write-Host "Playnite.SDK.dll not found under $PlaynitePath"; exit 2 }

$fw = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319"
if (-not (Test-Path "$fw\csc.exe")) { $fw = "$env:WINDIR\Microsoft.NET\Framework\v4.0.30319" }
$csc = Join-Path $fw "csc.exe"
if (-not (Test-Path $csc)) { Write-Host ".NET Framework csc.exe not found"; exit 2 }

$work = Join-Path $env:TEMP "kippix-overlay-target-tests"
if (Test-Path $work) { Remove-Item $work -Recurse -Force }
New-Item -ItemType Directory $work | Out-Null

Copy-Item $helperDll $work
Copy-Item $sdk $work
foreach ($extra in @("NLog.dll", "Newtonsoft.Json.dll")) {
    $src = Join-Path $PlaynitePath $extra
    if (Test-Path $src) { Copy-Item $src $work }
}

Write-Host "Compiling fixtures..."
$fixtureArgs = @(
    "/nologo", "/target:winexe", "/optimize+", "/out:$work\OverlayFixture.exe",
    "/r:System.dll", "/r:System.Core.dll", "/r:System.Drawing.dll", "/r:System.Windows.Forms.dll",
    "$testDir\fixture.cs"
)
& $csc $fixtureArgs
if ($LASTEXITCODE -ne 0) { Write-Host "Fixture compile failed"; exit $LASTEXITCODE }

Write-Host "Compiling tests..."
$testArgs = @(
    "/nologo", "/target:exe", "/optimize+", "/out:$work\OverlayTargetTests.exe",
    "/r:System.dll", "/r:System.Core.dll", "/r:$work\Playnite.SDK.dll",
    "$testDir\tests.cs"
)
& $csc $testArgs
if ($LASTEXITCODE -ne 0) { Write-Host "Tests compile failed"; exit $LASTEXITCODE }

Write-Host "Running overlay target tests..."
$out = & "$work\OverlayTargetTests.exe" $work 2>&1
$code = $LASTEXITCODE
$out | ForEach-Object { Write-Host $_ }
$out | Set-Content (Join-Path $work "test-output.txt")
Write-Host "Artifacts: $work"
if ($code -eq 0) { Write-Host "Overlay target tests PASSED" -ForegroundColor Green } else { Write-Host "Overlay target tests FAILED ($code)" -ForegroundColor Red }
exit $code
