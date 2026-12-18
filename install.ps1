#Requires -Version 7.2
[CmdletBinding()]
param([string]$GameDir, [switch]$BuildOnly)

$ErrorActionPreference = 'Stop'
$runtime = Join-Path $PSScriptRoot '.runtime'
$owml = Join-Path $runtime 'owml'
$copy = Join-Path $runtime 'game'
$mod = Join-Path $owml 'Mods/OuterWildsMCP.Bridge'
foreach ($dir in $runtime,$copy,$owml,(Join-Path $owml 'Mods'),$mod,(Join-Path $runtime 'venv')) {
    if ((Test-Path -LiteralPath $dir) -and (Get-Item -LiteralPath $dir -Force).LinkType) {
        throw 'Unexpected link in the private installation.'
    }
}
if (Get-Process -Name OuterWilds -ErrorAction SilentlyContinue) { throw 'Close Outer Wilds before installing.' }
if (!$GameDir) {
    $steam = (Get-ItemProperty 'HKCU:/Software/Valve/Steam').SteamPath
    $libraries = @($steam) + @(Get-Content (Join-Path $steam 'steamapps/libraryfolders.vdf') | ForEach-Object {
        if ($_ -match '^\s*"path"\s+"([^"]+)"') { $Matches[1].Replace('\\','\') }
    })
    $GameDir = $libraries | ForEach-Object { Join-Path $_ 'steamapps/common/Outer Wilds' } |
        Where-Object { Test-Path -LiteralPath (Join-Path $_ 'OuterWilds.exe') } | Select-Object -First 1
}
if (!$GameDir) { throw 'Specify -GameDir with the installed game folder.' }
$GameDir = (Resolve-Path -LiteralPath $GameDir).Path
$managed = Join-Path $GameDir 'OuterWilds_Data/Managed'
$gameAssembly = Join-Path $managed 'Assembly-CSharp.dll'
if (!(Test-Path -LiteralPath $gameAssembly) -or (Test-Path -LiteralPath (Join-Path $managed 'OWML.ModLoader.dll'))) {
    throw 'Expected an unmodified Steam installation.'
}
[void](New-Item -ItemType Directory -Force -Path $runtime)
if ($BuildOnly) {
    $prior = Get-Content -Raw -LiteralPath (Join-Path $runtime 'install.json') -Encoding utf8 | ConvertFrom-Json
    if ($prior.source -ne $GameDir -or $prior.assembly -ne (Get-FileHash -LiteralPath $gameAssembly).Hash) {
        throw 'Installed game changed. Run the full installer to synchronize the private copy.'
    }
}
$ownerId = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
& icacls.exe $runtime /inheritance:r /grant:r ("*" + $ownerId + ':(OI)(CI)F') '*S-1-5-18:(OI)(CI)F' '*S-1-5-32-544:(OI)(CI)F' | Out-Null
if ($LASTEXITCODE) { throw 'Could not protect the private runtime.' }

if (!$BuildOnly) {
    $archive = Join-Path $runtime 'OWML.zip'
    $digest = '6aaffdc7e958fe05f8c096e1eb69a0b6241facadbef624177d7573089b9bd2ed'
    if (!(Test-Path -LiteralPath $archive)) {
        Invoke-WebRequest 'https://github.com/ow-mods/owml/releases/download/2.16.3/OWML.zip' -OutFile "$archive.part"
        if ((Get-FileHash "$archive.part").Hash -ne $digest) { throw 'Unexpected OWML download.' }
        Move-Item -LiteralPath "$archive.part" -Destination $archive
    }
    if ((Get-FileHash $archive).Hash -ne $digest) { throw 'Invalid OWML archive.' }
    Expand-Archive -LiteralPath $archive -DestinationPath $owml -Force
    $python = Join-Path $runtime 'venv/Scripts/python.exe'
    if (!(Test-Path -LiteralPath $python)) {
        & python -m venv (Join-Path $runtime 'venv')
        if ($LASTEXITCODE) { throw 'Python setup failed.' }
    }
    & $python -m pip install -q --disable-pip-version-check -r (Join-Path $PSScriptRoot 'requirements.txt')
    if ($LASTEXITCODE) { throw 'MCP install failed.' }
    # OWML writes to Managed and boot.config. Only point it at our private game copy.
    if ($GameDir.StartsWith($runtime, [StringComparison]::OrdinalIgnoreCase) -or
        $runtime.StartsWith($GameDir, [StringComparison]::OrdinalIgnoreCase)) { throw 'Game and runtime must be separate.' }
    if ((Test-Path -LiteralPath $copy) -and (Get-Item -LiteralPath $copy).LinkType) { throw 'Unexpected game link.' }
    & robocopy.exe $GameDir $copy /E /XJ /COPY:DAT /R:1 /W:1 /NFL /NDL /NP /NJH /NJS
    if ($LASTEXITCODE -ge 8) { throw 'Game copy failed.' }
    $config = Get-Content -Raw -LiteralPath (Join-Path $owml 'OWML.DefaultConfig.json') | ConvertFrom-Json
    $config.gamePath = $copy
    $config.forceExe = $true
    $config | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $owml 'OWML.Config.json') -Encoding utf8NoBOM
    [PSCustomObject]@{ source = $GameDir; assembly = (Get-FileHash $gameAssembly).Hash } |
        ConvertTo-Json | Set-Content -LiteralPath (Join-Path $runtime 'install.json') -Encoding utf8NoBOM
}

$binaries = Join-Path $runtime 'venv/Lib/site-packages/imageio_ffmpeg/binaries'
$encoder = @(Get-ChildItem -LiteralPath $binaries -File -Filter 'ffmpeg-win-*.exe')
if ($encoder.Count -ne 1 -or $encoder[0].LinkType) { throw 'Missing video encoder. Run the full installer.' }
Add-Type -Path (Join-Path $PSHOME 'Microsoft.CodeAnalysis.dll')
Add-Type -Path (Join-Path $PSHOME 'Microsoft.CodeAnalysis.CSharp.dll')
$trees = [Collections.Generic.List[Microsoft.CodeAnalysis.SyntaxTree]]::new()
foreach ($src in (Get-ChildItem -LiteralPath (Join-Path $PSScriptRoot 'mod') -Filter '*.cs')) {
    $trees.Add([Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree]::ParseText([IO.File]::ReadAllText($src.FullName), $null, $src.Name))
}
$refs = [Collections.Generic.List[Microsoft.CodeAnalysis.MetadataReference]]::new()
foreach ($dll in (Get-ChildItem -LiteralPath $managed -Filter '*.dll')) {
    $refs.Add([Microsoft.CodeAnalysis.MetadataReference]::CreateFromFile($dll.FullName))
}
foreach ($name in 'OWML.Common.dll','OWML.ModHelper.dll','0Harmony.dll') {
    $refs.Add([Microsoft.CodeAnalysis.MetadataReference]::CreateFromFile((Join-Path $owml $name)))
}
$options = [Microsoft.CodeAnalysis.CSharp.CSharpCompilationOptions]::new([Microsoft.CodeAnalysis.OutputKind]::DynamicallyLinkedLibrary)
$compilation = [Microsoft.CodeAnalysis.CSharp.CSharpCompilation]::Create('OuterWildsMCP', $trees, $refs, $options)
$memory = [IO.MemoryStream]::new()
try {
    $result = $compilation.Emit($memory)
    $result.Diagnostics | Where-Object { $_.Severity -eq 'Error' -or ($_.Severity -eq 'Warning' -and $_.Id -ne 'CS1701') } |
        ForEach-Object { Write-Host $_.ToString() }
    if (!$result.Success) { throw 'Mod compilation failed.' }
    [void](New-Item -ItemType Directory -Force -Path $mod)
    [IO.File]::WriteAllBytes((Join-Path $mod 'OuterWildsMCP.dll'), $memory.ToArray())
} finally { $memory.Dispose() }
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'mod/manifest.json') -Destination $mod
Copy-Item -LiteralPath $encoder[0].FullName -Destination (Join-Path $mod 'ffmpeg.exe')
$key = Join-Path $mod 'bridge.key'
if (!(Test-Path -LiteralPath $key)) { [IO.File]::WriteAllBytes($key, [Security.Cryptography.RandomNumberGenerator]::GetBytes(32)) }
if ((Get-Item -LiteralPath $key).Length -ne 32) { throw 'Invalid existing bridge credential.' }
Write-Host 'Outer Wilds MCP mod ready.'
exit 0
