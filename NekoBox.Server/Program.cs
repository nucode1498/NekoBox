using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR;
using NekoBox.Common;
using NekoBox.Server;

var builder = WebApplication.CreateBuilder(args);

// Loopback only: the tunnel is the sole way in from outside, and it supplies HTTPS. The CF-Connecting-IP header
// used below can only be trusted because of this.
var port = builder.Configuration.GetValue("Port", 5210);
builder.WebHost.ConfigureKestrel(options =>
{
    options.ListenLocalhost(port);
    options.Limits.MaxConcurrentUpgradedConnections = 500;
});

builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<LobbyStore>();
builder.Services.AddSingleton<LobbyNotifier>();
builder.Services.AddHostedService<ExpiryService>();
builder.Services.AddSignalR(options =>
{
    options.MaximumReceiveMessageSize = 8 * 1024;
    options.AddFilter<CallRateFilter>();
});
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(context =>
        RateLimitPartition.GetFixedWindowLimiter(
            context.Request.Headers["CF-Connecting-IP"].FirstOrDefault() ?? "local",
            _ => new FixedWindowRateLimiterOptions { PermitLimit = 60, Window = TimeSpan.FromMinutes(1) }));
});

var app = builder.Build();
app.UseRateLimiter();
app.MapGet("/", () => "NekoBox server is running.");
app.MapHub<LobbyHub>(Protocol.HubPath, options => options.Transports = HttpTransportType.WebSockets);
app.Run();

public partial class Program;
