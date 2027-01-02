using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;

namespace CloudJump.Voice;

/// <summary>
/// Provides microphone capture. Recording format: 16 kHz, 16-bit, mono PCM.
/// </summary>
public interface IMicCapture : IDisposable
{
    /// <summary>
    /// Raised when a chunk of audio is recorded. Chunks are RAW PCM bytes
    /// (NOT WAV-wrapped); the consumer concatenates all chunks of a recording
    /// and wraps the result in a single WAV header (see
    /// <see cref="AudioFrameConverter.ToWav(byte[])"/>).
    /// </summary>
    event Action<ReadOnlyMemory<byte>>? OnAudioCaptured;

    /// <summary>
    /// Starts audio capture. Throws if the microphone is unavailable or
    /// already in use, or if capture is already running.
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
/// </summary>
public static class AudioFrameConverter
{
    /// <summary>Size in bytes of the RIFF/fmt/data header produced by <see cref="ToWav(byte[])"/>.</summary>
    public const int WavHeaderSize = 44;

    /// <summary>
    /// Wraps raw PCM bytes in a valid WAV header.
    /// Expects PCM data at 16000 Hz, 16-bit, mono.
    /// </summary>
    public static byte[] ToWav(byte[] pcmData)
    {
        byte[] wav = new byte[WavHeaderSize + pcmData.Length];
        WriteWavHeader(wav, pcmData.Length);
        pcmData.CopyTo(wav, WavHeaderSize);
        return wav;
    }

    /// <summary>
    /// CJ-P3-5: writes the 44-byte RIFF/fmt/data WAV header for a PCM payload
    /// of <paramref name="dataLength"/> bytes at the start of
    /// <paramref name="destination"/> (which must have at least
    /// <see cref="WavHeaderSize"/> writable bytes). Single source of truth for
    /// the header layout: <see cref="ToWav(byte[])"/> and the single-buffer
    /// assembly in <c>VoiceSession</c> both write their header through here,
    /// so the two paths can never drift apart.
    /// </summary>
    public static void WriteWavHeader(byte[] destination, int dataLength)
    {
        int fileSize = WavHeaderSize + dataLength;

        // RIFF header
        destination[0] = (byte)'R'; destination[1] = (byte)'I'; destination[2] = (byte)'F'; destination[3] = (byte)'F';
        WriteUInt32LE(destination, 4, fileSize - 8);
        destination[8] = (byte)'W'; destination[9] = (byte)'A'; destination[10] = (byte)'V'; destination[11] = (byte)'E';

        // fmt chunk
        destination[12] = (byte)'f'; destination[13] = (byte)'m'; destination[14] = (byte)'t'; destination[15] = (byte)' ';
        WriteUInt32LE(destination, 16, 16); // chunk size (16 for PCM)
        destination[20] = 1; // PCM format
        WriteUInt16LE(destination, 22, 1); // mono
        WriteUInt32LE(destination, 24, 16000); // sample rate
        WriteUInt32LE(destination, 28, 32000); // byte rate (16000 * 1 * 2)
        WriteUInt16LE(destination, 32, 2); // block align
        WriteUInt16LE(destination, 34, 16); // bits per sample

        // data chunk
        destination[36] = (byte)'d'; destination[37] = (byte)'a'; destination[38] = (byte)'t'; destination[39] = (byte)'a';
        WriteUInt32LE(destination, 40, dataLength);
    }

    /// <summary>
    /// Strips a leading 44-byte RIFF/WAVE header from a chunk that carries one.
    /// Pre-CJ-CORE-1 capture emitters wrapped every ~100 ms frame in its own
    /// WAV header, which corrupts byte-for-byte concatenation. This strips
    /// such a header so both raw-PCM and legacy WAV-wrapped chunks can be
    /// combined into one valid WAV.
    /// Returns <c>chunk</c> unchanged when it does NOT begin with a valid
    /// 44-byte WAV header (i.e. it is already raw PCM).
    /// </summary>
    public static byte[] StripWavHeaderIfPresent(byte[] chunk)
    {
        if (!IsWavWrapped(chunk)) return chunk;
        int pcmLen = chunk.Length - WavHeaderSize;
        byte[] pcm = new byte[pcmLen];
        Array.Copy(chunk, WavHeaderSize, pcm, 0, pcmLen);
        return pcm;
    }

