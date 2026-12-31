# Installing it for real

> **Before live use:** this has been tested with simulated devices only. Try it with your own equipment, let it run for
> some weeks beside your current monitoring, and have its security reviewed.

## Overview

```text
 Desktop apps ──HTTPS──► Server 1 ◄──HTTPS──► Server 2 ──► PostgreSQL
                            │                    │
                            └── SNMP, ping, OpenMetrics ──► your devices
                            ◄────────── SNMP traps ───────┘
```

You need:

- **Two or more servers**, Windows or Linux. One also works, but nothing takes over when it fails.
- **PostgreSQL**, tested with version 18. All servers share it, so make it highly available and back it up.
- **A certificate for each server**, trusted by the other servers and by the PCs with the app.
- **Read-only SNMP access** to your devices, preferably SNMPv3.
- **A PC with the .NET 10 SDK** to build the programs. The servers and operator PCs do not need .NET.

Correct time on all servers matters, so use NTP.

### Firewall

| From | To | Port |
|---|---|---|
| Operator PCs and the other servers | Servers | TCP, the port in `NMS_URL`, such as 443 |
| Servers | PostgreSQL | TCP 5432 |
| Servers | Devices | UDP 161 for SNMP, ping, and TCP for OpenMetrics if you use it |
| Devices | Servers | UDP 162 for traps |

## 1. Build

```powershell
dotnet publish src\NetworkMonitor.Server  -c Release -r win-x64 --self-contained -o publish\server
dotnet publish src\NetworkMonitor.Desktop -c Release -r win-x64 --self-contained -o publish\desktop
```

Use `-r linux-x64` for Linux. The configuration is not part of the result; you copy it in step 4.

## 2. Create the database

An ordinary account is enough. The servers create and update the tables themselves.

```sql
create role nms login password 'a long random password';
create database nms owner nms;
```

Turn on TLS in PostgreSQL if it runs on another computer.

## 3. Get certificates

Use your organisation's certificate authority if it has one. The certificate has to contain the name used in `NMS_URL`.
Save it with its key as a `.pfx` file that only the service account can read.

<details>
<summary>Without one: make your own with OpenSSL</summary>

```bash
# Once: the authority. Keep ca.key offline.
openssl req -x509 -newkey rsa:3072 -days 3650 -subj "/CN=Example NMS CA" -keyout ca.key -out ca.crt

# For each server
printf "subjectAltName=DNS:nms1.example.com\nextendedKeyUsage=serverAuth" > nms1.ext
openssl req -newkey rsa:3072 -nodes -subj "/CN=nms1.example.com" -keyout nms1.key -out nms1.csr
openssl x509 -req -in nms1.csr -CA ca.crt -CAkey ca.key -CAcreateserial -days 825 -extfile nms1.ext -out nms1.crt
openssl pkcs12 -export -inkey nms1.key -in nms1.crt -out nms1.pfx
```

Then trust `ca.crt` on every server and operator PC:

- Windows, as administrator: `certutil -addstore Root ca.crt`
- Debian and Ubuntu: copy it to `/usr/local/share/ca-certificates/` and run `sudo update-ca-certificates`

</details>

## 4. Prepare the configuration

Copy the [`config`](../config) folder to every server, for example to `C:\NetworkMonitor\config` or
`/etc/network-monitor/config`. Keep it the same on all of them; the app warns when it differs. Change at least
these in `system.yaml`:

- `credentials`: how to sign in to your devices. Keep passwords out of the file with `${env:NAME}` or `${file:path}`.
- `discovery.allowedNetworks`: the only networks that may be contacted. The standard file allows all private addresses.
- `discovery.addDevices`: `review` if an engineer should approve new devices first.

Email and webhook alerts are in `alarms.yaml`. See [Configuration](configuration.md) for everything else.

## 5. Install the servers

Each server gets its settings from environment variables:

