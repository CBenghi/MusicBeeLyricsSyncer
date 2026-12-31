using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MusicBeePlugin;
using Whisper.net;
using Whisper.net.Ggml;

namespace LyricsSyncer.WhisperWorker
{
    internal static class Program
    {
        private static async Task<int> Main(string[] args)
        {
            Console.OutputEncoding = Encoding.UTF8;

            if (args.Length < 1 || !File.Exists(args[0]))
            {
                Console.WriteLine("ERROR Usage: LyricsSyncer.WhisperWorker <audioFilePath> [--model base|small|tiny] [--lang auto] [--prompt-file path] [--ranges start-end,...]");
                return 1;
            }

            string audioPath = args[0];
            string modelName = "base";
            string language = "auto";
            string promptText = null;
            string rangesArg = null;
            bool useDtw = true;

            for (int i = 1; i < args.Length; i++)
            {
                if (args[i] == "--dtw") { useDtw = true; continue; }
                if (args[i] == "--no-dtw") { useDtw = false; continue; }
                if (i + 1 >= args.Length) break;
                if (args[i] == "--model") modelName = args[++i].ToLowerInvariant();
                else if (args[i] == "--lang") language = args[++i].ToLowerInvariant();
                else if (args[i] == "--prompt-file" && File.Exists(args[i + 1]))
                {
                    promptText = File.ReadAllText(args[++i], Encoding.UTF8);
                }
                else if (args[i] == "--ranges")
                {
                    rangesArg = args[++i];
                }
            }

            try
            {
                string modelPath = await EnsureModelAsync(modelName);

                Console.WriteLine("PROGRESS 5 Decoding audio to 16 kHz mono...");
                float[] pcm = MediaFoundationAudioReader.ExtractMono16kHzPcm(
                    audioPath,
                    0,
                    pct => Console.WriteLine($"PROGRESS {5 + (int)(pct * 0.10)} Decoding audio... {pct}%"),
                    CancellationToken.None);

                if (pcm == null || pcm.Length < 1600)
                {
                    Console.WriteLine("ERROR Failed to decode audio to 16 kHz PCM.");
                    return 1;
                }

                int totalDurationMs = (int)Math.Round(pcm.Length / 16.0);
                var rawSlices = ParseAndMergeRanges(rangesArg, totalDurationMs);
                var chunks = SplitIntoChunks(rawSlices);

                Console.WriteLine(useDtw ? "PROGRESS 15 Loading Whisper model (DTW)..." : "PROGRESS 15 Loading Whisper model...");
                int threads = Math.Max(1, Math.Min(8, Environment.ProcessorCount));

                var factoryOptions = new WhisperFactoryOptions
                {
                    UseGpu = false,
                    UseDtwTimeStamps = useDtw,
                    HeadsPreset = useDtw
                        ? (modelName == "small" ? WhisperAlignmentHeadsPreset.Small
                           : modelName == "tiny" ? WhisperAlignmentHeadsPreset.Tiny
                           : WhisperAlignmentHeadsPreset.Base)
                        : WhisperAlignmentHeadsPreset.None
                };
                using var factory = WhisperFactory.FromPath(modelPath, factoryOptions);

                long totalSliceMs = chunks.Sum(c => (long)(c.SliceEndMs - c.SliceStartMs));
                if (totalSliceMs <= 0) totalSliceMs = totalDurationMs;
                long completedMs = 0;
                int wordCount = 0;

                foreach (var chunk in chunks)
                {
                    int sliceStartMs = chunk.SliceStartMs;
                    int sliceEndMs = chunk.SliceEndMs;
                    int sliceDurMs = sliceEndMs - sliceStartMs;
                    if (sliceDurMs < 200) continue;

                    int startSample = Math.Max(0, Math.Min(pcm.Length - 1, sliceStartMs * 16));
                    int endSample = Math.Max(startSample + 1, Math.Min(pcm.Length, sliceEndMs * 16));
                    int sliceLen = endSample - startSample;

                    float[] slicePcm;
                    if (startSample == 0 && sliceLen == pcm.Length)
                    {
                        slicePcm = pcm;
                    }
                    else
                    {
                        slicePcm = new float[sliceLen];
                        Array.Copy(pcm, startSample, slicePcm, 0, sliceLen);
                    }

                    long capturedCompleted = completedMs;
                    var sliceWords = await RunSliceAsync(factory, slicePcm, sliceStartMs, sliceDurMs, totalSliceMs, capturedCompleted, threads, language, promptText, relaxedThresholds: false, useDtw: useDtw);

                    // If Whisper's default no-speech filter suppressed a loud or quiet vocal chunk, retry this chunk with relaxed thresholds.
                    int minExpectedWords = Math.Max(2, sliceDurMs / 10000);
                    if (sliceWords.Count < minExpectedWords)
                    {
                        var relaxedWords = await RunSliceAsync(factory, slicePcm, sliceStartMs, sliceDurMs, totalSliceMs, capturedCompleted, threads, language, promptText, relaxedThresholds: true, useDtw: useDtw);
                        if (relaxedWords.Count > sliceWords.Count)
                        {
                            sliceWords = relaxedWords;
                        }
                    }

                    foreach (var w in sliceWords)
                    {
                        int midMs = (w.Item1 + w.Item2) / 2;
                        if (midMs < chunk.OwnedStartMs) continue;
                        if (chunk.IsRangeEnd ? midMs > chunk.OwnedEndMs : midMs >= chunk.OwnedEndMs) continue;

                        Console.WriteLine($"WORD {w.Item1}\t{w.Item2}\t{w.Item3}");
                        wordCount++;
                    }

                    completedMs += sliceDurMs;
                }

                Console.WriteLine("PROGRESS 100 Done");
                Console.WriteLine($"DONE {wordCount}");
                return 0;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"ERROR {ex.Message.Replace('\r', ' ').Replace('\n', ' ')}");
                return 1;
            }
        }