    /// <summary>
    /// True when <paramref name="chunk"/> begins with the exact 44-byte
    /// RIFF/WAVE header that <see cref="ToWav(byte[])"/> produces:
    /// "RIFF" + (totalSize-8), "WAVE", "fmt " (size 16, PCM, mono, 16 kHz),
    /// "data" (size = chunk.Length - 44).
    /// </summary>
    public static bool IsWavWrapped(ReadOnlySpan<byte> chunk)
    {
        if (chunk.Length < WavHeaderSize) return false;
        if (chunk[0] != (byte)'R' || chunk[1] != (byte)'I' || chunk[2] != (byte)'F' || chunk[3] != (byte)'F') return false;
        if (chunk[8] != (byte)'W' || chunk[9] != (byte)'A' || chunk[10] != (byte)'V' || chunk[11] != (byte)'E') return false;
        if (chunk[12] != (byte)'f' || chunk[13] != (byte)'m' || chunk[14] != (byte)'t' || chunk[15] != (byte)' ') return false;
        int fmtSize = ReadUInt32LE(chunk, 16);
        if (fmtSize != 16) return false;
        int audioFormat = ReadUInt16LE(chunk, 20);
        if (audioFormat != 1) return false; // PCM
        int channels = ReadUInt16LE(chunk, 22);
        if (channels != 1) return false; // mono
        int sampleRate = ReadUInt32LE(chunk, 24);
        if (sampleRate != 16000) return false;
        int bits = ReadUInt16LE(chunk, 34);
        if (bits != 16) return false;
        if (chunk[36] != (byte)'d' || chunk[37] != (byte)'a' || chunk[38] != (byte)'t' || chunk[39] != (byte)'a') return false;
        int dataSize = ReadUInt32LE(chunk, 40);
        return dataSize == chunk.Length - WavHeaderSize;
    }

    private static int ReadUInt16LE(ReadOnlySpan<byte> buf, int off) =>
        (int)(buf[off] | (buf[off + 1] << 8));

    private static int ReadUInt32LE(ReadOnlySpan<byte> buf, int off) =>
        (int)(buf[off] | (buf[off + 1] << 8) | (buf[off + 2] << 16) | (buf[off + 3] << 24));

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
/// Real microphone capture via the Win32 waveIn (winmm.dll) API:
/// 16 kHz, 16-bit, mono PCM delivered as 3200-byte (100 ms) RAW-PCM chunks.
/// <para>
/// The type keeps the name <c>WinrtMicCapture</c> because existing
/// composition (CloudJump.App/VoiceComposition.cs) instantiates it. The old
/// stub that emitted 44-byte-header-wrapped silence is gone: each
/// <see cref="IMicCapture.OnAudioCaptured"/> chunk is now real raw PCM, and
/// <c>VoiceSession</c> wraps the concatenated recording in exactly one WAV
/// header before transcription.
/// </para>
/// </summary>
public sealed class WinrtMicCapture : IMicCapture
{
    private const int WAVE_FORMAT_PCM = 0x0001;
        // MM_WIM_DATA: Message sent to the callback function when the capture buffer is filled.
        // Source: mmsystem.h (Windows SDK) - Message block: MM_WOM_OPEN=0x3BB, MM_WOM_CLOSE=0x3BC,
        // MM_WOM_DONE=0x3BD, MM_WIM_OPEN=0x3BE, MM_WIM_CLOSE=0x3BF, MM_WIM_DATA=0x3C0.
        private const uint MM_WIM_DATA = 0x3C0;
        private const int MMSYSERR_NOERROR = 0;
        private const int MMSYSERR_NODRIVER = 0x00000004;
        // WAVERR_STILLPLAYING: A buffer header is still queued for playback/
        // recording, so it cannot be unprepared yet (mmsystem.h: #define
        // WAVERR_STILLPLAYING (0x21)). The stop path retries unprepare until
        // the driver drains it.
        private const int WAVERR_STILLPLAYING = 0x21;
        // MMSYSERR_HANDLEBUSY (mmsystem.h: #define MMSYSERR_HANDLEBUSY 0x25):
        // the handle is temporarily busy (driver still processing); the stop
        // path retries unprepare on this code too, same as STILLPLAYING.
        private const int MMSYSERR_HANDLEBUSY = 0x25;
        private const int CALLBACK_FUNCTION = 0x00000003;
        // WAVE_MAPPER: Predefined device id meaning "the system default capture device".
        // Source: mmsystem.h - #define WAVE_MAPPER (-1) → 0xFFFFFFFF as uint.
        private static readonly uint WAVE_MAPPER = unchecked((uint)-1); // 0xFFFFFFFF
        private const int SampleRate = 16000;
        private const int BitDepth = 16;
        private const int Channels = 1;
        private const int ChunkSizeBytes = 3200; // 16000 samples/s * 2 bytes/sample * 0.1 s
        private const int BufferCount = 8; // ~800 ms of capture buffering

