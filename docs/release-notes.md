**New since 0.9.1**

- **Linux demo:** one command starts the whole demo on Linux, as on Windows.
- **Fixed, on Linux servers without `ping`:** Discover lost everything it had found, and a device watched by ping could stay
  green after it went down. Now the app says what to install. `ping` is a requirement for Linux servers.
- **Fixed:** after a long delay, a server could report for a few seconds that the database was unreachable, although it was not.
- New pictures in the guides.

**Updating:** replace the program files on every server and computer, and keep your configuration. From 0.9.1, nothing else
changes. From 0.9.0, the first server that starts updates the database; after that, 0.9.0 servers can no longer start with
it, so make a backup first. See also [what was new in 0.9.1](https://github.com/feg2000/NMS-Network-Monitor-System/releases/tag/v0.9.1).

This is still an early version. It has been tested with **simulated devices only**, so please
[tell us how it works with yours](https://github.com/feg2000/NMS-Network-Monitor-System/issues/new/choose).

**Windows:** download the `win-x64` file, choose *Extract All*, and start **Run office demo** in the folder. It needs no
installation, but internet access the first time, for a portable PostgreSQL. Windows may warn that the publisher is
unknown, because the programs are not signed: choose *More info*, then *Run anyway*. Compare the file with
`SHA256SUMS.txt` if you want to be sure that it is the one built here.

**Linux:** extract the `linux-x64` file and run `bash tools/run-demo.sh` in the folder. This also needs internet access the
first time.

To use it for real, see the [installation guide](https://github.com/feg2000/NMS-Network-Monitor-System/blob/main/docs/installation.md).
