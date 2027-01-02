using System;
using System.Collections.Generic;
using System.Text;

namespace MusicBeePlugin
{
    public sealed class TimedWord
    {
        public string Word { get; }
        public int StartMs { get; }
        public int EndMs { get; }

        public TimedWord(string word, int startMs, int endMs)
        {
            Word = word ?? string.Empty;
            StartMs = startMs;
            EndMs = Math.Max(startMs, endMs);
        }
    }

    public sealed class WordAlignResult
    {
        public int TotalSynced => MatchedLines + InterpolatedLines;
        public int MatchedLines { get; set; }
        public int InterpolatedLines { get; set; }
    }

    /// <summary>
    /// Aligns Whisper-recognized timed words to known lyric lines using fuzzy global
    /// sequence alignment (Needleman-Wunsch with Levenshtein word similarity), respecting
    /// any manually confirmed anchors and interpolating unmatched lines cleanly.
    /// </summary>
    public static class WordToLineAligner
    {
        private sealed class LyricToken
        {
            public string NormWord;
            public int LineIndex;
            public int WordIndexInLine;
            public int TotalWordsInLine;
        }

        private sealed class MatchedLineInfo
        {
            public int StartMs;
            public float Confidence;
            public string Note;
            public HashSet<int> MatchedWordIndices;
        }

        public static int Align(LrcDocument doc, IList<TimedWord> recognizedWords, int durationMs)
        {
            return AlignWithDetails(doc, recognizedWords, durationMs).TotalSynced;
        }

        public static WordAlignResult AlignWithDetails(LrcDocument doc, IList<TimedWord> recognizedWords, int durationMs)
        {
            var result = new WordAlignResult();
            if (doc == null || doc.Lines.Count == 0 || recognizedWords == null || recognizedWords.Count == 0)
                return result;

            // Normalize recognized words
            var rec = new List<TimedWord>(recognizedWords.Count);
            foreach (var w in recognizedWords)
            {
                string nw = NormalizeWord(w.Word);
                if (!string.IsNullOrEmpty(nw))
                    rec.Add(new TimedWord(nw, w.StartMs, w.EndMs));
            }
            if (rec.Count == 0) return result;

            // Identify manually confirmed anchors; clear previous auto-timed estimates
            var anchors = new List<int>();
            for (int i = 0; i < doc.Lines.Count; i++)
            {
                if (doc.Lines[i].TimestampMs.HasValue && !doc.Lines[i].IsAutoTimed)
                {
                    anchors.Add(i);
                }
                else if (doc.Lines[i].IsAutoTimed)
                {
                    doc.Lines[i].TimestampMs = null;
                    doc.Lines[i].ConfirmTiming();
                }
            }

            if (anchors.Count == 0)
            {
                AlignSpan(doc, 0, doc.Lines.Count - 1, 0, durationMs, rec, result);
            }
            else
            {
                int first = anchors[0];
                if (first > 0)
                {
                    int endMs = doc.Lines[first].TimestampMs.Value;
                    AlignSpan(doc, 0, first - 1, 0, endMs, FilterWords(rec, 0, endMs), result);
                }

                for (int a = 0; a < anchors.Count - 1; a++)
                {
                    int startIdx = anchors[a];
                    int endIdx = anchors[a + 1];
                    if (endIdx - startIdx >= 2)
                    {
                        int startMs = doc.Lines[startIdx].TimestampMs.Value;
                        int endMs = doc.Lines[endIdx].TimestampMs.Value;
                        AlignSpan(doc, startIdx + 1, endIdx - 1, startMs, endMs, FilterWords(rec, startMs, endMs), result);
                    }
                }

                int last = anchors[anchors.Count - 1];
                if (last < doc.Lines.Count - 1)
                {
                    int startMs = doc.Lines[last].TimestampMs.Value;
                    AlignSpan(doc, last + 1, doc.Lines.Count - 1, startMs, durationMs, FilterWords(rec, startMs, durationMs), result);
                }
            }

            return result;
        }

        private static List<TimedWord> FilterWords(List<TimedWord> all, int minMs, int maxMs)
        {
            var list = new List<TimedWord>();
            foreach (var w in all)
            {
                if (w.StartMs >= minMs - 500 && w.StartMs <= maxMs + 500)
                    list.Add(w);
            }
            return list;
        }