        private readonly object _gate = new();
        private readonly WaveInProc _waveInCallback; // kept alive for the P/Invoke callback
        private volatile bool _disposed;
        private volatile bool _isCapturing;
        // CJ-P1-10 (clipping fix): drain mode. Set by StopInternal BEFORE
        // _isCapturing goes false and BEFORE waveInStop/waveInReset. While
        // draining, MM_WIM_DATA callbacks (including the reset-flushed buffers
        // holding the tail of the utterance) are still EMITTED to subscribers,
        // but never re-queued. The old code dropped every callback that
        // arrived after _isCapturing went false — which is exactly what
        // waveInReset produces — clipping the last ~100-800 ms of every
        // recording.
        private volatile bool _draining;
        // CJ-P1-10 (use-after-free guard): count of OS capture callbacks
        // currently executing. StopInternal waits (bounded) for this to reach
        // zero after waveInReset and before unprepare/close/free, so no
        // callback can touch the pinned headers or the PCM HGlobal buffers
        // while they are being torn down.
        private int _inFlightCallbacks;
        private IntPtr _waveInHandle = IntPtr.Zero;
        private WAVEHDR[] _headers = [];
        private IntPtr[] _bufferMemory = [];
        // GEM-P0-1: lifetime pin over _headers. winmm retains the ADDRESS of
        // each WAVEHDR after waveInAddBuffer returns and writes into it
        // (dwBytesRecorded etc.) from the callback thread until
        // waveInUnprepareHeader / waveInClose. Pinning that lasts only for a
        // single P/Invoke call (ref at the call site) is not enough: a GC
        // compaction in that window moves the array and the driver would DMA
        // into relocated heap memory. The GCHandle holds the array at a fixed
        // address for the full capture lifetime and is freed exactly once on
        // stop/dispose (after waveInClose), so the pinned array and the
        // element addresses handed to winmm stay valid end-to-end.
        //
        // The PCM data buffers themselves are unmanaged (Marshal.AllocHGlobal)
        // and never move, so they need no GC pin — only the headers do.
        private GCHandle _headersPin;

    public event Action<ReadOnlyMemory<byte>>? OnAudioCaptured;

    public bool IsCapturing => _isCapturing && !_disposed;

    public WinrtMicCapture()
    {
        _waveInCallback = WaveInProcHandler;
    }

    // ---- Win32 types & P/Invoke ----

    [StructLayout(LayoutKind.Sequential)]
    private struct WAVEFORMATEX
    {
        public ushort wFormatTag;
        public ushort nChannels;
        public uint nSamplesPerSec;
        public uint nAvgBytesPerSec;
        public ushort nBlockAlign;
        public ushort wBitsPerSample;
        public ushort cbSize;
    }

