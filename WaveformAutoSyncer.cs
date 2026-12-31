using System;
using System.Collections.Generic;

namespace MusicBeePlugin
{
    public sealed class AutoSyncResult
    {
        public int LinesSynced { get; }
        public int AnchorsPreserved { get; }
        public int VocalStartMs { get; }
        public int VocalEndMs { get; }

        public AutoSyncResult(int linesSynced, int anchorsPreserved, int vocalStartMs, int vocalEndMs)
        {
            LinesSynced = linesSynced;
            AnchorsPreserved = anchorsPreserved;
            VocalStartMs = vocalStartMs;
            VocalEndMs = vocalEndMs;
        }
    }

    /// <summary>
    /// Rough first-pass lyric auto-syncer driven by a center-dominant vocal-band (300-3400 Hz)
    /// amplitude envelope and optional beat timestamps. Uses saturated vocal-presence probability
    /// (so quiet verses and loud choruses are weighted equally, while instrumental breaks are skipped),
    /// phrase-overhead text weighting, and vocal-onset / beat snapping.
    /// </summary>
    public static class WaveformAutoSyncer
    {
        public static AutoSyncResult AutoSync(
            LrcDocument doc,
            float[] vocalEnvelope,
            int durationMs,
            BeatTrackResult beats = null)
        {
            if (doc == null || doc.Lines.Count == 0 || vocalEnvelope == null || vocalEnvelope.Length < 32 || durationMs <= 2000)
                return new AutoSyncResult(0, 0, 0, durationMs);

            int n = vocalEnvelope.Length;
            double binMs = (double)durationMs / n;

            // 1. Normalize vocal envelope
            var norm = new double[n];
            double maxVal = 0.0;
            for (int i = 0; i < n; i++)
            {
                double v = Math.Abs(vocalEnvelope[i]);
                if (double.IsNaN(v) || double.IsInfinity(v)) v = 0.0;
                norm[i] = v;
                if (v > maxVal) maxVal = v;
            }
            if (maxVal <= 1e-6)
                return new AutoSyncResult(0, 0, 0, durationMs);

            for (int i = 0; i < n; i++)
                norm[i] /= maxVal;

            // Short-term smooth (~240ms) for vocal presence & onsets
            int smoothHalf = Math.Max(1, (int)Math.Round(120.0 / binMs));
            var smooth = MovingAverage(norm, smoothHalf);

            // Medium-term smooth (~2.0s) for intro/outro & instrumental-break detection
            int medHalf = Math.Max(2, (int)Math.Round(1000.0 / binMs));
            var medSmooth = MovingAverage(norm, medHalf);

            // Compute percentile thresholds
            var sorted = (double[])smooth.Clone();
            Array.Sort(sorted);
            double p15 = sorted[(int)(n * 0.15)];
            double p25 = sorted[(int)(n * 0.25)];
            double p50 = sorted[(int)(n * 0.50)];
            double p80 = sorted[(int)(n * 0.80)];

            // Saturated vocal-presence probability in [0.20, 1.0]:
            // Quiet verses and loud choruses both saturate near 1.0 so loudness changes do NOT distort timing;
            // only genuine instrumental / quiet gaps drop low.
            double floor = p15;
            double knee = Math.Max(floor + 0.04, p25 + (p50 - p25) * 0.5);
            double span = Math.Max(0.03, knee - floor);

            var activity = new double[n];
            var onset = new double[n];
            for (int i = 0; i < n; i++)
            {
                double x = (smooth[i] - floor) / span;
                double prob = x <= 0.0 ? 0.0 : (x >= 1.0 ? 1.0 : x);
                // Smoothstep saturation + gentle baseline so we never stall completely in quiet passages
                prob = prob * prob * (3.0 - 2.0 * prob);
                activity[i] = 0.20 + 0.80 * prob;

                if (i > 0)
                {
                    double diff = smooth[i] - smooth[i - 1];
                    onset[i] = diff > 0 ? diff : 0.0;
                }
            }

            // Detect vocal start & end using sustained center-vocal energy
            double entryThresh = Math.Max(0.12, p25 + (p80 - p25) * 0.36);
            int sustainBins = Math.Max(2, (int)Math.Round(550.0 / binMs));
            int vocalStartBin = FindSustainedStart(smooth, entryThresh, sustainBins);
            int vocalEndBin = FindSustainedEnd(medSmooth, entryThresh, sustainBins);

            if (vocalEndBin <= vocalStartBin + sustainBins)
            {
                vocalStartBin = 0;
                vocalEndBin = n - 1;
            }

            int vocalStartMs = (int)Math.Round(vocalStartBin * binMs);
            int vocalEndMs = (int)Math.Round(vocalEndBin * binMs);

            // Collect manually confirmed anchors; clear any previous auto-timed estimates so they recalculate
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
                    doc.Lines[i].IsAutoTimed = false;
                }
            }

