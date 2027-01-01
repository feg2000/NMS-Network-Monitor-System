# Builds the downloads: everything in one folder, for computers without .NET. The result is in .tools\release.
param([string]$Version = '0.0.0-local', [string[]]$Runtimes = @('win-x64', 'linux-x64'))
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$out = Join-Path $root '.tools\release'
$dotnet = (Get-Command dotnet -ErrorAction SilentlyContinue).Source
if (-not $dotnet) { $dotnet = Join-Path $env:ProgramFiles 'dotnet\dotnet.exe' }
if (Test-Path $out) { Remove-Item $out -Recurse -Force }
New-Item -ItemType Directory $out | Out-Null

function Write-Notices($file) {
    # MIT and similar licenses require their text to come along with the programs.
    $packages = @{}
    foreach ($p in 'Server', 'Desktop', 'Simulator') {
        $assets = Get-Content (Join-Path $root "src\NetworkMonitor.$p\obj\project.assets.json") -Raw | ConvertFrom-Json
        $folder = @($assets.packageFolders.PSObject.Properties)[0].Name
        foreach ($l in $assets.libraries.PSObject.Properties | Where-Object { $_.Value.type -eq 'package' }) { $packages[$l.Name] = Join-Path $folder $l.Value.path }
    }
    $lines = New-Object Collections.Generic.List[string]
    $lines.Add('Network Monitor uses the following software. Its own license is in LICENSE.txt.')
    $lines.Add('It also contains the .NET runtime, (c) .NET Foundation and Contributors, MIT license: https://github.com/dotnet/runtime')
    foreach ($name in $packages.Keys | Sort-Object) {
        $folder = $packages[$name]
        $m = ([xml][IO.File]::ReadAllText((Get-ChildItem $folder -Filter *.nuspec | Select-Object -First 1).FullName)).package.metadata
        $license = if ($m.license.type -eq 'expression') { $m.license.'#text' } else { 'see below' }
        $lines.Add(''); $lines.Add('=' * 80); $lines.Add("$name  $($m.projectUrl)"); $lines.Add("$($m.copyright)  License: $license")
        $own = @(Get-ChildItem $folder -File | Where-Object Name -match '^(license|third-party-notices)')
        foreach ($f in $own) { $lines.Add(''); $lines.Add([IO.File]::ReadAllText($f.FullName)) }
        $known = Get-ChildItem (Join-Path $PSScriptRoot 'licenses') | Where-Object { $name -match "(^|\.)$($_.BaseName)/" }
        foreach ($f in $known) { $lines.Add(''); $lines.Add([IO.File]::ReadAllText($f.FullName)) }
        if (-not $own -and -not $known -and $license -ne 'MIT') { throw "The license text of $name is missing. Add it to tools\licenses." }
    }
    $lines.Add(''); $lines.Add('=' * 80); $lines.Add('The MIT license, for all of the above that name it:'); $lines.Add('')
    $lines.Add((([IO.File]::ReadAllText((Join-Path $root 'LICENSE'))) -split "(?=Permission is hereby granted)")[1])
    [IO.File]::WriteAllLines($file, $lines)
}

foreach ($runtime in $Runtimes) {
    $name = "NetworkMonitor-$Version-$runtime"
    $folder = Join-Path $out $name
    foreach ($p in 'Server', 'Desktop', 'Simulator') {
        & $dotnet publish (Join-Path $root "src\NetworkMonitor.$p") -c Release -r $runtime --self-contained -p:Version=$Version -p:DebugType=none -o (Join-Path $folder $p.ToLower()) -v quiet --nologo
        if ($LASTEXITCODE -ne 0) { throw 'The build failed.' }
    }
    Get-ChildItem $folder -Recurse -Filter *.pdb | Remove-Item
    foreach ($d in 'config', 'samples', 'docs') { Copy-Item (Join-Path $root $d) $folder -Recurse }
    Copy-Item (Join-Path $root 'README.md'), (Join-Path $root 'CONTRIBUTING.md') $folder
    Copy-Item (Join-Path $root 'LICENSE') (Join-Path $folder 'LICENSE.txt')
    Write-Notices (Join-Path $folder 'THIRD-PARTY-NOTICES.txt')

    $scripts = if ($runtime -like 'win-*') { 'ps1' } else { 'sh' }
    New-Item -ItemType Directory (Join-Path $folder 'tools') | Out-Null
    Copy-Item (Join-Path $PSScriptRoot "run-demo.$scripts"), (Join-Path $PSScriptRoot "get-postgres.$scripts") (Join-Path $folder 'tools')
    if ($runtime -like 'win-*') {
        foreach ($demo in @(@('Run office demo', 'office'), @('Run airport demo', 'airport'))) {
            [IO.File]::WriteAllText((Join-Path $folder "$($demo[0]).cmd"), "@echo off`r`npowershell -NoProfile -ExecutionPolicy Bypass -File `"%~dp0tools\run-demo.ps1`" -Sample $($demo[1])`r`nif errorlevel 1 pause`r`n")
        }
        Push-Location $out; tar -a -cf "$name.zip" $name; $code = $LASTEXITCODE; Pop-Location
    }
    else { Push-Location $out; tar -czf "$name.tar.gz" $name; $code = $LASTEXITCODE; Pop-Location }
    if ($code -ne 0) { throw 'The archive could not be written.' }
}
$archives = Get-ChildItem $out -File
[IO.File]::WriteAllLines((Join-Path $out 'SHA256SUMS.txt'), [string[]]@($archives | ForEach-Object { "$((Get-FileHash $_.FullName).Hash.ToLower())  $($_.Name)" }))
$archives | ForEach-Object { Write-Host ("{0}  {1:N0} MB" -f $_.Name, ($_.Length / 1MB)) }
