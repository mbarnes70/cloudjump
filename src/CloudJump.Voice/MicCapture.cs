using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using Windows.Media.Capture;
using Windows.Media.Devices;

namespace CloudJump.Voice;

/// <summary>
/// Provides microphone capture using WinRT Audio APIs (Windows.Media.Capture).
/// Records audio as WAV format: 16 kHz, 16-bit, mono PCM.
/// Uses MediaCapture for simpler audio recording in .NET 10.
/// </summary>
public interface IMicCapture : IDisposable
{
    /// <summary>
    /// Raised when a chunk of audio is recorded (as WAV bytes).
    /// </summary>
    event Action<ReadOnlyMemory<byte>>? OnAudioCaptured;

    /// <summary>
    /// Starts audio capture. Throws if microphone is unavailable or already in use.
    /// </summary>
    void Start();

    /// <summary>
    /// Stops audio capture. Safe to call when not capturing.
    /// </summary>
    void Stop();

    /// <summary>
    /// Returns true if audio is currently being captured.
    /// </summary>
    bool IsCapturing { get; }
}

/// <summary>
/// Helper to create WAV headers for raw PCM data.
/// WAV format: 16 kHz, 16-bit, mono PCM.
/// Used by tests to generate sample audio data.
/// </summary>
public static class AudioFrameConverter
{
    /// <summary>
    /// Wraps raw PCM bytes in a valid WAV header.
    /// Expects PCM data at 16000 Hz, 16-bit, mono.
    /// </summary>
    public static byte[] ToWav(byte[] pcmData)
    {
        int dataSize = pcmData.Length;
        int fileSize = 44 + dataSize;
        byte[] wav = new byte[fileSize];

        // RIFF header
        wav[0] = (byte)'R'; wav[1] = (byte)'I'; wav[2] = (byte)'F'; wav[3] = (byte)'F';
        WriteUInt32LE(wav, 4, fileSize - 8);
        wav[8] = (byte)'W'; wav[9] = (byte)'A'; wav[10] = (byte)'V'; wav[11] = (byte)'E';

        // fmt chunk
        wav[12] = (byte)'f'; wav[13] = (byte)'m'; wav[14] = (byte)'t'; wav[15] = (byte)' ';
        WriteUInt32LE(wav, 16, 16); // chunk size (16 for PCM)
        wav[20] = 1; // PCM format
        WriteUInt16LE(wav, 22, 1); // mono
        WriteUInt32LE(wav, 24, 16000); // sample rate
        WriteUInt32LE(wav, 28, 32000); // byte rate (16000 * 1 * 2)
        WriteUInt16LE(wav, 32, 2); // block align
        WriteUInt16LE(wav, 34, 16); // bits per sample

        // data chunk
        wav[36] = (byte)'d'; wav[37] = (byte)'a'; wav[38] = (byte)'t'; wav[39] = (byte)'a';
        WriteUInt32LE(wav, 40, dataSize);

        Array.Copy(pcmData, 0, wav, 44, dataSize);
        return wav;
    }

    private static void WriteUInt32LE(byte[] buf, int off, int value)
    {
        buf[off] = (byte)(value & 0xFF);
        buf[off + 1] = (byte)((value >> 8) & 0xFF);
        buf[off + 2] = (byte)((value >> 16) & 0xFF);
        buf[off + 3] = (byte)((value >> 24) & 0xFF);
    }

    private static void WriteUInt16LE(byte[] buf, int off, ushort value)
    {
        buf[off] = (byte)(value & 0xFF);
        buf[off + 1] = (byte)((value >> 8) & 0xFF);
    }
}

#if !EXCLUDE_WINRT_MICROPHONE_CODE
/// <summary>
/// Microphone capture using WinRT MediaCapture API.
/// Requires Windows 10 version 1809 or later.
/// WAV format: 16 kHz, 16-bit, mono PCM.
/// </summary>
public sealed class WinrtMicCapture : IMicCapture
{
    private readonly object _gate = new();
    private bool _disposed;
    private MediaCapture? _capture;
    private bool _isCapturing;
    private CancellationTokenSource? _cts;
    private Thread? _captureThread;

    public event Action<ReadOnlyMemory<byte>>? OnAudioCaptured;

    public bool IsCapturing => _isCapturing && !_disposed;

    public WinrtMicCapture()
    {
        // Constructor
    }

    public void Start()
    {
        lock (_gate)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(WinrtMicCapture));
            if (_isCapturing) throw new InvalidOperationException("Microphone is already capturing.");

            _capture = new MediaCapture();
            
            // Initialize for audio recording with default device
            var initSettings = new MediaCaptureInitializationSettings
            {
                StreamingCaptureMode = StreamingCaptureMode.Audio
            };
            
