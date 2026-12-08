param(
    [switch]$SkipTests
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$csc = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if (-not (Test-Path $csc)) {
    throw "csc.exe not found at $csc"
}

$buildDir = Join-Path $root "build"
$distDir = Join-Path $root "dist"
New-Item -ItemType Directory -Force -Path $buildDir | Out-Null
New-Item -ItemType Directory -Force -Path $distDir | Out-Null

# 1. Generate multi-res crisp .ico via temporary build tool (no System.Drawing linked into FlashNote.exe)
$iconGenExe = Join-Path $buildDir "IconGen.exe"
$icoPath = Join-Path $buildDir "flashnote.ico"
& $csc /nologo /optimize+ /platform:x64 /out:$iconGenExe (Join-Path $root "tools\IconGen.cs") /r:System.Drawing.dll
if ($LASTEXITCODE -ne 0) { throw "IconGen compile failed" }
& $iconGenExe $icoPath
if ($LASTEXITCODE -ne 0) { throw "IconGen execution failed" }

# 2. Compile FlashNote.exe (Pure Win32 native UI, zero external runtime deps)
$exePath = Join-Path $distDir "FlashNote.exe"
$sources = @(
    (Join-Path $root "src\Win32.cs"),
    (Join-Path $root "src\Models.cs"),
    (Join-Path $root "src\NoteStore.cs"),
    (Join-Path $root "src\Theme.cs"),
    (Join-Path $root "src\VirtualNoteList.cs"),
    (Join-Path $root "src\StickyWindow.cs"),
    (Join-Path $root "src\MainWindow.cs"),
    (Join-Path $root "src\Program.cs")
)
$manifest = Join-Path $root "src\app.manifest"

& $csc /nologo /optimize+ /platform:x64 /target:winexe `
    /win32icon:$icoPath `
    /win32manifest:$manifest `
    /out:$exePath `
    @sources

if ($LASTEXITCODE -ne 0) { throw "FlashNote compile failed" }

$sizeKb = [Math]::Round((Get-Item $exePath).Length / 1024.0, 1)
Write-Host "Built $exePath ($sizeKb KB)" -ForegroundColor Green

# 3. Compile and run unit tests + 10,000-note benchmark
if (-not $SkipTests) {
    $testExe = Join-Path $buildDir "NoteStoreTests.exe"
    & $csc /nologo /optimize+ /platform:x64 /target:exe `
        /out:$testExe `
        (Join-Path $root "src\Models.cs") `
        (Join-Path $root "src\NoteStore.cs") `
        (Join-Path $root "tests\NoteStoreTests.cs")
    if ($LASTEXITCODE -ne 0) { throw "NoteStoreTests compile failed" }

    & $testExe
    if ($LASTEXITCODE -ne 0) { throw "NoteStoreTests failed" }
}