    [StructLayout(LayoutKind.Sequential)]
        private struct WAVEHDR
        {
            public IntPtr lpData;
            public int dwBufferLength;
            public int dwBytesRecorded;
            public IntPtr dwUser;
            public IntPtr dwFlags;
            public IntPtr dwLoops;
            public IntPtr lpNext;
            public IntPtr reserved;
        }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void WaveInProc(IntPtr hWaveIn, uint uMsg, IntPtr dwInstance, IntPtr dwParam1, IntPtr dwParam2);

    [DllImport("winmm.dll", EntryPoint = "waveInOpen", SetLastError = true)]
    private static extern int waveInOpen(ref IntPtr hWaveIn, uint uDeviceID, ref WAVEFORMATEX pwfFormat,
        IntPtr dwCallback, IntPtr dwInstance, int uCallbackType);

    [DllImport("winmm.dll", EntryPoint = "waveInClose", SetLastError = true)]
    private static extern int waveInClose(IntPtr hWaveIn);

    [DllImport("winmm.dll", EntryPoint = "waveInStart", SetLastError = true)]
    private static extern int waveInStart(IntPtr hWaveIn);

    [DllImport("winmm.dll", EntryPoint = "waveInStop", SetLastError = true)]
    private static extern int waveInStop(IntPtr hWaveIn);

    [DllImport("winmm.dll", EntryPoint = "waveInReset", SetLastError = true)]
    private static extern int waveInReset(IntPtr hWaveIn);

    [DllImport("winmm.dll", EntryPoint = "waveInPrepareHeader", SetLastError = true)]
    private static extern int waveInPrepareHeader(IntPtr hWaveIn, ref WAVEHDR pWaveHeader, int cbHeaderSize);

    [DllImport("winmm.dll", EntryPoint = "waveInUnprepareHeader", SetLastError = true)]
    private static extern int waveInUnprepareHeader(IntPtr hWaveIn, ref WAVEHDR pWaveHeader, int cbHeaderSize);

    [DllImport("winmm.dll", EntryPoint = "waveInAddBuffer", SetLastError = true)]
    private static extern int waveInAddBuffer(IntPtr hWaveIn, ref WAVEHDR pWaveHeader, int cbHeaderSize);

    [DllImport("winmm.dll", EntryPoint = "waveInGetNumDevs", SetLastError = true)]
    private static extern uint waveInGetNumDevs();

    // ---- IMicCapture ----