        private static void AlignSpan(
            LrcDocument doc,
            int fromLine,
            int toLine,
            int minMs,
            int maxMs,
            List<TimedWord> rec,
            WordAlignResult result)
        {
            if (toLine < fromLine) return;

            var lyricTokens = new List<LyricToken>();
            var lineWordCounts = new Dictionary<int, int>();
            for (int lineIdx = fromLine; lineIdx <= toLine; lineIdx++)
            {
                var words = TokenizeLine(doc.Lines[lineIdx].Text);
                lineWordCounts[lineIdx] = words.Count;
                for (int w = 0; w < words.Count; w++)
                {
                    lyricTokens.Add(new LyricToken
                    {
                        NormWord = words[w],
                        LineIndex = lineIdx,
                        WordIndexInLine = w,
                        TotalWordsInLine = words.Count
                    });
                }
            }

            int m = lyricTokens.Count;
            int n = rec.Count;

            var matchedLineInfo = new Dictionary<int, MatchedLineInfo>();

            if (m > 0 && n > 0)
            {
                const float gapPenalty = -0.7f;
                var dp = new float[m + 1, n + 1];
                var trace = new byte[m + 1, n + 1];

                for (int i = 1; i <= m; i++) { dp[i, 0] = i * gapPenalty; trace[i, 0] = 2; }
                for (int j = 1; j <= n; j++) { dp[0, j] = j * gapPenalty; trace[0, j] = 3; }

                for (int i = 1; i <= m; i++)
                {
                    string lw = lyricTokens[i - 1].NormWord;
                    float lenWeight = lw.Length <= 2 ? 0.55f : (lw.Length == 3 ? 0.80f : 1.15f);
                    for (int j = 1; j <= n; j++)
                    {
                        float sim = WordSimilarity(lw, rec[j - 1].Word);
                        float subScore = sim >= 0.55f ? ((3.2f * sim - 0.3f) * lenWeight) : -1.2f;

                        float diag = dp[i - 1, j - 1] + subScore;
                        float up = dp[i - 1, j] + gapPenalty;
                        float left = dp[i, j - 1] + gapPenalty;

                        if (diag >= up && diag >= left)
                        {
                            dp[i, j] = diag;
                            trace[i, j] = 1;
                        }
                        else if (up >= left)
                        {
                            dp[i, j] = up;
                            trace[i, j] = 2;
                        }
                        else
                        {
                            dp[i, j] = left;
                            trace[i, j] = 3;
                        }
                    }
                }

                // Backtrack to collect confident word matches per line
                var lineMatches = new Dictionary<int, List<Tuple<int, TimedWord, int>>>(); // lineIdx -> (wordIdx, TimedWord, lyricWordLen)
                int ci = m, cj = n;
                while (ci > 0 && cj > 0)
                {
                    byte dir = trace[ci, cj];
                    if (dir == 1)
                    {
                        string lw = lyricTokens[ci - 1].NormWord;
                        float sim = WordSimilarity(lw, rec[cj - 1].Word);
                        if (sim >= 0.62f)
                        {
                            int li = lyricTokens[ci - 1].LineIndex;
                            if (!lineMatches.TryGetValue(li, out var list))
                            {
                                list = new List<Tuple<int, TimedWord, int>>();
                                lineMatches[li] = list;
                            }
                            list.Add(Tuple.Create(lyricTokens[ci - 1].WordIndexInLine, rec[cj - 1], lw.Length));
                        }
                        ci--;
                        cj--;
                    }
                    else if (dir == 2) ci--;
                    else cj--;
                }

                // Estimate the song's natural singing pace (ms/word) from consecutive matched words in the same line
                int songWordMs = EstimateSongWordDurationMs(lineMatches);

                // Estimate each matched line's start timestamp & confidence note
                foreach (var kv in lineMatches)
                {
                    var matches = kv.Value;
                    if (matches.Count == 1 && matches[0].Item3 <= 2)
                        continue;

                    matches.Sort((a, b) => a.Item1.CompareTo(b.Item1));

                    int totalWords = lineWordCounts.TryGetValue(kv.Key, out int wc) && wc > 0 ? wc : matches.Count;
                    int chosenStart = EstimateLineStartFromMatches(matches, totalWords, minMs, songWordMs);

                    float conf = Math.Max(0.35f, Math.Min(1.0f, (float)matches.Count / totalWords));
                    var matchedIdxSet = new HashSet<int>();
                    var snippet = new StringBuilder();
                    for (int k = 0; k < matches.Count; k++)
                    {
                        matchedIdxSet.Add(matches[k].Item1);
                        if (k < 5)
                        {
                            if (k > 0) snippet.Append(' ');
                            snippet.Append(matches[k].Item2.Word);
                        }
                    }
                    if (matches.Count > 5) snippet.Append("...");

                    matchedLineInfo[kv.Key] = new MatchedLineInfo
                    {
                        StartMs = chosenStart,
                        Confidence = conf,
                        Note = $"AI matched {matches.Count}/{totalWords} word(s): \"{snippet}\"",
                        MatchedWordIndices = matchedIdxSet
                    };
                }
            }

            // Assign matched timestamps (enforcing monotonicity)
            int prevMs = minMs;
            for (int i = fromLine; i <= toLine; i++)
            {
                if (matchedLineInfo.TryGetValue(i, out var info))
                {
                    int ts = info.StartMs;
                    if (ts < prevMs) ts = prevMs;
                    if (maxMs > 0 && ts > maxMs) ts = maxMs;
                    doc.Lines[i].TimestampMs = ts;
                    doc.Lines[i].IsAutoTimed = true;
                    doc.Lines[i].AutoConfidence = info.Confidence;
                    doc.Lines[i].AutoNote = info.Note;
                    doc.Lines[i].AutoMatchedWordIndices = info.MatchedWordIndices;
                    prevMs = ts;
                    result.MatchedLines++;
                }
            }

            // Interpolate any unmatched NON-EMPTY lines smoothly between surrounding matched/anchor lines.
            // Blank/empty stanza-separator lines are intentionally left untimed.
            int spanStart = fromLine;
            while (spanStart <= toLine)
            {
                if (doc.Lines[spanStart].TimestampMs.HasValue || string.IsNullOrWhiteSpace(doc.Lines[spanStart].Text))
                {
                    spanStart++;
                    continue;
                }

                int spanEnd = spanStart;
                while (spanEnd + 1 <= toLine && !doc.Lines[spanEnd + 1].TimestampMs.HasValue)
                    spanEnd++;

                // Trim trailing blank lines out of this interpolation span so they stay untimed
                int effectiveEnd = spanEnd;
                while (effectiveEnd > spanStart && string.IsNullOrWhiteSpace(doc.Lines[effectiveEnd].Text))
                    effectiveEnd--;

                int leftIdx = spanStart - 1;
                while (leftIdx >= 0 && !doc.Lines[leftIdx].TimestampMs.HasValue) leftIdx--;
                int rightIdx = spanEnd + 1;
                while (rightIdx < doc.Lines.Count && !doc.Lines[rightIdx].TimestampMs.HasValue) rightIdx++;

                var nonEmptyIndices = new List<int>();
                for (int idx = spanStart; idx <= effectiveEnd; idx++)
                {
                    if (!string.IsNullOrWhiteSpace(doc.Lines[idx].Text))
                        nonEmptyIndices.Add(idx);
                }

                int count = nonEmptyIndices.Count;
                if (count > 0)
                {
                    bool hasLeft = leftIdx >= 0 && doc.Lines[leftIdx].TimestampMs.HasValue;
                    bool hasRight = rightIdx < doc.Lines.Count && doc.Lines[rightIdx].TimestampMs.HasValue;

                    string spanDesc = (hasLeft && hasRight)
                        ? $"Interpolated between lines {leftIdx + 1} and {rightIdx + 1} (no direct AI word match)"
                        : "Interpolated (no direct AI word match)";

                    int leftBound;
                    int rightBound;
                    bool useInteriorFractions;

                    if (hasLeft && hasRight)
                    {
                        leftBound = doc.Lines[leftIdx].TimestampMs.Value;
                        rightBound = Math.Max(leftBound, doc.Lines[rightIdx].TimestampMs.Value);
                        useInteriorFractions = true;
                    }
                    else if (hasLeft)
                    {
                        leftBound = doc.Lines[leftIdx].TimestampMs.Value;
                        rightBound = maxMs > leftBound ? maxMs : leftBound + (count + 1) * 3000;
                        useInteriorFractions = true;
                    }
                    else if (hasRight)
                    {
                        rightBound = doc.Lines[rightIdx].TimestampMs.Value;
                        leftBound = Math.Max(minMs, rightBound - count * 4500);
                        useInteriorFractions = false;
                    }
                    else
                    {
                        leftBound = minMs;
                        rightBound = maxMs > minMs ? maxMs : minMs + count * 3000;
                        useInteriorFractions = false;
                    }

                    for (int k = 0; k < count; k++)
                    {
                        int idx = nonEmptyIndices[k];
                        double frac = useInteriorFractions
                            ? (double)(k + 1) / (count + 1)
                            : (double)k / Math.Max(1, count);
                        int interpMs = leftBound + (int)Math.Round((rightBound - leftBound) * frac);
                        doc.Lines[idx].TimestampMs = Math.Max(0, interpMs);
                        doc.Lines[idx].IsAutoTimed = true;
                        doc.Lines[idx].AutoConfidence = 0f;
                        doc.Lines[idx].AutoNote = spanDesc;
                        result.InterpolatedLines++;
                    }
                }

                spanStart = spanEnd + 1;
            }
        }

