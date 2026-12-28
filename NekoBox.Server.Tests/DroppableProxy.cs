using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;

namespace NekoBox.Server.Tests;

/// <summary>Forwards TCP to the server and can cut every connection, as a flaky tunnel would.</summary>
internal sealed class DroppableProxy : IDisposable
{
    private readonly TcpListener listener = new(IPAddress.Loopback, 0);
    private readonly ConcurrentBag<TcpClient> open = [];

    public DroppableProxy(int targetPort)
    {
        listener.Start();
        _ = AcceptAsync(targetPort);
    }

    public string Url => $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}";

    public void DropAll()
    {
        while (open.TryTake(out var client))
        {
            client.Close();
        }
    }

    public void Dispose()
    {
        listener.Stop();
        DropAll();
    }

    private async Task AcceptAsync(int targetPort)
    {
        try
        {
            while (true)
            {
                var inbound = await listener.AcceptTcpClientAsync();
                var outbound = new TcpClient();
                open.Add(inbound);
                open.Add(outbound);
                await outbound.ConnectAsync(IPAddress.Loopback, targetPort);
                _ = PumpAsync(inbound, outbound);
                _ = PumpAsync(outbound, inbound);
            }
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
        {
        }
    }

    private static async Task PumpAsync(TcpClient from, TcpClient to)
    {
        try
        {
            await from.GetStream().CopyToAsync(to.GetStream());
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
        }
    }
}