    public void Start()
        {
            lock (_gate)
            {
                if (_disposed) throw new ObjectDisposedException(nameof(WinrtMicCapture));
                if (_isCapturing) throw new InvalidOperationException("Microphone is already capturing.");

                if (waveInGetNumDevs() == 0)
                    throw new InvalidOperationException("No audio capture devices are available.");

                int rc;
                WAVEFORMATEX format = new()
                {
                    wFormatTag = (ushort)WAVE_FORMAT_PCM,
                    nChannels = Channels,
                    nSamplesPerSec = SampleRate,
                    nAvgBytesPerSec = SampleRate * BitDepth * Channels / 8,
                    nBlockAlign = (ushort)(BitDepth * Channels / 8),
                    wBitsPerSample = (ushort)BitDepth,
                    cbSize = 0,
                };

                IntPtr callbackPtr = Marshal.GetFunctionPointerForDelegate(_waveInCallback);
                IntPtr handle = IntPtr.Zero;
                // WAVE_MAPPER selects the user's default capture device. Note the
                // sample-rate/channel format is passed as requested; Windows
                // silently resamples/converts the device stream to the requested
                // WAVEFORMATEX, so 16 kHz/16-bit/mono PCM is guaranteed.
                rc = waveInOpen(ref handle, WAVE_MAPPER, ref format, callbackPtr, IntPtr.Zero, CALLBACK_FUNCTION);
                if (rc != MMSYSERR_NOERROR)
                    throw new InvalidOperationException(
                        rc == MMSYSERR_NODRIVER
                            ? "No audio input driver is available (MMSYSERR_NODRIVER)."
                            : $"waveInOpen failed (MMSYSERR {rc}, Win32 {Marshal.GetLastWin32Error()}).");
                if (handle == IntPtr.Zero)
                    throw new InvalidOperationException(
                        "waveInOpen reported success but returned no handle — the OS did not " +
                        "complete the callback-enabled device open in this environment. " +
                        "Microphone capture is unavailable.");
                _waveInHandle = handle;

                int headerSize = Marshal.SizeOf<WAVEHDR>();
                _headers = new WAVEHDR[BufferCount];
                _bufferMemory = new IntPtr[BufferCount];
                // GEM-P0-1: pin the WAVEHDR array BEFORE any header address is
                // handed to winmm (see field comment for the lifetime hazard).
                _headersPin = GCHandle.Alloc(_headers, GCHandleType.Pinned);
                try
                {
                    for (int i = 0; i < BufferCount; i++)
                    {
                        _bufferMemory[i] = Marshal.AllocHGlobal(ChunkSizeBytes);
                        _headers[i] = new WAVEHDR
                        {
                            lpData = _bufferMemory[i],
                            dwBufferLength = ChunkSizeBytes,
                            dwUser = (IntPtr)i,
                        };
                        rc = waveInPrepareHeader(_waveInHandle, ref _headers[i], headerSize);
                        if (rc != MMSYSERR_NOERROR)
                            throw new InvalidOperationException($"waveInPrepareHeader failed (MMSYSERR {rc}).");
                        rc = waveInAddBuffer(_waveInHandle, ref _headers[i], headerSize);
                        if (rc != MMSYSERR_NOERROR)
                            throw new InvalidOperationException($"waveInAddBuffer failed (MMSYSERR {rc}).");
                    }

                    rc = waveInStart(_waveInHandle);
                    if (rc != MMSYSERR_NOERROR)
                        throw new InvalidOperationException($"waveInStart failed (MMSYSERR {rc}).");
                }
                catch
                {
                    // GEM-P0-1 (round-2 review fix): a throw here means some
                    // headers may already be prepared/queued with winmm via
                    // waveInPrepareHeader/waveInAddBuffer. The driver still
                    // holds (and writes into) those headers, so we must tear
                    // down in the exact same order as StopInternal —
                    // waveInStop → waveInReset → unprepare → waveInClose →
                    // free the lifetime pin → free the PCM HGlobal buffers —
                    // NOT free buffers/pin before close (that would recreate
                    // the lifetime-pinning hazard). _waveInHandle is non-zero
                    // here and Stop/Dispose teardown has not run, so
                    // StopInternal cannot double-free anything.
                    StopInternal();
                    throw;
                }
                _isCapturing = true;
            }
        }

