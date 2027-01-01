# Running the demo

The demo runs everything on one computer with simulated devices. It does not contact your network, and it needs no
administrator rights.

## What you need

- Windows 10 or 11, or 64-bit Linux with a desktop
- An internet connection the first time, for a portable PostgreSQL
- Free TCP ports 5080, 5081 and 25432

## Start on Windows

**With the download:** get the `win-x64` file from [Releases](https://github.com/feg2000/NMS-Network-Monitor-System/releases), choose *Extract All*, and start
**Run office demo** in the folder. Windows may warn that the publisher is unknown, because the programs are not signed.
Choose *More info*, then *Run anyway*.

**From the source**, with the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0):

```powershell
git clone https://github.com/feg2000/NMS-Network-Monitor-System.git
cd NMS-Network-Monitor-System
powershell -ExecutionPolicy Bypass -File tools\run-demo.ps1
```

## Start on Linux

**With the download:** get the `linux-x64` file from [Releases](https://github.com/feg2000/NMS-Network-Monitor-System/releases), and then:

```bash
tar -xzf NetworkMonitor-*-linux-x64.tar.gz
cd NetworkMonitor-*-linux-x64
bash tools/run-demo.sh
```

**From the source**, with the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0):

```bash
git clone https://github.com/feg2000/NMS-Network-Monitor-System.git
cd NMS-Network-Monitor-System
bash tools/run-demo.sh
```

Start it as an ordinary user, not as root. It needs `curl`, `unzip` and `xz`, and says so if one is missing. The servers
need ICU, and `ping` for devices that do not answer SNMP. The app needs fontconfig and the usual X11 libraries. A Linux
desktop normally has all of these. On Wayland, the app uses XWayland.

## Sign in

The first start takes a few minutes. Then the app opens, and the window behind it shows the password. Sign in as `admin`. The
password is made up for your PC and is also saved in the file `demo-password.txt` in the folder `.tools`.

Closing the app stops everything. Devices, alarms and history are kept for the next time.

## The office

The app starts with a single switch, like a new installation would.

1. Open **Devices > Main switch** and choose **Discover**. Nine more devices appear on the **Overview**.
2. Watch the network diagram. A link turns red when a port or device goes down.
3. Open **Events** to see what happened, and choose **Create alert** on a line. **Add condition** adds more conditions,
   also on other devices. **Test on past data** shows when the alert would have been raised.
4. Choose **New dashboard** in the menu and add a pane, for example a line chart of **Traffic in** on the main switch.

These faults repeat every seven minutes:

| After | Fault |
|---|---|
| 1:00 | The router reports a failed sign-in in its log. Only **Events** shows it. |
| 1:30 | The printer on floor 1 is unplugged for 40 seconds |
| 2:50 | The UPS runs on battery for a minute |
| 4:20 | Access point 2 stops answering for 45 seconds |
| 5:30 | The main switch reports a failed power supply. No alert exists for this one, so you can create it. |
| 6:10 | A new printer is plugged in on floor 2 and is found by itself. This happens once after each start. |

## The airport

On Windows, start **Run airport demo** in the download, or from the source:

```powershell
powershell -ExecutionPolicy Bypass -File tools\run-demo.ps1 -Sample airport
```

On Linux:

```bash
bash tools/run-demo.sh --sample airport
```

This is a people mover with four vehicles, stations and its own dashboards. **System map** shows the vehicles moving.
It is the same program with other configuration files; see [samples/airport](../samples/airport). It has its own
database, so the two demos do not mix. Close one before starting the other.

![System map with four vehicles](images/airport-map.png)

**Network** is empty at first. Open **Devices > Station 1 switch** and choose **Discover** to fill it:

![Network of the airport with one link down](images/airport-network.png)

## See one server take over from the other

The demo runs two servers, which the app shows at the top right: **2 of 2 servers**. The script prints a command that
kills the first one. Within about ten seconds the second one polls all devices, and the app continues without a new
sign-in. It then shows **1 of 2 servers**, and a little later there is an alarm about the missing server. Wait a minute after
the start before you try this, because servers may be late at first.

## Start again from nothing

Close the app and delete `demo-office` or, for the airport, `demo-data` (`demo-airport` on Linux) in the folder
`.tools`. The password stays the same.

## If something goes wrong

| Problem | What to do |
|---|---|
| "Port ... is in use" | A demo is already running. Close its app. If there is none, another program uses the port. |
| The app says that no server can be reached | Wait a few seconds. Then look in the folder `.tools/logs`, first at `nms-a.log` and, on Windows, `nms-a.err.log`. |
| "The build failed" | Check that `dotnet --version` shows 10.0.400 or later. |
| Linux: "The app stopped with an error" and `Unable to load shared library` | Install the library it names. For `libSkiaSharp` that is fontconfig (`libfontconfig1` on Debian and Ubuntu). |
