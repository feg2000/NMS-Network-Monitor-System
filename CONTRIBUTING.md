# Contributing

Thank you for helping. You do not have to write code: **trying it with a real device and telling us how it went** is the
most useful thing right now. There is a [form](https://github.com/feg2000/NMS-Network-Monitor-System/issues/new/choose) for that.

For a small fix, just send a pull request. For anything bigger, open an issue first, so that you do not spend days on
something that does not fit.

## Build and test

You need the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0). On Windows:

```powershell
powershell -ExecutionPolicy Bypass -File tools\get-postgres.ps1   # once, a portable PostgreSQL
dotnet build NetworkMonitor.slnx
dotnet test --project tests\NetworkMonitor.Tests
```

On Linux, use any PostgreSQL 18 and set `NMS_TEST_DATABASE`, for example to
`Host=127.0.0.1;Username=postgres;Password=...;Persist Security Info=true`. The tests create and use their own databases.

All tests take about six minutes. While working, run one group, such as:

```powershell
dotnet tests\NetworkMonitor.Tests\bin\Debug\net10.0\NetworkMonitor.Tests.dll -class NetworkMonitor.Tests.DesktopTests
```

`tools\run-demo.ps1`, or `tools/run-demo.sh` on Linux, shows your change in the app. The [README](README.md#how-it-fits-together) explains the projects.

## Send a pull request

1. Fork the repository and make a branch.
2. Add a test that fails without your change.
3. Update the guides in `docs` if people will notice the change.
4. Open the pull request. The tests run by themselves on Windows and Linux. For your first one, they start after approval.

One pull request for one thing is much easier to review.

## What fits

- **It only monitors.** Nothing that changes a device.
- **Works for any organisation.** What only one needs belongs in configuration files, not in the program.
- **Common equipment** is welcome in `config/device-types.yaml`. Say which model you tried it with.
- **Few packages.** Please ask before adding one. Its license has to go together with [MIT](LICENSE).
- **No secrets or private data** in code, samples, pictures or logs.

Your contribution is published under the project's [MIT license](LICENSE).

**Found a security problem?** Please do not describe it in a public issue. Open one that only asks for a private contact.
