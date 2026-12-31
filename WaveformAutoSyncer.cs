using System;
using System.Collections.Generic;
using System.Text;

namespace MusicBeePlugin
{
    public sealed class AutoSyncResult
    {
        public int LinesSynced { get; }
        public int AnchorsPreserved { get; }
        public int VocalStartMs { get; }
        public int VocalEndMs { get; }
        public int ChorusAnchorsFound { get; }

        public AutoSyncResult(int linesSynced, int anchorsPreserved, int vocalStartMs, int vocalEndMs, int chorusAnchorsFound = 0)
        {
            LinesSynced = linesSynced;
            AnchorsPreserved = anchorsPreserved;
            VocalStartMs = vocalStartMs;
            VocalEndMs = vocalEndMs;
            ChorusAnchorsFound = chorusAnchorsFound;
        }
    }

    public sealed class AutoSyncOptions
    {
        public bool UseSyllableModulation { get; set; } = true;
        public bool UseVocalTexture { get; set; } = true;
        public bool UseChorusMirror { get; set; } = false;
    }

    /// <summary>
    /// Waveform auto-syncer combining multiple complementary audio cues ("oblique illumination"):
    /// 1. Center-dominant vocal-band energy (300-3400 Hz Mid - 0.75 * Side)
    /// 2. 3-8 Hz syllable-rate envelope modulation (dims sustained guitar/synth/string solos)
    /// 3. Consonant/vowel texture (ZCR variance + 4-8 kHz sibilance)
    /// 4. Structural self-similarity ("Chorus Mirror") matching repeated lyric blocks to repeated audio sections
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
            return AutoSync(doc, data, beats, new AutoSyncOptions { UseChorusMirror = false, UseVocalTexture = false });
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
            double[] medSmooth = MovingAverage(norm, medHalf);