        private static async Task<List<Tuple<int, int, string>>> RunSliceAsync(
            WhisperFactory factory,
            float[] slicePcm,
            int sliceStartMs,
            int sliceDurMs,
            long totalSliceMs,
            long capturedCompleted,
            int threads,
            string language,
            string promptText,
            bool relaxedThresholds,
            bool useDtw)
        {
            var collected = new List<Tuple<int, int, string>>();
            var builder = factory.CreateBuilder()
                .WithThreads(threads)
                .WithTokenTimestamps()
                .WithMaxSegmentLength(1)
                .SplitOnWord()
                .WithProgressHandler(pct =>
                {
                    double doneFraction = (capturedCompleted + sliceDurMs * (pct / 100.0)) / totalSliceMs;
                    int overall = 15 + (int)Math.Round(doneFraction * 84.0);
                    Console.WriteLine($"PROGRESS {Math.Min(99, overall)} AI aligning vocals... {(int)Math.Round(doneFraction * 100.0)}%");
                });

            if (relaxedThresholds)
            {
                builder.WithNoSpeechThreshold(0.92f).WithLogProbThreshold(-1.8f);
            }

            if (!string.IsNullOrWhiteSpace(promptText))
            {
                string cleanPrompt = promptText.Replace('\r', ' ').Replace('\n', ' ').Trim();
                if (cleanPrompt.Length > 220) cleanPrompt = cleanPrompt.Substring(0, 220);
                builder.WithPrompt(cleanPrompt);
            }

            if (language == "auto")
                builder.WithLanguageDetection();
            else
                builder.WithLanguage(language);

            using var processor = builder.Build();
            await foreach (var segment in processor.ProcessAsync(slicePcm))
            {
                collected.AddRange(ExtractTimedWordsFromSegment(segment, sliceStartMs, useDtw));
            }
            return collected;
        }

