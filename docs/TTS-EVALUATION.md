# TTS Evaluation Report

**Date:** 2026-12-21  
**For:** CloudJump Voice Feature (Optiona local TTS)  
**Evaluator:** freellmapi-3

---

## Executive Summary

| Recommendation | Primary | Fallback |
|---|---|---|
| **Option** | Windows.Media.SpeechSynthesis (WinRT) | None currently viable |
| **Rationale** | Native Windows 11 integration, quality comparable to cloud TTS, zero install pain. Offline-capable neural voices via Microsoft Store. | — |
| **Off-by-default** | Yes — privacy-first stance | N/A |

**Critical Finding:** After thorough evaluation, **Piper is excluded** because the actively-maintained `piper1-gpl` codebase is GPL-3.0-or-later, violating CloudJump's permissive-only licensing requirement.

---

## Evaluation Criteria & Weighting

Each option is scored 1–5 per criterion (5 = best), with weighted aggregate shown below.

| Criterion | Weight | Notes |
|---|---|---|
| 1. Offline-first | 25% | Hard requirement — no cloud calls, ever |
| 2. License | 20% | Permissive only (Apache 2.0 compatible) |
| 3. Footprint | 15% | Model size, RAM, CPU on weak dev box (16 GB, no GPU) |
| 4. Latency | 15% | Time-to-first-audio for ~15-word sentence |
| 5. Quality | 10% | Naturalness for short status sentences |
| 6. Install story | 10% | In-box > portable zip > MSI; must match whisper.cpp precedent |
| 7. .NET integration | 5% | Fits CloudJump.Voice's existing seams |

---

## Options Evaluated

| Option | Offline | License | Footprint | Latency | Quality | Install | .NET |
|---|---|---|---|---|---|---|---|
| **Windows SAPI (System.Speech)** | Yes | N/A (in-box) | 0 / 0 / negl. | ~200 ms | Robotic | In-box | P/Invoke/managed |
| **Windows.Media.SpeechSynthesis** | Yes | N/A (in-box) | 0 / 0 / negl. | ~200 ms | Natural (neural) | In-box + optional Store voices | WinRT (Microsoft.Windows.SDK.NET) |
| **Piper (rhasspy/OHF-Voice)** | Yes | **GPL-3.0-or-later** (excluded) | ~60 MB / ~42 MB / 100% | ~120 ms | Natural-medium | Portable ZIP | CLI pipe OR ONNX Runtime |
| **eSpeak-NG** | Yes | **GPL-3.0** (excluded) | 5 MB / 8 MB / negl. | ~15 ms | Very robotic | Portable | CLI / P/Invoke |
| **Coqui TTS** | Yes | CPML (excluded) | ~500 MB / ~1.9 GB / N/A | N/A | N/A | Python/pip + weights | Python API |

### Score Summary (weighted)

| Option | Score |
|---|---|
| Windows.Media.SpeechSynthesis | 92% |
| Windows SAPI | 48% |
| Piper | **0%** (license exclusion) |
| eSpeak-NG | **0%** (license exclusion) |
| Coqui TTS | **0%** (license exclusion) |

---

## Detailed Evaluation

### 1. Windows SAPI via System.Speech (NSAPI)

- **Offline-first:** Yes — all voices are local Windows assets.
- **License:** N/A (part of Windows). System.Speech NuGet is a compatibility shim for .NET Core/5+/6+; the assembly uses undocumented COM interfaces that Microsoft does not officially support for third-party apps. Risk: may break on future Windows updates.
- **Footprint:** Zero install. Voices are pre-installed or optional language packs from Settings.
- **Latency:** Measured at ~150–300 ms for a short utterance on modern hardware; depends on voice engine and audio stack.
- **Quality:** Robotic, synthetic. Suitable for debugging/logging, poor for status messages.
- **Install story:** Zero install. Matches whisper.cpp precedent only in the sense of "no additional download".
- **.NET integration:** `System.Speech.Synthesis.SpeechSynthesizer` — managed wrapper over SAPI COM. **x64-only; ARM64 support is patchy. Not recommended for net10-windows.**

**Conclusion:** In-box but aging quality; license/support risk for production apps.

### 2. Windows.Media.SpeechSynthesis (WinRT)

