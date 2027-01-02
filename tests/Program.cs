using System;
using MusicBeePlugin;

namespace LrcSyncTests
{
    internal static class Program
    {
        private static int _passed;
        private static int _failed;

        private static void Main()
        {
            Test("Parse and serialize standard LRC with headers", TestParseAndSerialize);
            Test("Parse plain unsynced lyrics", TestParsePlainLyrics);
            Test("Parse multi-timestamp line expands in order", TestMultiTimestampExpansion);
            Test("TryParseTimestamp accepts bracketed and bare formats", TestTryParseTimestamp);
            Test("StampLine applies reaction offset and clamps at zero", TestStampLine);
            Test("ShiftTimestamps shifts range and clamps at zero", TestShiftTimestamps);
            Test("DistributeIntermediate evenly", TestDistributeEven);
            Test("DistributeIntermediate proportionally by length", TestDistributeProportional);
            Test("DistributeAllGaps fills multiple gaps", TestDistributeAllGaps);
            Test("ScaleRange linearly rescales timestamps", TestScaleRange);
            Test("FindActiveLineIndex and FindNextTimedMs", TestActiveLineAndNext);
            Test("GetLineProgress computes elapsed fraction", TestLineProgress);
            Test("GetSelectionLoopRange spans full selected block", TestSelectionLoopRange);
            Test("EstimateUntimedLineMs handles all four boundary cases", TestEstimateUntimedLineMs);
            Test("GoogleLyricsConverter extracts and decodes Google HTML lyrics", TestGoogleLyricsConverter);
            Test("BeatDetector detects 120 BPM pulse train and range queries", TestBeatDetector);
            Test("MediaFoundationAudioReader decodes WAV with progress and detects beats", TestMediaFoundationDecoder);
            Test("WaveformAutoSyncer skips intro/outro and respects anchors", TestWaveformAutoSyncer);
            Test("WordToLineAligner aligns fuzzy words to lyric lines", TestWordToLineAligner);
            Test("Undo and Redo history", TestUndoRedo);

            Console.WriteLine($"\nResults: {_passed} passed, {_failed} failed.");
            Environment.Exit(_failed == 0 ? 0 : 1);
        }

        private static void Test(string name, Action body)
        {
            try
            {
                body();
                _passed++;
                Console.WriteLine($"[PASS] {name}");
            }
            catch (Exception ex)
            {
                _failed++;
                Console.WriteLine($"[FAIL] {name}: {ex.Message}");
            }
        }

        private static void AssertEqual<T>(T expected, T actual, string label = "")
        {
            if (!Equals(expected, actual))
                throw new Exception($"{label} Expected '{expected}', got '{actual}'");
        }

        private static void TestParseAndSerialize()
        {
            string input = "[ar:Test Artist]\n[ti:Test Song]\n[00:10.50]Line one\n[00:15.00]Line two";
            var doc = LrcDocument.Parse(input);
            AssertEqual(2, doc.Headers.Count, "Headers");
            AssertEqual(2, doc.Lines.Count, "Lines");
            AssertEqual(10500, doc.Lines[0].TimestampMs, "Line 0 ms");
            AssertEqual("Line one", doc.Lines[0].Text, "Line 0 text");
            AssertEqual(15000, doc.Lines[1].TimestampMs, "Line 1 ms");

            string output = doc.Serialize().Replace("\r\n", "\n");
            AssertEqual(input, output, "Round-trip serialize");
        }

        private static void TestParsePlainLyrics()
        {
            var doc = LrcDocument.Parse("First line\nSecond line\nThird line");
            AssertEqual(3, doc.Lines.Count, "Lines");
            AssertEqual((int?)null, doc.Lines[0].TimestampMs, "Untimed");
            AssertEqual("Second line", doc.Lines[1].Text, "Line 1 text");
        }

        private static void TestMultiTimestampExpansion()
        {
            var doc = LrcDocument.Parse("[00:10.00][01:00.00]Chorus\n[00:25.00]Verse");
            AssertEqual(3, doc.Lines.Count, "Expanded count");
            AssertEqual(10000, doc.Lines[0].TimestampMs, "First chorus");
            AssertEqual(25000, doc.Lines[1].TimestampMs, "Verse");
            AssertEqual(60000, doc.Lines[2].TimestampMs, "Second chorus");
        }

