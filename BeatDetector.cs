using System;
using System.Collections.Generic;

namespace MusicBeePlugin
{
    public sealed class BeatTrackResult
    {
        public static readonly BeatTrackResult Empty = new BeatTrackResult(new List<int>(), 0.0, false);

        public List<int> BeatsMs { get; }
        public double EstimatedBpm { get; }
        public bool FromBpmTagFallback { get; }

        public bool HasBeats => BeatsMs != null && BeatsMs.Count > 0;

        public BeatTrackResult(List<int> beatsMs, double estimatedBpm, bool fromBpmTagFallback)
        {
            BeatsMs = beatsMs ?? new List<int>();
            EstimatedBpm = estimatedBpm;
            FromBpmTagFallback = fromBpmTagFallback;
        }

        /// <summary>
        /// Returns indices [startIdx, endIdx) in BeatsMs whose timestamps fall in [startMs, endMs).
        /// </summary>
        public void GetBeatRangeIndices(int startMs, int endMs, out int startIdx, out int endIdx)
        {
            startIdx = 0;
            endIdx = 0;
            if (BeatsMs.Count == 0 || endMs <= startMs) return;

            int lo = BeatsMs.BinarySearch(startMs);
            if (lo < 0) lo = ~lo;

            int hi = BeatsMs.BinarySearch(endMs);
            if (hi < 0) hi = ~hi;

            startIdx = lo;
            endIdx = Math.Max(lo, hi);
        }
    }

    public static class BeatDetector
    {
        private const double MinBpm = 65.0;
        private const double MaxBpm = 175.0;

