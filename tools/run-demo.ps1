# Runs the whole demo on this PC: database, simulated devices, two servers and the desktop app.
# Use -Sample airport for a people mover with vehicles and a site map instead of an office.
# Closing the desktop app stops everything. With -NoDesktop, press Ctrl+C to stop.
param([switch]$NoDesktop, [ValidateSet('office', 'airport')][string]$Sample = 'office')
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$tools = Join-Path $root '.tools'
$logs = Join-Path $tools 'logs'
$data = Join-Path $tools $(if ($Sample -eq 'airport') { 'demo-data' } else { "demo-$Sample" })
$passwordFile = Join-Path $tools 'demo-password.txt'
$config = if ($Sample -eq 'airport') { Join-Path $root 'samples\airport' } else { "$(Join-Path $root 'config');$(Join-Path $root "samples\$Sample")" }
$bin = Join-Path $tools 'postgres\bin'
New-Item -ItemType Directory -Force $logs | Out-Null
$dotnet = (Get-Command dotnet -ErrorAction SilentlyContinue).Source
if (-not $dotnet) { $dotnet = Join-Path $env:ProgramFiles 'dotnet\dotnet.exe' }

# Without this check, the servers would use whatever database is already on the port.
$inUse = @(Get-NetTCPConnection -State Listen -LocalPort 5080, 5081, 55432 -ErrorAction SilentlyContinue).LocalPort | Sort-Object -Unique
if ($inUse) { throw "Port $($inUse -join ', ') is in use. If a demo is already running, close its app first." }

& (Join-Path $PSScriptRoot 'get-postgres.ps1')
& $dotnet build (Join-Path $root 'NetworkMonitor.slnx') -v quiet --nologo
if ($LASTEXITCODE -ne 0) { throw 'The build failed.' }

function New-Secret { $b = New-Object byte[] 24; $r = [Security.Cryptography.RandomNumberGenerator]::Create(); $r.GetBytes($b); [Convert]::ToBase64String($b).Replace('+', 'a').Replace('/', 'b') }
if (-not (Test-Path (Join-Path $data 'PG_VERSION'))) {
    Write-Host 'Creating the demo database. This can take a minute.'
    & (Join-Path $bin 'initdb.exe') -D $data -U postgres -A trust -E UTF8 --no-locale | Out-Null
    if (-not (Test-Path $passwordFile)) { New-Secret | Set-Content $passwordFile -Encoding ascii }
}
$password = (Get-Content $passwordFile).Trim()

$started = @()
function Start-Part($name, $project, $arguments = @()) {
    $dll = Join-Path $root "src\NetworkMonitor.$project\bin\Debug\net10.0\NetworkMonitor.$project.dll"
    Start-Process $dotnet -ArgumentList (@("`"$dll`"") + $arguments) -PassThru -WindowStyle Hidden -RedirectStandardOutput (Join-Path $logs "$name.log") -RedirectStandardError (Join-Path $logs "$name.err.log")
}
try {
    Start-Process (Join-Path $bin 'pg_ctl.exe') -ArgumentList "-D `"$data`" -l `"$(Join-Path $logs 'database.log')`" -o `"-p 55432 -h 127.0.0.1`" start" -WindowStyle Hidden
    $started += Start-Part 'simulator' 'Simulator' @("`"$(Join-Path $root "samples\simulated\$Sample.yaml")`"")
    $env:NMS_DATABASE = 'Host=127.0.0.1;Port=55432;Username=postgres;Database=postgres'
    $env:NMS_CLUSTER_KEY = New-Secret
    $env:NMS_ADMIN_PASSWORD = $password
    $env:NMS_CONFIG = $config
    foreach ($n in @(@('nms-a', 5080, 1162), @('nms-b', 5081, 1163))) {
        $env:NMS_NODE_ID = $n[0]; $env:NMS_URL = "http://127.0.0.1:$($n[1])"; $env:NMS_TRAP_PORT = $n[2]
        $started += Start-Part $n[0] 'Server'
    }
    Write-Host "`nSign in as:  admin`nPassword:    $password`n`nTo see failover, stop one server:  Stop-Process -Id $($started[1].Id)   (nms-a)`n"
    if ($NoDesktop) { while ($true) { Start-Sleep 1 } }
    $app = Start-Process $dotnet -ArgumentList "`"$(Join-Path $root 'src\NetworkMonitor.Desktop\bin\Debug\net10.0\NetworkMonitor.Desktop.dll')`"" -PassThru -WindowStyle Hidden
    $app.WaitForExit()
}
finally {
    foreach ($p in $started) { if (-not $p.HasExited) { Stop-Process -Id $p.Id -Force } }
    & (Join-Path $bin 'pg_ctl.exe') -D $data -m fast -w stop | Out-Null
}