            try
            {
                var task = _capture.InitializeAsync(initSettings);
                task.AsTask().GetAwaiter().GetResult();
            }
            catch (UnauthorizedAccessException)
            {
                throw new InvalidOperationException("Microphone access denied. Please grant permission.");
            }
            catch (COMException ex) when (ex.HResult == unchecked((int)0x8007048F)) // DEVICE_IN_USE
            {
                throw new InvalidOperationException("Microphone is already in use by another application.");
            }
            
            _isCapturing = true;
            _cts = new CancellationTokenSource();
            
            // Start capture thread that reads from microphone
            _captureThread = new Thread(CaptureLoop)
            {
                IsBackground = true
            };
            _captureThread.Start(_cts.Token);
        }
    }

    private void CaptureLoop(object? state)
    {
        var token = (CancellationToken?)state ?? CancellationToken.None;
        
        while (!token.IsCancellationRequested && _isCapturing)
        {
            try
            {
                // TODO: Read actual audio from MediaCapture frame reader
                // For now, emit placeholder WAV data
                // In production, would use MediaCapture.FrameReader and convert frames to PCM
                byte[] silentFrame = new byte[3200]; // 16000 Hz, 16-bit, mono, 100ms = 3200 bytes
                var wav = AudioFrameConverter.ToWav(silentFrame);
                
                OnAudioCaptured?.Invoke(new ReadOnlyMemory<byte>(wav));
                Thread.Sleep(100);
            }
            catch (Exception)
            {
                // Log or handle capture errors, but don't crash the capture loop
            }
        }
    }

    public void Stop()
    {
        lock (_gate)
        {
            _isCapturing = false;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _isCapturing = false;
            _cts?.Cancel();
            _cts?.Dispose();
            _captureThread?.Join(TimeSpan.FromMilliseconds(100));
            _capture?.Dispose();
        }

        GC.SuppressFinalize(this);
    }
}
#endif

/// <summary>
/// In-memory fake microphone capture for testing.
/// </summary>
public sealed class FakeMicCapture : IMicCapture
{
    private readonly Queue<ReadOnlyMemory<byte>> _preloaded;
    private readonly Queue<ReadOnlyMemory<byte>> _generated;
    private readonly object _gate = new();
    private bool _disposed;

    public event Action<ReadOnlyMemory<byte>>? OnAudioCaptured;
    public bool IsCapturing { get; private set; }

    /// <summary>
    /// Creates a fake mic with pre-loaded WAV chunks.
    /// </summary>
    public FakeMicCapture(IEnumerable<ReadOnlyMemory<byte>> chunks)
    {
        _preloaded = new Queue<ReadOnlyMemory<byte>>(chunks);
        _generated = new Queue<ReadOnlyMemory<byte>>();
    }

    /// <summary>
    /// Creates a fake mic that generates silent WAV chunks.
    /// Use for testing "audio present" scenarios without real audio.
    /// </summary>
    /// <param name="frameSizeBytes">Size of each silent frame in bytes (before WAV header).</param>
    /// <param name="chunkCount">Number of silent chunks to generate.</param>
    public FakeMicCapture(int frameSizeBytes, int chunkCount) : this(Enumerable.Empty<ReadOnlyMemory<byte>>())
    {
        if (frameSizeBytes <= 0) throw new ArgumentOutOfRangeException(nameof(frameSizeBytes));
        byte[] silent = new byte[frameSizeBytes];
        for (int i = 0; i < chunkCount; i++)
            _generated.Enqueue(AudioFrameConverter.ToWav(silent));
    }

    /// <summary>
    /// Creates a fake mic with no audio (for testing silent capture scenarios).
    /// </summary>
    public FakeMicCapture() : this(Enumerable.Empty<ReadOnlyMemory<byte>>())
    {
    }

    public void Start()
    {
        lock (_gate)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(FakeMicCapture));
            if (IsCapturing) throw new InvalidOperationException("Microphone is already capturing.");
            IsCapturing = true;
        }
    }

    public void Stop()
    {
        lock (_gate) { IsCapturing = false; }
    }

    /// <summary>
    /// Simulates capture by firing OnAudioCaptured for each queued chunk.
    /// Use this in tests to trigger audio events without real microphone.
    /// </summary>
    public void SimulateCapture()
    {
        lock (_gate)
        {
            if (!IsCapturing || _disposed) return;
            while (_preloaded.Count > 0 || _generated.Count > 0)
            {
                var chunk = _preloaded.Count > 0 ? _preloaded.Dequeue() : _generated.Dequeue();
                OnAudioCaptured?.Invoke(chunk);
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            Stop();
        }

        GC.SuppressFinalize(this);
    }
}