        private static List<Tuple<int, int>> ParseAndMergeRanges(string rangesArg, int totalDurationMs)
        {
            if (string.IsNullOrWhiteSpace(rangesArg))
                return new List<Tuple<int, int>> { Tuple.Create(0, totalDurationMs) };

            var raw = new List<Tuple<int, int>>();
            foreach (var part in rangesArg.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var bounds = part.Split('-');
                if (bounds.Length == 2 &&
                    int.TryParse(bounds[0], out int s) &&
                    int.TryParse(bounds[1], out int e))
                {
                    s = Math.Max(0, s - 1000); // 1s pad for context
                    e = Math.Min(totalDurationMs, e + 1000);
                    if (e > s + 200) raw.Add(Tuple.Create(s, e));
                }
            }

            if (raw.Count == 0)
                return new List<Tuple<int, int>> { Tuple.Create(0, totalDurationMs) };

            raw.Sort((a, b) => a.Item1.CompareTo(b.Item1));
            var merged = new List<Tuple<int, int>> { raw[0] };
            for (int i = 1; i < raw.Count; i++)
            {
                var prev = merged[merged.Count - 1];
                if (raw[i].Item1 <= prev.Item2 + 3000) // merge gaps <= 3s
                {
                    merged[merged.Count - 1] = Tuple.Create(prev.Item1, Math.Max(prev.Item2, raw[i].Item2));
                }
                else
                {
                    merged.Add(raw[i]);
                }
            }
            return merged;
        }

        private struct AudioChunk
        {
            public int SliceStartMs;
            public int SliceEndMs;
            public int OwnedStartMs;
            public int OwnedEndMs;
            public bool IsRangeEnd;
        }

        /// <summary>
        /// Splits long audio ranges into overlapping ~25-second chunks so each chunk gets a fresh Whisper context.
        /// This prevents long instrumental intros/solos from poisoning the decoder for the rest of the song
        /// and keeps word-level timestamps tighter.
        /// </summary>
        private static List<AudioChunk> SplitIntoChunks(List<Tuple<int, int>> ranges)
        {
            const int maxSingleSliceMs = 28_000;
            const int chunkLenMs = 25_000;
            const int overlapMs = 2_000;
            const int stepMs = chunkLenMs - overlapMs;
            const int minTailMs = 5_000;

            var result = new List<AudioChunk>();
            foreach (var r in ranges)
            {
                int s = r.Item1;
                int e = r.Item2;
                if (e - s <= maxSingleSliceMs)
                {
                    result.Add(new AudioChunk
                    {
                        SliceStartMs = s,
                        SliceEndMs = e,
                        OwnedStartMs = s,
                        OwnedEndMs = e,
                        IsRangeEnd = true
                    });
                    continue;
                }

                int pos = s;
                while (pos < e)
                {
                    int cEnd = Math.Min(e, pos + chunkLenMs);
                    if (e - cEnd < minTailMs) cEnd = e;

                    bool isStart = (pos == s);
                    bool isEnd = (cEnd >= e);

                    result.Add(new AudioChunk
                    {
                        SliceStartMs = pos,
                        SliceEndMs = cEnd,
                        OwnedStartMs = isStart ? s : pos + (overlapMs / 2),
                        OwnedEndMs = isEnd ? e : cEnd - (overlapMs / 2),
                        IsRangeEnd = isEnd
                    });

                    if (isEnd) break;
                    pos += stepMs;
                }
            }
            return result;
        }

