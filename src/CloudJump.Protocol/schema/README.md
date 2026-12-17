# CloudJump Binary Frame Format

## Overview

Binary frames are used for efficient media transport (video/audio) over the WebSocket connection. Each binary frame consists of a fixed 21-byte header followed by the payload data.

## Header Layout (21 bytes, little-endian)

| Offset | Size | Field | Type | Description |
|--------|------|-------|------|-------------|
| 0      | 1    | kind  | uint8 | Frame kind: `0x01` = video, `0x02` = audio |
| 1      | 8    | seq   | uint64 | Sequence number (monotonically increasing per stream) |
| 9      | 8    | ts    | uint64 | Unix timestamp in milliseconds (UTC) |
| 17     | 2    | width | uint16 | Frame width in pixels (video) / unused (audio, set to 0) |
| 19     | 2    | height | uint16 | Frame height in pixels (video) / unused (audio, set to 0) |

**Total header size: 21 bytes**

## Payload

The payload immediately follows the header. Maximum payload size: 16 MB.

- **Video frames**: JPEG or PNG encoded image data
- **Audio frames**: Raw PCM16 or Opus encoded audio data

## Usage Notes

1. Sequence numbers are per-stream (separate counters for video and audio)
2. Timestamps use Unix milliseconds (UTC) for synchronization
3. Width/height are only meaningful for video frames; set to 0 for audio
4. The receiver should validate `seq` is strictly increasing to detect drops
5. Payload format is indicated by the corresponding JSON `frame.push` / `audio.push` event's `format` field

## Example (hex dump of a video frame header)

```
01 00 00 00 00 00 00 00 01  // kind=1 (video), seq=1
D0 4E 2A 1A 0C 00 00 00     // ts=1734456789000 (example)
80 07 38 04                 // width=1920, height=1080
```

## C# API

```csharp
// Writing
var header = BinaryFrameHeader.CreateVideo(seq: 1, timestamp: 1734456789000, width: 1920, height: 1080);
var frameBytes = new byte[BinaryFrameHeader.Size + payload.Length];
BinaryFrame.WriteFrame(frameBytes, header, payload);

// Reading
var (header, payload) = BinaryFrame.ReadFrame(receivedBytes);
```

## Versioning

This is version 1 of the binary frame format. Future versions may add fields after the current 21 bytes. Receivers should tolerate longer headers by ignoring unknown trailing bytes.
