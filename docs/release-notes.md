**New since 0.10.0**

- **Server status:** the app shows at the top right which server it uses and how many are working, such as *2 of 2 servers*.
  Click it to see each server with its state, devices, version and address.
- **An alarm when a server fails:** until now, the remaining server took over silently. Now you are told, by pop-up, email or
  webhook like for any other alarm. It works without changing your configuration files. A server that is stopped normally
  causes no alarm.
- An administrator can remove a server that will not come back.
- **Fixed:** the demo now and then did not start, because its database used a port that the system also hands out. It now uses
  25432.

**Updating:** make a backup of the database first. Then replace the program files on every server and computer, and keep your
configuration. The first server that starts updates the database; after that, older servers can no longer start with it. See
also [what was new in 0.10.0](https://github.com/feg2000/NMS-Network-Monitor-System/releases/tag/v0.10.0).

This is still an early version. It has been tested with **simulated devices only**, so please
[tell us how it works with yours](https://github.com/feg2000/NMS-Network-Monitor-System/issues/new/choose).

**Windows:** download the `win-x64` file, choose *Extract All*, and start **Run office demo** in the folder. It needs no
installation, but internet access the first time, for a portable PostgreSQL. Windows may warn that the publisher is
unknown, because the programs are not signed: choose *More info*, then *Run anyway*. Compare the file with
`SHA256SUMS.txt` if you want to be sure that it is the one built here.

**Linux:** extract the `linux-x64` file and run `bash tools/run-demo.sh` in the folder. This also needs internet access the
first time.

To use it for real, see the [installation guide](https://github.com/feg2000/NMS-Network-Monitor-System/blob/main/docs/installation.md).
