# Audio & Waveform Syncing Analysis

This document explains the audio-processing, beat-detection, and waveform auto-syncing logic implemented in **MusicBee Lyrics Syncer**. All processing runs locally in pure C# (`.NET Framework 4.8`) with zero external dependencies, using Windows Media Foundation for audio decoding.

---

## 1. Single-Pass Audio Decoding & Dual-Band Envelopes

Implemented in `MediaFoundationAudioReader.cs`.

When beat detection or waveform auto-sync runs on a local track, `IMFSourceReader` decodes the first audio stream to uncompressed 32-bit IEEE float PCM and computes two **20 ms RMS envelopes** (50 Hz) in a single pass (cached per file URL so both features share the result):

1. **Bass-weighted envelope (for beat detection)**
   - Downmixes to mono `M = (L + R) / 2`.
   - Applies a 1-pole low-pass filter at **220 Hz** and blends **75% low-pass + 25% full-band** to emphasize kick drums while keeping snare/acoustic transients.
   - Computes RMS over each 20 ms bin.

2. **Center-dominant vocal-band envelope (for waveform auto-sync)**
   - Computes stereo **Mid** `M = (L + R) / 2` and **Side** `S = (L - R) / 2`.
   - Passes both `M` and `S` through a cascaded 1-pole band-pass filter (**300 Hz high-pass → 3,400 Hz low-pass**), isolating the primary human vocal frequency range.
   - Computes per-bin RMS for both and subtracts wide stereo energy:
     ```
     CenterVocal = max(0, MidRMS - 0.75 * SideRMS)
     ```
   - Because lead vocals in stereo mixes are typically panned dead-center while guitars, keyboards, backing vocals, and reverb are panned wide, this suppresses instrumental intros, solos, and fade-outs much better than plain mono energy.

3. **Consonant/vowel texture cues ("oblique illumination")**
   - **Zero-Crossing Rate (`ZcrEnvelope`)**: counts sign flips per 20 ms bin on the Mid vocal-band signal. Its local standard deviation (`±150 ms`) is high when vocals alternate between smooth vowels and sharp consonants, and low on steady pads or constant noise.
   - **Sibilance (`SibilanceEnvelope`)**: 1-pole band-pass (**4,000–8,000 Hz**) RMS on Mid, capturing crisp consonant bursts (`s`, `t`, `f`, `sh`).

---

## 2. Beat Detection

Implemented in `BeatDetector.cs`.

1. **Fast path & fallbacks**
   - Uses MusicBee's `NowPlaying_GetSoundGraph` immediately if MusicBee's waveform cache is populated; otherwise decodes via `MediaFoundationAudioReader` on a background thread with live 0–100% progress reporting.
   - Falls back to a regular grid from the track's `BeatsPerMin` tag if decoding is unavailable.

2. **Adaptive onset strength**
   - Normalizes the bass envelope to `[0, 1]` and computes half-wave rectified first differences (`max(0, env[i] - env[i-1])`).
   - Subtracts `0.85 × localMean` over a `±150 ms` moving window so sustained loud passages don't mask percussive transients.

3. **Tempo (BPM) estimation**
   - If a valid `BeatsPerMin` tag (`50–220 BPM`) is present, uses it directly as the beat period.
   - Otherwise searches autocorrelation lags across **65–175 BPM**, adding `0.35 × corr(2 * lag)` harmonic reinforcement (favoring the true beat over half-beats) and weighting by a gentle log-normal tempo prior centered at **115 BPM**.

4. **Phase lock & local peak snapping**
   - Evaluates candidate starting phases across `[0, period)` to maximize summed onset energy on the grid.
   - Steps through the track, gently pulling each beat toward the strongest local onset peak within `±14%` of the beat period (`0.55 * grid + 0.45 * peak` when peak exceeds `1.2 × avgOnset`) so slight live-drummer tempo drift is tracked without losing the global pulse.

5. **Visualization**
   - Off by default (`Beats` checkbox). When enabled, binary-searches beats falling inside each timed line's `[startMs, endMs)` span and renders subtle vertical bars behind the lyrics (with every 4th beat slightly stronger for measure context).

---

## 3. Waveform Auto-Sync

Implemented in `WaveformAutoSyncer.cs`.

### Pipeline

1. **Multi-cue vocal scoring (oblique illumination)**
   - Normalizes `CenterVocal` to `[0, 1]` and computes a short-term moving average (`~240 ms`).
   - **3–8 Hz Syllable-Rate Modulation**: band-passes the 50 Hz vocal envelope itself at **2.8–8.5 Hz**, rectifies and smooths (`±220 ms`), and gates `smooth * (0.50 + 0.50 * mod)` — dimming sustained guitar/organ/string solos while keeping syllabic singing bright.
   - **Consonant/Vowel Texture**: blends `0.65 * localStdDev(ZCR) + 0.35 * sibilance` and gates `combined * (0.65 + 0.35 * texture)`.
   - Re-normalizes the combined vocal score and computes a medium-term moving average (`~2.0 s`) for outro detection.

2. **Saturated vocal-presence curve**
   - Computes percentile landmarks (`p15`, `p25`, `p50`, `p80`) of the smoothed vocal envelope.
   - Maps `smooth[i]` through a smoothstep curve between `floor = p15` and `knee = p25 + 0.5 * (p50 - p25)` into `[0.20, 1.0]`:
     ```
     activity[i] = 0.20 + 0.80 * smoothstep((smooth[i] - floor) / (knee - floor))
     ```
   - **Why saturation matters**: Raw amplitude weighting (`amplitude^p`) severely distorts timing in songs with quiet verses and loud choruses because loud choruses consume 2–3× more "lyric budget" per second. Saturating vocal presence keeps quiet verses and loud choruses progressing at the same rate while still compressing quiet instrumental breaks.

