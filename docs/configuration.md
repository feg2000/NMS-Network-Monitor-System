# Configuration

[`config`](../config) is a starting point for any organisation. It has common device types and alarm rules, and no devices. To begin:

1. Put your SNMP login under `credentials` in `system.yaml`.
2. In the app, add your main switch or router and choose **Discover**.

All YAML files in the folder are read together, so split them any way you like. Changes apply within seconds. If a file
has a mistake, the previous configuration stays in use and the app shows the problem. Put the same files on every
server; the app warns if they differ.

| What | File |
|---|---|
| Polling, discovery, retention, severities, credentials | `system.yaml` |
| Equipment types: readings, units, states, how SNMP recognises them | `device-types.yaml` |
| Icons (SVG path data) | `icons.yaml` |
| Alarm rules, trap rules, email, webhook and pop-up channels | `alarms.yaml` |
| Menu and dashboards | `views.yaml` |
| Sites and devices, if you prefer files over the app; `repeat` creates many similar ones | see [samples/airport/sites](../samples/airport/sites) |

`NMS_CONFIG` can name several folders, separated by semicolons. A file in a later folder replaces the one with the same
name in an earlier folder, so your own changes can be kept apart from the standard files.

Devices, settings and alerts made in the app are stored in the database and shared by all servers.

Secrets can be written as `${env:NAME}` or `${file:path}`. The device types use standard
readings. For readings that only one vendor has, add the OIDs from its MIB files.

## Alarms

An alarm rule with `switchPorts: true` watches switch ports. Empty ports are ignored: a port counts as used when a
device is known on it or it has worked before.

Alarms with the same cause are shown as one. An unplugged device shows as its port alarm, a failed switch as one alarm
for the switch, and a cut cable between two switches once. The others can be shown as side effects. The main alarm takes
the highest severity among them, and acknowledging it covers them all. A side effect is still sent to a channel that
does not get the main alarm. This needs known links, so run Discover first.

A condition can count: with `times: 4` and `withinMinutes: 60` it has to become true four times within an hour. Trap
rules can count in the same way. An alarm from a trap that no other trap clears ends when someone acknowledges it.

When a problem ends by itself, its alarm moves to **Recovered** and stays there until someone
acknowledges it, so that nobody overlooks a device that fails every night. If it comes back before that, the list shows
how often it happened. With `keepClearedUntilAcknowledged: false` under `system.alarms`, recovered alarms disappear at
once and are only listed under **Events**.

## Event history

**Events**, and **Event history** on a device's page, list alarms, traps, state changes, lost connections and settings
changes. They can be filtered, searched and exported. **Create alert** starts an alert from an event, and **Test on past
data** shows when it would have been raised, using the detailed readings that are still stored (`rawRetentionDays`).

All traps from known devices are kept for `eventRetentionDays`, with or without a rule. Repetitions within a minute are
combined. Traps from unknown addresses or with a wrong login are summarised once an hour for each sender. Set
`events: false` on a state that changes all the time, such as doors.

### The devices' own log messages

Most switches, routers, firewalls and servers can send their log (syslog). Tell each device to send it to every server,
to UDP port 514. The messages then appear under **Events**, and **Create alert** makes an alert from one.

```yaml
system:
  logs:
    enabled: true
    level: notice        # less important messages are ignored
    maxPerMinute: 100    # different messages kept from one device
  storage:
    logRetentionDays: 30
```

Only messages from the addresses of known devices are accepted. Syslog has no proof of who sent a message, so anyone in
the network could forge one. Do not base an alert on it alone if that matters. TCP and TLS are not supported.

In the files, an alert for a log message is a trap rule with `logText` instead of `oid`:

```yaml
trapRules:
  - { id: login-failed, name: Failed sign-ins, logText: "LOGIN_FAILED", times: 5, withinMinutes: 10, severity: major, message: "{device}: {text}" }
```

## Combined alerts

**Add condition** in the alert form adds conditions, also on other devices. Each can be a reading, a lost connection or a
trap or log message. Readings of one device can be combined as "all at the same time" or "any". Otherwise, all
conditions have to happen within some minutes. In the files these are `patternRules`:

```yaml
patternRules:
  - id: power-problem
    name: Power problem
    withinMinutes: 5
    inOrder: true
    severity: major
    steps:
      - { device: ups-server-room, metric: battery-charge, when: below, value: 50 }
      - { device: main-switch, oid: 1.3.6.1.6.3.1.1.5.1, label: Restarted }
```

With `countOngoing` (the default), a reading that began earlier also counts while it is still true. For `inOrder` across
devices polled by different servers, the clocks of the servers have to agree, so use NTP. The order is only as exact as
the polling interval.