        private static void TestTryParseTimestamp()
        {
            AssertEqual(65250, LrcDocument.TryParseTimestamp("[01:05.25]"), "Bracketed");
            AssertEqual(65250, LrcDocument.TryParseTimestamp("01:05.25"), "Bare");
            AssertEqual(65000, LrcDocument.TryParseTimestamp("1:05"), "No fraction");
            AssertEqual((int?)null, LrcDocument.TryParseTimestamp("invalid"), "Invalid");
        }

        private static void TestStampLine()
        {
            var doc = LrcDocument.Parse("A\nB");
            doc.StampLine(0, 5000, -150);
            AssertEqual(4850, doc.Lines[0].TimestampMs, "Offset applied");
            doc.StampLine(1, 100, -250);
            AssertEqual(0, doc.Lines[1].TimestampMs, "Clamped to 0");
        }

        private static void TestShiftTimestamps()
        {
            var doc = LrcDocument.Parse("[00:01.00]A\n[00:05.00]B\n[00:10.00]C");
            int count = doc.ShiftTimestamps(0, 1, -2000);
            AssertEqual(2, count, "Shifted count");
            AssertEqual(0, doc.Lines[0].TimestampMs, "Clamped line 0");
            AssertEqual(3000, doc.Lines[1].TimestampMs, "Shifted line 1");
            AssertEqual(10000, doc.Lines[2].TimestampMs, "Unchanged line 2");
        }

        private static void TestDistributeEven()
        {
            var doc = LrcDocument.Parse("[00:10.00]Start\nMid1\nMid2\n[00:22.00]End");
            int count = doc.DistributeIntermediate(0, 3, proportionalByLength: false);
            AssertEqual(2, count, "Distributed count");
            AssertEqual(14000, doc.Lines[1].TimestampMs, "Mid1");
            AssertEqual(18000, doc.Lines[2].TimestampMs, "Mid2");
        }

        private static void TestDistributeProportional()
        {
            // Line 0 has 10 non-ws chars, Line 1 has 30 non-ws chars -> total 40.
            // Span 0 -> 40000ms: Line 1 should start at 10000ms (10/40 of span).
            var doc = LrcDocument.Parse("[00:00.00]1234567890\n123456789012345678901234567890\n[00:40.00]End");
            int count = doc.DistributeIntermediate(0, 2, proportionalByLength: true);
            AssertEqual(1, count, "Distributed count");
            AssertEqual(10000, doc.Lines[1].TimestampMs, "Proportional midpoint");
        }

        private static void TestDistributeAllGaps()
        {
            var doc = LrcDocument.Parse("[00:00.00]A\nB\n[00:10.00]C\nD\nE\n[00:40.00]F");
            int count = doc.DistributeAllGaps(proportionalByLength: false);
            AssertEqual(3, count, "Total filled");
            AssertEqual(5000, doc.Lines[1].TimestampMs, "Gap 1");
            AssertEqual(20000, doc.Lines[3].TimestampMs, "Gap 2a");
            AssertEqual(30000, doc.Lines[4].TimestampMs, "Gap 2b");
        }

        private static void TestScaleRange()
        {
            var doc = LrcDocument.Parse("[00:10.00]A\n[00:20.00]B\n[00:30.00]C");
            int count = doc.ScaleRange(0, 2, 10000, 50000);
            AssertEqual(3, count, "Scaled count");
            AssertEqual(10000, doc.Lines[0].TimestampMs, "Start");
            AssertEqual(30000, doc.Lines[1].TimestampMs, "Mid");
            AssertEqual(50000, doc.Lines[2].TimestampMs, "End");
        }

        private static void TestActiveLineAndNext()
        {
            var doc = LrcDocument.Parse("[00:10.00]A\nUntimed\n[00:20.00]B\n[00:30.00]C");
            AssertEqual(-1, doc.FindActiveLineIndex(5000), "Before first");
            AssertEqual(0, doc.FindActiveLineIndex(15000), "During A");
            AssertEqual(2, doc.FindActiveLineIndex(25000), "During B");
            AssertEqual(20000, doc.FindNextTimedMs(0), "Next timed after 0");
            AssertEqual((int?)null, doc.FindNextTimedMs(3), "Next timed after last");
        }

