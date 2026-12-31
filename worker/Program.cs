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
                Console.WriteLine("ERROR Usage: LyricsSyncer.WhisperWorker <audioFilePath> [--model base|small|tiny] [--lang auto]");
                return 1;
            }

            string audioPath = args[0];
            string modelName = "base";
            string language = "auto";
            string promptText = null;

            for (int i = 1; i < args.Length - 1; i++)
            {
                if (args[i] == "--model") modelName = args[i + 1].ToLowerInvariant();
                else if (args[i] == "--lang") language = args[i + 1].ToLowerInvariant();
                else if (args[i] == "--prompt-file" && File.Exists(args[i + 1]))
                {
                    promptText = File.ReadAllText(args[i + 1], Encoding.UTF8);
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

                Console.WriteLine("PROGRESS 15 Loading Whisper model...");
                int threads = Math.Max(1, Math.Min(8, Environment.ProcessorCount));

                using var factory = WhisperFactory.FromPath(modelPath);
                var builder = factory.CreateBuilder()
                    .WithThreads(threads)
                    .WithTokenTimestamps()
                    .WithNoSpeechThreshold(0.95f)
                    .WithLogProbThreshold(-2.0f)
                    .WithProgressHandler(pct =>
                    {
                        int overall = 15 + (int)Math.Round(pct * 0.85);
                        Console.WriteLine($"PROGRESS {Math.Min(99, overall)} AI aligning vocals... {pct}%");
                    });

                if (!string.IsNullOrWhiteSpace(promptText))
                {
                    // Provide the first ~220 chars of lyrics as initial prompt so Whisper locks onto the song's language & vocabulary.
                    string cleanPrompt = promptText.Replace('\r', ' ').Replace('\n', ' ').Trim();
                    if (cleanPrompt.Length > 220) cleanPrompt = cleanPrompt.Substring(0, 220);
                    builder.WithPrompt(cleanPrompt);
                }

                if (language == "auto")
                    builder.WithLanguageDetection();
                else
                    builder.WithLanguage(language);

                using var processor = builder.Build();

                int wordCount = 0;
                await foreach (var segment in processor.ProcessAsync(pcm))
                {
                    var words = ExtractTimedWordsFromSegment(segment);
                    foreach (var w in words)
                    {
                        Console.WriteLine($"WORD {w.Item1}\t{w.Item2}\t{w.Item3}");
                        wordCount++;
                    }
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

        private static async Task<string> EnsureModelAsync(string modelName)
        {
            // Prefer the real (non-MSIX-virtualized) LocalAppData path when available so Store apps reuse cached models.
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

        private static List<Tuple<int, int, string>> ExtractTimedWordsFromSegment(SegmentData segment)
        {
            var result = new List<Tuple<int, int, string>>();
            if (segment == null || string.IsNullOrWhiteSpace(segment.Text))
                return result;

            int segStart = Math.Max(0, (int)Math.Round(segment.Start.TotalMilliseconds));
            int segEnd = Math.Max(segStart + 50, (int)Math.Round(segment.End.TotalMilliseconds));

            // Split segment text into words and distribute across [segStart, segEnd] proportionally by length
            var rawWords = segment.Text
                .Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .Where(w => !w.StartsWith("[") && !w.StartsWith("("))
                .ToList();

            if (rawWords.Count == 0) return result;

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