## Discovery

Discovery reads the LLDP, CDP, MAC and ARP tables of each device and follows the links. It never sweeps address
ranges, and only contacts addresses inside the allowed networks.

The standard files allow all private addresses (`10.x`, `172.16.x` to `172.31.x` and `192.168.x`). For a device in another
network, the app asks when you choose **Discover**, and also after it has found devices it may not contact. Only an
administrator can allow a network, because Discover tries your SNMP login on the devices there. The answer is saved for
all servers and can be removed on the same page. To allow less, change `system.discovery.allowedNetworks` in the files.
The list does not limit devices that you add yourself.

Discovery runs:

- **When you choose Discover** on a device. The first one also tells the schedule where to start.
- **On a schedule:** `schedule.every` can be `off`, `hourly`, `daily`, `weekly`, or a time such as `30m`, `6h` or `2d`.
  `at` sets the time of day, `day` the weekday and `timeZone` the time zone. The shortest interval is 5 minutes.
- **When a switch port comes up** (`onPortUp`), after `portUpDelaySeconds`. Only that switch is read again.

Devices that answer SNMP are monitored fully. Others are watched with ping if they answer it (`ping`), and are
otherwise only shown. Automatic discoveries announce new devices through `eventRules`. With `addDevices: review`, they
wait until an engineer approves them on their page.

Limits: a basic switch may know only the hardware address of a device. Its IP address then has to come from the router,
so start Discover from the router once if it supports SNMP. Devices behind an unmanaged switch are reported as a
warning, because their wiring is unknown. Devices that only speak OpenMetrics have to be configured. On Linux, the
server needs `ping` (package `iputils` or `iputils-ping`) or the right to send pings itself (`CAP_NET_RAW`), and the ICU
libraries.

In the network diagram, a link is green when it is up, red when the device or port at either end is down, and grey when
its state is unknown. The labels are port names; set `showPorts: false` on a `topology` widget to hide them. A dashed
link closes a loop, so it is a second path. The app does not know which path the switches are currently using. Devices
without a known cable are in a row below the network.

Drag the handle between two parts of a page to change their heights, and double-click it for the standard size. The app
remembers this for each person on their own computer. The standard size comes from `rowSpan`.

The button above the menu reduces it to icons. `icon` on a view chooses another one from `icons.yaml`.


## Dashboards

**In the app:** choose **New dashboard** in the menu. Start with an empty page or with a copy of another one, then choose **Add
pane**: a line chart, bars, a table, one large number, device tiles, the network diagram, alarms or log messages. Every step
is saved at once, and **Undo** takes it back.

![A dashboard with a chart, a table, alarms and log messages](images/dashboard.png)

| Who | Can |
|---|---|
| Everyone | make dashboards that only they see |
| Engineers and administrators | also make dashboards for everyone, and change or delete those of others |

Only the person who made a shared dashboard can make it private again. When an account is deleted, its shared dashboards stay
and its private ones are deleted. Dashboards are in the database, so they are included in its backup.

Drag the pages in the menu to arrange them, or right-click one. The app remembers the order on each computer.

**In `views.yaml`:** these pages come first in the menu, and the app does not change them.

```yaml
views:
  - id: uplinks
    name: Uplinks
    columns: 4
    widgets:
      - { title: Internet, type: chart, metric: traffic-in, match: { devices: [main-switch] }, instances: [ge1], rangeMinutes: 1440, columnSpan: 2, rowSpan: 2 }
      - { title: Errors, type: logs, logLevel: error, logText: link, rangeMinutes: 1440, columnSpan: 2, rowSpan: 2 }
```

Types are `chart`, `gauge` (bars), `table`, `stat` (one large number), `deviceOverview` (tiles), `topology` (network diagram),
`alarmList` and `logs`. `instances` are the rows of a table, such as port names. `match` can name `devices`, `types`, `sites` or
`tags`.

A chart shows at most 8 lines. Periods of more than six hours use the 5-minute values.

## Size

Measured with `tools\load-test.ps1` on a 4-core laptop (i7-8650U) that also ran the simulator and the database:

| 5,000 devices, about 50 readings each, every 10 s | |
|---|---|
| Readings per second | about 25,600 |
| Each of 2 servers | 1.5 CPU cores, 1 GB memory |
| Stored per second | about 8,700 |

Storage at that rate would be about 70 GB a day, because every simulated traffic counter changes all the time. Set
`deadband` or `history: false` on readings you do not need in detail, and choose `rawRetentionDays` to match.
