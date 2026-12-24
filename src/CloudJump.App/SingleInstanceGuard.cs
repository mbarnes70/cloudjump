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
///
/// Implementation notes:
/// - Message-mode pipes are single-use: after a client disconnects, the server
///   instance cannot accept another connection, so a fresh server instance is
///   created for every connection cycle.
/// - Every error path includes a backoff delay so a persistent failure can
///   never become a tight loop that saturates the UI thread.
/// </summary>
internal sealed class SingleInstanceGuard : IDisposable
{
    private const string MutexName = "CloudJum…utex";
    private const string PipeName = "CloudJump_SingleInstance_Signal";
    private const int ErrorBackoffMs = 500;

    private Mutex? _mutex;
    private bool _ownsMutex;
    private CancellationTokenSource? _cts;

    /// <summary>
    /// Tries to become the single instance. Returns true if this process is
    /// the first one (and should continue startup); false if another instance
    /// owns it (the caller has already signaled it and should exit).
    /// </summary>
    /// <param name="window">The first instance's main window.</param>
    /// <param name="onActivate">
    /// FB-8 §3.4 (PROPOSAL-window-ux.md): optional callback invoked on the UI
    /// thread when a later launch signals this instance, so the first instance
    /// restores its window through the same centralized path as a tray click.
    /// When null, the guard keeps its legacy inline Show+Activate behavior
    /// (standalone use stays behavior-identical).
    /// </param>
    public bool TryAcquire(Window window, Action? onActivate = null)
    {
        _mutex = new Mutex(true, MutexName, out _ownsMutex);
        BootLog.Info("Guard: mutex owned=" + _ownsMutex);
        if (!_ownsMutex)
        {
            SignalExistingInstance();
            return false;
        }

        // We are first: host the pipe server so future launches can reach us.
        _cts = new CancellationTokenSource();
        BootLog.Info("Guard: listener started");
        _ = ListenLoopAsync(_cts.Token, window, onActivate);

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
            BootLog.Info("Guard: signal timed out (existing instance not reachable)");
        }
        catch (Exception ex)
        {
            BootLog.Info("Guard: signal failed: " + ex.GetType().Name);
        }
    }

    private static async Task ListenLoopAsync(CancellationToken token, Window window, Action? onActivate)
    {
        var dispatcher = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();

        while (!token.IsCancellationRequested)
        {
            NamedPipeServerStream? server = null;
            try
            {
                server = new NamedPipeServerStream(
                    PipeName,
                    PipeDirection.In,
                    1,
                    PipeTransmissionMode.Message,
                    PipeOptions.Asynchronous);

                BootLog.Info("Pipe: waiting for connection");
                await server.WaitForConnectionAsync(token);

                var buffer = new byte[1];
                _ = await server.ReadAsync(buffer, 0, 1, token);
                BootLog.Info("Pipe: signal received");

                dispatcher?.TryEnqueue(() =>
                {
                    if (onActivate != null)
                    {
                        // FB-8 §3.4: centralized restore path (tray lifecycle).
                        onActivate();
                    }
                    else
                    {
                        // Legacy inline behavior (standalone use, no callback).
                        window.AppWindow.Show();
                        window.Activate();
                    }
                });
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                // Transient or permanent pipe error: back off, then retry with a
                // fresh server instance. Never spin without a delay.
                BootLog.Info("Pipe: error " + ex.GetType().Name + ", backing off " + ErrorBackoffMs + "ms");
                try
                {
                    await Task.Delay(ErrorBackoffMs, token);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
            finally
            {
                try { server?.Dispose(); } catch { /* best effort */ }
            }
        }

        BootLog.Info("Pipe: listener exited");
    }

    public void Dispose()
    {
        _cts?.Cancel();
        _cts?.Dispose();
        _cts = null;
        if (_ownsMutex)
        {
            try { _mutex?.ReleaseMutex(); } catch { /* already released */ }
        }
        _mutex?.Dispose();
        _mutex = null;
    }
}