    private void WaveInProcHandler(IntPtr hWaveIn, uint uMsg, IntPtr dwInstance, IntPtr dwParam1, IntPtr dwParam2)
        {
            if (uMsg != MM_WIM_DATA) return;
            if (dwParam1 == IntPtr.Zero) return;

            // CJ-P1-10 (use-after-free guard): register this callback as
            // IN-FLIGHT before touching any state the stop path frees.
            // StopInternal waits (bounded) for the counter to reach zero
            // after waveInReset and before unprepare/close/free, so the
            // snapshots below can never be torn out from under a running
            // callback. The cheap message checks above are safe before the
            // increment: they touch no shared state.
            Interlocked.Increment(ref _inFlightCallbacks);
            try
            {
                // After Dispose the object (and its buffers) may already be
                // gone; subscribers are detached by then, so dropping is the
                // safe choice. (VoiceSession disposes via Stop() first, which
                // drains and emits the tail BEFORE _disposed is set here.)
                if (_disposed) return;

                // CJ-P1-10 (clipping fix): EMIT during the stop drain as
                // well. waveInReset fires MM_WIM_DATA for every queued
                // buffer — including the partially filled one holding the
                // tail of the utterance — but StopInternal sets
                // _isCapturing=false BEFORE calling reset. The old
                // `_isCapturing == false => drop` check threw that tail away
                // (the last ~100-800 ms of every recording was clipped).
                bool capturing = _isCapturing;
                bool draining = _draining;
                if (!capturing && !draining) return;

                // Snapshot the arrays once: StopInternal may swap in empty
                // arrays concurrently; operating on one consistent snapshot
                // is safe.
                WAVEHDR[] headers = _headers;
                IntPtr[] buffers = _bufferMemory;

                WAVEHDR header = Marshal.PtrToStructure<WAVEHDR>(dwParam1);
                int index = (int)header.dwUser;
                if (index < 0 || index >= buffers.Length || buffers[index] == IntPtr.Zero) return;

                int recorded = header.dwBytesRecorded;
                if (recorded < 0 || recorded > ChunkSizeBytes) recorded = ChunkSizeBytes;
                byte[] pcm = new byte[recorded];
                if (recorded > 0)
                {
                    // Copy into managed memory BEFORE invoking subscribers:
                    // the native buffer must never escape this callback.
                    Marshal.Copy(buffers[index], pcm, 0, recorded);
                }

                try
                {
                    OnAudioCaptured?.Invoke(new ReadOnlyMemory<byte>(pcm));
                }
                catch
                {
                    // A subscriber error must never crash the OS callback thread.
                }

                // CJ-P1-10: re-queue ONLY while actively capturing and not
                // draining. The old code re-queued unconditionally — even
                // after stop had begun — racing waveInClose with a buffer
                // add on a stopping/closing device. The fresh _draining
                // re-check right before the call narrows the race window to
                // the nanoseconds between check and call; a stray re-queue
                // that still sneaks through simply fails on the stopped
                // handle (ignored), and the unprepare retry loop in
                // StopInternal covers the resulting header state.
                if (capturing && !_draining && !_disposed)
                {
                    int headerSize = Marshal.SizeOf<WAVEHDR>();
                    _ = waveInAddBuffer(_waveInHandle, ref headers[index], headerSize);
                }
            }
            finally
            {
                Interlocked.Decrement(ref _inFlightCallbacks);
            }
        }

    public void Stop()
    {
        lock (_gate)
        {
            StopInternal();
        }
    }

