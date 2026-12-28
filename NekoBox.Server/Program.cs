using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR;
using NekoBox.Common;
using NekoBox.Server;

const string connectLimit = "connect";

var builder = WebApplication.CreateBuilder(args);

// Loopback only by default: a Cloudflare tunnel is then the sole way in from outside. "Hosted" accepts connections
// from other machines, for platforms such as Render that put their own HTTPS proxy in front of the server.
var port = builder.Configuration.GetValue("Port", 5210);
var hosted = builder.Configuration.GetValue("Hosted", false);
builder.WebHost.ConfigureKestrel(options =>
{
    if (hosted)
    {
        options.ListenAnyIP(port);
    }
    else
    {
        options.ListenLocalhost(port);
    }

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
    // Cloudflare sets this header itself, so callers cannot fake it while the server is only reachable through it.
    options.AddPolicy(connectLimit, context =>
        RateLimitPartition.GetFixedWindowLimiter(
            ClientIp(context) ?? "unknown",
            _ => new FixedWindowRateLimiterOptions { PermitLimit = 60, Window = TimeSpan.FromMinutes(1) }));
});

var app = builder.Build();
app.UseRateLimiter();

// Also the health check, so it must stay outside the rate limit.
app.MapGet("/", () => "NekoBox server is running.");
// Shows callers only their own address, to check that rate limiting tells them apart on a new host.
app.MapGet("/ip", (HttpContext context) => ClientIp(context) ?? "unknown");
app.MapHub<LobbyHub>(Protocol.HubPath, options => options.Transports = HttpTransportType.WebSockets)
    .RequireRateLimiting(connectLimit);
app.Run();

static string? ClientIp(HttpContext context) => context.Request.Headers["CF-Connecting-IP"].FirstOrDefault();

public partial class Program;