            // 2. Light #1: 3-8 Hz syllable-rate modulation of the vocal envelope
            double[] combined = (double[])smooth.Clone();
            if (options.UseSyllableModulation && binMs <= 40.0)
            {
                double[] mod = ComputeSyllableModulation(norm, binMs);
                for (int i = 0; i < n; i++)
                {
                    // Gate/boost vocal presence by syllable modulation so sustained pads/solos dim while singing stays bright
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

            int userAnchorCount = anchors.Count;
            int chorusAnchorsFound = 0;

            // 4. Light #3: Chorus Mirror (structural self-similarity) when few anchors exist
            if (options.UseChorusMirror && anchors.Count <= 2 && doc.Lines.Count >= 12)
            {
                int spanStartMs = anchors.Count >= 1 && anchors[0] == 0
                    ? doc.Lines[0].TimestampMs.Value
                    : vocalStartMs;
                int spanEndMs = anchors.Count >= 1 && anchors[anchors.Count - 1] == doc.Lines.Count - 1
                    ? doc.Lines[doc.Lines.Count - 1].TimestampMs.Value
                    : vocalEndMs;

                var discovered = TryFindChorusAnchors(doc, analysis, combined, spanStartMs, spanEndMs, anchors);
                foreach (var kv in discovered)
                {
                    if (!doc.Lines[kv.Key].TimestampMs.HasValue)
                    {
                        doc.Lines[kv.Key].TimestampMs = kv.Value;
                        doc.Lines[kv.Key].IsAutoTimed = true;
                        anchors.Add(kv.Key);
                        chorusAnchorsFound++;
                    }
                }
                if (chorusAnchorsFound > 0)
                {
                    anchors.Sort();
                }
            }

            int linesSynced = chorusAnchorsFound;

            if (anchors.Count == 0)
            {
                linesSynced += SyncSpan(doc, 0, doc.Lines.Count - 1, vocalStartMs, vocalEndMs, includeStart: true, activity, onset, binMs, beats);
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

            return new AutoSyncResult(linesSynced, userAnchorCount, vocalStartMs, vocalEndMs, chorusAnchorsFound);
        }

        /// <summary>
        /// Computes 3-8 Hz syllable-rate modulation energy of the vocal envelope.
        /// </summary>
        private static double[] ComputeSyllableModulation(double[] env, double binMs)
        {
            int n = env.Length;
            double dt = binMs / 1000.0;

            // 1-pole high-pass at 2.8 Hz -> 1-pole low-pass at 8.5 Hz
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

        /// <summary>
        /// Finds the longest repeated lyric block (chorus) in doc.Lines and searches for the
        /// strongest matching repeated audio segment via coarse 0.5s multi-feature cosine similarity.
        /// </summary>
        private static Dictionary<int, int> TryFindChorusAnchors(
            LrcDocument doc,
            AudioAnalysisData analysis,
            double[] vocalScore,
            int spanStartMs,
            int spanEndMs,
            List<int> existingAnchors)
        {
            var result = new Dictionary<int, int>();
            if (spanEndMs - spanStartMs < 40000) return result;

            // 1. Find repeated multi-line lyric block (length >= 3 non-empty lines)
            var normLines = new string[doc.Lines.Count];
            var lineWeights = new double[doc.Lines.Count];
            double totalWeight = 0.0;
            for (int i = 0; i < doc.Lines.Count; i++)
            {
                normLines[i] = NormalizeLyricText(doc.Lines[i].Text);
                lineWeights[i] = ComputeTextWeight(doc.Lines[i].Text);
                totalWeight += lineWeights[i];
            }

            int bestLen = 0;
            int bestIdx1 = -1;
            int bestIdx2 = -1;
            for (int i = 0; i < doc.Lines.Count - 5; i++)
            {
                if (string.IsNullOrEmpty(normLines[i])) continue;
                for (int j = i + 4; j < doc.Lines.Count - 2; j++)
                {
                    if (normLines[i] != normLines[j]) continue;
                    int matchLen = 0;
                    int nonEmptyMatches = 0;
                    while (j + matchLen < doc.Lines.Count &&
                           i + matchLen < j &&
                           normLines[i + matchLen] == normLines[j + matchLen])
                    {
                        if (!string.IsNullOrEmpty(normLines[i + matchLen])) nonEmptyMatches++;
                        matchLen++;
                    }
                    if (nonEmptyMatches >= 3 && nonEmptyMatches > bestLen)
                    {
                        bestLen = nonEmptyMatches;
                        bestIdx1 = i;
                        bestIdx2 = j;
                    }
                }
            }

            if (bestIdx1 < 0 || bestIdx2 < 0) return result;

            // Compute expected fractions f1, f2 and chorus duration
            double w1 = 0, w2 = 0, wBlock = 0;
            for (int i = 0; i < bestIdx1; i++) w1 += lineWeights[i];
            for (int i = 0; i < bestIdx2; i++) w2 += lineWeights[i];
            for (int i = bestIdx1; i < bestIdx1 + bestLen; i++) wBlock += lineWeights[i];

            double f1 = w1 / totalWeight;
            double f2 = w2 / totalWeight;
            double fBlock = wBlock / totalWeight;
            double spanSec = (spanEndMs - spanStartMs) / 1000.0;

            // 2. Build coarse 0.5-second multi-feature frames: [Bass, Vocal, Sibilance]
            const int frameMs = 500;
            int numFrames = analysis.DurationMs / frameMs;
            if (numFrames < 40) return result;

            var fBass = DownsampleNormalized(analysis.BassEnvelope, numFrames);
            var fVocal = DownsampleNormalized(vocalScore, numFrames);
            var fSib = DownsampleNormalized(analysis.SibilanceEnvelope, numFrames);

            int winFrames = Math.Max(10, Math.Min(36, (int)Math.Round((fBlock * spanSec) / 0.5)));
            int exp1 = (int)Math.Round((spanStartMs + f1 * (spanEndMs - spanStartMs)) / frameMs);
            int exp2 = (int)Math.Round((spanStartMs + f2 * (spanEndMs - spanStartMs)) / frameMs);
            int searchRad = Math.Max(16, (int)Math.Round((spanSec * 0.16) / 0.5)); // +/-16% of song span

            int minF1 = Math.Max(spanStartMs / frameMs, exp1 - searchRad);
            int maxF1 = Math.Min(numFrames - winFrames - 20, exp1 + searchRad);
            int minF2 = Math.Max(minF1 + 20, exp2 - searchRad);
            int maxF2 = Math.Min(numFrames - winFrames - 1, exp2 + searchRad);
            if (minF1 >= maxF1 || minF2 >= maxF2) return result;

            // Precompute per-frame z-scored feature vectors for cosine similarity
            double bestSim = -1.0;
            int bestF1 = -1;
            int bestF2 = -1;
            double sumSim = 0.0;
            int countSim = 0;

            for (int t1 = minF1; t1 <= maxF1; t1 += 2)
            {
                for (int t2 = Math.Max(minF2, t1 + Math.Max(20, winFrames)); t2 <= maxF2; t2 += 2)
                {
                    double sim = WindowSimilarity(fBass, fVocal, fSib, t1, t2, winFrames);
                    sumSim += sim;
                    countSim++;
                    if (sim > bestSim)
                    {
                        bestSim = sim;
                        bestF1 = t1;
                        bestF2 = t2;
                    }
                }
            }

            if (countSim == 0 || bestF1 < 0) return result;
            double meanSim = sumSim / countSim;

            // Require a genuinely strong structural match well above background similarity
            if (bestSim < 0.80 || (bestSim - meanSim) < 0.14)
                return result;

            int t1Ms = bestF1 * frameMs;
            int t2Ms = bestF2 * frameMs;

            // Respect existing confirmed anchors' monotonic ordering
            foreach (int a in existingAnchors)
            {
                int aMs = doc.Lines[a].TimestampMs.Value;
                if ((a < bestIdx1 && aMs >= t1Ms) || (a > bestIdx1 && aMs <= t1Ms)) return result;
                if ((a < bestIdx2 && aMs >= t2Ms) || (a > bestIdx2 && aMs <= t2Ms)) return result;
            }

            result[bestIdx1] = t1Ms;
            result[bestIdx2] = t2Ms;
            return result;
        }

        private static double WindowSimilarity(double[] a, double[] b, double[] c, int t1, int t2, int len)
        {
            double dot = 0.0, na = 0.0, nb = 0.0;
            for (int k = 0; k < len; k++)
            {
                double x1 = a[t1 + k], y1 = a[t2 + k];
                double x2 = b[t1 + k], y2 = b[t2 + k];
                double x3 = c[t1 + k], y3 = c[t2 + k];
                dot += x1 * y1 + 1.5 * x2 * y2 + 0.5 * x3 * y3;
                na += x1 * x1 + 1.5 * x2 * x2 + 0.5 * x3 * x3;
                nb += y1 * y1 + 1.5 * y2 * y2 + 0.5 * y3 * y3;
            }
            if (na <= 1e-9 || nb <= 1e-9) return 0.0;
            return dot / Math.Sqrt(na * nb);
        }

        private static double[] DownsampleNormalized(float[] src, int targetLen)
        {
            var dst = new double[targetLen];
            if (src == null || src.Length == 0) return dst;
            double ratio = (double)src.Length / targetLen;
            double maxVal = 0.0;
            for (int i = 0; i < targetLen; i++)
            {
                int a = (int)(i * ratio);
                int b = Math.Min(src.Length, (int)((i + 1) * ratio));
                if (b <= a) b = Math.Min(src.Length, a + 1);
                double sum = 0.0;
                for (int j = a; j < b; j++) sum += Math.Abs(src[j]);
                dst[i] = sum / Math.Max(1, b - a);
                if (dst[i] > maxVal) maxVal = dst[i];
            }
            if (maxVal > 1e-6)
                for (int i = 0; i < targetLen; i++) dst[i] /= maxVal;
            return dst;
        }

        private static double[] DownsampleNormalized(double[] src, int targetLen)
        {
            var dst = new double[targetLen];
            if (src == null || src.Length == 0) return dst;
            double ratio = (double)src.Length / targetLen;
            double maxVal = 0.0;
            for (int i = 0; i < targetLen; i++)
            {
                int a = (int)(i * ratio);
                int b = Math.Min(src.Length, (int)((i + 1) * ratio));
                if (b <= a) b = Math.Min(src.Length, a + 1);
                double sum = 0.0;
                for (int j = a; j < b; j++) sum += Math.Abs(src[j]);
                dst[i] = sum / Math.Max(1, b - a);
                if (dst[i] > maxVal) maxVal = dst[i];
            }
            if (maxVal > 1e-6)
                for (int i = 0; i < targetLen; i++) dst[i] /= maxVal;
            return dst;
        }

        private static string NormalizeLyricText(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return string.Empty;
            var sb = new StringBuilder(text.Length);
            foreach (char c in text)
            {
                if (char.IsLetterOrDigit(c)) sb.Append(char.ToLowerInvariant(c));
            }
            return sb.ToString();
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
