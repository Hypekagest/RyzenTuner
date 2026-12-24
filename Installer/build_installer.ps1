param(
    [string]$Version = '5.1.45',
    [string]$PayloadZip = 'f:\src\RyzenTuner\RyzenTuner-v5.1.45-win-x64.zip',
    [string]$OutputExe = 'f:\src\RyzenTuner\RyzenTuner-Setup-v5.1.45.exe',
    [ValidateSet('STABLE', 'TEST')]
    [string]$Channel = 'STABLE'
)

$ErrorActionPreference = 'Stop'
$csc = Join-Path $env:SystemRoot 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$srcFile = 'f:\src\RyzenTuner\Installer\SetupProgram.cs'
$icoFile = 'f:\src\RyzenTuner\Assets\app.ico'
$pngFile = 'f:\src\RyzenTuner\Assets\app_icon.png'

if (-not (Test-Path $PayloadZip)) { throw "Payload ZIP non trovato: $PayloadZip" }
if (-not (Test-Path $csc)) { throw "csc.exe .NET Framework 4.8 non trovato: $csc" }

$channelUpper = $Channel.ToUpperInvariant()

# Sync version & channel constants in SetupProgram.cs (and restore STABLE after TEST compile so source tree stays clean!)
$origCode = Get-Content $srcFile -Raw -Encoding UTF8
$code = $origCode
$code = $code -replace 'public const string AppVersion = "[^"]+";', "public const string AppVersion = `"$Version`";"
$code = $code -replace 'public const string BuildChannel = "[^"]+";', "public const string BuildChannel = `"$channelUpper`";"
$code = $code -replace 'AssemblyVersion\("[^"]+"\)', "AssemblyVersion(`"$Version.0`")"
$code = $code -replace 'AssemblyFileVersion\("[^"]+"\)', "AssemblyFileVersion(`"$Version.0`")"
[System.IO.File]::WriteAllText($srcFile, $code, (New-Object System.Text.UTF8Encoding($false)))

try {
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
    if ($LASTEXITCODE -ne 0) { throw "Compilazione RyzenTuner-Setup ($channelUpper) fallita (exit=$LASTEXITCODE)" }
}
finally {
    # Keep checked-in SetupProgram.cs pinned to STABLE default while preserving updated version!
    $cleanCode = $code -replace 'public const string BuildChannel = "[^"]+";', 'public const string BuildChannel = "STABLE";'
    [System.IO.File]::WriteAllText($srcFile, $cleanCode, (New-Object System.Text.UTF8Encoding($false)))
}

$info = Get-Item $OutputExe
Write-Host ("INSTALLER [{0}] CREATO: {1} ({2:N2} MB)" -f $channelUpper, $info.FullName, ($info.Length / 1MB))
