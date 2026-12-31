param(
    [string]$Version = '5.1.46',
    [string]$PayloadZip = '',
    [string]$OutputExe = '',
    [ValidateSet('STABLE', 'TEST')]
    [string]$Channel = 'STABLE'
)

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot
if ([string]::IsNullOrWhiteSpace($PayloadZip)) { $PayloadZip = Join-Path $repoRoot "RyzenTuner-v$Version-win-x64.zip" }
if ([string]::IsNullOrWhiteSpace($OutputExe)) { $OutputExe = Join-Path $repoRoot "RyzenTuner-Setup-v$Version.exe" }

$csc = Join-Path $env:SystemRoot 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$srcFile = Join-Path $PSScriptRoot 'SetupProgram.cs'
$icoFile = Join-Path $repoRoot 'Assets\app.ico'
$pngFile = Join-Path $repoRoot 'Assets\app_icon.png'

if (-not (Test-Path $PayloadZip)) { throw "Payload ZIP non trovato: $PayloadZip" }
if (-not (Test-Path $csc)) { throw "csc.exe .NET Framework 4.8 non trovato: $csc" }

$channelUpper = $Channel.ToUpperInvariant()

# P2-12: Generate temporary version/channel-patched copy in $env:TEMP so checked-in SetupProgram.cs is NEVER mutated!
$tempSrc = Join-Path $env:TEMP ("RyzenTuner_SetupProgram_" + [Guid]::NewGuid().ToString('N') + ".cs")
$origCode = Get-Content $srcFile -Raw -Encoding UTF8
$code = $origCode
$asmVer = if (($Version -split '\.').Count -ge 4) { $Version } else { "$Version.0" }
$code = $code -replace 'public const string AppVersion = "[^"]+";', "public const string AppVersion = `"$Version`";"
$code = $code -replace 'public const string BuildChannel = "[^"]+";', "public const string BuildChannel = `"$channelUpper`";"
$code = $code -replace 'AssemblyVersion\("[^"]+"\)', "AssemblyVersion(`"$asmVer`")"
$code = $code -replace 'AssemblyFileVersion\("[^"]+"\)', "AssemblyFileVersion(`"$asmVer`")"
[System.IO.File]::WriteAllText($tempSrc, $code, (New-Object System.Text.UTF8Encoding($false)))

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
        $tempSrc
    )

    & $csc @argsList
    if ($LASTEXITCODE -ne 0) { throw "Compilazione RyzenTuner-Setup ($channelUpper) fallita (exit=$LASTEXITCODE)" }
}
finally {
    if (Test-Path $tempSrc) { Remove-Item -LiteralPath $tempSrc -Force -ErrorAction SilentlyContinue }
}

$info = Get-Item $OutputExe
Write-Host ("INSTALLER [{0}] CREATO: {1} ({2:N2} MB)" -f $channelUpper, $info.FullName, ($info.Length / 1MB))
