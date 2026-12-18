param(
    [string]$Version = '5.1.7',
    [string]$PayloadZip = 'f:\src\RyzenTuner\RyzenTuner-v5.1.7-win-x64.zip',
    [string]$OutputExe = 'f:\src\RyzenTuner\RyzenTuner-Setup-v5.1.7.exe'
)

$ErrorActionPreference = 'Stop'
$csc = Join-Path $env:SystemRoot 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$srcFile = 'f:\src\RyzenTuner\Installer\SetupProgram.cs'
$icoFile = 'f:\src\RyzenTuner\Assets\app.ico'
$pngFile = 'f:\src\RyzenTuner\Assets\app_icon.png'

if (-not (Test-Path $PayloadZip)) { throw "Payload ZIP non trovato: $PayloadZip" }
if (-not (Test-Path $csc)) { throw "csc.exe .NET Framework 4.8 non trovato: $csc" }

# Sync version constant in SetupProgram.cs
$code = Get-Content $srcFile -Raw -Encoding UTF8
$code = $code -replace 'public const string AppVersion = "[^"]+";', "public const string AppVersion = `"$Version`";"
$code = $code -replace 'AssemblyVersion\("[^"]+"\)', "AssemblyVersion(`"$Version.0`")"
$code = $code -replace 'AssemblyFileVersion\("[^"]+"\)', "AssemblyFileVersion(`"$Version.0`")"
[System.IO.File]::WriteAllText($srcFile, $code, (New-Object System.Text.UTF8Encoding($false)))

$argsList = @(
    '/nologo',
    '/target:winexe',
    '/platform:x64',
    '/optimize+',
    "/win32icon:$icoFile",
    "/resource:$PayloadZip,RyzenTuner.Payload.zip",
    "/resource:$pngFile,RyzenTuner.app_icon.png",
    '/r:System.dll',
    '/r:System.Drawing.dll',
    '/r:System.Windows.Forms.dll',
    '/r:System.IO.Compression.dll',
    '/r:System.IO.Compression.FileSystem.dll',
    "/out:$OutputExe",
    $srcFile
)

& $csc @argsList
if ($LASTEXITCODE -ne 0) { throw "Compilazione RyzenTuner-Setup fallita (exit=$LASTEXITCODE)" }

$info = Get-Item $OutputExe
Write-Host ("INSTALLER CREATO: {0} ({1:N2} MB)" -f $info.FullName, ($info.Length / 1MB))