        private static void TestLineProgress()
        {
            var doc = LrcDocument.Parse("[00:10.00]A\nUntimed\n[00:20.00]B\n[00:30.00]C");
            AssertEqual((double?)null, doc.GetLineProgress(1, 15000, 60000), "Untimed line");
            AssertEqual(0.0, doc.GetLineProgress(0, 5000, 60000), "Before line start");
            AssertEqual(0.5, doc.GetLineProgress(0, 15000, 60000), "Midway through line 0");
            AssertEqual(1.0, doc.GetLineProgress(0, 25000, 60000), "After line 0");
            AssertEqual(0.5, doc.GetLineProgress(3, 45000, 60000), "Last line uses track duration");
            AssertEqual((int?)10000, doc.GetLineDurationMs(0, 60000), "Line 0 duration ms");
            AssertEqual((int?)null, doc.GetLineDurationMs(1, 60000), "Untimed line duration");
            AssertEqual((int?)30000, doc.GetLineDurationMs(3, 60000), "Last line duration ms");
            AssertEqual(0, doc.FindFirstTimedLineIndex(), "First timed index");
            AssertEqual(0.5, doc.GetIntroProgress(5000), "Midway through intro");
            AssertEqual((double?)null, doc.GetIntroProgress(10000), "At first line intro ends");
        }

        private static void TestSelectionLoopRange()
        {
            var doc = LrcDocument.Parse("[00:10.00]A\n[00:15.00]B\n[00:20.00]C\n[00:28.00]D");
            // Selecting lines 0..1 should loop from 10000 to 20000 (next timed line after 1)
            var range1 = doc.GetSelectionLoopRange(new[] { 0, 1 }, 60000);
            AssertEqual(10000, range1.Item1, "Multi-line loop start");
            AssertEqual(20000, range1.Item2, "Multi-line loop end");

            // Selecting last line should loop to track duration
            var range2 = doc.GetSelectionLoopRange(new[] { 3 }, 60000);
            AssertEqual(28000, range2.Item1, "Last line loop start");
            AssertEqual(60000, range2.Item2, "Last line loop end");
        }

        private static void TestEstimateUntimedLineMs()
        {
            // Case 1: bounded on both sides
            var bounded = LrcDocument.Parse("[00:10.00]Line A\nLine B\n[00:20.00]Line C");
            int mid = bounded.EstimateUntimedLineMs(1, 60000);
            if (mid < 14000 || mid > 16000)
                throw new Exception($"Expected bounded estimate near 15000ms, got {mid}");

            // Case 2: only after boundary (leading untimed)
            var lead = LrcDocument.Parse("Intro 1\nIntro 2\n[00:20.00]Chorus");
            int lead0 = lead.EstimateUntimedLineMs(0, 60000);
            int lead1 = lead.EstimateUntimedLineMs(1, 60000);
            if (!(lead0 >= 0 && lead0 < lead1 && lead1 < 20000))
                throw new Exception($"Expected 0 <= lead0 < lead1 < 20000, got {lead0}, {lead1}");

            // Case 3: only before boundary (trailing untimed)
            var trail = LrcDocument.Parse("[00:30.00]Verse\nOutro 1\nOutro 2");
            int trail1 = trail.EstimateUntimedLineMs(1, 60000);
            int trail2 = trail.EstimateUntimedLineMs(2, 60000);
            if (!(trail1 > 30000 && trail2 > trail1 && trail2 < 60000))
                throw new Exception($"Expected 30000 < trail1 < trail2 < 60000, got {trail1}, {trail2}");

            // Case 4: no timed lines at all
            var none = LrcDocument.Parse("Line 1\nLine 2\nLine 3\nLine 4");
            int none0 = none.EstimateUntimedLineMs(0, 40000);
            int none2 = none.EstimateUntimedLineMs(2, 40000);
            AssertEqual(0, none0, "First unsynced line starts at 0");
            if (none2 < 15000 || none2 > 25000)
                throw new Exception($"Expected middle unsynced line near 20000ms, got {none2}");
        }

        private static void TestGoogleLyricsConverter()
        {
            string html = "Version:0.9\r\nSourceURL:https://www.google.com/search?q=artist+song+lyrics\r\n<html><body><div data-lyricid=\"123\"><span>Line one</span><br><span>Don&#39;t stop &amp; go</span></div><div><span>Verse two</span></div></body></html>";
            bool ok = GoogleLyricsConverter.TryExtractFromHtml(html, out string lyrics);
            AssertEqual(true, ok, "Detected Google HTML");
            AssertEqual("Line one\nDon't stop & go\n\nVerse two", lyrics, "Converted plain text");

            bool notGoogle = GoogleLyricsConverter.TryExtractFromHtml("<html><body>Normal page</body></html>", out _);
            AssertEqual(false, notGoogle, "Non-Google HTML ignored");
        }

