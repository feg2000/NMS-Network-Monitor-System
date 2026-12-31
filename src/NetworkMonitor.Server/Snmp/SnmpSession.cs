using System.Globalization;
using System.Net;
using System.Text;
using Lextm.SharpSnmpLib;
using Lextm.SharpSnmpLib.Messaging;
using Lextm.SharpSnmpLib.Security;
using NetworkMonitor.Core;
using NetworkMonitor.Core.Configuration;
using NetworkMonitor.Core.Discovery;

namespace NetworkMonitor.Server.Snmp;

public sealed class SnmpFailure(string message) : Exception(message);

/// <summary>A credential with its secrets read, ready to use for any number of devices.</summary>
public sealed class SnmpAccess
{
    public VersionCode Version { get; }
    public OctetString Community { get; }
    public OctetString User { get; }
    public IPrivacyProvider Privacy { get; }
    public UserRegistry Users { get; } = new();
    private readonly Levels _level;

    /// <summary>
    /// True if a message has at least the configured protection, so nobody can downgrade a device to
    /// plain messages. The library gives messages that fail authentication or decryption an unknown type.
    /// </summary>
    public bool Trusts(ISnmpMessage message) => message.Version == Version && message.TypeCode() != SnmpType.Unknown
        && (Version == VersionCode.V3 ? (message.Header.SecurityLevel & _level) == _level : message.Community() == Community);

    public SnmpAccess(CredentialDef c)
    {
        Version = c.Version switch { SnmpVersion.V1 => VersionCode.V1, SnmpVersion.V2c => VersionCode.V2, _ => VersionCode.V3 };
        Community = new OctetString(Secrets.Resolve(c.Community) ?? "");
        User = new OctetString(c.User ?? "");
        _level = (c.Auth == SnmpAuth.None ? 0 : Levels.Authentication) | (c.Privacy == SnmpPrivacy.None ? 0 : Levels.Privacy);
        var authPhrase = new OctetString(Secrets.Resolve(c.AuthPassphrase) ?? "");
        var privacyPhrase = new OctetString(Secrets.Resolve(c.PrivacyPassphrase) ?? "");

        // MD5, SHA-1 and DES are obsolete but some older equipment supports nothing better.
#pragma warning disable CS0618
        IAuthenticationProvider auth = c.Auth switch
        {
            SnmpAuth.None => DefaultAuthenticationProvider.Instance,
            SnmpAuth.Md5 => new MD5AuthenticationProvider(authPhrase),
            SnmpAuth.Sha1 => new SHA1AuthenticationProvider(authPhrase),
            SnmpAuth.Sha256 => new SHA256AuthenticationProvider(authPhrase),
            SnmpAuth.Sha384 => new SHA384AuthenticationProvider(authPhrase),
            _ => new SHA512AuthenticationProvider(authPhrase),
        };
        Privacy = c.Privacy switch
        {
            SnmpPrivacy.None => new DefaultPrivacyProvider(auth),
            SnmpPrivacy.Des => new DESPrivacyProvider(privacyPhrase, auth),
            SnmpPrivacy.Aes128 => new AESPrivacyProvider(privacyPhrase, auth),
            SnmpPrivacy.Aes192 => new AES192PrivacyProvider(privacyPhrase, auth),
            _ => new AES256PrivacyProvider(privacyPhrase, auth),
        };
#pragma warning restore CS0618
        if (Version == VersionCode.V3) Users.Add(User, Privacy);
    }
}

/// <summary>Read-only requests to one device. It has no way to send an SNMP Set.</summary>
public sealed class SnmpSession(IPEndPoint device, SnmpAccess access, TimeSpan timeout, int retries)
{
    private const int MaxPerRequest = 20;
    private const int BulkRows = 20;
    private const int MaxRows = 50_000;
    private ISnmpMessage? _discovery;