        /// <summary>
        /// Returns character spans (startIndex, length) for each word token in a lyric line,
        /// matching the exact tokenization used by alignment so the UI can highlight matched words.
        /// </summary>
        public static List<Tuple<int, int>> GetWordSpans(string line)
        {
            var spans = new List<Tuple<int, int>>();
            if (string.IsNullOrWhiteSpace(line)) return spans;

            int start = -1;
            int lastLetterOrDigit = -1;
            for (int i = 0; i < line.Length; i++)
            {
                char c = line[i];
                if (char.IsLetterOrDigit(c))
                {
                    if (start < 0) start = i;
                    lastLetterOrDigit = i;
                }
                else if (c == '\'' || c == '’')
                {
                    // Keep apostrophes inside words
                }
                else
                {
                    if (start >= 0 && lastLetterOrDigit >= start)
                    {
                        spans.Add(Tuple.Create(start, lastLetterOrDigit - start + 1));
                    }
                    start = -1;
                    lastLetterOrDigit = -1;
                }
            }
            if (start >= 0 && lastLetterOrDigit >= start)
            {
                spans.Add(Tuple.Create(start, lastLetterOrDigit - start + 1));
            }
            return spans;
        }

        private static List<string> TokenizeLine(string line)
        {
            var words = new List<string>();
            var spans = GetWordSpans(line);
            foreach (var sp in spans)
            {
                string raw = line.Substring(sp.Item1, sp.Item2);
                string norm = NormalizeWord(raw);
                if (!string.IsNullOrEmpty(norm)) words.Add(norm);
            }
            return words;
        }