        private static void TestBeatDetector()
        {
            // Synthetic 60-second track at 120 BPM (beat every 500ms), 2048 soundGraph bins (~29.3ms/bin)
            int durationMs = 60000;
            int n = 2048;
            var graph = new float[n];
            double binMs = (double)durationMs / n;
            for (int i = 0; i < n; i++)
            {
                double t = i * binMs;
                double phase = t % 500.0;
                graph[i] = phase < 60.0 ? 1.0f : 0.15f;
            }

            var res = BeatDetector.DetectFromSoundGraph(graph, durationMs);
            if (!res.HasBeats) throw new Exception("Expected beats to be detected");
            if (Math.Abs(res.EstimatedBpm - 120.0) > 6.0)
                throw new Exception($"Expected ~120 BPM, got {res.EstimatedBpm}");

            res.GetBeatRangeIndices(10000, 12000, out int s, out int e);
            int inTwoSec = e - s;
            if (inTwoSec < 3 || inTwoSec > 5)
                throw new Exception($"Expected 3-5 beats in 2s window at 120 BPM, got {inTwoSec}");
        }

        private static void TestMediaFoundationDecoder()
        {
            string tempWav = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "mb_lyricssyncer_test_120bpm.wav");
            try
            {
                // Generate a 10-second 44.1kHz mono 16-bit WAV with a 120 BPM kick pulse (every 500ms)
                int sampleRate = 44100;
                int seconds = 10;
                int totalSamples = sampleRate * seconds;
                using (var fs = System.IO.File.Create(tempWav))
                using (var bw = new System.IO.BinaryWriter(fs))
                {
                    int dataBytes = totalSamples * 2;
                    bw.Write(System.Text.Encoding.ASCII.GetBytes("RIFF"));
                    bw.Write(36 + dataBytes);
                    bw.Write(System.Text.Encoding.ASCII.GetBytes("WAVE"));
                    bw.Write(System.Text.Encoding.ASCII.GetBytes("fmt "));
                    bw.Write(16);
                    bw.Write((short)1); // PCM
                    bw.Write((short)1); // mono
                    bw.Write(sampleRate);
                    bw.Write(sampleRate * 2);
                    bw.Write((short)2);
                    bw.Write((short)16);
                    bw.Write(System.Text.Encoding.ASCII.GetBytes("data"));
                    bw.Write(dataBytes);

                    for (int i = 0; i < totalSamples; i++)
                    {
                        double t = (double)i / sampleRate;
                        double beatPhase = t % 0.5; // 120 BPM
                        double amp = beatPhase < 0.05 ? Math.Exp(-beatPhase * 40.0) : 0.02;
                        double val = amp * Math.Sin(2.0 * Math.PI * 80.0 * t);
                        short s = (short)Math.Max(short.MinValue, Math.Min(short.MaxValue, val * 28000));
                        bw.Write(s);
                    }
                }

                int progressCallbacks = 0;
                int lastPct = -1;
                float[] env = MediaFoundationAudioReader.ExtractEnvelope(
                    tempWav,
                    seconds * 1000,
                    pct => { progressCallbacks++; lastPct = pct; },
                    System.Threading.CancellationToken.None);

                if (env == null || env.Length < 400)
                    throw new Exception($"Expected ~500 envelope bins, got {env?.Length ?? 0}");
                if (progressCallbacks < 2 || lastPct != 100)
                    throw new Exception($"Expected progress updates reaching 100%, got {progressCallbacks} callbacks, last={lastPct}%");

                var res = BeatDetector.DetectFromSoundGraph(env, seconds * 1000);
                if (!res.HasBeats)
                    throw new Exception("Expected beats from decoded WAV");
                if (Math.Abs(res.EstimatedBpm - 120.0) > 6.0)
                    throw new Exception($"Expected ~120 BPM from decoded WAV, got {res.EstimatedBpm}");
            }
            finally
            {
                if (System.IO.File.Exists(tempWav))
                    System.IO.File.Delete(tempWav);
            }
        }

