using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using NetworkMonitor.Core;
using NetworkMonitor.Core.Configuration;
using NetworkMonitor.Server;
using NetworkMonitor.Server.Monitoring;
using NetworkMonitor.Server.Storage;
using Xunit;

namespace NetworkMonitor.Tests;

/// <summary>Sends notifications to a local web server and a local mail server.</summary>
public sealed class NotifierTests(PostgresFixture postgres) : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("nms-notify-").FullName;
    private readonly HttpListener _web = new();
    private readonly TcpListener _mail = new(IPAddress.Loopback, 0);
    private readonly List<string> _posts = [];
    private int _webStatus = 200;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Factory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }

    public void Dispose()
    {
        _web.Close();
        _mail.Stop();
        Directory.Delete(_folder, recursive: true);
    }

    private async Task<(NpgsqlDataSource Db, Notifier Notifier, Func<Alarm, AlarmEvent, string, Task> Raise)> Start()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        _web.Prefixes.Add($"http://127.0.0.1:{port}/");
        _web.Start();
        _ = Task.Run(async () =>
        {
            while (_web.IsListening)
            {
                var context = await _web.GetContextAsync();
                using var reader = new StreamReader(context.Request.InputStream);
                var body = await reader.ReadToEndAsync();
                lock (_posts) _posts.Add(body);
                context.Response.StatusCode = _webStatus;
                context.Response.Close();
            }
        });
        _mail.Start();

        await File.WriteAllTextAsync(Path.Combine(_folder, "a.yaml"), $$"""
            severities: [{ id: major, name: Major }]
            deviceTypes: [{ id: t, protocol: openMetrics }]
            devices: [{ id: core, type: t, address: x }, { id: d, name: Radio, type: t, address: x, parent: core }]
            alarmRules: [{ id: r, metric: reachable, when: equal, value: 0, severity: major }]
            notificationChannels:
              - { id: hook, type: webhook, url: "http://127.0.0.1:{{port}}/" }
              - { id: mail, type: email, smtpHost: 127.0.0.1, smtpPort: {{((IPEndPoint)_mail.LocalEndpoint).Port}}, smtpTls: false, from: nms@test, to: [ops@test] }
            """, Ct);
        var db = await postgres.CreateDatabase();
        var options = new ServerOptions { NodeId = "n", Url = new("http://127.0.0.1"), Database = "", ClusterKey = "", ConfigFolder = _folder };
        var config = new ConfigStore(db, options, NullLogger<ConfigStore>.Instance);
        await config.StartAsync(Ct);
        var cluster = new ClusterMembership(db, () => new("n", "", "", ""), new() { Shards = 1 });
        await cluster.JoinAsync(Ct);
        await cluster.TickAsync(Ct);

        var live = new LiveState();
        live.Update(new() { Id = "core", Name = "core", Connected = _coreUp }, "n");
        var store = new AlarmStore(db);
        return (db, new(db, store, config, live, new Factory(), NullLogger<Notifier>.Instance), async (alarm, happened, channel) =>
        {
            Assert.True(await store.SaveAsync(new(alarm, happened, alarm.ClearedAt is null, 0, cluster.Owned[0]), [channel], TimeSpan.Zero, Ct));
            _alarms.RemoveAll(a => a.Id == alarm.Id);
            _alarms.Add(alarm);
            live.SetAlarms("n", _alarms);
            live.RefreshAlarms(new(config.Current.Config, config.Current.Devices), new HashSet<string> { "n" });
        });
    }

    private bool _coreUp = true;
    private readonly List<Alarm> _alarms = [];

    private static Alarm NewAlarm() => new()
    {
        Key = "r|d|", Rule = "r", Device = "d", Severity = "major", Message = "Radio is not responding", RaisedAt = DateTimeOffset.UtcNow,
    };

    private static async Task<string> Result(NpgsqlDataSource db, string happened)
    {
        await using var command = db.CreateCommand($"select coalesce(result, 'waiting') from outbox where event = '{happened}'");
        return (string)(await command.ExecuteScalarAsync(Ct))!;
    }

    [Fact]
    public async Task WebhookIsRetriedAfterAFailureAndThenSentOnce()
    {
        var (db, notifier, raise) = await Start();
        await using var _ = db;
        await raise(NewAlarm(), AlarmEvent.Raised, "hook");

        _webStatus = 500;
        await notifier.SendDueAsync(Ct);
        Assert.Contains("500", await Result(db, "Raised"));

        _webStatus = 200;
        await using (var now = db.CreateCommand("update outbox set next_attempt = now()")) await now.ExecuteNonQueryAsync(Ct);
        await notifier.SendDueAsync(Ct);
        await notifier.SendDueAsync(Ct);
        Assert.Equal("sent", await Result(db, "Raised"));
        Assert.Equal(2, _posts.Count);
        Assert.Contains("\"message\":\"Radio is not responding\"", _posts[1]);
    }

    [Fact]
    public async Task BriefAlarmsAndSideEffectsAreNotSent()
    {
        var (db, notifier, raise) = await Start();
        await using var _ = db;
        var brief = NewAlarm();
        await raise(brief, AlarmEvent.Raised, "hook");
        await raise(brief with { ClearedAt = DateTimeOffset.UtcNow }, AlarmEvent.Cleared, "hook");
        await notifier.SendDueAsync(Ct);
        await using (var again = db.CreateCommand("update outbox set finished_at = null, next_attempt = now() where event = 'Cleared'")) await again.ExecuteNonQueryAsync(Ct);
        await notifier.SendDueAsync(Ct);
        Assert.Equal("skipped: cleared before it was sent", await Result(db, "Raised"));
        Assert.Equal("skipped: the alarm itself was not sent", await Result(db, "Cleared"));
        Assert.Empty(_posts);
    }

    [Fact]
    public async Task NothingIsSentWhileTheUpstreamDeviceIsDown()
    {
        _coreUp = false;
        var (db, notifier, raise) = await Start();
        await using var _ = db;
        await raise(NewAlarm(), AlarmEvent.Raised, "hook");
        await notifier.SendDueAsync(Ct);
        Assert.Equal("skipped: part of another alarm", await Result(db, "Raised"));
    }

    [Fact]
    public async Task ASideEffectIsStillSentIfTheMainAlarmGoesElsewhere()
    {
        var (db, notifier, raise) = await Start();
        await using var _ = db;
        await raise(NewAlarm() with { Key = "r|core|", Device = "core", Message = "main", Channels = ["mail"] }, AlarmEvent.Cleared, "none");
        await raise(NewAlarm(), AlarmEvent.Raised, "hook");
        await notifier.SendDueAsync(Ct);
        Assert.Equal("sent", await Result(db, "Raised"));
    }

    [Fact]
    public async Task EmailReachesTheMailServer()
    {
        var (db, notifier, raise) = await Start();
        await using var _ = db;
        await raise(NewAlarm(), AlarmEvent.Raised, "mail");
        var received = ReceiveMail();
        await notifier.SendDueAsync(Ct);
        Assert.Equal("sent", await Result(db, "Raised"));
        var mail = await received.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        Assert.Contains("RCPT TO:<ops@test>", mail);
        Assert.Contains("Subject: [MAJOR] Radio is not responding", mail);
    }

    private async Task<string> ReceiveMail()
    {
        using var client = await _mail.AcceptTcpClientAsync(Ct);
        await using var stream = client.GetStream();
        using var reader = new StreamReader(stream, Encoding.ASCII);
        await using var writer = new StreamWriter(stream, Encoding.ASCII) { AutoFlush = true, NewLine = "\r\n" };
        var log = new StringBuilder();
        var data = false;
        await writer.WriteLineAsync("220 test");
        while (await reader.ReadLineAsync(Ct) is { } line)
        {
            log.AppendLine(line);
            if (data)
            {
                if (line != ".") continue;
                data = false;
                await writer.WriteLineAsync("250 ok");
            }
            else if (line == "DATA")
            {
                data = true;
                await writer.WriteLineAsync("354 go on");
            }
            else if (line == "QUIT")
            {
                await writer.WriteLineAsync("221 bye");
                break;
            }
            else
            {
                await writer.WriteLineAsync("250 ok");
            }
            if (!data && log.ToString().Contains("\n.\r\n")) break;
        }
        return log.ToString();
    }
}
