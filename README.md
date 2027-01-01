# NMS - Network Monitor System

[![Tests](https://github.com/feg2000/NMS-Network-Monitor-System/actions/workflows/tests.yml/badge.svg)](https://github.com/feg2000/NMS-Network-Monitor-System/actions/workflows/tests.yml)

Monitoring for the network devices of any organisation: switches, routers, access points, servers, UPS units, printers,
cameras and special equipment, even vehicles. It polls over SNMP and OpenMetrics, receives SNMP traps, discovers the
network, raises alarms and shows everything in a desktop app.

It only monitors. It has no function that changes a device.

![An airport people mover with four moving vehicles](docs/images/airport-map.png)

*The airport sample: vehicles move along the map while their stations, radios and UPS units are monitored. The radio in
Terminal 3 has just stopped answering. It is the same program as below, adapted by configuration alone.*

![The network behind it, with one link down](docs/images/airport-network.png)

*The network of the same sample, found by Discover. The red link is a radio that was just disconnected. The vehicles are
in a row of their own, because they are reached by radio and not through a switch port.*

## What it does

- **Finds your network:** start from one switch and it follows the links, on request, on a schedule or when a port comes up.
- **Shows it live:** a network diagram with port names, and maps that you define.
- **Your own dashboards:** everyone can put charts, tables, alarms and logs on pages of their own, or share them with the team.
- **Alarms without the noise:** an unplugged device or a failed switch is one alarm, not twenty.
- **Your own alerts:** combine conditions on several devices, and test them on past data before you save them.
- **Event history:** everything that happened on a device, with its traps and log messages (syslog), searchable and exportable.
- **Accounts:** four roles, with passwords or your company sign-in (OpenID Connect, such as Microsoft Entra ID or Keycloak).
- **Keeps running:** two or more servers share the work and take over from each other. You are told when one of them fails.
- **Configurable:** device types, readings, alarms, pages and icons are plain YAML files or set in the app.

| Office network | Create an alert |
|---|---|
| ![Network diagram with a disconnected printer](docs/images/office-overview.png) | ![Alert form](docs/images/create-alert.png) |

![A dashboard with a chart, a table, alarms and log messages](docs/images/dashboard.png)

*A dashboard that someone made in the app, without a configuration file: traffic of two ports, the state of a switch, alarms
and log messages.*

## Try the demo

Everything runs on your own computer, Windows or Linux, with simulated devices. Get the file for your system from
[Releases](https://github.com/feg2000/NMS-Network-Monitor-System/releases) and extract it.

**Windows:** start **Run office demo**, or **Run airport demo** for the vehicles.

**Linux:** run `bash tools/run-demo.sh` in the folder, or `bash tools/run-demo.sh --sample airport`.

**Or build it yourself** with the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0):

```powershell
git clone https://github.com/feg2000/NMS-Network-Monitor-System.git
cd NMS-Network-Monitor-System
powershell -ExecutionPolicy Bypass -File tools\run-demo.ps1   # on Linux: bash tools/run-demo.sh
```

The [demo guide](docs/demo.md) shows what to try.

## Documentation

| Guide | For |
|---|---|
| [Running the demo](docs/demo.md) | Trying it on your PC |
| [Installing it for real](docs/installation.md) | Servers on Windows or Linux, database, certificates, accounts, updates |
| [Configuration](docs/configuration.md) | Device types, alarms, combined alerts, discovery, sizing |

## How it fits together

| Project | Purpose |
|---|---|
| `NetworkMonitor.Desktop` | Operator app (Avalonia, Windows and Linux) |
| `NetworkMonitor.Server` | Polling, traps, alarms, notifications, discovery, API. Run two or more. |
| `NetworkMonitor.Core` | Configuration, alarm rules, discovery logic |
| `NetworkMonitor.Simulator` | Simulated devices for the demo and tests |

- **Sharing work:** devices are split into groups that servers lease through the database. When a server fails, the
  others take its groups after `leaseSeconds`. Late writes from the failed server are refused.
- **Database outage:** polling and live screens continue. Readings and alarm changes wait in memory and are saved
  later. Signing in and changing settings need the database. A server cannot start without it.
- **Notifications:** saved in the same transaction as the alarm, then sent by any server. After a crash at the wrong
  moment a message can arrive twice, but it is not lost.

## Tests

```powershell
powershell -ExecutionPolicy Bypass -File tools\get-postgres.ps1   # once
dotnet test --project tests\NetworkMonitor.Tests
```

They use a real PostgreSQL, real SNMP traffic and separate server processes, one of which is killed. To use another
database server, set `NMS_TEST_DATABASE`.

## Not done yet

- Installers and signed builds
- SNMP informs
- Trying it with real equipment, a long soak test, and an independent security review. Do these before live use.

## Contributing

Feedback is welcome, above all from real devices: [open an issue](https://github.com/feg2000/NMS-Network-Monitor-System/issues/new/choose). To change something
yourself, see [CONTRIBUTING.md](CONTRIBUTING.md).

## License

[MIT](LICENSE). The packages it uses have their own licenses.
