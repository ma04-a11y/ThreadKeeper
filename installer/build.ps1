# Builds both files for sharing:
#   publish\ThreadKeeper.exe                   standalone app, runs from anywhere
#   publish\ThreadKeeper-Setup-<version>.exe   installer (needs Inno Setup 6 to build)
# Run from anywhere:  powershell -ExecutionPolicy Bypass -File installer\build.ps1
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$project = Join-Path $root 'ThreadKeeper.csproj'

$iscc = @(
    "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe",
    "$env:ProgramFiles\Inno Setup 6\ISCC.exe",
    "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe"
) | Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $iscc) { throw 'Inno Setup 6 not found (https://jrsoftware.org/isinfo.php).' }

# 1. The standalone exe (compressed, about 29 MB).
dotnet publish $project -p:PublishProfile=Standalone
if ($LASTEXITCODE) { throw 'dotnet publish failed' }

# 2. The copy inside the installer is left uncompressed: the installer's own LZMA compression
#    does much better than .NET's (about 19 MB to download instead of 24), and the installed
#    app skips decompressing itself at every start.
$inner = Join-Path $root 'obj\installer-app'
dotnet publish $project -p:PublishProfile=Standalone -p:EnableCompressionInSingleFile=false "-p:PublishDir=$inner\"
if ($LASTEXITCODE) { throw 'dotnet publish (installer copy) failed' }

& $iscc /Q "/DAppExe=$inner\ThreadKeeper.exe" (Join-Path $PSScriptRoot 'ThreadKeeper.iss')
if ($LASTEXITCODE) { throw 'Inno Setup failed' }

Get-ChildItem (Join-Path $root 'publish') -Filter *.exe | Format-Table Name, @{ n = 'MB'; e = { [math]::Round($_.Length / 1MB, 1) } } -AutoSize
