using System.Text;
using System.Text.RegularExpressions;

namespace NetworkMonitor.Core;

/// <param name="Level">0 is an emergency, 7 is for debugging.</param>
/// <param name="Program">The program or message code it came from, if it says so.</param>
public sealed record LogLine(int Level, int Facility, string Program, string Text);

/// <summary>Reads syslog messages of RFC 5424, of the older BSD style and of Cisco devices.</summary>
public static partial class LogText
{
    public const int MaxLength = 1000;
    public static readonly string[] Levels = ["emergency", "alert", "critical", "error", "warning", "notice", "info", "debug"];

    /// <summary>How combined alerts name a log message, where a trap has its OID.</summary>
    public static string Key(string text) => "log:" + text;

    public static bool Contains(string message, string text) => message.Contains(text, StringComparison.OrdinalIgnoreCase);

    /// <summary>Returns null if there is no text in it.</summary>
    public static LogLine? Parse(ReadOnlySpan<byte> data)
    {
        // Control characters would garble lists and exports, and the database does not accept a zero.
        var text = string.Concat(Encoding.UTF8.GetString(data[..Math.Min(data.Length, 8192)]).Select(c => char.IsControl(c) ? ' ' : c)).Trim(' ', '\uFEFF');
        var (level, facility) = (5, 1);   // what the standard assumes when nothing is given
        if (Priority().Match(text) is { Success: true } p && int.Parse(p.Groups[1].Value) is var code and <= 191)
        {
            (level, facility) = (code % 8, code / 8);
            text = text[p.Length..];
        }
        var (program, message) = Split(text);
        if (message.Length > MaxLength) message = message[..MaxLength];
        return message.Length == 0 ? null : new(level, facility, program.Length > 100 ? program[..100] : program, message);
    }

    private static (string Program, string Message) Split(string text)
    {
        if (text.StartsWith("1 ") && text.Split(' ', 7) is { Length: 7 } parts)
        {
            // 1 TIME HOST PROGRAM PROCESS ID [data] message
            var end = DataEnd(parts[6]);
            var program = parts[3] == "-" ? "" : parts[3];
            var message = parts[6][end..].Trim(' ', '\uFEFF');
            if (message.Length == 0) message = end > 1 ? parts[6][..end] : parts[5].Trim('-');
            return (program, program.Length > 0 && message.Length > 0 ? $"{program}: {message}" : message);
        }
        if (Cisco().Match(text) is { Success: true } cisco) return (cisco.Groups[1].Value, text[cisco.Index..].Trim());

        var rest = text;
        if (Time().Match(rest) is { Success: true } time)
        {
            rest = rest[time.Length..];
            var word = rest.IndexOf(' ');
            if (word > 0 && !rest[..word].EndsWith(':')) rest = rest[(word + 1)..];   // the device's own name
        }
        rest = rest.Trim();
        return Tag().Match(rest) is { Success: true } tag ? (tag.Groups[1].Value, $"{tag.Groups[1].Value}: {rest[tag.Length..].Trim()}") : ("", rest);
    }

    private static int DataEnd(string text)
    {
        if (!text.StartsWith('[')) return Math.Min(1, text.Length);
        var quoted = false;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '\\') i++;
            else if (text[i] == '"') quoted = !quoted;
            else if (text[i] == ']' && !quoted && (i + 1 == text.Length || text[i + 1] != '[')) return i + 1;
        }
        return text.Length;
    }

    [GeneratedRegex(@"^<(\d{1,3})>")]
    private static partial Regex Priority();

    [GeneratedRegex(@"%([A-Z][A-Z0-9_]*(?:-[A-Z0-9_]+)*-[0-7]-[A-Z0-9_]+):")]
    private static partial Regex Cisco();

    [GeneratedRegex(@"^(?:[A-Z][a-z]{2} [ \d]\d (?:\d{4} )?\d\d:\d\d:\d\d(?:\.\d+)?|\d{4}-\d\d-\d\dT[\d:.]+(?:Z|[+-]\d\d:?\d\d)?):? +")]
    private static partial Regex Time();

    [GeneratedRegex(@"^([\w./-]{1,48})(?:\[\d+\])?: ")]
    private static partial Regex Tag();
}