    /// <summary>
    /// GEM-P0-1 teardown, in order: waveInStop → waveInReset (flush every
    /// buffer still queued with the driver) → waveInUnprepareHeader (retrying
    /// while the driver reports WAVERR_STILLPLAYING) → waveInClose → release
    /// the lifetime header pin → free the PCM memory. Must hold _gate.
    /// </summary>
        private void StopInternal()
        {
            // CJ-P1-10: enter drain mode BEFORE _isCapturing goes false and
            // before waveInStop/waveInReset, so reset-flushed buffers (which
            // carry the tail of the utterance) are still emitted but never
            // re-queued.
            _draining = true;
            _isCapturing = false;
            if (_waveInHandle == IntPtr.Zero)
            {
                _draining = false;
                return;
            }

            _ = waveInStop(_waveInHandle);
            // GEM-P0-1: waveInReset returns every buffer still queued with the
            // driver (firing MM_WIM_DATA for each), so no header stays
            // prepared/queued when we unprepare and close below.
            _ = waveInReset(_waveInHandle);

            // CJ-P1-10 (use-after-free guard): the reset-flushed MM_WIM_DATA
            // callbacks run on OS threads and may still be in flight when
            // waveInReset returns. Wait (bounded) for the in-flight counter
            // to reach zero BEFORE unprepare/close/free below, so no callback
            // can touch the pinned headers or the PCM HGlobal buffers while
            // they are being torn down. The old code relied on waveInClose's
            // internal drain, which is not guaranteed across drivers.
            WaitForInFlightCallbacks();

            int headerSize = Marshal.SizeOf<WAVEHDR>();
            // Unconditionally unprepare all headers to avoid use-after-free from in-flight
            // OS callbacks. Ignore MMSYSERR_INVALHDR: some buffers may already be unprepared.
            // Retry on WAVERR_STILLPLAYING / MMSYSERR_HANDLEBUSY while the driver is still
            // draining a buffer (Reset/Stop complete asynchronously; a buffer
            // re-queued by a callback that raced the drain check can land
            // here); give up after ~0.5 s rather than spinning forever —
            // waveInClose below will also wait for in-flight callbacks.
            foreach (ref WAVEHDR header in _headers.AsSpan())
            {
                int rc;
                int attempts = 0;
                do
                {
                    rc = waveInUnprepareHeader(_waveInHandle, ref header, headerSize);
                    if (rc != WAVERR_STILLPLAYING && rc != MMSYSERR_HANDLEBUSY) break;
                    attempts++;
                    if (attempts > 50) break;
                    Thread.Sleep(10);
                }
                while (rc == WAVERR_STILLPLAYING || rc == MMSYSERR_HANDLEBUSY);
            }

            _ = waveInClose(_waveInHandle);
            _waveInHandle = IntPtr.Zero;

            // GEM-P0-1: winmm no longer references the headers (device closed) —
            // release the lifetime pin exactly once, before dropping the array.
            if (_headersPin.IsAllocated)
            {
                _headersPin.Free();
                _headersPin = default;
            }

            foreach (IntPtr memory in _bufferMemory)
            {
                if (memory != IntPtr.Zero) Marshal.FreeHGlobal(memory);
            }
            _bufferMemory = [];
            _headers = [];

            // Teardown complete: leave drain mode. Any stray callback that
            // still fires (device closed — should not happen) sees
            // !capturing && !draining and drops.
            _draining = false;
        }

    /// <summary>
    /// CJ-P1-10: bounded spin waiting for in-flight OS capture callbacks to
    /// finish (~2 s cap; in practice the counter hits zero within one
    /// buffer-fill period). The cap only prevents a wedged driver from
    /// hanging Stop() forever — the unprepare retry loop and waveInClose
    /// remain as backstops.
    /// </summary>
    private void WaitForInFlightCallbacks()
    {
        for (int i = 0; i < 2000; i++)
        {
            if (Volatile.Read(ref _inFlightCallbacks) == 0) return;
            Thread.Sleep(1);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            StopInternal();
        }

        GC.SuppressFinalize(this);
    }
}
#endif

/// <summary>
/// In-memory fake microphone capture for testing. Preloaded chunks are
/// delivered verbatim (callers decide raw PCM vs. legacy WAV-wrapped bytes).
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
    /// Creates a fake mic with pre-loaded chunks (usually raw PCM).
    /// </summary>
    public FakeMicCapture(IEnumerable<ReadOnlyMemory<byte>> chunks)
    {
        _preloaded = new Queue<ReadOnlyMemory<byte>>(chunks);
        _generated = new Queue<ReadOnlyMemory<byte>>();
    }

    /// <summary>
    /// Creates a fake mic that generates silent RAW-PCM chunks (no WAV header —
    /// the consumer wraps the concatenated recording exactly once).
    /// Use for testing "audio present" scenarios without real audio.
    /// </summary>
    /// <param name="frameSizeBytes">Size of each raw-PCM frame in bytes (e.g. 3200 = 100 ms at 16 kHz/16-bit/mono).</param>
    /// <param name="chunkCount">Number of silent chunks to generate.</param>
    public FakeMicCapture(int frameSizeBytes, int chunkCount) : this(Enumerable.Empty<ReadOnlyMemory<byte>>())
    {
        if (frameSizeBytes <= 0) throw new ArgumentOutOfRangeException(nameof(frameSizeBytes));
        byte[] silent = new byte[frameSizeBytes];
        for (int i = 0; i < chunkCount; i++)
            _generated.Enqueue(new ReadOnlyMemory<byte>(silent));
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
