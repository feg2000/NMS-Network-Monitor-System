**New since 0.9.2**

- **Your own dashboards:** choose **New dashboard** in the menu and add charts, tables, alarms, log messages or the network
  diagram. A page is private, or engineers and administrators share it with everyone.
- **Charts of single ports:** choose the ports that a chart, a table or bars show.
- **Arrange the menu:** drag the pages into the order you like, or right-click one.
- The app has its own icon, and the button that hides the menu is clearer.
- **Fixed:** in a narrow pane, the text beside **Acknowledge all** ran under the button.

**Updating:** make a backup of the database first. Then replace the program files on every server and computer, and keep your
configuration. The first server that starts updates the database; after that, older servers can no longer start with it.

This is still an early version. It has been tested with **simulated devices only**, so please
[tell us how it works with yours](https://github.com/feg2000/NMS-Network-Monitor-System/issues/new/choose).

**Windows:** download the `win-x64` file, choose *Extract All*, and start **Run office demo** in the folder. It needs no
installation, but internet access the first time, for a portable PostgreSQL. Windows may warn that the publisher is
unknown, because the programs are not signed: choose *More info*, then *Run anyway*. Compare the file with
`SHA256SUMS.txt` if you want to be sure that it is the one built here.

**Linux:** extract the `linux-x64` file and run `bash tools/run-demo.sh` in the folder. This also needs internet access the
first time.

To use it for real, see the [installation guide](https://github.com/feg2000/NMS-Network-Monitor-System/blob/main/docs/installation.md).
