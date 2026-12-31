namespace NetworkMonitor.Core.Configuration;

/// <summary>Reads secrets written as ${env:NAME} or ${file:path}. Other text is returned unchanged.</summary>
public static class Secrets
{
    public static string? Resolve(string? value)
    {
        if (value is null || !value.StartsWith("${") || !value.EndsWith('}')) return value;
        var parts = value[2..^1].Split(':', 2);
        if (parts.Length == 2 && parts[0] == "env")
            return Environment.GetEnvironmentVariable(parts[1])
                ?? throw new InvalidOperationException($"Environment variable '{parts[1]}' is not set.");
        if (parts.Length == 2 && parts[0] == "file")
            return File.Exists(parts[1])
                ? File.ReadAllText(parts[1]).Trim()
                : throw new InvalidOperationException($"Secret file '{parts[1]}' was not found.");
        throw new InvalidOperationException("A secret must be written as ${env:NAME} or ${file:path}.");
    }
}