3. **Intro & outro boundary detection**
   - Scans forward (`smooth`) and backward (`medSmooth`) for sustained energy (`~550 ms`) above `entryThresh = max(0.12, p25 + 0.36 * (p80 - p25))` to estimate `VocalStartMs` and `VocalEndMs`.

4. **Phrase-overhead text weighting**
   - Each lyric line's expected relative duration is weighted as:
     - Non-empty line: `22.0 + nonWhitespaceCharCount` (accounting for fixed phrasing/breathing overhead per sung line).
     - Blank stanza-break line: `16.0`.

5. **Cumulative vocal-activity mapping + onset/beat snapping**
   - Within each untimed span `[startMs, endMs]`, builds the cumulative sum of `activity[i]` and maps each line's cumulative text weight fraction to a timestamp via binary search.
   - Snaps each placed timestamp to the strongest distance-weighted vocal onset within `±260 ms`, and then to the nearest detected beat within `±140 ms` if one is present, while enforcing strictly monotonic spacing (`>= 200 ms`).

6. **Iterative anchor-guided refinement (`IsAutoTimed`)**
   - Auto-placed timestamps are flagged `IsAutoTimed = true` and displayed in **italic amber**.
   - Manually stamping, nudging (`« ‹ › »`), or editing (`F2`) a line clears `IsAutoTimed`, promoting it to a **confirmed anchor**.
   - Pressing **`⚡ Auto`** again keeps all confirmed anchors fixed and recomputes only the remaining auto-timed/untimed spans around them.
   - Clicking **`✕ Auto`** clears all unconfirmed auto-timings; clicking **`Save`** or **`.lrc`** prompts whether to keep or discard unconfirmed auto-timings.

---

## 4. Empirical Benchmarks & Limitations

Evaluated against real synced MP3s across two disjoint sets (10-track development set + 13-track unseen held-out set spanning rock, ballads, pop, folk, live recordings, and progressive rock):

| Scenario (13 Unseen Held-Out Tracks) | CenterVocal Only (Med / MAE) | + 3–8 Hz Mod + ZCR/Sibilance (Med / MAE) | Plain Linear Baseline (Med / MAE) |
|---|---|---|---|
| **Intro detection** | 5.62 s | **2.62 s** *(>2× better)* | — |
| **0 anchors (full song)** | 12.24 s / 21.12 s | **11.57 s / 20.43 s** | — |
| **2 anchors (1st + last line)** | 5.82 s / 13.46 s | **5.80 s / 13.30 s** | 7.08 s / 17.74 s |
| **Section anchors (every 8th line)** | 1.08 s / 3.41 s | **1.05 s / 3.40 s** | 1.03 s / 3.90 s |

*(We also tested a 3-band amplitude self-similarity "Chorus Mirror" heuristic and a Vocal-to-Bass contrast ratio; both regressed on the 13-track held-out set despite looking good on the dev set, so both were rejected and removed to avoid overfitting.)*

---

## 5. Local Whisper AI Sync (`Whisper.net` 64-bit C# Worker)

Implemented in `worker/LyricsSyncer.WhisperWorker.csproj`, `worker/Program.cs`, and `WordToLineAligner.cs`.

Because MusicBee is a 32-bit (x86) process, Whisper inference runs in an out-of-process 64-bit C# worker (`LyricsSyncerWorker\LyricsSyncer.WhisperWorker.exe`) communicating progress and recognized words over `stdout`:

1. **On-demand model download**: Downloads quantized multilingual GGML weights (`Base Q5_1` ~60 MB or `Tiny Q5_1` ~32 MB) on first use into `%LOCALAPPDATA%\MusicBeeLyricsSyncer\models\`, running 100% offline thereafter on CPU.
2. **16 kHz mono PCM decoding**: Reuses `MediaFoundationAudioReader.ExtractMono16kHzPcm` (Media Foundation's built-in resampler) to feed Whisper's native format.
3. **Fuzzy word-to-line alignment (`WordToLineAligner.cs`)**: Aligns Whisper's recognized timed words to the track's known lyric lines using global Needleman-Wunsch Dynamic Programming with Levenshtein word similarity (`>= 0.60`), respecting any manually confirmed anchors and smoothly interpolating missed lines.

### Whisper 0-Anchor CPU Benchmark (5 English & Italian Tracks)

| Track | CPU Time | Recognized Words | 0-Anchor Median | 0-Anchor MAE |
|---|---:|---:|---:|---:|
| *4 Non Blondes – What's Up* | 47.8 s | 254 | **0.83 s** | 4.99 s |
| *Aerosmith – Rag Doll* | 33.7 s | 270 | **1.47 s** | 1.34 s |
| *Aerosmith – I Don't Want to Miss a Thing* | 32.7 s | 360 | **1.67 s** | 1.79 s |
| *Elisa – Luce* (Italian) | 69.4 s | 210 | **1.42 s** | 2.68 s |
| *Francesco Guccini – Un Altro Giorno Andato* (Italian) | 35.3 s | 348 | **0.89 s** | 1.08 s |
| **Overall (0 anchors)** | ~35–48 s | — | **1.33 s** | **2.46 s** |
