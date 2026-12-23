# Only for Soundboard 1.2.0 and older. Their "Update dari GitHub" button downloads this repository as a ZIP and runs the
# build.ps1 in it. It used to compile the source; now it installs the finished version from the Releases page.
# Newer versions download the installer themselves. ($Url and $App are only for tests.)
param([switch]$Install, [string]$Url, [string]$App = (Join-Path $env:LOCALAPPDATA 'Programs\Soundboard\Soundboard.exe'))
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
[Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12

$version = (Get-Content (Join-Path $PSScriptRoot 'VERSION') -Raw).Trim()
if ($version -notmatch '^\d{1,4}(\.\d{1,4}){1,3}$') { throw 'Nomor versinya gak kebaca.' }
if (-not $Url) { $Url = "https://github.com/mefathurizkiii/smc-pad-soundboard/releases/download/v$version/Soundboard-Setup-$version.exe" }

$dir = Join-Path ([IO.Path]::GetTempPath()) ('soundboard-' + [Guid]::NewGuid())
New-Item -ItemType Directory $dir | Out-Null
try {
    $setup = Join-Path $dir "Soundboard-Setup-$version.exe"
    Write-Host "Download Soundboard $version..."
    Invoke-WebRequest -UseBasicParsing -Uri $Url -OutFile $setup
    Write-Host 'Masang... Soundboard ketutup bentar terus kebuka lagi.'
    # The installer closes the running app gently first. Sounds and settings stay.
    $p = Start-Process $setup -ArgumentList '/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART' -Wait -PassThru
    if ($p.ExitCode -ne 0) { throw "Pemasangnya berhenti (kode $($p.ExitCode))." }
} finally { Remove-Item $dir -Recurse -Force -ErrorAction SilentlyContinue }
Start-Process $App
Write-Host "Soundboard $version udah kepasang." -ForegroundColor Green
