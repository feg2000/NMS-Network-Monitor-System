using System.Globalization;
using System.Text;

namespace NetworkMonitor.Core;

public sealed record MetricSample(string Name, Dictionary<string, string> Labels, double Value);

/// <summary>Reads and writes the OpenMetrics / Prometheus text format.</summary>
public static class OpenMetricsText
{
    public const string ContentType = "application/openmetrics-text; version=1.0.0; charset=utf-8";

    public static List<MetricSample> Parse(string text)
    {
        var samples = new List<MetricSample>();
        var number = 0;
        foreach (var raw in text.Split('\n'))
        {
            number++;
            var line = raw.Trim();
            if (line == "# EOF") break;
            if (line.Length == 0 || line[0] == '#') continue;
            samples.Add(ParseLine(line) ?? throw new FormatException($"Line {number} is not a valid metric sample."));
        }
        return samples;
    }

    private static MetricSample? ParseLine(string line)
    {
        var i = line.IndexOfAny(['{', ' ', '\t']);
        if (i <= 0) return null;
        var name = line[..i];
        var labels = new Dictionary<string, string>();

        if (line[i] == '{')
        {
            i++;
            while (true)
            {
                while (i < line.Length && line[i] is ' ' or ',') i++;
                if (i >= line.Length) return null;
                if (line[i] == '}') { i++; break; }

                var equals = line.IndexOf('=', i);
                if (equals < 0 || equals + 1 >= line.Length || line[equals + 1] != '"') return null;
                var key = line[i..equals].Trim();
                var value = new StringBuilder();
                for (i = equals + 2; i < line.Length && line[i] != '"'; i++)
                {
                    if (line[i] == '\\' && i + 1 < line.Length)
                        value.Append(line[++i] == 'n' ? '\n' : line[i]);
                    else
                        value.Append(line[i]);
                }
                if (i >= line.Length) return null;
                i++;
                labels[key] = value.ToString();
            }
        }

        // An optional timestamp or exemplar after the value is ignored.
        var token = line[i..].Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        return ParseValue(token) is { } parsed ? new(name, labels, parsed) : null;
    }

    private static double? ParseValue(string? token) => token switch
    {
        null => null,
        "+Inf" or "Inf" => double.PositiveInfinity,
        "-Inf" => double.NegativeInfinity,
        "NaN" => double.NaN,
        _ => double.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : null,
    };

    /// <summary>Writes gauges grouped by name, ending with the required EOF marker.</summary>
    public static string Write(IEnumerable<MetricSample> samples)
    {
        var sb = new StringBuilder();
        foreach (var family in samples.GroupBy(s => s.Name))
        {
            sb.Append("# TYPE ").Append(family.Key).Append(" gauge\n");
            foreach (var s in family)
            {
                sb.Append(s.Name);
                if (s.Labels.Count > 0)
                    sb.Append('{').AppendJoin(',', s.Labels.Select(l => $"{l.Key}=\"{Escape(l.Value)}\"")).Append('}');
                sb.Append(' ').Append(Number(s.Value)).Append('\n');
            }
        }
        return sb.Append("# EOF\n").ToString();
    }

    private static string Number(double v) =>
        double.IsPositiveInfinity(v) ? "+Inf" : double.IsNegativeInfinity(v) ? "-Inf" : v.ToString("R", CultureInfo.InvariantCulture);

    private static string Escape(string s) => s.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n");
}
