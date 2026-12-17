using System;
using System.Buffers;
using System.IO;
using System.Net.WebSockets;
using System.Threading;
using System.Threading.Tasks;

namespace CloudJump.Brain.Transport;

/// <summary>
/// Low-level WebSocket frame I/O helpers that handle fragmentation.
/// </summary>
internal static class WebSocketFrameIO
{
    private const int DefaultBufferSize = 64 * 1024;

    /// <summary>
    /// Reads a complete WebSocket message (handling fragmentation) into a byte array.
    /// Returns null if the connection closed cleanly.
    /// </summary>
    public static async Task<byte[]?> ReadMessageAsync(WebSocket webSocket, CancellationToken ct = default)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(DefaultBufferSize);
        try
        {
            using var ms = new MemoryStream();
            WebSocketReceiveResult result;
            do
            {
                ct.ThrowIfCancellationRequested();
                result = await webSocket.ReceiveAsync(buffer, ct).ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    return null; // connection closed
                }
                ms.Write(buffer, 0, result.Count);
            }
            while (!result.EndOfMessage);

            return ms.ToArray();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>
    /// Sends a text message as a single WebSocket text frame.
    /// </summary>
    public static async Task SendTextAsync(WebSocket webSocket, string text, CancellationToken ct = default)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(text);
        await webSocket.SendAsync(bytes, WebSocketMessageType.Text, true, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Sends a binary message as a single WebSocket binary frame.
    /// </summary>
    public static async Task SendBinaryAsync(WebSocket webSocket, ReadOnlyMemory<byte> bytes, CancellationToken ct = default)
    {
        await webSocket.SendAsync(bytes, WebSocketMessageType.Binary, true, ct).ConfigureAwait(false);
    }
}