using System.Globalization;
using System.Net;
using NetworkMonitor.Simulator;

// Usage: NetworkMonitor.Simulator [scenario.yaml] [--scale device-count]
var scale = Array.IndexOf(args, "--scale") is var i and >= 0 ? int.Parse(args[i + 1]) : 0;
var file = args.FirstOrDefault(a => a.EndsWith(".yaml")) ?? Path.Combine(AppContext.BaseDirectory, "network.yaml");
var scenario = Scenario.Load(file);
if (scale > 0) scenario.Scale(scale);

var builder = WebApplication.CreateBuilder();
builder.Logging.SetMinimumLevel(LogLevel.Warning);
var vehicles = scenario.Vehicles;
var prefix = vehicles.Network[..(vehicles.Network.LastIndexOf('.') + 1)];
builder.WebHost.ConfigureKestrel(k =>
{
    for (var n = 1; n <= vehicles.Count; n++) k.Listen(IPAddress.Parse(prefix + n), vehicles.Port);
    if (vehicles.Count == 0) k.Listen(IPAddress.Loopback, 0);   // a web server needs at least one address
});
var app = builder.Build();
var start = DateTime.UtcNow;

app.MapGet("/metrics", (HttpContext http) =>
{
    var number = http.Connection.LocalIpAddress!.GetAddressBytes()[3];
    var t = (DateTime.UtcNow - start).TotalSeconds;
    var loop = vehicles.LoopSeconds;

    // Four equal legs with a stop at the end of each one.
    var leg = loop / 4;
    var clock = (t + (number - 1) * loop / vehicles.Count) % loop;
    var within = clock % leg / leg;
    var moving = within < 0.75;
    var done = moving ? (1 - Math.Cos(Math.PI * within / 0.75)) / 2 : 1;
    var position = ((int)(clock / leg) + done) * 25 % 100;
    var speed = moving ? 45 * Math.Sin(Math.PI * within / 0.75) : 0;
    double Signal(double shift) => -62 - 14 * Math.Pow(Math.Sin(Math.PI * (position + shift) / 25), 2);

    string F(double v) => v.ToString("0.###", CultureInfo.InvariantCulture);
    return Results.Text($$"""
        # TYPE vehicle_position_percent gauge
        vehicle_position_percent {{F(position)}}
        # TYPE vehicle_speed_kmh gauge
        vehicle_speed_kmh {{F(speed)}}
        # TYPE vehicle_radio_rssi_dbm gauge
        vehicle_radio_rssi_dbm{radio="front"} {{F(Signal(0))}}
        vehicle_radio_rssi_dbm{radio="rear"} {{F(Signal(4))}}
        # TYPE vehicle_battery_volts gauge
        vehicle_battery_volts {{F(27.2 + 0.4 * Math.Sin(t / 40 + number))}}
        # TYPE vehicle_cabin_temperature_celsius gauge
        vehicle_cabin_temperature_celsius {{F(21.5 + 1.5 * Math.Sin(t / 90 + number))}}
        # TYPE vehicle_door_state gauge
        vehicle_door_state {{(moving ? 0 : 1)}}
        # EOF

        """.ReplaceLineEndings("\n"), "application/openmetrics-text; version=1.0.0; charset=utf-8");
});

await using var network = new SimulatedNetwork(scenario);
Console.WriteLine($"Simulating {scenario.Devices.Count} network devices on SNMP port {scenario.SnmpPort} and {vehicles.Count} vehicles. Ctrl+C stops.");
using var stop = CancellationTokenSource.CreateLinkedTokenSource(app.Lifetime.ApplicationStopping);
var faults = network.RunFaultsAsync(stop.Token);
await app.RunAsync();
await faults;