    /// <summary>Returns the values that exist; missing objects are left out.</summary>
    public async Task<List<Variable>> GetAsync(IReadOnlyCollection<string> oids, CancellationToken ct)
    {
        var result = new List<Variable>();
        foreach (var chunk in oids.Chunk(MaxPerRequest))
        {
            var response = await Request(chunk, bulk: false, next: false, ct);
            if (response.Pdu().ErrorStatus.ToInt32() == 0)
            {
                result.AddRange(response.Pdu().Variables.Where(Exists));
                continue;
            }

            // SNMP v1 rejects the whole request when one object is missing.
            if (chunk.Length > 1)
                foreach (var oid in chunk) result.AddRange(await GetAsync([oid], ct));
        }
        return result;
    }

    public async Task<List<Variable>> WalkAsync(string root, CancellationToken ct)
    {
        var result = new List<Variable>();
        var last = root;
        while (result.Count < MaxRows)
        {
            var response = await Request([last], bulk: access.Version != VersionCode.V1, next: true, ct);
            var rows = response.Pdu().Variables;
            if (response.Pdu().ErrorStatus.ToInt32() != 0 || rows.Count == 0) return result;
            foreach (var row in rows)
            {
                var oid = Text(row.Id);
                if (!Exists(row) || !DeviceRules.IsUnder(oid, root)) return result;

                // Some faulty agents repeat themselves, which would otherwise loop forever.
                if (Compare(oid, last) <= 0) return result;
                result.Add(row);
                last = oid;
            }
        }
        return result;
    }