        private static async Task<string> EnsureModelAsync(string modelName)
        {
            string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string realLocalAppData = !string.IsNullOrEmpty(userProfile)
                ? Path.Combine(userProfile, "AppData", "Local")
                : Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

            string modelsDir = Path.Combine(realLocalAppData, "MusicBeeLyricsSyncer", "models");
            Directory.CreateDirectory(modelsDir);

            GgmlType ggmlType;
            QuantizationType quant;
            string fileName;

            switch (modelName)
            {
                case "tiny":
                    ggmlType = GgmlType.Tiny;
                    quant = QuantizationType.Q5_1;
                    fileName = "ggml-tiny-q5_1.bin";
                    break;
                case "small":
                    ggmlType = GgmlType.Small;
                    quant = QuantizationType.Q5_1;
                    fileName = "ggml-small-q5_1.bin";
                    break;
                default:
                    ggmlType = GgmlType.Base;
                    quant = QuantizationType.Q5_1;
                    fileName = "ggml-base-q5_1.bin";
                    break;
            }

            string modelPath = Path.Combine(modelsDir, fileName);
            if (File.Exists(modelPath) && new FileInfo(modelPath).Length > 10_000_000)
                return modelPath;

            Console.WriteLine($"PROGRESS 1 Downloading Whisper {modelName} model (one-time)...");
            string tempPath = modelPath + ".downloading";

            using (var modelStream = await WhisperGgmlDownloader.Default.GetGgmlModelAsync(ggmlType, quant))
            using (var fileStream = File.Create(tempPath))
            {
                var buffer = new byte[81920];
                long totalRead = 0;
                int read;
                long approxTotal = modelName == "small" ? 190_000_000L : (modelName == "tiny" ? 32_000_000L : 60_000_000L);
                int lastPct = -1;

                while ((read = await modelStream.ReadAsync(buffer, 0, buffer.Length)) > 0)
                {
                    await fileStream.WriteAsync(buffer, 0, read);
                    totalRead += read;
                    int pct = Math.Min(99, (int)Math.Round((totalRead * 100.0) / approxTotal));
                    if (pct >= lastPct + 5)
                    {
                        lastPct = pct;
                        Console.WriteLine($"PROGRESS {Math.Min(5, pct / 20)} Downloading Whisper {modelName} model... {totalRead / (1024 * 1024)} MB");
                    }
                }
            }

            if (File.Exists(modelPath)) File.Delete(modelPath);
            File.Move(tempPath, modelPath);
            return modelPath;
        }

        private static List<Tuple<int, int, string>> ExtractTimedWordsFromSegment(SegmentData segment, int offsetMs, bool useDtw)
        {
            var result = new List<Tuple<int, int, string>>();
            if (segment == null || string.IsNullOrWhiteSpace(segment.Text))
                return result;

            int segStart = offsetMs + Math.Max(0, (int)Math.Round(segment.Start.TotalMilliseconds));
            int segEnd = offsetMs + Math.Max((int)Math.Round(segment.Start.TotalMilliseconds) + 40, (int)Math.Round(segment.End.TotalMilliseconds));

            if (useDtw && segment.Tokens != null && segment.Tokens.Length > 0)
            {
                // Whisper.net exposes DTW timestamps in centiseconds (10ms ticks) on WhisperToken.DtwTimestamp
                var dtwTimes = new List<int>();
                foreach (var t in segment.Tokens)
                {
                    if (t.DtwTimestamp > 0) dtwTimes.Add(offsetMs + (int)(t.DtwTimestamp * 10));
                }
                if (dtwTimes.Count > 0)
                {
                    segStart = dtwTimes[0];
                    segEnd = Math.Max(segStart + 80, dtwTimes[dtwTimes.Count - 1]);
                }
            }

            var rawWords = segment.Text
                .Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .Where(w => !w.StartsWith("[") && !w.StartsWith("(") && w.Any(char.IsLetterOrDigit))
                .ToList();

            if (rawWords.Count == 0) return result;
            if (rawWords.Count == 1)
            {
                result.Add(Tuple.Create(segStart, segEnd, rawWords[0]));
                return result;
            }

            int totalChars = rawWords.Sum(w => Math.Max(1, w.Length));
            int span = segEnd - segStart;
            int cumChars = 0;

            for (int i = 0; i < rawWords.Count; i++)
            {
                string w = rawWords[i];
                int wStart = segStart + (int)Math.Round(span * ((double)cumChars / totalChars));
                cumChars += Math.Max(1, w.Length);
                int wEnd = segStart + (int)Math.Round(span * ((double)cumChars / totalChars));
                result.Add(Tuple.Create(wStart, Math.Max(wStart, wEnd), w));
            }

            return result;
        }
    }
}