        /// <summary>
        /// Estimates the song's natural singing pace (ms per word) from pairs of consecutive matched words
        /// within the same line, clamped to [280, 720] ms/word (defaults to 360 ms/word if too few pairs).
        /// </summary>
        private static int EstimateSongWordDurationMs(Dictionary<int, List<Tuple<int, TimedWord, int>>> lineMatches)
        {
            var perWordRates = new List<int>();
            foreach (var kv in lineMatches)
            {
                var list = kv.Value;
                if (list.Count < 2) continue;
                list.Sort((a, b) => a.Item1.CompareTo(b.Item1));
                for (int k = 1; k < list.Count; k++)
                {
                    int wordDelta = list[k].Item1 - list[k - 1].Item1;
                    if (wordDelta <= 0 || wordDelta > 4) continue;
                    int dt = list[k].Item2.StartMs - list[k - 1].Item2.StartMs;
                    int rate = dt / wordDelta;
                    if (rate >= 160 && rate <= 1200)
                        perWordRates.Add(rate);
                }
            }
            if (perWordRates.Count < 5) return 360;
            perWordRates.Sort();
            int med = perWordRates[perWordRates.Count / 2];
            return Math.Max(280, Math.Min(720, med));
        }

        /// <summary>
        /// Estimates the true start of a matched lyric line while compensating for whisper.cpp's
        /// tendency to stretch preceding silence/instrumental intros across the opening words of a segment.
        /// </summary>
        private static int EstimateLineStartFromMatches(
            List<Tuple<int, TimedWord, int>> matches,
            int totalWordsInLine,
            int minMs,
            int avgWordMs)
        {
            // Partition matched words into tight (normal vocal duration) vs pause-stretched words
            var tightImplied = new List<int>();
            var allImplied = new List<int>(matches.Count);

            for (int k = 0; k < matches.Count; k++)
            {
                var mItem = matches[k];
                int wordIdx = mItem.Item1;
                TimedWord w = mItem.Item2;
                int dur = w.EndMs - w.StartMs;
                int maxTightDur = Math.Min(950, 260 + w.Word.Length * 85);

                // Ignore stray 1-2 letter function words (e.g. "I", "a") that sit >1.5s before the next matched word
                bool isStrayShortOpener = k == 0 && matches.Count >= 3 && mItem.Item3 <= 2 &&
                    (matches[1].Item2.StartMs - w.EndMs) > 1500;
                if (isStrayShortOpener) continue;

                // A word that starts immediately after the previous matched word has no leading silence
                // (any long duration is a held vocal note, not pause-stretching).
                bool immediatelyFollowsPrev = k > 0 && (w.StartMs - matches[k - 1].Item2.EndMs) < 400;
                int effStart = immediatelyFollowsPrev ? w.StartMs : GetEffectiveWordStartMs(w);
                int implied = Math.Max(minMs, effStart - wordIdx * avgWordMs);
                allImplied.Add(implied);

                if (dur <= maxTightDur)
                {
                    tightImplied.Add(Math.Max(minMs, w.StartMs - wordIdx * avgWordMs));
                }
            }

            // Check if the entire matched line was stretched across an instrumental intro/pause
            // (e.g., 11 words spread evenly over 17 seconds -> average word duration > 900ms).
            int firstRawStart = matches[0].Item2.StartMs;
            int lastRawEnd = matches[matches.Count - 1].Item2.EndMs;
            int lastWordIdx = matches[matches.Count - 1].Item1;
            int coveredWords = Math.Max(1, lastWordIdx - matches[0].Item1 + 1);
            int spanMs = lastRawEnd - firstRawStart;

            if (tightImplied.Count >= 2)
            {
                // Prefer tight (non-stretched) words — take median so a single mis-timed word cannot pull the line
                tightImplied.Sort();
                int tightMedian = tightImplied[tightImplied.Count / 2];

                // If word 0 itself is a substantive (>=3-letter) tight match consistent with the rest of the line, trust its exact StartMs
                var firstMatch = matches[0];
                int firstDur = firstMatch.Item2.EndMs - firstMatch.Item2.StartMs;
                int firstMaxTight = Math.Min(950, 260 + firstMatch.Item2.Word.Length * 85);
                bool substantiveWord0 = firstMatch.Item3 >= 3 || (matches.Count >= 2 && matches[1].Item1 == 1 && (matches[1].Item2.StartMs - firstMatch.Item2.EndMs) < 400);
                if (firstMatch.Item1 == 0 && substantiveWord0 && firstDur <= firstMaxTight && Math.Abs(firstRawStart - tightMedian) <= 1200)
                {
                    return Math.Max(minMs, firstRawStart);
                }

                return tightMedian;
            }

            if (coveredWords >= 3 && spanMs > coveredWords * 950)
            {
                // Entire line was stretched across a long intro/pause: anchor backward from the line's EndMs
                int expectedMs = Math.Max(1200, (lastWordIdx + 1) * avgWordMs);
                return Math.Max(minMs, lastRawEnd - expectedMs);
            }

            if (tightImplied.Count == 1)
            {
                return tightImplied[0];
            }

            allImplied.Sort();
            return allImplied[allImplied.Count / 2];
        }

