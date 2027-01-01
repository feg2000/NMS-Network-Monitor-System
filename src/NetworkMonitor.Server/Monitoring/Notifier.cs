using System.Net;
using System.Net.Http.Json;
using System.Net.Mail;
using Npgsql;
using NetworkMonitor.Core;
using NetworkMonitor.Core.Configuration;
using NetworkMonitor.Server.Storage;

namespace NetworkMonitor.Server.Monitoring;

/// <summary>
/// Sends queued notifications. Every server runs one; each message is claimed by a single server
/// and offered again if that server stops before confirming it.
/// </summary>
public sealed class Notifier(NpgsqlDataSource db, AlarmStore alarms, ConfigStore config, LiveState live,
    IHttpClientFactory http, ILogger<Notifier> log)
{
    private const int MaxAttempts = 12;

    private sealed record Message(long Id, Guid Alarm, AlarmEvent Event, string Channel, int Attempts);

    public async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await SendDueAsync(ct); }
            catch (Exception ex) when (!ct.IsCancellationRequested) { log.LogDebug(ex, "Cannot read notifications."); }
            await Task.Delay(TimeSpan.FromSeconds(1), ct).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    public async Task SendDueAsync(CancellationToken ct)
    {
        var due = new List<Message>();
        await using (var claim = db.CreateCommand("""
            update outbox set attempts = attempts + 1, next_attempt = now() + interval '2 minutes'
            where id in (select id from outbox where finished_at is null and next_attempt <= now()
                         order by id limit 20 for update skip locked)
            returning id, alarm_id, event, channel, attempts
            """))
        await using (var r = await claim.ExecuteReaderAsync(ct))
            while (await r.ReadAsync(ct))
                due.Add(new(r.GetInt64(0), r.GetGuid(1), Enum.Parse<AlarmEvent>(r.GetString(2)), r.GetString(3), r.GetInt32(4)));

        await Task.WhenAll(due.Select(m => Handle(m, ct)));
    }

    private async Task Handle(Message m, CancellationToken ct)
    {
        try
        {
            if (await alarms.GetAsync(m.Alarm, ct) is not { } alarm) return;
            var current = config.Current;
            var channel = current.Config.NotificationChannels.FirstOrDefault(c => c.Id == m.Channel);
            var skip = channel is null ? "channel no longer exists"
                : m.Event == AlarmEvent.Raised && alarm.ClearedAt is not null ? "cleared before it was sent"
                : m.Event == AlarmEvent.Raised && IsCovered(alarm, m.Channel) ? "part of another alarm"
                : m.Event == AlarmEvent.Cleared && await RaisedWasSkipped(m, ct) ? "the alarm itself was not sent"
                : null;
            if (skip is null) await Send(channel!, m.Event, alarm, current, ct);
            await Finish(m.Id, skip is null ? "sent" : "skipped: " + skip, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            if (m.Attempts >= MaxAttempts)
            {
                log.LogError(ex, "Gave up sending a notification through {Channel}.", m.Channel);
                await Finish(m.Id, "failed: " + ex.Message, ct);
                return;
            }
            log.LogWarning("Sending through {Channel} failed and will be retried: {Reason}", m.Channel, ex.Message);
            await using var retry = db.CreateCommand("update outbox set next_attempt = now() + $2, result = $3 where id = $1");
            retry.Parameters.Add(new() { Value = m.Id });
            retry.Parameters.Add(new() { Value = TimeSpan.FromSeconds(Math.Min(900, 5 * Math.Pow(2, m.Attempts))) });
            retry.Parameters.Add(new() { Value = ex.Message });
            await retry.ExecuteNonQueryAsync(ct);
        }
    }

    /// <summary>
    /// True if this is a side effect and the main alarm goes to the same channel. Otherwise it is sent,
    /// so that for example a channel for critical alarms only never misses one.
    /// </summary>
    private bool IsCovered(Alarm alarm, string channel)
    {
        var alarms = live.Alarms;
        if (alarms.FirstOrDefault(a => a.Id == alarm.Id) is not { Suppressed: true } related) return false;
        return related.PartOf is null || alarms.FirstOrDefault(a => a.Id == related.PartOf)?.Channels.Contains(channel) != false;
    }

    private async Task<bool> RaisedWasSkipped(Message m, CancellationToken ct)
    {
        await using var command = db.CreateCommand(
            "select result like 'skipped%' from outbox where alarm_id = $1 and channel = $2 and event = 'Raised' and finished_at is not null");
        command.Parameters.Add(new() { Value = m.Alarm });
        command.Parameters.Add(new() { Value = m.Channel });
        return await command.ExecuteScalarAsync(ct) is true;
    }

    private async Task Finish(long id, string result, CancellationToken ct)
    {
        await using var command = db.CreateCommand("update outbox set finished_at = now(), result = $2 where id = $1");
        command.Parameters.Add(new() { Value = id });
        command.Parameters.Add(new() { Value = result });
        await command.ExecuteNonQueryAsync(ct);
    }

    private async Task Send(ChannelDef channel, AlarmEvent happened, Alarm alarm, ActiveConfig current, CancellationToken ct)
    {
        var device = current.Devices.GetValueOrDefault(alarm.Device);
        var server = ServerAlarms.Is(alarm.Device) ? ServerAlarms.NameOf(alarm.Device) : null;
        var severity = current.Config.Severities.FirstOrDefault(s => s.Id == alarm.Severity)?.Name ?? alarm.Severity;
        var site = current.Config.Sites.FirstOrDefault(s => s.Id == device?.Site)?.Name ?? device?.Site ?? "";

        if (channel.Type == ChannelType.Webhook)
        {
            using var client = http.CreateClient("webhook");
            using var response = await client.PostAsJsonAsync(Secrets.Resolve(channel.Url), new
            {
                @event = happened, alarm.Id, alarm.Rule, severity, alarm.Message, alarm.Device, deviceName = server ?? device?.Name, site,
                alarm.Instance, alarm.RaisedAt, alarm.ClearedAt, system = current.System.Name,
            }, NmsJson.Options, ct);
            response.EnsureSuccessStatusCode();
            return;
        }

        var state = happened == AlarmEvent.Cleared ? "CLEARED" : severity.ToUpperInvariant();
        using var mail = new MailMessage
        {
            From = new(channel.From!),
            Subject = $"[{state}] {alarm.Message}".ReplaceLineEndings(" "),
            Body = $"{alarm.Message}\n\n{(server is null ? $"Device:   {device?.Name ?? alarm.Device} ({device?.Address})\nSite:     {site}" : $"Server:   {server}")}\nSeverity: {severity}\n"
                + $"Raised:   {alarm.RaisedAt:u}\n" + (alarm.ClearedAt is { } cleared ? $"Cleared:  {cleared:u}\n" : "") + $"\n{current.System.Name}",
        };
        foreach (var to in channel.To) mail.To.Add(to);
        using var smtp = new SmtpClient(channel.SmtpHost, channel.SmtpPort) { EnableSsl = channel.SmtpTls };
        if (channel.User is not null) smtp.Credentials = new NetworkCredential(channel.User, Secrets.Resolve(channel.Password));
        await smtp.SendMailAsync(mail, ct);
    }
}