        private static void TestWaveformAutoSyncer()
        {
            // 30-second track (1500 bins @ 20ms):
            // 0..5s quiet intro, 5..12s Verse 1, 12..18s quiet instrumental break, 18..25s Verse 2, 25..30s quiet outro
            int durationMs = 30000;
            int n = 1500;
            var vocal = new float[n];
            for (int i = 0; i < n; i++)
            {
                int ms = i * 20;
                bool isVerse = (ms >= 5000 && ms < 12000) || (ms >= 18000 && ms < 25000);
                vocal[i] = isVerse ? 0.85f : 0.03f;
            }

            // Full-song auto-sync (no anchors) -> non-empty lines marked IsAutoTimed, blank line left untimed
            var doc = LrcDocument.Parse("Verse one line A\nVerse one line B\n\nVerse two line A\nVerse two line B");
            var res = WaveformAutoSyncer.AutoSync(doc, vocal, durationMs);
            AssertEqual(4, res.LinesSynced, "All 4 non-empty lines synced");
            AssertEqual((int?)null, doc.Lines[2].TimestampMs, "Blank line left untimed");
            if (!doc.Lines[0].IsAutoTimed || !doc.Lines[3].IsAutoTimed)
                throw new Exception("Expected auto-synced lines to be marked IsAutoTimed");
            if (doc.Lines[0].TimestampMs < 4500 || doc.Lines[0].TimestampMs > 6000)
                throw new Exception($"Expected line 0 near 5000ms (after intro), got {doc.Lines[0].TimestampMs}");
            // Monotonic timestamps across timed lines
            int prevTs = -1;
            for (int i = 0; i < doc.Lines.Count; i++)
            {
                if (doc.Lines[i].TimestampMs.HasValue)
                {
                    if (doc.Lines[i].TimestampMs.Value <= prevTs)
                        throw new Exception($"Expected monotonic timestamps at line {i}");
                    prevTs = doc.Lines[i].TimestampMs.Value;
                }
            }

            // Iterative refinement: user manually fixes line 3 (becomes confirmed anchor), then runs AutoSync again
            doc.StampLine(3, 18000, 0);
            AssertEqual(false, doc.Lines[3].IsAutoTimed, "Manually stamped line is confirmed");
            var resIter = WaveformAutoSyncer.AutoSync(doc, vocal, durationMs);
            AssertEqual(1, resIter.AnchorsPreserved, "Confirmed line preserved as anchor");
            AssertEqual(3, resIter.LinesSynced, "Remaining 3 non-empty auto lines recomputed");
            AssertEqual((int?)null, doc.Lines[2].TimestampMs, "Blank line still untimed");
            AssertEqual(18000, doc.Lines[3].TimestampMs, "Confirmed anchor timestamp unchanged");
            AssertEqual(false, doc.Lines[3].IsAutoTimed, "Confirmed anchor stays confirmed");
            AssertEqual(true, doc.Lines[0].IsAutoTimed, "Recomputed line stays auto-timed");

            // Anchor-preserving auto-sync
            var anchored = LrcDocument.Parse("[00:05.00]Start\nMiddle line\n[00:12.00]End");
            var res2 = WaveformAutoSyncer.AutoSync(anchored, vocal, durationMs);
            AssertEqual(1, res2.LinesSynced, "Only untimed line synced");
            AssertEqual(2, res2.AnchorsPreserved, "Both anchors preserved");
            AssertEqual(5000, anchored.Lines[0].TimestampMs, "Anchor 0 unchanged");
            AssertEqual(12000, anchored.Lines[2].TimestampMs, "Anchor 2 unchanged");
            if (anchored.Lines[1].TimestampMs <= 5000 || anchored.Lines[1].TimestampMs >= 12000)
                throw new Exception($"Expected middle line between 5000 and 12000, got {anchored.Lines[1].TimestampMs}");
        }

