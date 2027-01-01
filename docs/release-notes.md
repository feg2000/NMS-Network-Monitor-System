**New since 0.9.0**

- **Alarms:** active and recovered alarms are in separate groups, a repeating alarm shows how often it came back, and
  *Acknowledge all* clears a whole group.
- **Discover** asks before it contacts a network that is not allowed yet; an administrator can allow it there.
- **Network diagram:** devices that are not connected to a known switch stay visible, in a row of their own.
- **Layout:** drag the bar between two panes to change their height, and use the menu button to shrink the menu to icons.
  The app remembers both on each computer.
- **Fixed:** an alarm that came back left its earlier entry open in the database for ever.

**Updating from 0.9.0:** replace the program files on every server and computer, and keep your configuration. The first
server that starts updates the database; after that, 0.9.0 servers can no longer start with it, so make a backup first.

This is still an early version. It has been tested with **simulated devices only**, so please
[tell us how it works with yours](https://github.com/feg2000/NMS-Network-Monitor-System/issues/new/choose).

**Windows:** download the `win-x64` file, choose *Extract All*, and start **Run office demo** in the folder. It needs no
installation, but internet access the first time, for a portable PostgreSQL. Windows may warn that the publisher is
unknown, because the programs are not signed: choose *More info*, then *Run anyway*. Compare the file with
`SHA256SUMS.txt` if you want to be sure that it is the one built here.

**Linux:** extract the `linux-x64` file and run `bash tools/run-demo.sh` in the folder. This also needs internet access the
first time.

To use it for real, see the [installation guide](https://github.com/feg2000/NMS-Network-Monitor-System/blob/main/docs/installation.md).