        /// <summary>
        /// Trims leading silence/instrumental pause that whisper.cpp often packs onto the start of
        /// the first word after a gap, anchoring unrealistically long words backward from EndMs.
        /// </summary>
        private static int GetEffectiveWordStartMs(TimedWord w)
        {
            int dur = w.EndMs - w.StartMs;
            int maxExpectedWordMs = Math.Min(1200, 300 + w.Word.Length * 85);
            if (dur > maxExpectedWordMs)
            {
                return Math.Max(w.StartMs, w.EndMs - maxExpectedWordMs);
            }
            return w.StartMs;
        }

        private static string NormalizeWord(string word)
        {
            if (string.IsNullOrWhiteSpace(word)) return string.Empty;
            var sb = new StringBuilder(word.Length);
            foreach (char c in word)
            {
                if (char.IsLetterOrDigit(c)) sb.Append(char.ToLowerInvariant(c));
            }
            return sb.ToString();
        }

        private static float WordSimilarity(string a, string b)
        {
            if (a == b) return 1.0f;
            int maxLen = Math.Max(a.Length, b.Length);
            if (maxLen == 0) return 1.0f;
            if (Math.Abs(a.Length - b.Length) > maxLen / 2 + 1) return 0.0f;

            int dist = Levenshtein(a, b);
            return Math.Max(0.0f, 1.0f - (float)dist / maxLen);
        }

        private static int Levenshtein(string a, string b)
        {
            int la = a.Length, lb = b.Length;
            var prev = new int[lb + 1];
            var curr = new int[lb + 1];
            for (int j = 0; j <= lb; j++) prev[j] = j;

            for (int i = 1; i <= la; i++)
            {
                curr[0] = i;
                for (int j = 1; j <= lb; j++)
                {
                    int cost = a[i - 1] == b[j - 1] ? 0 : 1;
                    curr[j] = Math.Min(Math.Min(curr[j - 1] + 1, prev[j] + 1), prev[j - 1] + cost);
                }
                var tmp = prev; prev = curr; curr = tmp;
            }
            return prev[lb];
        }
    }
}