            int linesSynced = 0;

            if (anchors.Count == 0)
            {
                linesSynced = SyncSpan(doc, 0, doc.Lines.Count - 1, vocalStartMs, vocalEndMs, includeStart: true, activity, onset, binMs, beats);
            }
            else
            {
                int firstAnchor = anchors[0];
                if (firstAnchor > 0)
                {
                    int firstAnchorMs = doc.Lines[firstAnchor].TimestampMs.Value;
                    int leadStart = Math.Min(vocalStartMs, Math.Max(0, firstAnchorMs - firstAnchor * 2800));
                    if (firstAnchorMs > leadStart + 300)
                    {
                        linesSynced += SyncSpan(doc, 0, firstAnchor - 1, leadStart, firstAnchorMs, includeStart: true, activity, onset, binMs, beats);
                    }
                }

                for (int a = 0; a < anchors.Count - 1; a++)
                {
                    int startIdx = anchors[a];
                    int endIdx = anchors[a + 1];
                    if (endIdx - startIdx >= 2)
                    {
                        int startMs = doc.Lines[startIdx].TimestampMs.Value;
                        int endMs = doc.Lines[endIdx].TimestampMs.Value;
                        linesSynced += SyncSpan(doc, startIdx, endIdx - 1, startMs, endMs, includeStart: false, activity, onset, binMs, beats);
                    }
                }

                int lastAnchor = anchors[anchors.Count - 1];
                if (lastAnchor < doc.Lines.Count - 1)
                {
                    int lastAnchorMs = doc.Lines[lastAnchor].TimestampMs.Value;
                    int trailEnd = Math.Max(vocalEndMs, Math.Min(durationMs - 500, lastAnchorMs + (doc.Lines.Count - lastAnchor) * 2800));
                    if (trailEnd > lastAnchorMs + 300)
                    {
                        linesSynced += SyncSpan(doc, lastAnchor, doc.Lines.Count - 1, lastAnchorMs, trailEnd, includeStart: false, activity, onset, binMs, beats);
                    }
                }
            }

