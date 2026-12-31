using NetworkMonitor.Core.Configuration;

namespace NetworkMonitor.Core;

public static class NotificationRouter
{
    /// <summary>The alarm rule's own channels, plus those from matching notification rules.</summary>
    public static List<string> Channels(NmsConfig config, Alarm alarm, DeviceDef device, string? type,
        IReadOnlyList<string> ruleChannels, AlarmEvent happened) =>
        [.. ruleChannels.Concat(config.NotificationRules
            .Where(r => r.On.Contains(happened)
                && (r.Severities.Count == 0 || r.Severities.Contains(alarm.Severity))
                && DeviceRules.Matches(r.Match, device.Id, type, device.Site, device.Tags))
            .SelectMany(r => r.Channels)).Distinct()];
}
