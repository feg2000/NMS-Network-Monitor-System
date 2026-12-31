using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace NetworkMonitor.Simulator;

public sealed class Scenario
{
    public int SnmpPort { get; set; } = 1161;
    public string Community { get; set; } = "public";
    public V3User V3 { get; set; } = new();
    public List<string> TrapTargets { get; set; } = [];
    public List<string> LogTargets { get; set; } = [];
    public Dictionary<string, Kind> Kinds { get; set; } = [];
    public List<SimDevice> Devices { get; set; } = [];

    /// <summary>Each link is [device, port, device, port].</summary>
    public List<List<string>> Links { get; set; } = [];
    public Vehicles Vehicles { get; set; } = new();
    public FaultPlan Faults { get; set; } = new();

    public static Scenario Load(string path) => new DeserializerBuilder()
        .WithNamingConvention(CamelCaseNamingConvention.Instance).Build().Deserialize<Scenario>(File.ReadAllText(path));

    /// <summary>
    /// Replaces the devices with a tree of the given size for load tests: every switch serves
    /// up to 20 devices, on addresses from 127.10.0.1 upwards.
    /// </summary>
    public void Scale(int count)
    {
        Devices.Clear();
        Links.Clear();
        Faults.Events.Clear();
        for (var i = 0; i < count; i++)
        {
            var isSwitch = i % 21 == 0;
            Devices.Add(new()
            {
                Id = $"load-{i:00000}", Address = $"127.{10 + i / 62500}.{i / 250 % 250}.{i % 250 + 1}",
                Kind = "switch", Ports = isSwitch ? 24 : 16,
            });
            var parent = isSwitch ? (i / 21 - 1) / 2 * 21 : i / 21 * 21;
            if (i == 0) continue;
            var port = isSwitch ? 22 + (i / 21 - 1) % 2 : i % 21;
            Links.Add([$"load-{parent:00000}", $"{port}", $"load-{i:00000}", isSwitch ? "24" : "1"]);
        }
    }
}

public sealed class V3User
{
    public string User { get; set; } = "nms";
    public string AuthPassphrase { get; set; } = "simulator-auth";
    public string PrivacyPassphrase { get; set; } = "simulator-privacy";
}

public sealed class Kind
{
    public string SysObjectId { get; set; } = "";
    public string SysDescr { get; set; } = "";
    public List<SimValue> Values { get; set; } = [];
}

public enum ValueType { Integer, Counter }

public sealed class SimValue
{
    /// <summary>{port} creates one row per port.</summary>
    public string Oid { get; set; } = "";
    public ValueType Type { get; set; }

    /// <summary>A fixed text instead of a number.</summary>
    public string? Text { get; set; }

    /// <summary>Middle of the wave; for counters, the rate per second.</summary>
    public double Value { get; set; }
    public double Wave { get; set; }
    public double Period { get; set; } = 60;
}

public sealed class SimDevice
{
    public string Id { get; set; } = "";
    public string Address { get; set; } = "";

    /// <summary>Without a kind the device does not answer SNMP.</summary>
    public string? Kind { get; set; }
    public int Ports { get; set; } = 1;
    public bool Lldp { get; set; } = true;
    public bool V3 { get; set; }

    /// <summary>Not connected until an event plugs it in.</summary>
    public bool Unplugged { get; set; }

    /// <summary>False if no device knows its IP address, only its hardware address.</summary>
    public bool AddressKnown { get; set; } = true;
}

public sealed class Vehicles
{
    public int Count { get; set; }
    public string Network { get; set; } = "127.0.4.0";
    public int Port { get; set; } = 9100;
    public double LoopSeconds { get; set; } = 180;
}

public sealed class FaultPlan
{
    public double CycleSeconds { get; set; } = 300;
    public List<Fault> Events { get; set; } = [];
}

public sealed class Fault
{
    public double At { get; set; }
    public double For { get; set; }
    public string Device { get; set; } = "";
    public int? Port { get; set; }
    public bool Offline { get; set; }

    /// <summary>Connects an unplugged device, once. It stays connected.</summary>
    public bool PlugIn { get; set; }
    public string? Oid { get; set; }

    /// <summary>Only sends a trap with this OID, and Text as its explanation.</summary>
    public string? Trap { get; set; }
    public string Text { get; set; } = "";

    /// <summary>Only sends this log message.</summary>
    public string? Log { get; set; }
    public double Value { get; set; }
}