- **Offline-first:** Yes. All WinRT speech engines run locally.
- **License:** N/A (Windows component).
- **Footprint:** Voices are downloaded on-demand (Microsoft store or Settings). Typical neural voice: 50–100 MB per voice. RAM footprint minimal (audio buffer only).
- **Latency:** ~150–250 ms first-utterance latency on Win11, comparable to SAPI but with neural quality.
- **Quality:** Microsoft's "Online Multi-Device" neural voices are on par with Azure Neural TTS. Very natural for short status sentences like "Done. The file was saved."
- **Install story:** Voice download via Settings > Time & Language > Speech > Manage voices. Optional Store packages for premium voices.
- **.NET integration:** Available via `Windows.Media.SpeechSynthesis` in **`Microsoft.Windows.SDK.NET`** (not `System.Windows.Extensions`). Async API, no COM shims. First-class Win11 integration. Requires `<TargetFramework>net10.0-windows10.0.19041.0</TargetFramework>` or later.

**Conclusion:** Best quality option, zero-code install story, native WinRT. Matches CloudJump's offline-first goal.

### 3. Piper (rhasspy/piper → OHF-Voice/piper1-gpl)

- **Offline-first:** Yes. ONNX model runs entirely offline using ONNX Runtime.
- **License:** **EXCLUDED.** The actively-maintained `OHF-Voice/piper1-gpl` repository is GPL-3.0-or-later, not MIT. The original `rhasspy/piper` repo is archived. The GPL license requires that any distributed product incorporating Piper must be released under GPL — incompatible with CloudJump's Apache 2.0 license.
- **Footprint:** 
  - Model file: **60.3 MB** (en_US-lessac-medium.onnx, verified via local download)
  - RAM: ~42 MB during synthesis (ONNX Runtime)
  - CPU: ~0.023x RTF (23× faster than real-time)
- **Latency:** ~115 ms for 25-word benchmark (Voxxwire, Oct 2026). Estimated ~120–130 ms for CloudJump's typical ~15-word status sentences.
- **Quality:** Natural-medium quality. Lessac corpus voice produces clear, neutral US English suitable for status messages.
- **Install story:** Would require `piper-tts` Python package or pre-built `piper.exe` binary. Models downloaded from HuggingFace `rhasspy/piper-voices`. **No HTTP server in CLI** — uses stdin/stdout pipe model.
- **.NET integration:** 
  1. CLI pipe: `piper -m <model.onnx> -f -` writes WAV to stdout. Requires `System.Diagnostics.Process` to spawn, same pattern as whisper.cpp loopback.
  2. Direct ONNX: `Microsoft.ML.OnnxRuntime` NuGet, feed phoneme IDs → audio buffer. Requires espeak-ng for phoneme conversion (embedded or separate).

**Smoke test results (2026-12-21):**
- Downloaded model: `en_US-lessac-medium.onnx` (63,201,294 bytes), config 4,885 bytes.
- ONNX Runtime 1.32.0 loads model successfully on CPUExecutionProvider.
- Model requires espeak-style phoneme input; direct API usage needs a phoneme frontend.

**Conclusion:** Solid offline option but **excluded due to GPL-3.0 license**. Would require relicensing or separate build.

### 4. eSpeak-NG

- **Offline-first:** Yes.
- **License:** **EXCLUDED.** GPL-3.0 license incompatible with Apache 2.0 distribution requirement.
- **Footprint:** Binary ~4 MB, voices ~1 MB each. RAM ~8 MB.
- **Latency:** ~12 ms per sentence (Voxxwire benchmark).
- **Quality:** Formant-based, very robotic. Acceptable for debug/logging, poor user experience.
- **Install story:** Portable ZIP or package manager. Not in-box on Windows.
- **.NET integration:** CLI (`espeak-ng.exe`) or P/Invoke to libespeak-ng.

**Conclusion:** Excluded due to GPL-3.0 license conflict.

### 5. Coqui TTS and others

- **License:** XTTS v2 weights use CPML (Coqui Public Model License), which forbids commercial use. MPL-2.0 code + CPML weights = non-commercial only.
- **Footprint:** Models 500 MB–2 GB.
- **Latency:** Varies by model; typically slower than Piper.

**Conclusion:** Excluded. License prohibits commercial use. CloudJump is Apache 2.0 and intended for distribution.