            return new AutoSyncResult(linesSynced, anchors.Count, vocalStartMs, vocalEndMs);
        }

        private static double[] MovingAverage(double[] src, int halfWindow)
        {
            int n = src.Length;
            var prefix = new double[n + 1];
            for (int i = 0; i < n; i++) prefix[i + 1] = prefix[i] + src[i];

            var dst = new double[n];
            for (int i = 0; i < n; i++)
            {
                int a = Math.Max(0, i - halfWindow);
                int b = Math.Min(n - 1, i + halfWindow);
                dst[i] = (prefix[b + 1] - prefix[a]) / (b - a + 1);
            }
            return dst;
        }

        private static int SyncSpan(
            LrcDocument doc,
            int fromIdx,
            int toIdx,
            int startMs,
            int endMs,
            bool includeStart,
            double[] activity,
            double[] onset,
            double binMs,
            BeatTrackResult beats)
        {
            if (toIdx < fromIdx || endMs <= startMs) return 0;

            int n = activity.Length;
            int binStart = Math.Max(0, Math.Min(n - 1, (int)Math.Round(startMs / binMs)));
            int binEnd = Math.Max(binStart + 1, Math.Min(n - 1, (int)Math.Round(endMs / binMs)));

            int len = binEnd - binStart + 1;
            var cum = new double[len];
            double totalAct = 0.0;
            for (int i = 0; i < len; i++)
            {
                totalAct += activity[binStart + i];
                cum[i] = totalAct;
            }

            int count = toIdx - fromIdx + 1;
            var weights = new double[count];
            double totalWeight = 0.0;
            for (int i = 0; i < count; i++)
            {
                weights[i] = ComputeTextWeight(doc.Lines[fromIdx + i].Text);
                totalWeight += weights[i];
            }

            int synced = 0;
            double cumWeight = 0.0;
            int prevAssignedMs = startMs;

            for (int i = 0; i < count; i++)
            {
                int lineIdx = fromIdx + i;
                bool shouldStamp = (i > 0 || includeStart) && !doc.Lines[lineIdx].TimestampMs.HasValue;

                if (shouldStamp)
                {
                    double targetFrac = totalWeight > 0 ? cumWeight / totalWeight : (double)i / count;
                    int rawMs = MapFractionToTime(targetFrac, cum, totalAct, binStart, binMs, startMs, endMs);

                    int snappedMs = SnapToOnsetOrBeat(rawMs, onset, binMs, beats, startMs, endMs);

                    if (i > 0 && snappedMs < prevAssignedMs + 200)
                        snappedMs = Math.Min(endMs - 50, prevAssignedMs + 200);
                    snappedMs = Math.Max(startMs, Math.Min(endMs - 20, snappedMs));

                    doc.Lines[lineIdx].TimestampMs = snappedMs;
                    doc.Lines[lineIdx].IsAutoTimed = true;
                    prevAssignedMs = snappedMs;
                    synced++;
                }
                else if (doc.Lines[lineIdx].TimestampMs.HasValue)
                {
                    prevAssignedMs = doc.Lines[lineIdx].TimestampMs.Value;
                }

                cumWeight += weights[i];
            }

            return synced;
        }

        private static int MapFractionToTime(
            double frac,
            double[] cum,
            double totalAct,
            int binStart,
            double binMs,
            int startMs,
            int endMs)
        {
            if (frac <= 0.0 || totalAct <= 1e-9) return startMs;
            if (frac >= 1.0) return endMs;

            double target = frac * totalAct;
            int lo = 0, hi = cum.Length - 1;
            while (lo < hi)
            {
                int mid = (lo + hi) / 2;
                if (cum[mid] < target) lo = mid + 1;
                else hi = mid;
            }

            int ms = (int)Math.Round((binStart + lo) * binMs);
            return Math.Max(startMs, Math.Min(endMs, ms));
        }

        private static int SnapToOnsetOrBeat(
            int rawMs,
            double[] onset,
            double binMs,
            BeatTrackResult beats,
            int minMs,
            int maxMs)
        {
            int n = onset.Length;
            int centerBin = Math.Max(0, Math.Min(n - 1, (int)Math.Round(rawMs / binMs)));
            int radiusBins = Math.Max(1, (int)Math.Round(260.0 / binMs));
            int lo = Math.Max(0, centerBin - radiusBins);
            int hi = Math.Min(n - 1, centerBin + radiusBins);

            int bestBin = centerBin;
            double bestOnset = 0.0;
            for (int i = lo; i <= hi; i++)
            {
                double distPenalty = 1.0 - 0.40 * (Math.Abs(i - centerBin) / (double)(radiusBins + 1));
                double score = onset[i] * distPenalty;
                if (score > bestOnset)
                {
                    bestOnset = score;
                    bestBin = i;
                }
            }

            int candidateMs = bestOnset > 0.03 ? (int)Math.Round(bestBin * binMs) : rawMs;

            if (beats != null && beats.HasBeats)
            {
                beats.GetBeatRangeIndices(candidateMs - 140, candidateMs + 141, out int bStart, out int bEnd);
                int nearestBeat = -1;
                int nearestDist = int.MaxValue;
                for (int b = bStart; b < bEnd; b++)
                {
                    int d = Math.Abs(beats.BeatsMs[b] - candidateMs);
                    if (d < nearestDist)
                    {
                        nearestDist = d;
                        nearestBeat = beats.BeatsMs[b];
                    }
                }
                if (nearestBeat >= 0)
                {
                    candidateMs = nearestBeat;
                }
            }

            return Math.Max(minMs, Math.Min(maxMs, candidateMs));
        }

        private static int FindSustainedStart(double[] smooth, double threshold, int sustainBins)
        {
            int consecutive = 0;
            for (int i = 0; i < smooth.Length; i++)
            {
                if (smooth[i] >= threshold)
                {
                    consecutive++;
                    if (consecutive >= sustainBins)
                        return Math.Max(0, i - sustainBins + 1);
                }
                else
                {
                    consecutive = 0;
                }
            }
            return 0;
        }

        private static int FindSustainedEnd(double[] smooth, double threshold, int sustainBins)
        {
            int consecutive = 0;
            for (int i = smooth.Length - 1; i >= 0; i--)
            {
                if (smooth[i] >= threshold)
                {
                    consecutive++;
                    if (consecutive >= sustainBins)
                        return Math.Min(smooth.Length - 1, i + sustainBins - 1);
                }
                else
                {
                    consecutive = 0;
                }
            }
            return smooth.Length - 1;
        }

        private static double ComputeTextWeight(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
                return 16.0; // Blank stanza-break line occupies a brief musical pause

            int chars = 0;
            foreach (char c in text)
            {
                if (!char.IsWhiteSpace(c)) chars++;
            }
            // Fixed phrase/breathing overhead + character rate matches real sung-line durations much better than raw char count.
            return 22.0 + chars;
        }
    }
}
