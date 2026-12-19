using System.Net;

namespace CloudJump.Voice.Tests;

/// <summary>
/// A minimal fake HTTP "server" on 127.0.0.1 backed by HttpListener — the
/// stand-in for whisper.cpp in unit tests. NO real downloads happen in tests.
/// </summary>
public sealed class FakeHttpServer : IDisposable
{
    private readonly HttpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _loop;

    public FakeHttpServer(Func<HttpListenerContext, CancellationToken, Task> handler)
    {
        int port = GetFreePort();
        BaseAddress = new Uri($"http://127.0.0.1:{port}/");
        _listener = new HttpListener();
        _listener.Prefixes.Add(BaseAddress.ToString());
        _listener.Start();
        Handler = handler;
        _loop = Task.Run(() => LoopAsync(_cts.Token));
    }

    public Uri BaseAddress { get; }

    public Func<HttpListenerContext, CancellationToken, Task> Handler { get; }

    public static int GetFreePort()
    {
        var socket = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        socket.Start();
        int port = ((IPEndPoint)socket.LocalEndpoint).Port;
        socket.Stop();
        return port;
    }

    public static async Task ServeBytesAsync(HttpListenerContext ctx, byte[] bytes, CancellationToken ct)
    {
        ctx.Response.ContentType = "application/octet-stream";
        ctx.Response.ContentLength64 = bytes.Length;
        await ctx.Response.OutputStream.WriteAsync(bytes, ct);
        ctx.Response.Close();
    }

    private async Task LoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            HttpListenerContext ctx;
            try
            {
                var receiveTask = _listener.GetContextAsync();
                var completed = await Task.WhenAny(receiveTask, Task.Delay(Timeout.Infinite, ct));
                if (completed != receiveTask)
                {
                    break;
                }

                ctx = await receiveTask;
            }
            catch
            {
                break;
            }

            try
            {
                await Handler(ctx, ct);
            }
            catch
            {
                try { ctx.Response.Abort(); }
                catch { /* socket already gone */ }
            }
        }
    }

    public void Dispose()
    {
        _cts.Cancel();
        try { _listener.Stop(); }
        catch { }
        try { _loop.Wait(TimeSpan.FromSeconds(2)); }
        catch { }
        _cts.Dispose();
    }
}
