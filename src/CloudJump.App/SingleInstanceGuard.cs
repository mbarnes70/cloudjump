using System.IO.Pipes;
using Microsoft.UI.Xaml;

namespace CloudJump.App;

/// <summary>
/// Single-instance guard.
///
/// A mutex decides who the first instance is. The first instance then hosts a
/// named-pipe server; any later launch signals that pipe (to ask the first
/// instance to activate its window) and exits. This avoids the classic
/// race where two processes both think they are first.
/// </summary>
internal sealed class SingleInstanceGuard : IDisposable
{
    private const string MutexName = "CloudJum…utex";
    private const string PipeName = "CloudJump_SingleInstance_Signal";

    private Mutex? _mutex;
    private bool _ownsMutex;
    private CancellationTokenSource? _cts;
    private NamedPipeServerStream? _server;

    /// <summary>
    /// Tries to become the single instance. Returns true if this process is
    /// the first one (and should continue startup); false if another instance
    /// owns it (the caller has already signaled it and should exit).
    /// </summary>
    public bool TryAcquire(Window window)
    {
        _mutex = new Mutex(true, MutexName, out _ownsMutex);
        BootLog.Info("Guard: mutex owned=" + _ownsMutex);
        if (!_ownsMutex)
        {
            SignalExistingInstance();
            return false;
        }

        // We are first: host the pipe server so future launches can reach us.
        try
        {
            _server = new NamedPipeServerStream(
                PipeName,
                PipeDirection.In,
                1,
                PipeTransmissionMode.Message,
                PipeOptions.Asynchronous);
            _cts = new CancellationTokenSource();
            BootLog.Info("Guard: pipe server created, listener started");
            _ = ListenLoopAsync(_server, _cts.Token, window);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine("[CloudJump] Pipe server failed: " + ex);
            // Not fatal: single-instance still works via the mutex; we just
            // won't get activation signals.
        }

        return true;
    }

    private static void SignalExistingInstance()
    {
        try
        {
            using var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.Out);
            pipe.Connect(500);
            pipe.Write(new byte[] { 1 }, 0, 1);
            pipe.Flush();
        }
        catch (TimeoutException)
        {
            System.Diagnostics.Debug.WriteLine(
                "[CloudJump] Signal: existing instance not reachable (timed out).",
                System.Diagnostics.TraceEventType.Information);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine("[CloudJump] Signal failed: " + ex);
        }
    }

    private async Task ListenLoopAsync(NamedPipeServerStream server, CancellationToken token, Window window)
    {
        var dispatcher = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
        while (!token.IsCancellationRequested)
        {
            try
            {
                BootLog.Info("Pipe: waiting for connection");
                await server.WaitForConnectionAsync(token);
                var buffer = new byte[1];
                _ = await server.ReadAsync(buffer, 0, 1, token);
                BootLog.Info("Pipe: signal received");
                dispatcher?.TryEnqueue(() =>
                {
                    window.AppWindow.Show();
                    window.Activate();
                });
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (IOException)
            {
                // Client disconnected oddly; keep serving.
            }
            catch (ObjectDisposedException)
            {
                break;
            }
        }
    }

    public void Dispose()
    {
        _cts?.Cancel();
        _server?.Dispose();
        _cts?.Dispose();
        if (_ownsMutex)
        {
            try { _mutex?.ReleaseMutex(); } catch { /* already released */ }
        }
        _mutex?.Dispose();
        _mutex = null;
    }
}