    private async Task<ISnmpMessage> Request(IEnumerable<string> oids, bool bulk, bool next, CancellationToken ct)
    {
        var variables = oids.Select(o => new Variable(new ObjectIdentifier(o))).ToList();
        for (var attempt = 0; ; attempt++)
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(timeout);
            try
            {
                var transport = SnmpTransport.For(device);
                var isV3 = access.Version == VersionCode.V3;
                if (isV3 && _discovery is null)
                    _discovery = await transport.ExchangeAsync(device, Messenger.GetNextDiscovery(SnmpType.GetRequestPdu).ToBytes(),
                        access.Users, m => m.TypeCode() == SnmpType.ReportPdu, limit.Token);

                var request = Build(variables, bulk, next);
                var response = await transport.ExchangeAsync(device, request.ToBytes(), access.Users, m =>
                    m.TypeCode() == SnmpType.ResponsePdu && access.Trusts(m)
                        && (isV3 ? m.MessageId() == request.MessageId() : m.RequestId() == request.RequestId())
                    || isV3 && m.TypeCode() == SnmpType.ReportPdu && m.MessageId() == request.MessageId(), limit.Token);
                if (response.TypeCode() != SnmpType.ReportPdu) return response;

                // Usually the device restarted or the clock window moved on, so start a fresh exchange.
                _discovery = null;
                if (attempt >= Math.Max(retries, 1))
                    throw new SnmpFailure($"The device refused the SNMPv3 request: {Reason(response)}");
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                _discovery = null;
                if (attempt >= retries) throw new SnmpFailure("No SNMP response.");
            }
            catch (System.Net.Sockets.SocketException ex)
            {
                if (attempt >= retries) throw new SnmpFailure($"No SNMP response ({ex.SocketErrorCode}).");
            }
        }
    }

    private ISnmpMessage Build(List<Variable> variables, bool bulk, bool next)
    {
        var id = Messenger.NextRequestId;
        if (access.Version != VersionCode.V3)
            return bulk ? new GetBulkRequestMessage(id, access.Version, access.Community, 0, BulkRows, variables)
                : next ? new GetNextRequestMessage(id, access.Version, access.Community, variables)
                : new GetRequestMessage(id, access.Version, access.Community, variables);

        var message = Messenger.NextMessageId;
        return bulk
            ? new GetBulkRequestMessage(VersionCode.V3, message, id, access.User, OctetString.Empty, 0, BulkRows, variables,
                access.Privacy, Messenger.MaxMessageSize, _discovery!)
            : new GetRequestMessage(VersionCode.V3, message, id, access.User, OctetString.Empty, variables,
                access.Privacy, Messenger.MaxMessageSize, _discovery!);
    }

    private static string Reason(ISnmpMessage report) => report.Pdu().Variables.Select(v => Text(v.Id)).FirstOrDefault() switch
    {
        "1.3.6.1.6.3.15.1.1.1.0" => "it does not support this security level",
        "1.3.6.1.6.3.15.1.1.2.0" => "its clock window does not match",
        "1.3.6.1.6.3.15.1.1.3.0" => "unknown user",
        "1.3.6.1.6.3.15.1.1.5.0" => "wrong authentication passphrase or method",
        "1.3.6.1.6.3.15.1.1.6.0" => "wrong privacy passphrase or method",
        var other => other ?? "no reason given",
    };

    private static bool Exists(Variable v) =>
        v.Data.TypeCode is not (SnmpType.NoSuchObject or SnmpType.NoSuchInstance or SnmpType.EndOfMibView or SnmpType.Null);

    public static string Text(ObjectIdentifier? oid) => oid is { } o ? string.Join('.', o.ToNumerical()) : "";

    private static int Compare(string a, string b)
    {
        var (x, y) = (a.Split('.'), b.Split('.'));
        for (var i = 0; i < Math.Min(x.Length, y.Length); i++)
        {
            var c = uint.Parse(x[i]).CompareTo(uint.Parse(y[i]));
            if (c != 0) return c;
        }
        return x.Length.CompareTo(y.Length);
    }

    /// <summary>Numeric value of a variable, or null if it is not a number.</summary>
    public static double? Number(Variable v) => v.Data switch
    {
        Integer32 i => i.ToInt32(),
        Gauge32 g => g.ToUInt32(),
        Counter32 c => c.ToUInt32(),
        Counter64 c => c.ToUInt64(),
        TimeTicks t => t.ToUInt32(),
        OctetString s => double.TryParse(s.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : null,
        _ => null,
    };

    public static SnmpRow Row(Variable v)
    {
        var bytes = v.Data switch
        {
            OctetString s => s.GetRaw(),
            IP ip => ip.GetRaw(),
            _ => [],
        };
        var text = v.Data switch
        {
            OctetString => Encoding.UTF8.GetString(bytes).TrimEnd('\0'),
            ObjectIdentifier o => Text(o),
            _ => Number(v)?.ToString(CultureInfo.InvariantCulture) ?? v.Data.ToString() ?? "",
        };
        return new(Text(v.Id), bytes, text);
    }

    public const string SysDescr = "1.3.6.1.2.1.1.1.0";
    public const string SysObjectId = "1.3.6.1.2.1.1.2.0";
    public const string SysName = "1.3.6.1.2.1.1.5.0";

    public async Task<DeviceIdentity> IdentifyAsync(CancellationToken ct)
    {
        var rows = (await GetAsync([SysDescr, SysObjectId, SysName], ct)).Select(Row).ToDictionary(r => r.Oid, r => r.Text);
        return new(rows.GetValueOrDefault(SysObjectId), rows.GetValueOrDefault(SysDescr), rows.GetValueOrDefault(SysName));
    }
}

/// <summary>Gives discovery access to devices, using the configured credentials.</summary>
public sealed class SnmpReader(Func<string, SnmpAccess> access, TimeSpan timeout) : ISnmpReader
{
    private SnmpSession Session(IPAddress address, int port, string credential) =>
        new(new(address, port), access(credential), timeout, retries: 1);

    public async Task<DeviceIdentity?> IdentifyAsync(IPAddress address, int port, string credentialId, CancellationToken ct)
    {
        try { return await Session(address, port, credentialId).IdentifyAsync(ct); }
        catch (SnmpFailure) { return null; }
    }

    public async Task<IReadOnlyList<SnmpRow>> WalkAsync(IPAddress address, int port, string credentialId, string oid, CancellationToken ct)
    {
        try { return [.. (await Session(address, port, credentialId).WalkAsync(oid, ct)).Select(SnmpSession.Row)]; }
        catch (SnmpFailure) { return []; }
    }
}
