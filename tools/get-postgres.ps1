# Downloads a portable PostgreSQL into .tools for development and tests. Nothing is installed.
# Production servers should use a properly installed and backed-up PostgreSQL instead.
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
[Net.ServicePointManager]::SecurityProtocol = 'Tls12'
$version = '18.7.0'
$tools = Join-Path (Split-Path $PSScriptRoot) '.tools'
$target = Join-Path $tools 'postgres'
if (Test-Path (Join-Path $target 'bin\postgres.exe')) { Write-Host 'PostgreSQL is already there.'; return }

New-Item -ItemType Directory -Force $target | Out-Null
$url = "https://repo1.maven.org/maven2/io/zonky/test/postgres/embedded-postgres-binaries-windows-amd64/$version/embedded-postgres-binaries-windows-amd64-$version.jar"
$zip = Join-Path $tools 'pg.zip'
Invoke-WebRequest $url -OutFile $zip -UseBasicParsing
$expected = (Invoke-WebRequest "$url.sha1" -UseBasicParsing).Content
if ($expected -is [byte[]]) { $expected = [Text.Encoding]::ASCII.GetString($expected) }
if ($expected.Trim().Split(' ')[0] -ne (Get-FileHash $zip -Algorithm SHA1).Hash) { Remove-Item $zip; throw 'The download is damaged. Try again.' }
$unpacked = Join-Path $tools 'jar'
Expand-Archive $zip $unpacked -Force
tar -xf (Get-ChildItem $unpacked -Filter *.txz -Recurse | Select-Object -First 1).FullName -C $target
Remove-Item $zip, $unpacked -Recurse -Force
Write-Host "PostgreSQL $version is ready in $target"
