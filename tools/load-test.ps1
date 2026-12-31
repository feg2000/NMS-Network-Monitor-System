# Measures two servers polling many simulated devices, about 50 readings each, all on this PC.
param([int]$Devices = 5000, [int]$Minutes = 4)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$tools = Join-Path $root '.tools'
$work = Join-Path $tools 'load'
$bin = Join-Path $tools 'postgres\bin'
$dotnet = (Get-Command dotnet -ErrorAction SilentlyContinue).Source
if (-not $dotnet) { $dotnet = Join-Path $env:ProgramFiles 'dotnet\dotnet.exe' }

& (Join-Path $PSScriptRoot 'get-postgres.ps1')
$out = Join-Path $work 'bin'
foreach ($p in 'Server', 'Simulator') {
    & $dotnet publish (Join-Path $root "src\NetworkMonitor.$p") -c Release -o (Join-Path $out $p) -v quiet --nologo
    if ($LASTEXITCODE -ne 0) { throw 'The build failed.' }
}

# The normal configuration, with generated devices added.
$config = Join-Path $work 'config'
if (Test-Path $config) { Remove-Item $config -Recurse -Force }
Copy-Item (Join-Path $root 'config') $config -Recurse
Remove-Item (Join-Path $config 'views.yaml') -Force
$system = Join-Path $config 'system.yaml'
(Get-Content $system -Raw).Replace('intervalSeconds: 30', 'intervalSeconds: 10') | Set-Content $system -Encoding ascii
$lines = New-Object Collections.Generic.List[string]
$lines.Add('devices:')
for ($i = 0; $i -lt $Devices; $i++) {
    $address = "127.$(10 + [math]::Floor($i / 62500)).$([math]::Floor($i / 250) % 250).$($i % 250 + 1)"
    $lines.Add(('  - {{ id: load-{0:00000}, name: "Load {0:00000}", type: switch, address: {1}, port: 1161, credential: default }}' -f $i, $address))
}
[IO.File]::WriteAllLines((Join-Path $config 'devices.yaml'), $lines)
[IO.File]::WriteAllText((Join-Path $config 'views.yaml'), "views:`n  - { id: all, name: All, widgets: [{ title: All, type: deviceOverview, groupBy: type, tileMetrics: [uptime], columnSpan: 4 }] }`n")

$data = Join-Path $work 'data'
if (Test-Path $data) { Remove-Item $data -Recurse -Force }
& (Join-Path $bin 'initdb.exe') -D $data -U postgres -A trust -E UTF8 --no-locale | Out-Null

$parts = [ordered]@{}
function Start-Part($name, $project, $arguments = @()) {
    $dll = Join-Path $out "$project\NetworkMonitor.$project.dll"
    $script:parts[$name] = Start-Process $dotnet -ArgumentList (@("`"$dll`"") + $arguments) -PassThru -WindowStyle Hidden -RedirectStandardOutput (Join-Path $work "$name.log") -RedirectStandardError (Join-Path $work "$name.err.log")
}
function Read-Metrics($port) {
    # Read as a file: the text has hundreds of thousands of lines, which PowerShell handles slowly.
    $file = Join-Path $work "metrics-$port.txt"
    (New-Object Net.WebClient).DownloadFile("http://127.0.0.1:$port/metrics", $file)
    $values = @{ time = Get-Date; live = 0 }
    foreach ($m in Select-String -Path $file -Pattern '^(nms_(?!reading\{|device)\w+)\{[^}]*\} (\S+)$') { $values[$m.Matches[0].Groups[1].Value] = [double]$m.Matches[0].Groups[2].Value }
    $values['reachable'] = @(Select-String -Path $file -Pattern '^nms_device_reachable.* 1$').Count
    foreach ($line in [IO.File]::ReadLines($file)) { $values.live++ }
    $values
}
function Read-Usage { $r = @{}; foreach ($n in $parts.Keys) { $p = Get-Process -Id $parts[$n].Id; $r[$n] = @($p.TotalProcessorTime.TotalSeconds, [math]::Round($p.WorkingSet64 / 1MB)) }; $r }

try {
    Start-Process (Join-Path $bin 'pg_ctl.exe') -ArgumentList "-D `"$data`" -l `"$(Join-Path $work 'database.log')`" -o `"-p 55433 -h 127.0.0.1 -c shared_buffers=1GB -c max_wal_size=4GB`" start" -WindowStyle Hidden
    Start-Part 'simulator' 'Simulator' @('--scale', "$Devices")
    Start-Sleep 10
    $env:NMS_DATABASE = 'Host=127.0.0.1;Port=55433;Username=postgres;Database=postgres'
    $env:NMS_CLUSTER_KEY = 'load-test-only-' + [guid]::NewGuid().ToString('N')
    $env:NMS_ADMIN_PASSWORD = 'load-test-password'
    $env:NMS_CONFIG = $config
    foreach ($n in @(@('load-a', 5090, 1172, 1524), @('load-b', 5091, 1173, 1525))) {
        $env:NMS_NODE_ID = $n[0]; $env:NMS_URL = "http://127.0.0.1:$($n[1])"; $env:NMS_TRAP_PORT = $n[2]; $env:NMS_LOG_PORT = $n[3]
        Start-Part $n[0] 'Server'
    }
    Write-Host 'Warming up for 90 seconds.'
    Start-Sleep 90
    $m1 = @((Read-Metrics 5090), (Read-Metrics 5091)); $u1 = Read-Usage; 
    Start-Sleep ($Minutes * 60)
    $m2 = @((Read-Metrics 5090), (Read-Metrics 5091)); $u2 = Read-Usage; $s = ($m2[0].time - $m1[0].time).TotalSeconds

    $polls = ($m2[0].nms_polls + $m2[1].nms_polls - $m1[0].nms_polls - $m1[1].nms_polls) / $s
    $stored = ($m2[0].nms_readings_stored + $m2[1].nms_readings_stored - $m1[0].nms_readings_stored - $m1[1].nms_readings_stored) / $s
    Write-Host ("Devices reachable:    {0} of {1}" -f $m2[0].reachable, $Devices)
    Write-Host ("Shared as:            {0} + {1}" -f $m2[0].nms_owned_devices, $m2[1].nms_owned_devices)
    Write-Host ("Polls per second:     {0:N0} (needed: {1:N0})" -f $polls, ($Devices / 10))
    Write-Host ("Readings per second:  {0:N0}" -f ($polls * $m2[0].live / $Devices))
    Write-Host ("Stored per second:    {0:N0}" -f $stored)
    Write-Host ("Waiting to be stored: {0} + {1}" -f $m2[0].nms_readings_waiting, $m2[1].nms_readings_waiting)
    foreach ($n in $parts.Keys) { Write-Host ("{0,-10} {1:N1} CPU cores, {2:N0} MB memory" -f $n, (($u2[$n][0] - $u1[$n][0]) / $s), $u2[$n][1]) }
    Write-Host ("Database files:       {0:N0} MB" -f ((Get-ChildItem (Join-Path $data 'base') -Recurse -File | Measure-Object Length -Sum).Sum / 1MB))
}
finally {
    foreach ($p in $parts.Values) { if (-not $p.HasExited) { Stop-Process -Id $p.Id -Force } }
    & (Join-Path $bin 'pg_ctl.exe') -D $data -m immediate -w stop | Out-Null
}
