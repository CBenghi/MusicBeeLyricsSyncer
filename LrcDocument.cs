using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace MusicBeePlugin
{
    public sealed class LrcLine
    {
        public int? TimestampMs { get; set; }
        public string Text { get; set; }
        public bool IsAutoTimed { get; set; }
        public float AutoConfidence { get; set; }
        public string AutoNote { get; set; }
        public HashSet<int> AutoMatchedWordIndices { get; set; }

        public LrcLine(
            int? timestampMs,
            string text,
            bool isAutoTimed = false,
            float autoConfidence = 0f,
            string autoNote = null,
            HashSet<int> autoMatchedWordIndices = null)
        {
            TimestampMs = timestampMs;
            Text = text ?? string.Empty;
            IsAutoTimed = isAutoTimed;
            AutoConfidence = autoConfidence;
            AutoNote = autoNote;
            AutoMatchedWordIndices = autoMatchedWordIndices != null ? new HashSet<int>(autoMatchedWordIndices) : null;
        }

        public LrcLine Clone()
        {
            return new LrcLine(TimestampMs, Text, IsAutoTimed, AutoConfidence, AutoNote, AutoMatchedWordIndices);
        }

        public void ConfirmTiming()
        {
            IsAutoTimed = false;
            AutoConfidence = 0f;
            AutoNote = null;
            AutoMatchedWordIndices = null;
        }

        public string FormattedTimestamp => TimestampMs.HasValue
            ? LrcDocument.FormatTimestamp(TimestampMs.Value)
            : string.Empty;
    }

    public sealed class LrcDocument
    {
        private static readonly Regex TimestampRegex = new Regex(
            @"\[(\d{1,3}):(\d{2})(?:[.:](\d{1,3}))?\]",
            RegexOptions.Compiled);

        private static readonly Regex HeaderTagRegex = new Regex(
            @"^\[(ti|ar|al|au|lr|length|by|offset|re|ve):(.*)\]$",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        public List<string> Headers { get; } = new List<string>();
        public List<LrcLine> Lines { get; } = new List<LrcLine>();

        public bool HasTimedLyrics => Lines.Any(l => l.TimestampMs.HasValue);

        public static LrcDocument Parse(string rawText)
        {
            var doc = new LrcDocument();
            if (string.IsNullOrEmpty(rawText))
            {
                return doc;
            }

            var rawLines = rawText.Replace("\r\n", "\n").Replace("\r", "\n").Split('\n');
            var timedEntries = new List<Tuple<int, int, string>>();
            var hasAnyTimestamp = false;
            var hasMultiTimestamp = false;

            for (int i = 0; i < rawLines.Length; i++)
            {
                var raw = rawLines[i];
                var trimmed = raw.Trim();

                if (HeaderTagRegex.IsMatch(trimmed) && !TimestampRegex.IsMatch(trimmed))
                {
                    doc.Headers.Add(trimmed);
                    continue;
                }

                var matches = TimestampRegex.Matches(raw);
                if (matches.Count == 0)
                {
                    doc.Lines.Add(new LrcLine(null, raw));
                }
                else
                {
                    hasAnyTimestamp = true;
                    var lyricText = TimestampRegex.Replace(raw, string.Empty).TrimStart();
                    if (matches.Count == 1)
                    {
                        var ms = ParseMatchToMs(matches[0]);
                        doc.Lines.Add(new LrcLine(ms, lyricText));
                    }
                    else
                    {
                        hasMultiTimestamp = true;
                        foreach (Match m in matches)
                        {
                            var ms = ParseMatchToMs(m);
                            timedEntries.Add(Tuple.Create(ms, i, lyricText));
                        }
                    }
                }
            }

            // If multi-timestamp lines existed (e.g. [00:12.00][01:05.00]Chorus), expand & merge in time order.
            if (hasMultiTimestamp && hasAnyTimestamp)
            {
                foreach (var entry in timedEntries)
                {
                    doc.Lines.Add(new LrcLine(entry.Item1, entry.Item3));
                }
                doc.SortTimedLinesPreservingUntimed();
            }

            return doc;
        }

        public static int? TryParseTimestamp(string input)
        {
            if (string.IsNullOrWhiteSpace(input))
            {
                return null;
            }

            var trimmed = input.Trim();
            if (!trimmed.StartsWith("["))
            {
                trimmed = "[" + trimmed + "]";
            }

            var m = TimestampRegex.Match(trimmed);
            if (!m.Success || m.Length != trimmed.Length)
            {
                return null;
            }

            return ParseMatchToMs(m);
        }

        private static int ParseMatchToMs(Match m)
        {
            int minutes = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
            int seconds = int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
            int ms = 0;
            if (m.Groups[3].Success)
            {
                string frac = m.Groups[3].Value;
                if (frac.Length == 1)
                    ms = int.Parse(frac, CultureInfo.InvariantCulture) * 100;
                else if (frac.Length == 2)
                    ms = int.Parse(frac, CultureInfo.InvariantCulture) * 10;
                else
                    ms = int.Parse(frac.Substring(0, 3), CultureInfo.InvariantCulture);
            }
            return (minutes * 60 + seconds) * 1000 + ms;
        }

        public static string FormatTimestamp(int ms)
        {
            if (ms < 0) ms = 0;
            int totalCentiseconds = (int)Math.Round(ms / 10.0, MidpointRounding.AwayFromZero);
            int minutes = totalCentiseconds / 6000;
            int seconds = (totalCentiseconds % 6000) / 100;
            int centiseconds = totalCentiseconds % 100;
            return string.Format(CultureInfo.InvariantCulture, "[{0:00}:{1:00}.{2:00}]", minutes, seconds, centiseconds);
        }

        public static string FormatClock(int ms)
        {
            if (ms < 0) ms = 0;
            int totalCentiseconds = ms / 10;
            int minutes = totalCentiseconds / 6000;
            int seconds = (totalCentiseconds % 6000) / 100;
            int centiseconds = totalCentiseconds % 100;
            return string.Format(CultureInfo.InvariantCulture, "{0:00}:{1:00}.{2:00}", minutes, seconds, centiseconds);
        }

        public string Serialize()
        {
            var sb = new StringBuilder();
            foreach (var h in Headers)
            {
                sb.AppendLine(h);
            }
            for (int i = 0; i < Lines.Count; i++)
            {
                var line = Lines[i];
                if (line.TimestampMs.HasValue)
                {
                    sb.Append(FormatTimestamp(line.TimestampMs.Value));
                }
                sb.Append(line.Text);
                if (i < Lines.Count - 1)
                {
                    sb.AppendLine();
                }
            }
            return sb.ToString();
        }

        public LrcDocument Clone()
        {
            var copy = new LrcDocument();
            copy.Headers.AddRange(Headers);
            foreach (var line in Lines)
            {
                copy.Lines.Add(line.Clone());
            }
            return copy;
        }

        public void StampLine(int index, int currentMs, int reactionOffsetMs)
        {
            if (index < 0 || index >= Lines.Count) return;
            Lines[index].TimestampMs = Math.Max(0, currentMs + reactionOffsetMs);
            Lines[index].ConfirmTiming();
        }

        public void ClearTimestamp(int index)
        {
            if (index < 0 || index >= Lines.Count) return;
            Lines[index].TimestampMs = null;
            Lines[index].ConfirmTiming();
        }

        public int ShiftTimestamps(int startIndex, int endIndex, int deltaMs)
        {
            if (Lines.Count == 0) return 0;
            startIndex = Math.Max(0, startIndex);
            endIndex = Math.Min(Lines.Count - 1, endIndex);
            int changed = 0;

            for (int i = startIndex; i <= endIndex; i++)
            {
                if (Lines[i].TimestampMs.HasValue)
                {
                    Lines[i].TimestampMs = Math.Max(0, Lines[i].TimestampMs.Value + deltaMs);
                    Lines[i].ConfirmTiming();
                    changed++;
                }
            }
            return changed;
        }

        /// <summary>
        /// Distributes timestamps for intermediate lines strictly between startIndex and endIndex.
        /// Requires startIndex and endIndex to both have timestamps (with endIndex >= startIndex + 2).
        /// </summary>
        public int DistributeIntermediate(int startIndex, int endIndex, bool proportionalByLength)
        {
            if (startIndex < 0 || endIndex >= Lines.Count || endIndex - startIndex < 2)
            {
                return 0;
            }

            if (!Lines[startIndex].TimestampMs.HasValue || !Lines[endIndex].TimestampMs.HasValue)
            {
                return 0;
            }

            int startMs = Lines[startIndex].TimestampMs.Value;
            int endMs = Lines[endIndex].TimestampMs.Value;
            int spanMs = endMs - startMs;
            int segments = endIndex - startIndex;

            int distributed = 0;
            if (!proportionalByLength)
            {
                for (int i = startIndex + 1; i < endIndex; i++)
                {
                    if (string.IsNullOrWhiteSpace(Lines[i].Text)) continue;
                    double fraction = (double)(i - startIndex) / segments;
                    Lines[i].TimestampMs = Math.Max(0, startMs + (int)Math.Round(spanMs * fraction));
                    Lines[i].ConfirmTiming();
                    distributed++;
                }
                return distributed;
            }

            // Proportional by the length of the preceding line (how long it takes to sing line k before line k+1 starts).
            var weights = new double[segments];
            double totalWeight = 0;
            for (int s = 0; s < segments; s++)
            {
                int lineIdx = startIndex + s;
                double w = ComputeLineWeight(Lines[lineIdx].Text);
                weights[s] = w;
                totalWeight += w;
            }

            double cumulative = 0;
            for (int s = 0; s < segments - 1; s++)
            {
                cumulative += weights[s];
                int targetIdx = startIndex + s + 1;
                if (string.IsNullOrWhiteSpace(Lines[targetIdx].Text)) continue;
                double fraction = totalWeight > 0 ? cumulative / totalWeight : (double)(s + 1) / segments;
                Lines[targetIdx].TimestampMs = Math.Max(0, startMs + (int)Math.Round(spanMs * fraction));
                Lines[targetIdx].ConfirmTiming();
                distributed++;
            }

            return distributed;
        }

        /// <summary>
        /// Finds all gaps of untimed lines bounded by two timed anchor lines and interpolates them.
        /// </summary>
        public int DistributeAllGaps(bool proportionalByLength)
        {
            int totalDistributed = 0;
            int prevAnchor = -1;

            for (int i = 0; i < Lines.Count; i++)
            {
                if (Lines[i].TimestampMs.HasValue)
                {
                    if (prevAnchor >= 0 && i - prevAnchor >= 2)
                    {
                        bool allIntermediateUntimed = true;
                        for (int j = prevAnchor + 1; j < i; j++)
                        {
                            if (Lines[j].TimestampMs.HasValue)
                            {
                                allIntermediateUntimed = false;
                                break;
                            }
                        }
                        if (allIntermediateUntimed)
                        {
                            totalDistributed += DistributeIntermediate(prevAnchor, i, proportionalByLength);
                        }
                    }
                    prevAnchor = i;
                }
            }
            return totalDistributed;
        }

        /// <summary>
        /// Rescales all timed lines in [startIndex, endIndex] linearly from their current span to [newStartMs, newEndMs].
        /// </summary>
        public int ScaleRange(int startIndex, int endIndex, int newStartMs, int newEndMs)
        {
            if (startIndex < 0 || endIndex >= Lines.Count || endIndex <= startIndex) return 0;
            if (!Lines[startIndex].TimestampMs.HasValue || !Lines[endIndex].TimestampMs.HasValue) return 0;

            int oldStart = Lines[startIndex].TimestampMs.Value;
            int oldEnd = Lines[endIndex].TimestampMs.Value;
            int oldSpan = oldEnd - oldStart;
            if (oldSpan <= 0) return 0;

            int changed = 0;
            for (int i = startIndex; i <= endIndex; i++)
            {
                if (Lines[i].TimestampMs.HasValue)
                {
                    double t = (double)(Lines[i].TimestampMs.Value - oldStart) / oldSpan;
                    Lines[i].TimestampMs = Math.Max(0, newStartMs + (int)Math.Round((newEndMs - newStartMs) * t));
                    changed++;
                }
            }
            return changed;
        }

        public int FindActiveLineIndex(int currentMs)
        {
            int active = -1;
            int bestTs = -1;
            for (int i = 0; i < Lines.Count; i++)
            {
                var ts = Lines[i].TimestampMs;
                if (ts.HasValue && ts.Value <= currentMs && ts.Value >= bestTs)
                {
                    bestTs = ts.Value;
                    active = i;
                }
            }
            return active;
        }

        public int FindFirstTimedLineIndex()
        {
            for (int i = 0; i < Lines.Count; i++)
            {
                if (Lines[i].TimestampMs.HasValue)
                    return i;
            }
            return -1;
        }

        /// <summary>
        /// Returns normalized [0.0, 1.0) playback progress during the intro before the first timed line,
        /// or null if there are no timed lines or playback has already reached the first timed line.
        /// </summary>
        public double? GetIntroProgress(int currentMs)
        {
            int firstIdx = FindFirstTimedLineIndex();
            if (firstIdx < 0) return null;

            int firstTs = Lines[firstIdx].TimestampMs.Value;
            if (firstTs <= 0 || currentMs >= firstTs) return null;
            if (currentMs <= 0) return 0.0;
            return (double)currentMs / firstTs;
        }

        /// <summary>
        /// Finds the timestamp of the next timed line after lineIndex, useful for line progress and looping.
        /// </summary>
        public int? FindNextTimedMs(int lineIndex)
        {
            for (int i = lineIndex + 1; i < Lines.Count; i++)
            {
                if (Lines[i].TimestampMs.HasValue)
                {
                    return Lines[i].TimestampMs.Value;
                }
            }
            return null;
        }

        /// <summary>
        /// Estimates a reasonable seek position (in ms) for an untimed line based on the
        /// boundary conditions of the untimed region it belongs to (prev/next timed lines and track duration).
        /// </summary>
        public int EstimateUntimedLineMs(int lineIndex, int trackDurationMs)
        {
            if (lineIndex < 0 || lineIndex >= Lines.Count) return 0;
            if (Lines[lineIndex].TimestampMs.HasValue) return Lines[lineIndex].TimestampMs.Value;

            int prevIdx = -1;
            for (int i = lineIndex - 1; i >= 0; i--)
            {
                if (Lines[i].TimestampMs.HasValue) { prevIdx = i; break; }
            }

            int nextIdx = -1;
            for (int i = lineIndex + 1; i < Lines.Count; i++)
            {
                if (Lines[i].TimestampMs.HasValue) { nextIdx = i; break; }
            }

            if (prevIdx >= 0 && nextIdx >= 0)
            {
                int prevMs = Lines[prevIdx].TimestampMs.Value;
                int nextMs = Lines[nextIdx].TimestampMs.Value;
                double frac = CumulativeWeightFraction(prevIdx, nextIdx, lineIndex);
                return Math.Max(0, prevMs + (int)Math.Round((nextMs - prevMs) * frac));
            }

            if (prevIdx >= 0)
            {
                int prevMs = Lines[prevIdx].TimestampMs.Value;
                int remainingLines = Lines.Count - prevIdx;
                int defaultEnd = prevMs + remainingLines * 3200;
                int endMs = trackDurationMs > prevMs ? Math.Min(trackDurationMs, defaultEnd) : defaultEnd;
                double frac = CumulativeWeightFraction(prevIdx, Lines.Count, lineIndex);
                return Math.Max(0, prevMs + (int)Math.Round((endMs - prevMs) * frac));
            }

            if (nextIdx >= 0)
            {
                int nextMs = Lines[nextIdx].TimestampMs.Value;
                int startMs = Math.Max(0, nextMs - nextIdx * 3200);
                double frac = CumulativeWeightFraction(0, nextIdx, lineIndex);
                return Math.Max(0, startMs + (int)Math.Round((nextMs - startMs) * frac));
            }

            if (trackDurationMs > 2000 && Lines.Count > 1)
            {
                double frac = CumulativeWeightFraction(0, Lines.Count, lineIndex);
                return Math.Max(0, Math.Min(trackDurationMs - 500, (int)Math.Round(trackDurationMs * frac)));
            }

            return 0;
        }

        private double CumulativeWeightFraction(int fromInclusive, int toExclusive, int targetIndex)
        {
            if (targetIndex <= fromInclusive) return 0.0;
            if (targetIndex >= toExclusive) return 1.0;

            double total = 0.0;
            double beforeTarget = 0.0;
            for (int i = fromInclusive; i < toExclusive && i < Lines.Count; i++)
            {
                double w = 22.0 + ComputeLineWeight(Lines[i].Text);
                if (i < targetIndex) beforeTarget += w;
                total += w;
            }
            return total > 0.0 ? beforeTarget / total : (double)(targetIndex - fromInclusive) / Math.Max(1, toExclusive - fromInclusive);
        }

        /// <summary>
        /// Returns the duration in milliseconds from this timed line until the next timed line
        /// (or until trackDurationMs for the last timed line), or null if unavailable.
        /// </summary>
        public int? GetLineDurationMs(int lineIndex, int trackDurationMs)
        {
            if (lineIndex < 0 || lineIndex >= Lines.Count) return null;
            var startTs = Lines[lineIndex].TimestampMs;
            if (!startTs.HasValue) return null;

            int? nextTs = FindNextTimedMs(lineIndex);
            if (nextTs.HasValue)
            {
                return Math.Max(0, nextTs.Value - startTs.Value);
            }

            if (trackDurationMs > startTs.Value)
            {
                return trackDurationMs - startTs.Value;
            }

            return null;
        }

        /// <summary>
        /// Returns the (startMs, endMs) time span for a timed line, or null if the line is untimed.
        /// </summary>
        public Tuple<int, int> GetLineTimeSpan(int lineIndex, int trackDurationMs)
        {
            if (lineIndex < 0 || lineIndex >= Lines.Count) return null;
            var startTs = Lines[lineIndex].TimestampMs;
            if (!startTs.HasValue) return null;

            int startMs = startTs.Value;
            int? nextTs = FindNextTimedMs(lineIndex);
            int endMs = nextTs ?? (trackDurationMs > startMs ? trackDurationMs : startMs + 4000);
            if (endMs <= startMs) endMs = startMs + 500;
            return Tuple.Create(startMs, endMs);
        }

        /// <summary>
        /// Computes normalized [0.0, 1.0] playback progress within a timed line.
        /// Returns null if the line is untimed.
        /// </summary>
        public double? GetLineProgress(int lineIndex, int currentMs, int trackDurationMs)
        {
            var span = GetLineTimeSpan(lineIndex, trackDurationMs);
            if (span == null) return null;
            int startMs = span.Item1;
            int endMs = span.Item2;
            if (currentMs <= startMs) return 0.0;
            if (currentMs >= endMs) return 1.0;
            return (double)(currentMs - startMs) / (endMs - startMs);
        }

        /// <summary>
        /// Computes the (startMs, endMs) loop range covering all selected lines.
        /// Starts at the first timed line in the selection and ends at the next timed line after the selection
        /// (or trackDurationMs if no later timed line exists).
        /// </summary>
        public Tuple<int, int> GetSelectionLoopRange(IList<int> selectedIndices, int trackDurationMs)
        {
            if (selectedIndices == null || selectedIndices.Count == 0 || Lines.Count == 0)
                return null;

            int minIdx = int.MaxValue;
            int maxIdx = int.MinValue;
            foreach (int idx in selectedIndices)
            {
                if (idx >= 0 && idx < Lines.Count)
                {
                    if (idx < minIdx) minIdx = idx;
                    if (idx > maxIdx) maxIdx = idx;
                }
            }

            if (minIdx > maxIdx) return null;

            int? startMs = null;
            for (int i = minIdx; i <= maxIdx; i++)
            {
                if (Lines[i].TimestampMs.HasValue)
                {
                    startMs = Lines[i].TimestampMs.Value;
                    break;
                }
            }

            if (!startMs.HasValue) return null;

            int? nextAfterSelection = FindNextTimedMs(maxIdx);
            int endMs = nextAfterSelection ?? (trackDurationMs > startMs.Value ? trackDurationMs : startMs.Value + 4000);
            if (endMs <= startMs.Value) endMs = startMs.Value + 500;
            return Tuple.Create(startMs.Value, endMs);
        }

        public void SortTimedLinesPreservingUntimed()
        {
            var timed = Lines.Where(l => l.TimestampMs.HasValue)
                             .OrderBy(l => l.TimestampMs.Value)
                             .ToList();
            var untimed = Lines.Where(l => !l.TimestampMs.HasValue).ToList();
            Lines.Clear();
            Lines.AddRange(timed);
            Lines.AddRange(untimed);
        }

        private static double ComputeLineWeight(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                // Empty/instrumental line gets a small default weight so it still occupies a brief pause.
                return 6.0;
            }

            int nonWhitespace = 0;
            foreach (char c in text)
            {
                if (!char.IsWhiteSpace(c)) nonWhitespace++;
            }
            return Math.Max(4.0, nonWhitespace);
        }
    }

    public sealed class LrcHistory
    {
        private readonly Stack<LrcDocument> _undo = new Stack<LrcDocument>();
        private readonly Stack<LrcDocument> _redo = new Stack<LrcDocument>();
        private const int MaxDepth = 100;

        public bool CanUndo => _undo.Count > 0;
        public bool CanRedo => _redo.Count > 0;

        public void Clear()
        {
            _undo.Clear();
            _redo.Clear();
        }

        public void PushSnapshot(LrcDocument current)
        {
            if (_undo.Count >= MaxDepth)
            {
                var items = _undo.ToArray();
                _undo.Clear();
                for (int i = items.Length - 2; i >= 0; i--)
                {
                    _undo.Push(items[i]);
                }
            }
            _undo.Push(current.Clone());
            _redo.Clear();
        }

        public LrcDocument Undo(LrcDocument current)
        {
            if (_undo.Count == 0) return current;
            _redo.Push(current.Clone());
            return _undo.Pop();
        }

        public LrcDocument Redo(LrcDocument current)
        {
            if (_redo.Count == 0) return current;
            _undo.Push(current.Clone());
            return _redo.Pop();
        }
    }
}