        /// <summary>
        /// Detects beat timestamps (in ms) from a track's amplitude envelope (e.g. MusicBee's NowPlaying_GetSoundGraph).
        /// Optionally uses a BPM tag hint when available.
        /// </summary>
        public static BeatTrackResult DetectFromSoundGraph(float[] soundGraph, int durationMs, double? bpmTagHint = null)
        {
            if (durationMs <= 2000)
                return BeatTrackResult.Empty;

            if (soundGraph == null || soundGraph.Length < 64)
                return BuildFallbackFromBpmTag(durationMs, bpmTagHint);

            int n = soundGraph.Length;
            var env = new double[n];
            double maxVal = 0.0;
            for (int i = 0; i < n; i++)
            {
                double v = Math.Abs(soundGraph[i]);
                if (double.IsNaN(v) || double.IsInfinity(v)) v = 0.0;
                env[i] = v;
                if (v > maxVal) maxVal = v;
            }

            if (maxVal <= 1e-6)
                return BuildFallbackFromBpmTag(durationMs, bpmTagHint);

            // Normalize envelope to [0, 1]
            for (int i = 0; i < n; i++)
                env[i] /= maxVal;

            double binMs = (double)durationMs / n;

            // Step 1: Onset strength = positive first-difference minus local moving mean
            var rawOnset = new double[n];
            for (int i = 1; i < n; i++)
            {
                double diff = env[i] - env[i - 1];
                rawOnset[i] = diff > 0 ? diff : 0.0;
            }

            int halfWin = Math.Max(2, (int)Math.Round(150.0 / binMs));
            var onset = new double[n];
            double onsetEnergy = 0.0;
            for (int i = 0; i < n; i++)
            {
                int wStart = Math.Max(0, i - halfWin);
                int wEnd = Math.Min(n - 1, i + halfWin);
                double sum = 0.0;
                for (int j = wStart; j <= wEnd; j++)
                    sum += rawOnset[j];
                double mean = sum / (wEnd - wStart + 1);
                double val = rawOnset[i] - mean * 0.85;
                onset[i] = val > 0 ? val : 0.0;
                onsetEnergy += onset[i];
            }

            if (onsetEnergy <= 1e-6)
                return BuildFallbackFromBpmTag(durationMs, bpmTagHint);

            // Step 2: Estimate beat period (in bins) via weighted autocorrelation or BPM tag hint
            double periodBins;
            double estimatedBpm;

            if (bpmTagHint.HasValue && bpmTagHint.Value >= 50.0 && bpmTagHint.Value <= 220.0)
            {
                estimatedBpm = bpmTagHint.Value;
                periodBins = (60000.0 / estimatedBpm) / binMs;
            }
            else
            {
                int minLag = Math.Max(2, (int)Math.Floor((60000.0 / MaxBpm) / binMs));
                int maxLag = Math.Min(n / 4, (int)Math.Ceiling((60000.0 / MinBpm) / binMs));
                if (maxLag <= minLag)
                    return BuildFallbackFromBpmTag(durationMs, bpmTagHint);

                int bestLag = minLag;
                double bestScore = -1.0;

                for (int lag = minLag; lag <= maxLag; lag++)
                {
                    double corr = 0.0;
                    int count = n - lag;
                    for (int i = 0; i < count; i++)
                    {
                        corr += onset[i] * onset[i + lag];
                    }
                    corr /= count;

                    // Add gentle harmonic reinforcement at 2x lag to favor true beat over half-beat
                    if (lag * 2 < n)
                    {
                        double corr2 = 0.0;
                        int count2 = n - lag * 2;
                        for (int i = 0; i < count2; i++)
                            corr2 += onset[i] * onset[i + lag * 2];
                        corr += 0.35 * (corr2 / count2);
                    }

                    // Gentle log-normal tempo prior centered around ~115 BPM
                    double bpm = 60000.0 / (lag * binMs);
                    double logDist = Math.Log(bpm / 115.0);
                    double prior = Math.Exp(-0.5 * (logDist / 0.45) * (logDist / 0.45));

                    double score = corr * prior;
                    if (score > bestScore)
                    {
                        bestScore = score;
                        bestLag = lag;
                    }
                }

                periodBins = bestLag;
                estimatedBpm = 60000.0 / (periodBins * binMs);
            }

            if (periodBins < 1.5)
                return BuildFallbackFromBpmTag(durationMs, bpmTagHint);

            // Step 3: Find optimal starting phase in [0, periodBins)
            int phaseSteps = Math.Max(4, (int)Math.Ceiling(periodBins * 2.0));
            double bestPhase = 0.0;
            double bestPhaseScore = -1.0;

            for (int p = 0; p < phaseSteps; p++)
            {
                double phase = (p * periodBins) / phaseSteps;
                double score = 0.0;
                for (double pos = phase; pos < n; pos += periodBins)
                {
                    int idx = (int)Math.Round(pos);
                    if (idx >= 0 && idx < n)
                        score += onset[idx];
                }
                if (score > bestPhaseScore)
                {
                    bestPhaseScore = score;
                    bestPhase = phase;
                }
            }

            // Step 4: Step through track, gently snapping each beat to strong local onset peaks
            var beatsMs = new List<int>();
            int snapRadius = Math.Max(1, (int)Math.Round(periodBins * 0.14));
            double avgOnset = onsetEnergy / n;
            double curPos = bestPhase;

            while (curPos < n)
            {
                int center = (int)Math.Round(curPos);
                int lo = Math.Max(0, center - snapRadius);
                int hi = Math.Min(n - 1, center + snapRadius);

                int bestIdx = center;
                double bestVal = (center >= 0 && center < n) ? onset[center] : 0.0;
                for (int i = lo; i <= hi; i++)
                {
                    if (onset[i] > bestVal)
                    {
                        bestVal = onset[i];
                        bestIdx = i;
                    }
                }

                double beatBin = (bestVal > avgOnset * 1.2)
                    ? (curPos * 0.55 + bestIdx * 0.45) // gentle pull toward peak without losing global grid
                    : curPos;

                int ms = (int)Math.Round(beatBin * binMs);
                if (ms >= 0 && ms < durationMs && (beatsMs.Count == 0 || ms > beatsMs[beatsMs.Count - 1] + 150))
                {
                    beatsMs.Add(ms);
                }

                curPos = beatBin + periodBins;
            }

            return new BeatTrackResult(beatsMs, Math.Round(estimatedBpm, 1), fromBpmTagFallback: false);
        }

        public static BeatTrackResult BuildFallbackFromBpmTag(int durationMs, double? bpmTagHint)
        {
            if (durationMs <= 2000 || !bpmTagHint.HasValue || bpmTagHint.Value < 40.0 || bpmTagHint.Value > 240.0)
                return BeatTrackResult.Empty;

            double stepMs = 60000.0 / bpmTagHint.Value;
            var beats = new List<int>();
            for (double t = 0; t < durationMs; t += stepMs)
            {
                beats.Add((int)Math.Round(t));
            }
            return new BeatTrackResult(beats, Math.Round(bpmTagHint.Value, 1), fromBpmTagFallback: true);
        }
    }
}