        private static void TestWordToLineAligner()
        {
            var doc = LrcDocument.Parse("Livin' on a prayer\n\nTake my hand we'll make it\nI swear");
            var words = new[]
            {
                new TimedWord("living", 12000, 12500),
                new TimedWord("on", 12500, 12700),
                new TimedWord("the", 12700, 12900),
                new TimedWord("prayer", 12900, 13600),
                new TimedWord("take", 15500, 15900),
                new TimedWord("my", 15900, 16200),
                new TimedWord("hand", 16200, 16700),
                new TimedWord("make", 17200, 17600),
                new TimedWord("it", 17600, 17900),
                new TimedWord("i", 19000, 19200),
                new TimedWord("swear", 19200, 20000)
            };

            int synced = WordToLineAligner.Align(doc, words, 30000);
            AssertEqual(3, synced, "All 3 non-empty lines aligned");
            AssertEqual(12000, doc.Lines[0].TimestampMs, "Line 0 matched");
            AssertEqual((int?)null, doc.Lines[1].TimestampMs, "Blank line left untimed");
            AssertEqual(15500, doc.Lines[2].TimestampMs, "Line 2 matched");
            AssertEqual(19000, doc.Lines[3].TimestampMs, "Line 3 matched");
            AssertEqual(true, doc.Lines[0].IsAutoTimed, "Marked auto-timed");
            if (doc.Lines[0].AutoMatchedWordIndices == null || !doc.Lines[0].AutoMatchedWordIndices.Contains(3))
                throw new Exception("Expected matched word index 3 ('prayer') to be tracked on line 0");

            // Verify leading-pause trimming on pause-stretched verse-opening word (e.g. 28880..32480 -> ~31415)
            var pauseDoc = LrcDocument.Parse("imputati\nmetteteci Dio");
            var pauseWords = new[]
            {
                new TimedWord("imputati", 25680, 28880),
                new TimedWord("metteteci", 28880, 32480),
                new TimedWord("dio", 32480, 33720)
            };
            WordToLineAligner.Align(pauseDoc, pauseWords, 40000);
            if (pauseDoc.Lines[1].TimestampMs < 31000 || pauseDoc.Lines[1].TimestampMs > 32200)
                throw new Exception($"Expected leading pause to be trimmed (~31415ms), got {pauseDoc.Lines[1].TimestampMs}");

            // Verify intro-stretched full line (e.g. Whisper stretching 11 words across a 14s piano intro 6400..23700)
            var introDoc = LrcDocument.Parse("Well I hope that I don't fall in love with you");
            var introWords = new[]
            {
                new TimedWord("well", 6400, 8000),
                new TimedWord("i", 8000, 9600),
                new TimedWord("hope", 9600, 11200),
                new TimedWord("that", 11200, 12800),
                new TimedWord("i", 12800, 14400),
                new TimedWord("dont", 14400, 16000),
                new TimedWord("fall", 16000, 17600),
                new TimedWord("in", 17600, 19200),
                new TimedWord("love", 19200, 20800),
                new TimedWord("with", 20800, 22200),
                new TimedWord("you", 22200, 23700)
            };
            WordToLineAligner.Align(introDoc, introWords, 60000);
            if (introDoc.Lines[0].TimestampMs < 19000 || introDoc.Lines[0].TimestampMs > 21000)
                throw new Exception($"Expected intro-stretched line anchored near ~20000ms, got {introDoc.Lines[0].TimestampMs}");

            // Verify interpolated line between closely spaced matched lines (< 1800ms apart) stays strictly monotonic
            var tightGapDoc = LrcDocument.Parse("Just remember\nOnly love\nYou can live");
            var tightGapWords = new[]
            {
                new TimedWord("just", 96540, 96800),
                new TimedWord("remember", 96800, 97200),
                new TimedWord("you", 97420, 97650),
                new TimedWord("can", 97650, 97850),
                new TimedWord("live", 97850, 98200)
            };
            WordToLineAligner.Align(tightGapDoc, tightGapWords, 120000);
            if (tightGapDoc.Lines[1].TimestampMs < tightGapDoc.Lines[0].TimestampMs ||
                tightGapDoc.Lines[1].TimestampMs > tightGapDoc.Lines[2].TimestampMs)
                throw new Exception($"Expected interpolated line strictly between neighbors ({tightGapDoc.Lines[0].TimestampMs}..{tightGapDoc.Lines[2].TimestampMs}), got {tightGapDoc.Lines[1].TimestampMs}");
        }

        private static void TestUndoRedo()
        {
            var history = new LrcHistory();
            var doc = LrcDocument.Parse("Line 1");
            history.PushSnapshot(doc);
            doc.StampLine(0, 5000, 0);
            AssertEqual(5000, doc.Lines[0].TimestampMs, "Stamped");

            doc = history.Undo(doc);
            AssertEqual((int?)null, doc.Lines[0].TimestampMs, "Undone");

            doc = history.Redo(doc);
            AssertEqual(5000, doc.Lines[0].TimestampMs, "Redone");
        }
    }
}