| Variable | Meaning |
|---|---|
| `NMS_URL` | Address of this server, such as `https://nms1.example.com`. Must be `https` unless it is this computer. |
| `NMS_DATABASE` | PostgreSQL connection string. Use `SSL Mode=VerifyFull` across a network. |
| `NMS_CLUSTER_KEY` | The same random text of 32 or more characters on every server |
| `NMS_NODE_ID` | A different name on each server. Defaults to the computer name. |
| `NMS_CONFIG` | Full path of the configuration folder, or several separated by semicolons |
| `NMS_ADMIN_PASSWORD` | Creates the first account, `admin`. At least 12 characters. Remove it afterwards. |
| `NMS_METRICS_TOKEN` | Optional. Lets Prometheus read `/metrics` from another computer. |
| `NMS_TRAP_PORT` | Optional. Overrides the trap port. |
| `Kestrel__Certificates__Default__Path` | The `.pfx` file |
| `Kestrel__Certificates__Default__Password` | Its password |

`openssl rand -base64 48` makes a good cluster key.

### Windows

Copy `publish\server` to `C:\NetworkMonitor\server`. Then, as administrator:

```powershell
sc.exe create NetworkMonitor binPath= "C:\NetworkMonitor\server\NetworkMonitor.Server.exe" start= delayed-auto obj= "NT SERVICE\NetworkMonitor"
sc.exe failure NetworkMonitor reset= 86400 actions= restart/5000/restart/30000/restart/60000

$key = 'HKLM:\SYSTEM\CurrentControlSet\Services\NetworkMonitor'
Set-ItemProperty $key -Name Environment -Type MultiString -Value @(
    'NMS_NODE_ID=nms1'
    'NMS_URL=https://nms1.example.com'
    'NMS_DATABASE=Host=db.example.com;Database=nms;Username=nms;Password=...;SSL Mode=VerifyFull'
    'NMS_CLUSTER_KEY=...'
    'NMS_CONFIG=C:\NetworkMonitor\config'
    'NMS_ADMIN_PASSWORD=...'
    'Kestrel__Certificates__Default__Path=C:\NetworkMonitor\nms1.pfx'
    'Kestrel__Certificates__Default__Password=...'
)

New-NetFirewallRule -DisplayName 'Network Monitor' -Direction Inbound -Protocol TCP -LocalPort 443 -Action Allow
New-NetFirewallRule -DisplayName 'Network Monitor traps' -Direction Inbound -Protocol UDP -LocalPort 162 -Action Allow
New-EventLog -LogName Application -Source NetworkMonitor.Server
Start-Service NetworkMonitor
```

- Every user of the computer can normally read that registry key. In `regedit`, remove **Users** from its permissions.
- Give `NT SERVICE\NetworkMonitor` read access to the configuration and the `.pfx` file, and nobody else to the latter.
- If the Windows **SNMP Trap** service is running, it uses port 162. Stop and disable it.
- Warnings and errors are in the Windows **Application** event log.

### Linux

Copy `publish/server` to `/opt/network-monitor`. The server needs the ICU libraries (`libicu` on most systems).

```bash
sudo useradd --system --no-create-home --shell /usr/sbin/nologin nms
sudo chmod +x /opt/network-monitor/NetworkMonitor.Server
sudo touch /etc/network-monitor/server.env
sudo chown root:root /etc/network-monitor/server.env && sudo chmod 600 /etc/network-monitor/server.env
sudo chown nms:nms /etc/network-monitor/nms1.pfx && sudo chmod 400 /etc/network-monitor/nms1.pfx
```

`/etc/network-monitor/server.env`:

```ini
NMS_NODE_ID=nms1
NMS_URL=https://nms1.example.com
NMS_DATABASE="Host=db.example.com;Database=nms;Username=nms;Password=...;SSL Mode=VerifyFull"
NMS_CLUSTER_KEY=...
NMS_CONFIG=/etc/network-monitor/config
NMS_ADMIN_PASSWORD=...
Kestrel__Certificates__Default__Path=/etc/network-monitor/nms1.pfx
Kestrel__Certificates__Default__Password=...
```

`/etc/systemd/system/network-monitor.service`:

```ini
[Unit]
Description=Network Monitor server
Wants=network-online.target
After=network-online.target

[Service]
Type=notify
User=nms
EnvironmentFile=/etc/network-monitor/server.env
ExecStart=/opt/network-monitor/NetworkMonitor.Server
Restart=always
RestartSec=5
# Ports below 1024 (443 and 162), and ping
AmbientCapabilities=CAP_NET_BIND_SERVICE CAP_NET_RAW
CapabilityBoundingSet=CAP_NET_BIND_SERVICE CAP_NET_RAW
NoNewPrivileges=true
ProtectSystem=strict
ProtectHome=true
PrivateTmp=true

[Install]
WantedBy=multi-user.target
```

```bash
sudo systemctl daemon-reload
sudo systemctl enable --now network-monitor
journalctl -u network-monitor -f
```

### Check

`https://nms1.example.com/health/ready` answers `"ok"` when the server and its database connection work. Start the
second server in the same way, with its own `NMS_NODE_ID`, `NMS_URL` and certificate. Then sign in once and remove
`NMS_ADMIN_PASSWORD` from both.

## 6. Install the app

Copy `publish\desktop` to each operator PC, and list all servers in `desktop.json` next to the program:

```json
{
  "servers": [ "https://nms1.example.com", "https://nms2.example.com" ],
  "userName": "",
  "startView": "",
  "fullScreen": false
}
```

Start `NetworkMonitor.Desktop.exe`. The app uses one server and changes to the next when that one fails. For a wall
screen, set `fullScreen` to `true` and `startView` to the id of a page in `views.yaml`.

## 7. Add accounts

Give everyone their own account. There is no screen for this yet, so use PowerShell:

```powershell
$server = 'https://nms1.example.com'
$login = Invoke-RestMethod "$server/api/login" -Method Post -ContentType 'application/json' -Body (@{
    name = 'admin'; password = Read-Host 'Your admin password' } | ConvertTo-Json)
$headers = @{ Authorization = "Bearer $($login.token)" }

Invoke-RestMethod "$server/api/users/maria" -Method Put -Headers $headers -ContentType 'application/json' -Body (@{
    password = Read-Host 'New password for maria'; role = 'Operator'; disabled = $false } | ConvertTo-Json)

Invoke-RestMethod "$server/api/users" -Headers $headers    # lists all accounts
```

| Role | May also |
|---|---|
| `Viewer` | see everything |
| `Operator` | acknowledge alarms |
| `Engineer` | change devices and alerts, and start discovery |
| `Admin` | manage accounts |

To block someone, send the same request with `disabled = $true` and without `password`. Five wrong passwords lock an
account for five minutes.

## 8. Add your devices

1. On your devices, create a read-only SNMP user. Send traps to **every** server; duplicates are ignored.
2. In the app, choose **Devices > Add device** and enter your main switch.
3. Open it and choose **Discover**. Start with one switch and check the result before doing the whole network.
4. Unplug something harmless and check that the alarm arrives where it should.

## Looking after it

**Back up** the database and the configuration folder. For example: `pg_dump -Fc -d nms -f nms.dump`

**Update:** back up the database, stop all servers, replace the program folder on each, and start them again. The
first one updates the database. An older version may not work with an updated database, so going back means restoring
the backup.

**Watch the monitoring itself:** let another system check `/health/ready` on every server.

**Disk space:** see [Size](configuration.md#size). Adjust `storage` in `system.yaml`.

### Grafana

Optional. Let Prometheus scrape `/metrics` of one server, which covers all devices, and point an unmodified Grafana at
Prometheus. Readings are in `nms_reading`, with the labels `device`, `metric`, `instance_name`, `site` and `type`.

## If something goes wrong

| Problem | What to do |
|---|---|
| The server stops at once | The log says why, such as "NMS_URL is not set" or an error in a configuration file. |
| "Waiting for the database" | Check `NMS_DATABASE`, the firewall and PostgreSQL's `pg_hba.conf`. |
| The app reports a certificate or SSL error | The PC does not trust the certificate, or its name differs from the address in `desktop.json`. |
| "The servers have different configuration files" | Copy the same configuration folder to all servers. |
| A device is not responding | Check its SNMP user, its access list and UDP port 161 from **every** server. |
| No traps arrive | Check UDP port 162, and that the trap comes from the address the device has in the app. |