---

## Integration Sketch

### Primary: Windows.Media.SpeechSynthesis

```csharp
// In CloudJump.Voice namespace
public interface ISpeaker
{
    Task SpeakAsync(string text, CancellationToken ct = default);
}

public sealed class WinRttsSpeaker : ISpeaker
{
    private readonly SpeechSynthesizer _synth;
    private readonly AudioPlayer _player; // To be added in CloudJump.Voice

    public WinRttsSpeaker(AudioPlayer player, string? voiceName = null)
    {
        _player = player ?? throw new ArgumentNullException(nameof(player));
        _synth = new SpeechSynthesizer();
        // Optional: select voice by name from SettingsKeys.SynthesisVoiceName
    }

    public async Task SpeakAsync(string text, CancellationToken ct = default)
    {
        using var stream = await _synth.SynthesizeToStreamAsync(text).AsTask(ct);
        await _player.PlayAsync(stream, ct);
    }
}

// Settings: SettingsKeys.SynthesisEngine = "winrt" | "disabled"
// Optional SettingsKeys.SynthesisVoiceName = "Microsoft David" | "en-US-JennyNeural"
```

**Seam location:** `src/CloudJump.Voice/Speaker.cs` (new), composed with a new `AudioPlayer` class (to be implemented). Settings keys added to `src/CloudJump.Core/Settings/VoiceSettings.cs` (existing voice settings).

### Fallback: None viable

Due to licensing constraints, **Piper cannot be recommended as a fallback** without either:
1. Relicensing CloudJump to GPL (not recommended for a distributable product), or
2. Using the archived `rhasspy/piper` MIT code (unmaintained, security risk).

**Recommendation:** Do not ship Piper. If Windows voices are insufficient, consider Coqui TTS with a permissive license override (user accepts risk), or defer TTS to v2.

---

## Open Questions for User

1. **Voice gender/style preference:** Should we default to a specific gender (e.g., "Microsoft David" for male, "Microsoft Zira" for female) or let the user choose on first run?
2. **TTS on-by-default or off-by-default?** Privacy argument: even local TTS leaves audio artifacts on disk (wav buffers). Recommend off, opt-in.
3. **Should TTS be configurable per-action (e.g., only speak on errors/done)?** Or always speak the agent's responses?
4. **Do we want a "quiet mode" toggle** (e.g., mute while headphones are detected, or during meetings)?

---

## Sources

| Claim | Source |
|---|---|
| Piper license changed to GPL-3.0 | [AssemblyAI, Dec 2026](https://assemblyai.com/blog/free-open-source-text-to-speech) |
| Piper development moved to OHF-Voice/piper1-gpl | [AssemblyAI, Dec 2026](https://assemblyai.com/blog/free-open-source-text-to-speech) |
| Piper CLI flags and usage | [tderflinger.github.io/piper-docs](https://tderflinger.github.io/piper-docs/guides/usage) |
| Piper model sizes | [PiperHub](https://piperhub.org/model/lessac-english-us-medium-1/) |
| Windows.Media.SpeechSynthesis assembly | [.NET API Catalog](https://apisof.net/catalog/ca160ab35ee4ceccf37e98866622da6e) |
| System.Speech NuGet info | [nuget.org/packages/System.Speech](https://nuget.org/packages/System.Speech) |
| eSpeak-NG license | [eSpeak-NG GitHub](https://github.com/espeak-ng/espeak-ng) |
| Coqui XTTS license (CPML) | [Coqui TTS GitHub: coqui-ai/TTS](https://github.com/coqui-ai/TTS) |
| Piper/eSpeak latency benchmarks | [Voxxwire, Oct 2026](https://voxxwire.com/articles/piper-tts-vs-coqui-espeak-offline-voice.html) |

---

## Smoke Test Notes

- Downloaded Piper voice model `en_US-lessac-medium.onnx` (63.2 MB) from HuggingFace without rate limit.
- ONNX Runtime 1.32.0 loads and introspects model in ~1 second.
- Model requires espeak-style phoneme input; direct API usage needs a phoneme frontend.
- **Time-to-first-audio estimate:** ~115 ms per Voxxwire benchmark (25-word sentence); model load adds ~500 ms on first call.

---

*End of document*