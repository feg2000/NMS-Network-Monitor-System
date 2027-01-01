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
- **On Linux servers, `ping` and the ICU libraries.** Most systems have both; very small ones may not. See [Linux](#linux).

Correct time on all servers matters, so use NTP.

### Firewall

| From | To | Port |
|---|---|---|
| Operator PCs and the other servers | Servers | TCP, the port in `NMS_URL`, such as 443 |
| Servers | PostgreSQL | TCP 5432 |
| Servers | Devices | UDP 161 for SNMP, ping, and TCP for OpenMetrics if you use it |
| Devices | Servers | UDP 162 for traps, UDP 514 for log messages |
| Servers | Your company sign-in, if you use one | TCP 443 |

## 1. Get the programs

Download the file for Windows or Linux from [Releases](https://github.com/feg2000/NMS-Network-Monitor-System/releases). It has the folders `server`, `desktop` and
`config`. Nothing else has to be installed, not even .NET.

<details>
<summary>Or build them yourself</summary>

With the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0):

```powershell
dotnet publish src\NetworkMonitor.Server  -c Release -r win-x64 --self-contained -o publish\server
dotnet publish src\NetworkMonitor.Desktop -c Release -r win-x64 --self-contained -o publish\desktop
```

Use `-r linux-x64` for Linux. Below, `publish\server` and `publish\desktop` are then the folders `server` and `desktop`.

</details>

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
- `discovery.allowedNetworks`: the networks that Discover may contact. The standard file allows all private addresses, so
  narrow it if you can. Administrators can allow more in the app.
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
| `NMS_TRAP_PORT`, `NMS_LOG_PORT` | Optional. Override the ports for traps and log messages. |
| `Kestrel__Certificates__Default__Path` | The `.pfx` file |
| `Kestrel__Certificates__Default__Password` | Its password |

`openssl rand -base64 48` makes a good cluster key.

### Windows

Copy the folder `server` to `C:\NetworkMonitor\server`. Then, as administrator:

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
New-NetFirewallRule -DisplayName 'Network Monitor traps and logs' -Direction Inbound -Protocol UDP -LocalPort 162, 514 -Action Allow
New-EventLog -LogName Application -Source NetworkMonitor.Server
Start-Service NetworkMonitor
```

- Every user of the computer can normally read that registry key. In `regedit`, remove **Users** from its permissions.
- Give `NT SERVICE\NetworkMonitor` read access to the configuration and the `.pfx` file, and nobody else to the latter.
- If the Windows **SNMP Trap** service is running, it uses port 162. Stop and disable it.
- Warnings and errors are in the Windows **Application** event log.

### Linux

Copy the folder `server` to `/opt/network-monitor`. The server needs `ping`, to watch devices that do not
answer SNMP, and the ICU libraries. Check with `command -v ping`, and install what is missing:

```bash
sudo apt install iputils-ping libicu-dev   # Debian, Ubuntu
sudo dnf install iputils libicu            # Fedora, Red Hat
sudo zypper install iputils libicu         # openSUSE, SUSE
```

Then prepare the account and the files:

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
# Ports below 1024 (443, 162 and 514), and ping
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

Copy the folder `desktop` to each operator PC, and list all servers in `desktop.json` next to the program:

```json
{
  "servers": [ "https://nms1.example.com", "https://nms2.example.com" ],
  "userName": "",
  "startView": "",
  "fullScreen": false
}
```

Start `NetworkMonitor.Desktop.exe`, or on Linux `NetworkMonitor.Desktop` after `chmod +x NetworkMonitor.Desktop`. The app uses one server and changes to the next when that one fails, so list them all. For a wall
screen, set `fullScreen` to `true` and `startView` to the id of a page in `views.yaml`.

## 7. Add accounts

Give everyone their own account: sign in as `admin` and open **Accounts**. People change their own password by clicking
their name at the top right.

| Role | May also |
|---|---|
| Viewer | see everything |
| Operator | acknowledge alarms |
| Engineer | change devices and alerts, and start discovery |
| Admin | manage accounts |

Five wrong passwords lock an account for five minutes. Changes to accounts and sign-ins are written to the `audit` table.

### With your company's accounts

People can also sign in with Microsoft Entra ID, Keycloak, Okta or another OpenID Connect provider. Register the app
there:

- Type: **native or desktop app**, public client with PKCE
- Redirect address: `http://localhost`. If your provider needs a fixed port, use for example `http://localhost:8400` and
  set the same as `redirectUri`.
- Roles or groups in the ID token, as a list of texts

Then add this to `system.yaml` on all servers:

```yaml
system:
  companySignIn:
    name: Example Inc.                 # the button says "Sign in with Example Inc."
    authority: https://login.microsoftonline.com/<tenant id>/v2.0
    clientId: <application id>
    # clientSecret: ${env:NMS_OIDC_SECRET}   # only if your provider requires one
    roleClaim: roles                   # or groups
    roles:
      viewer: [nms-viewers]
      operator: [nms-operators]
      engineer: [nms-engineers]
      admin: [nms-admins]
```

With Entra ID, create these as **App roles** and assign people or groups to them. With Keycloak, `authority` looks like
`https://login.example.com/realms/example`, and a mapper has to add the roles or groups to the ID token.

- The highest matching role counts, and it is read at each sign-in. People without a match have no access.
- A sign-in lasts up to 12 hours. To end someone's access at once, block the account under **Accounts** as well.
- Keep one administrator with a password, for the day when the company sign-in does not work.

This has been tested with a simulated provider, not yet with the products named here.

## 8. Add your devices

1. On your devices, create a read-only SNMP user. Send traps and log messages (syslog, UDP) to **every** server;
   duplicates are ignored.
2. In the app, choose **Devices > Add device** and enter your main switch.
3. Open it and choose **Discover**. Start with one switch and check the result before doing the whole network.
4. Unplug something harmless and check that the alarm arrives where it should.

## Looking after it

**Back up** the database and the configuration folder. For example: `pg_dump -Fc -d nms -f nms.dump`

**Update:** back up the database, stop all servers, replace the program folder on each, and start them again. The
first one updates the database. An older version may not work with an updated database, so going back means restoring
the backup.

**Watch the servers themselves:** the app shows at the top right how many servers are working, such as *2 of 2 servers*.
Click it to see each of them. When a server fails, the others raise an alarm after about 20 seconds (two times
`leaseSeconds`), which goes to your notification channels like any other. A server that you stop normally is listed as
stopped, without an alarm. After replacing a server, an administrator can remove the old one from the list.

![The list of servers, one of which does not respond](images/servers.png)

To change the alarm, for example its severity or who is told, edit the rule with `event: serverFailed` in `alarms.yaml`.
Without such a rule, a standard one applies; with `enabled: false`, there is no alarm.

If all servers fail at once, nobody is left to tell you. For that, let another system check `/health/ready` on every server.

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
| No traps or log messages arrive | Check UDP ports 162 and 514, and that they come from the address the device has in the app. **Events** shows ignored ones once an hour. If another syslog program runs on the server, it may use port 514. |
| The company button is missing | The server cannot reach the provider, or `companySignIn` has a mistake. The log says which. |
| "The company sign-in did not work" | The server's log has the reason, such as a wrong client id or redirect address. |
