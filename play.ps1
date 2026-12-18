#Requires -Version 5.1
$ErrorActionPreference = 'Stop'
$runtime = Join-Path $PSScriptRoot '.runtime'
$owml = Join-Path $runtime 'owml'
$game = Join-Path $runtime 'game'
if (Get-Process -Name OuterWilds -ErrorAction SilentlyContinue) { throw 'Outer Wilds is already running.' }
if (!(Get-Process -Name steam -ErrorAction SilentlyContinue)) { throw 'Start Steam first.' }
$settings = Get-Content -LiteralPath (Join-Path $owml 'OWML.Config.json') -Raw -Encoding UTF8 | ConvertFrom-Json
$info = Get-Content -LiteralPath (Join-Path $runtime 'install.json') -Raw -Encoding UTF8 | ConvertFrom-Json
$sha = [Security.Cryptography.SHA256]::Create()
try {
    $path = Join-Path $info.source 'OuterWilds_Data/Managed/Assembly-CSharp.dll'
    $installedHash = [BitConverter]::ToString($sha.ComputeHash([IO.File]::ReadAllBytes($path))).Replace('-', '')
} finally { $sha.Dispose() }
if ([IO.Path]::GetFullPath($settings.gamePath) -ne $game -or !$settings.forceExe -or (Get-Item -LiteralPath $game).LinkType -or
    (Get-Item -LiteralPath $runtime).LinkType -or (Get-Item -LiteralPath $owml).LinkType -or
    !(Test-Path -LiteralPath (Join-Path $game 'OuterWilds.exe')) -or
    !(Test-Path -LiteralPath (Join-Path $game 'OuterWilds_Data/Managed/Assembly-CSharp.dll')) -or
    $installedHash -ne $info.assembly) {
    throw 'Game installation changed. Run install.ps1 again.'
}
& (Join-Path $runtime 'venv/Scripts/python.exe') -B (Join-Path $PSScriptRoot 'ow_profiles.py')
if ($LASTEXITCODE -ne 0) { throw 'Steam profile check failed. Game was not started.' }
