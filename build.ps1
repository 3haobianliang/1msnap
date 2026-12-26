param(
    [switch]$Test
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$csc = 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path $csc)) {
    $csc = 'C:\Windows\Microsoft.NET\Framework\v4.0.30319\csc.exe'
}
if (-not (Test-Path $csc)) {
    throw '未找到 .NET Framework 4.x csc.exe 编译器。'
}

$outDir = Join-Path $root 'outputs'
if (-not (Test-Path $outDir)) { New-Item -ItemType Directory -Path $outDir | Out-Null }
$outExe = Join-Path $outDir '1m截图.exe'

$srcFiles = @(
    'src\Win32.cs',
    'src\Annotation.cs',
    'src\ScrollShot.cs',
    'src\LongPreviewForm.cs',
    'src\OverlayForm.cs',
    'src\Program.cs'
) | ForEach-Object { Join-Path $root $_ }

$argsList = @(
    '/nologo',
    '/codepage:65001',
    '/utf8output',
    '/optimize+',
    '/debug-',
    '/target:winexe',
    '/platform:anycpu',
    "/out:$outExe",
    "/win32icon:$(Join-Path $root 'src\snap.ico')",
    "/win32manifest:$(Join-Path $root 'src\app.manifest')",
    '/r:System.Drawing.dll',
    '/r:System.Windows.Forms.dll'
) + $srcFiles

Write-Host 'Building 1m截图.exe ...'
& $csc @argsList
if ($LASTEXITCODE -ne 0) { throw "Build failed with exit code $LASTEXITCODE" }

$info = Get-Item $outExe
Write-Host ("Build OK: {0} ({1:N0} bytes / {2:N1} KB)" -f $info.FullName, $info.Length, ($info.Length / 1024.0))

if ($Test) {
    $testExe = Join-Path $root 'tests\SelfTest.exe'
    $testSources = @(
        'src\Win32.cs',
        'src\Annotation.cs',
        'src\ScrollShot.cs',
        'src\LongPreviewForm.cs',
        'src\OverlayForm.cs',
        'tests\SelfTest.cs'
    ) | ForEach-Object { Join-Path $root $_ }

    $testArgs = @(
        '/nologo',
        '/codepage:65001',
        '/utf8output',
        '/target:exe',
        "/out:$testExe",
        '/r:System.Drawing.dll',
        '/r:System.Windows.Forms.dll'
    ) + $testSources

    Write-Host 'Building SelfTest.exe ...'
    & $csc @testArgs
    if ($LASTEXITCODE -ne 0) { throw "Test build failed with exit code $LASTEXITCODE" }

    Write-Host 'Running SelfTest.exe ...'
    & $testExe
    $code = $LASTEXITCODE
    Remove-Item $testExe -ErrorAction SilentlyContinue
    if ($code -ne 0) { throw "SelfTest failed with exit code $code" }
}
