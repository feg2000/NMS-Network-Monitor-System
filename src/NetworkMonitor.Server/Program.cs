using NetworkMonitor.Server;

var settings = new ConfigurationBuilder().AddEnvironmentVariables("NMS_").Build();
var app = await ServerApp.CreateAsync(ServerOptions.Read(settings), args);
await app.RunAsync();
