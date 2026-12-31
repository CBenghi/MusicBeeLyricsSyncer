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

    public sealed class AutoSyncOptions
    {
        public bool UseSyllableModulation { get; set; } = true;
        public bool UseVocalTexture { get; set; } = true;
    }

    /// <summary>
    /// Waveform auto-syncer combining held-out-validated vocal cues ("oblique illumination"):
    /// 1. Center-dominant vocal-band energy (300-3400 Hz Mid - 0.75 * Side)
    /// 2. 3-8 Hz syllable-rate envelope modulation (dims sustained guitar/synth/string intros & solos)
    /// 3. Consonant/vowel texture (ZCR variance + 4-8 kHz sibilance)
    /// 4. Saturated vocal-presence curve, phrase-overhead text weighting, and onset/beat snapping
    /// </summary>
    public static class WaveformAutoSyncer
    {
        public static AutoSyncResult AutoSync(
            LrcDocument doc,
            float[] vocalEnvelope,
            int durationMs,
            BeatTrackResult beats = null)
        {
            var data = new AudioAnalysisData(null, vocalEnvelope, 20, durationMs);
            return AutoSync(doc, data, beats, new AutoSyncOptions { UseVocalTexture = false });
        }

        public static AutoSyncResult AutoSync(
            LrcDocument doc,
            AudioAnalysisData analysis,
            BeatTrackResult beats = null,
            AutoSyncOptions options = null)
        {
            if (doc == null || doc.Lines.Count == 0 || analysis == null || analysis.VocalEnvelope == null || analysis.VocalEnvelope.Length < 32 || analysis.DurationMs <= 2000)
                return new AutoSyncResult(0, 0, 0, analysis?.DurationMs ?? 0);

            options = options ?? new AutoSyncOptions();
            int durationMs = analysis.DurationMs;
            float[] vocalEnvelope = analysis.VocalEnvelope;
            int n = vocalEnvelope.Length;
            double binMs = (double)durationMs / n;

            // 1. Normalize center-dominant vocal envelope
            double[] norm = NormalizeAbs(vocalEnvelope);
            if (norm == null)
                return new AutoSyncResult(0, 0, 0, durationMs);

            // Short-term smooth (~240ms) for vocal presence & onsets
            int smoothHalf = Math.Max(1, (int)Math.Round(120.0 / binMs));
            double[] smooth = MovingAverage(norm, smoothHalf);

            // Medium-term smooth (~2.0s) for outro detection
            int medHalf = Math.Max(2, (int)Math.Round(1000.0 / binMs));

            // 2. Light #1: 3-8 Hz syllable-rate modulation of the vocal envelope
            double[] combined = (double[])smooth.Clone();
            if (options.UseSyllableModulation && binMs <= 40.0)
            {
                double[] mod = ComputeSyllableModulation(norm, binMs);
                for (int i = 0; i < n; i++)
                {
                    combined[i] = smooth[i] * (0.50 + 0.50 * mod[i]);
                }
            }

            // 3. Light #2: Consonant/vowel texture (ZCR variance + 4-8 kHz sibilance)
            if (options.UseVocalTexture && analysis.ZcrEnvelope != null && analysis.ZcrEnvelope.Length == n)
            {
                double[] zcrVar = ComputeLocalStdDev(analysis.ZcrEnvelope, Math.Max(2, (int)Math.Round(150.0 / binMs)));
                double[] sibNorm = (analysis.SibilanceEnvelope != null && analysis.SibilanceEnvelope.Length == n)
                    ? MovingAverage(NormalizeAbs(analysis.SibilanceEnvelope) ?? new double[n], smoothHalf)
                    : new double[n];

                for (int i = 0; i < n; i++)
                {
                    double texture = 0.65 * zcrVar[i] + 0.35 * sibNorm[i];
                    combined[i] = combined[i] * (0.65 + 0.35 * texture);
                }
            }

            // Re-normalize combined vocal score
            double maxComb = 0.0;
            for (int i = 0; i < n; i++) if (combined[i] > maxComb) maxComb = combined[i];
            if (maxComb > 1e-6)
            {
                for (int i = 0; i < n; i++) combined[i] /= maxComb;
            }
            double[] medCombined = MovingAverage(combined, medHalf);

            // Percentile thresholds on combined vocal score
            var sorted = (double[])combined.Clone();
            Array.Sort(sorted);
            double p15 = sorted[(int)(n * 0.15)];
            double p25 = sorted[(int)(n * 0.25)];
            double p50 = sorted[(int)(n * 0.50)];
            double p80 = sorted[(int)(n * 0.80)];

            // Saturated vocal-presence probability in [0.20, 1.0]
            double floor = p15;
            double knee = Math.Max(floor + 0.04, p25 + (p50 - p25) * 0.5);
            double span = Math.Max(0.03, knee - floor);

            var activity = new double[n];
            var onset = new double[n];
            for (int i = 0; i < n; i++)
            {
                double x = (combined[i] - floor) / span;
                double prob = x <= 0.0 ? 0.0 : (x >= 1.0 ? 1.0 : x);
                prob = prob * prob * (3.0 - 2.0 * prob);
                activity[i] = 0.20 + 0.80 * prob;

                if (i > 0)
                {
                    double diff = combined[i] - combined[i - 1];
                    onset[i] = diff > 0 ? diff : 0.0;
                }
            }

            // Detect vocal start & end
            double entryThresh = Math.Max(0.12, p25 + (p80 - p25) * 0.36);
            int sustainBins = Math.Max(2, (int)Math.Round(550.0 / binMs));
            int vocalStartBin = FindSustainedStart(combined, entryThresh, sustainBins);
            int vocalEndBin = FindSustainedEnd(medCombined, entryThresh, sustainBins);

            if (vocalEndBin <= vocalStartBin + sustainBins)
            {
                vocalStartBin = 0;
                vocalEndBin = n - 1;
            }

            int vocalStartMs = (int)Math.Round(vocalStartBin * binMs);
            int vocalEndMs = (int)Math.Round(vocalEndBin * binMs);

            // Collect manually confirmed anchors; clear any previous auto-timed estimates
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

        private static double[] ComputeSyllableModulation(double[] env, double binMs)
        {
            int n = env.Length;
            double dt = binMs / 1000.0;

            double hpRc = 1.0 / (2.0 * Math.PI * 2.8);
            double hpAlpha = hpRc / (hpRc + dt);
            double lpRc = 1.0 / (2.0 * Math.PI * 8.5);
            double lpAlpha = dt / (lpRc + dt);

            var rect = new double[n];
            double hp = 0.0, prevIn = 0.0, lp = 0.0;
            for (int i = 0; i < n; i++)
            {
                hp = hpAlpha * (hp + env[i] - prevIn);
                prevIn = env[i];
                lp += lpAlpha * (hp - lp);
                rect[i] = Math.Abs(lp);
            }

            int smoothHalf = Math.Max(2, (int)Math.Round(220.0 / binMs));
            double[] mod = MovingAverage(rect, smoothHalf);
            double maxVal = 0.0;
            for (int i = 0; i < n; i++) if (mod[i] > maxVal) maxVal = mod[i];
            if (maxVal > 1e-6)
            {
                for (int i = 0; i < n; i++) mod[i] /= maxVal;
            }
            return mod;
        }

        private static double[] ComputeLocalStdDev(float[] src, int halfWindow)
        {
            int n = src.Length;
            var pSum = new double[n + 1];
            var pSq = new double[n + 1];
            for (int i = 0; i < n; i++)
            {
                double v = double.IsNaN(src[i]) || double.IsInfinity(src[i]) ? 0.0 : src[i];
                pSum[i + 1] = pSum[i] + v;
                pSq[i + 1] = pSq[i] + v * v;
            }

            var std = new double[n];
            double maxVal = 0.0;
            for (int i = 0; i < n; i++)
            {
                int a = Math.Max(0, i - halfWindow);
                int b = Math.Min(n - 1, i + halfWindow);
                int cnt = b - a + 1;
                double mean = (pSum[b + 1] - pSum[a]) / cnt;
                double varVal = Math.Max(0.0, ((pSq[b + 1] - pSq[a]) / cnt) - mean * mean);
                std[i] = Math.Sqrt(varVal);
                if (std[i] > maxVal) maxVal = std[i];
            }

            if (maxVal > 1e-6)
            {
                for (int i = 0; i < n; i++) std[i] /= maxVal;
            }
            return std;
        }

        private static double[] NormalizeAbs(float[] src)
        {
            if (src == null || src.Length == 0) return null;
            int n = src.Length;
            var dst = new double[n];
            double maxVal = 0.0;
            for (int i = 0; i < n; i++)
            {
                double v = Math.Abs(src[i]);
                if (double.IsNaN(v) || double.IsInfinity(v)) v = 0.0;
                dst[i] = v;
                if (v > maxVal) maxVal = v;
            }
            if (maxVal <= 1e-6) return null;
            for (int i = 0; i < n; i++) dst[i] /= maxVal;
            return dst;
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
                bool isEmpty = string.IsNullOrWhiteSpace(doc.Lines[lineIdx].Text);
                bool shouldStamp = !isEmpty && (i > 0 || includeStart) && !doc.Lines[lineIdx].TimestampMs.HasValue;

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
                    doc.Lines[lineIdx].AutoConfidence = 0.2f;
                    doc.Lines[lineIdx].AutoNote = "Waveform auto-sync estimate";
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
                return 16.0;

            int chars = 0;
            foreach (char c in text)
            {
                if (!char.IsWhiteSpace(c)) chars++;
            }
            return 22.0 + chars;
        }
    }
}
