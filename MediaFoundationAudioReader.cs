using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;

namespace MusicBeePlugin
{
    public sealed class AudioAnalysisData
    {
        public float[] BassEnvelope { get; }
        public float[] VocalEnvelope { get; }
        public float[] SibilanceEnvelope { get; }
        public float[] ZcrEnvelope { get; }
        public int BinMs { get; }
        public int DurationMs { get; }

        public AudioAnalysisData(
            float[] bassEnvelope,
            float[] vocalEnvelope,
            int binMs,
            int durationMs,
            float[] sibilanceEnvelope = null,
            float[] zcrEnvelope = null)
        {
            BassEnvelope = bassEnvelope;
            VocalEnvelope = vocalEnvelope;
            SibilanceEnvelope = sibilanceEnvelope;
            ZcrEnvelope = zcrEnvelope;
            BinMs = binMs;
            DurationMs = durationMs;
        }
    }

    /// <summary>
    /// Decodes local audio files (MP3, M4A/AAC, FLAC, WAV, WMA, etc.) into bass-weighted
    /// and vocal-band (300-3400 Hz) amplitude envelopes using Windows Media Foundation
    /// (zero external dependencies), reporting progress from 0 to 100%.
    /// </summary>
    public static class MediaFoundationAudioReader
    {
        private const uint MF_VERSION = 0x00020070; // Windows 7+
        private const uint MFSTARTUP_NOSOCKET = 0x1;
        private const int MF_SOURCE_READER_ALL_STREAMS = unchecked((int)0xFFFFFFFE);
        private const int MF_SOURCE_READER_FIRST_AUDIO_STREAM = unchecked((int)0xFFFFFFFD);
        private const int MF_SOURCE_READERF_ENDOFSTREAM = 0x00000002;

        private static readonly Guid MF_MT_MAJOR_TYPE = new Guid("48eba18e-f8c9-4687-bf11-0a74c9f96a8f");
        private static readonly Guid MF_MT_SUBTYPE = new Guid("f7e34c9a-42e8-4714-b74b-cb29d72c35e5");
        private static readonly Guid MF_MT_AUDIO_NUM_CHANNELS = new Guid("37e48bf5-645e-4c5b-89de-ada9e29b696a");
        private static readonly Guid MF_MT_AUDIO_SAMPLES_PER_SECOND = new Guid("5faeeae7-0290-4c31-9e8a-c534f68d9dba");
        private static readonly Guid MFMediaType_Audio = new Guid("73647561-0000-0010-8000-00aa00389b71");
        private static readonly Guid MFAudioFormat_Float = new Guid("00000003-0000-0010-8000-00aa00389b71");

        [DllImport("mfplat.dll", ExactSpelling = true)]
        private static extern int MFStartup(uint version, uint dwFlags);

        [DllImport("mfplat.dll", ExactSpelling = true)]
        private static extern int MFShutdown();

        [DllImport("mfplat.dll", ExactSpelling = true)]
        private static extern int MFCreateMediaType(out IMFMediaType ppMFType);

        [DllImport("mfreadwrite.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
        private static extern int MFCreateSourceReaderFromURL(string pwszURL, IntPtr pAttributes, out IMFSourceReader ppSourceReader);

        /// <summary>
        /// Decodes the audio file to 16 kHz mono 32-bit float PCM (Whisper's native input format)
        /// using Windows Media Foundation's built-in resampler.
        /// </summary>
        public static float[] ExtractMono16kHzPcm(
            string filePath,
            int expectedDurationMs,
            Action<int> reportProgressPercent,
            CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(filePath))
                return null;

            bool mfStarted = false;
            IMFSourceReader reader = null;
            IMFMediaType partialType = null;
            IMFMediaType actualType = null;

            try
            {
                int hr = MFStartup(MF_VERSION, MFSTARTUP_NOSOCKET);
                if (hr < 0) return null;
                mfStarted = true;

                hr = MFCreateSourceReaderFromURL(filePath, IntPtr.Zero, out reader);
                if (hr < 0 || reader == null) return null;

                reader.SetStreamSelection(MF_SOURCE_READER_ALL_STREAMS, false);
                hr = reader.SetStreamSelection(MF_SOURCE_READER_FIRST_AUDIO_STREAM, true);
                if (hr < 0) return null;

                hr = MFCreateMediaType(out partialType);
                if (hr < 0 || partialType == null) return null;

                partialType.SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Audio);
                partialType.SetGUID(MF_MT_SUBTYPE, MFAudioFormat_Float);
                partialType.SetUINT32(MF_MT_AUDIO_NUM_CHANNELS, 1);
                partialType.SetUINT32(MF_MT_AUDIO_SAMPLES_PER_SECOND, 16000);

                hr = reader.SetCurrentMediaType(MF_SOURCE_READER_FIRST_AUDIO_STREAM, IntPtr.Zero, partialType);
                if (hr < 0) return null;

                hr = reader.GetCurrentMediaType(MF_SOURCE_READER_FIRST_AUDIO_STREAM, out actualType);
                if (hr < 0 || actualType == null) return null;

                actualType.GetUINT32(MF_MT_AUDIO_NUM_CHANNELS, out uint channels);
                actualType.GetUINT32(MF_MT_AUDIO_SAMPLES_PER_SECOND, out uint sampleRate);
                if (channels == 0) channels = 1;
                if (sampleRate == 0) sampleRate = 16000;

                int initialCap = expectedDurationMs > 0 ? (int)((expectedDurationMs / 1000.0) * 16000) + 16000 : 16000 * 180;
                var samples = new List<float>(initialCap);
                double duration100ns = expectedDurationMs > 0 ? expectedDurationMs * 10000.0 : 0.0;
                int lastReportedPct = -1;
                byte[] managedBytes = null;

                while (!cancellationToken.IsCancellationRequested)
                {
                    hr = reader.ReadSample(
                        MF_SOURCE_READER_FIRST_AUDIO_STREAM,
                        0,
                        out _,
                        out int streamFlags,
                        out long timestamp100ns,
                        out IMFSample sample);

                    if (hr < 0) break;

                    if (sample != null)
                    {
                        IMFMediaBuffer buffer = null;
                        try
                        {
                            hr = sample.ConvertToContiguousBuffer(out buffer);
                            if (hr >= 0 && buffer != null)
                            {
                                hr = buffer.Lock(out IntPtr dataPtr, out _, out int currentLength);
                                if (hr >= 0 && currentLength > 0)
                                {
                                    try
                                    {
                                        if (managedBytes == null || managedBytes.Length < currentLength)
                                            managedBytes = new byte[Math.Max(currentLength, 16384)];
                                        Marshal.Copy(dataPtr, managedBytes, 0, currentLength);

                                        int ch = (int)channels;
                                        int frames = (currentLength / 4) / ch;
                                        for (int f = 0; f < frames; f++)
                                        {
                                            int baseByte = f * ch * 4;
                                            if (ch == 1)
                                            {
                                                samples.Add(BitConverter.ToSingle(managedBytes, baseByte));
                                            }
                                            else
                                            {
                                                float sum = 0f;
                                                for (int c = 0; c < ch; c++)
                                                    sum += BitConverter.ToSingle(managedBytes, baseByte + c * 4);
                                                samples.Add(sum / ch);
                                            }
                                        }
                                    }
                                    finally
                                    {
                                        buffer.Unlock();
                                    }
                                }
                            }
                        }
                        finally
                        {
                            if (buffer != null) Marshal.ReleaseComObject(buffer);
                            Marshal.ReleaseComObject(sample);
                        }

                        if (duration100ns > 0 && reportProgressPercent != null)
                        {
                            int pct = Math.Max(0, Math.Min(99, (int)Math.Round((timestamp100ns / duration100ns) * 100.0)));
                            if (pct >= lastReportedPct + 5 || lastReportedPct < 0)
                            {
                                lastReportedPct = pct;
                                reportProgressPercent(pct);
                            }
                        }
                    }

                    if ((streamFlags & MF_SOURCE_READERF_ENDOFSTREAM) != 0)
                        break;
                }

                if (cancellationToken.IsCancellationRequested || samples.Count < 1600)
                    return null;

                // If Media Foundation returned a different sample rate, linearly resample to 16 kHz
                if (sampleRate != 16000)
                {
                    double ratio = (double)sampleRate / 16000.0;
                    int outLen = (int)Math.Round(samples.Count / ratio);
                    var resampled = new float[outLen];
                    for (int i = 0; i < outLen; i++)
                    {
                        double srcPos = i * ratio;
                        int idx = (int)srcPos;
                        double frac = srcPos - idx;
                        float s0 = samples[Math.Min(idx, samples.Count - 1)];
                        float s1 = samples[Math.Min(idx + 1, samples.Count - 1)];
                        resampled[i] = (float)(s0 + (s1 - s0) * frac);
                    }
                    reportProgressPercent?.Invoke(100);
                    return resampled;
                }

                reportProgressPercent?.Invoke(100);
                return samples.ToArray();
            }
            catch
            {
                return null;
            }
            finally
            {
                if (actualType != null) Marshal.ReleaseComObject(actualType);
                if (partialType != null) Marshal.ReleaseComObject(partialType);
                if (reader != null) Marshal.ReleaseComObject(reader);
                if (mfStarted)
                {
                    try { MFShutdown(); } catch { }
                }
            }
        }

        /// <summary>
        /// Decodes the audio file and returns a ~20ms-binned low-frequency-weighted amplitude envelope.
        /// Returns null if the file cannot be decoded or is cancelled.
        /// </summary>
        public static float[] ExtractEnvelope(
            string filePath,
            int expectedDurationMs,
            Action<int> reportProgressPercent,
            CancellationToken cancellationToken)
        {
            return ExtractAnalysis(filePath, expectedDurationMs, reportProgressPercent, cancellationToken)?.BassEnvelope;
        }

        /// <summary>
        /// Decodes the audio file in a single pass and returns both bass-weighted (for beat detection)
        /// and vocal-band 300-3400 Hz (for waveform auto-sync) 20ms envelopes.
        /// </summary>
        public static AudioAnalysisData ExtractAnalysis(
            string filePath,
            int expectedDurationMs,
            Action<int> reportProgressPercent,
            CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(filePath))
                return null;

            bool mfStarted = false;
            IMFSourceReader reader = null;
            IMFMediaType partialType = null;
            IMFMediaType actualType = null;

            try
            {
                int hr = MFStartup(MF_VERSION, MFSTARTUP_NOSOCKET);
                if (hr < 0) return null;
                mfStarted = true;

                hr = MFCreateSourceReaderFromURL(filePath, IntPtr.Zero, out reader);
                if (hr < 0 || reader == null) return null;

                // Select only the first audio stream
                reader.SetStreamSelection(MF_SOURCE_READER_ALL_STREAMS, false);
                hr = reader.SetStreamSelection(MF_SOURCE_READER_FIRST_AUDIO_STREAM, true);
                if (hr < 0) return null;

                // Request uncompressed 32-bit IEEE float PCM
                hr = MFCreateMediaType(out partialType);
                if (hr < 0 || partialType == null) return null;

                partialType.SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Audio);
                partialType.SetGUID(MF_MT_SUBTYPE, MFAudioFormat_Float);

                hr = reader.SetCurrentMediaType(MF_SOURCE_READER_FIRST_AUDIO_STREAM, IntPtr.Zero, partialType);
                if (hr < 0) return null;

                hr = reader.GetCurrentMediaType(MF_SOURCE_READER_FIRST_AUDIO_STREAM, out actualType);
                if (hr < 0 || actualType == null) return null;

                actualType.GetUINT32(MF_MT_AUDIO_NUM_CHANNELS, out uint channels);
                actualType.GetUINT32(MF_MT_AUDIO_SAMPLES_PER_SECOND, out uint sampleRate);
                if (channels == 0) channels = 2;
                if (sampleRate == 0) sampleRate = 44100;

                // 20 ms hop (~50 Hz envelope)
                const int binMs = 20;
                int framesPerBin = Math.Max(1, (int)Math.Round(sampleRate * (binMs / 1000.0)));
                int initialCap = expectedDurationMs > 0 ? (expectedDurationMs / binMs) + 64 : 8192;
                var bassEnvelope = new List<float>(initialCap);
                var vocalEnvelope = new List<float>(initialCap);
                var sibilanceEnvelope = new List<float>(initialCap);
                var zcrEnvelope = new List<float>(initialCap);

                double dt = 1.0 / sampleRate;

                // 1-pole low-pass (~220 Hz) for bass/kick rhythm
                double bassRc = 1.0 / (2.0 * Math.PI * 220.0);
                double bassAlpha = dt / (bassRc + dt);
                double bassLp = 0.0;

                // 1-pole band-pass (~300 Hz HP -> ~3400 Hz LP) for Mid (center) and Side (stereo) vocal-band energy
                double vocalHpRc = 1.0 / (2.0 * Math.PI * 300.0);
                double vocalHpAlpha = vocalHpRc / (vocalHpRc + dt);
                double vocalLpRc = 1.0 / (2.0 * Math.PI * 3400.0);
                double vocalLpAlpha = dt / (vocalLpRc + dt);
                double midPrevIn = 0.0, midHp = 0.0, midLp = 0.0, prevMidLp = 0.0;
                double sidePrevIn = 0.0, sideHp = 0.0, sideLp = 0.0;

                // 1-pole band-pass (~4000 Hz HP -> ~8000 Hz LP) for consonant sibilance ("s", "t", "f", "sh")
                double sibHpRc = 1.0 / (2.0 * Math.PI * 4000.0);
                double sibHpAlpha = sibHpRc / (sibHpRc + dt);
                double sibLpRc = 1.0 / (2.0 * Math.PI * 8000.0);
                double sibLpAlpha = dt / (sibLpRc + dt);
                double sibPrevIn = 0.0, sibHp = 0.0, sibLp = 0.0;

                double bassEnergy = 0.0;
                double midVocalEnergy = 0.0;
                double sideVocalEnergy = 0.0;
                double sibEnergy = 0.0;
                int zcrCount = 0;
                int framesInBin = 0;
                int lastReportedPct = -1;
                double duration100ns = expectedDurationMs > 0 ? expectedDurationMs * 10000.0 : 0.0;
                byte[] managedBytes = null;

                while (!cancellationToken.IsCancellationRequested)
                {
                    hr = reader.ReadSample(
                        MF_SOURCE_READER_FIRST_AUDIO_STREAM,
                        0,
                        out _,
                        out int streamFlags,
                        out long timestamp100ns,
                        out IMFSample sample);

                    if (hr < 0) break;

                    if (sample != null)
                    {
                        IMFMediaBuffer buffer = null;
                        try
                        {
                            hr = sample.ConvertToContiguousBuffer(out buffer);
                            if (hr >= 0 && buffer != null)
                            {
                                hr = buffer.Lock(out IntPtr dataPtr, out _, out int currentLength);
                                if (hr >= 0 && currentLength > 0)
                                {
                                    try
                                    {
                                        if (managedBytes == null || managedBytes.Length < currentLength)
                                            managedBytes = new byte[Math.Max(currentLength, 16384)];

                                        Marshal.Copy(dataPtr, managedBytes, 0, currentLength);

                                        int totalFloats = currentLength / 4;
                                        int ch = (int)channels;
                                        int frames = totalFloats / ch;

                                        for (int f = 0; f < frames; f++)
                                        {
                                            int baseByte = f * ch * 4;
                                            double mono;
                                            double side = 0.0;
                                            if (ch >= 2)
                                            {
                                                double left = BitConverter.ToSingle(managedBytes, baseByte);
                                                double right = BitConverter.ToSingle(managedBytes, baseByte + 4);
                                                mono = 0.5 * (left + right);
                                                side = 0.5 * (left - right);
                                            }
                                            else
                                            {
                                                mono = BitConverter.ToSingle(managedBytes, baseByte);
                                            }

                                            // Bass-weighted signal
                                            bassLp += bassAlpha * (mono - bassLp);
                                            double bassWeighted = 0.75 * bassLp + 0.25 * mono;
                                            bassEnergy += bassWeighted * bassWeighted;

                                            // Mid (center) vocal-band signal (300 - 3400 Hz)
                                            midHp = vocalHpAlpha * (midHp + mono - midPrevIn);
                                            midPrevIn = mono;
                                            midLp += vocalLpAlpha * (midHp - midLp);
                                            midVocalEnergy += midLp * midLp;

                                            if ((midLp >= 0.0 && prevMidLp < 0.0) || (midLp < 0.0 && prevMidLp >= 0.0))
                                                zcrCount++;
                                            prevMidLp = midLp;

                                            // Side (stereo-panned instruments/reverb) vocal-band signal
                                            if (ch >= 2)
                                            {
                                                sideHp = vocalHpAlpha * (sideHp + side - sidePrevIn);
                                                sidePrevIn = side;
                                                sideLp += vocalLpAlpha * (sideHp - sideLp);
                                                sideVocalEnergy += sideLp * sideLp;
                                            }

                                            // Consonant sibilance band (4000 - 8000 Hz on Mid)
                                            sibHp = sibHpAlpha * (sibHp + mono - sibPrevIn);
                                            sibPrevIn = mono;
                                            sibLp += sibLpAlpha * (sibHp - sibLp);
                                            sibEnergy += sibLp * sibLp;

                                            framesInBin++;

                                            if (framesInBin >= framesPerBin)
                                            {
                                                double midRms = Math.Sqrt(midVocalEnergy / framesInBin);
                                                double sideRms = Math.Sqrt(sideVocalEnergy / framesInBin);
                                                double centerVocal = Math.Max(0.0, midRms - 0.75 * sideRms);

                                                bassEnvelope.Add((float)Math.Sqrt(bassEnergy / framesInBin));
                                                vocalEnvelope.Add((float)centerVocal);
                                                sibilanceEnvelope.Add((float)Math.Sqrt(sibEnergy / framesInBin));
                                                zcrEnvelope.Add((float)zcrCount / framesInBin);

                                                bassEnergy = 0.0;
                                                midVocalEnergy = 0.0;
                                                sideVocalEnergy = 0.0;
                                                sibEnergy = 0.0;
                                                zcrCount = 0;
                                                framesInBin = 0;
                                            }
                                        }
                                    }
                                    finally
                                    {
                                        buffer.Unlock();
                                    }
                                }
                            }
                        }
                        finally
                        {
                            if (buffer != null) Marshal.ReleaseComObject(buffer);
                            Marshal.ReleaseComObject(sample);
                        }

                        if (duration100ns > 0 && reportProgressPercent != null)
                        {
                            int pct = Math.Max(0, Math.Min(99, (int)Math.Round((timestamp100ns / duration100ns) * 100.0)));
                            if (pct >= lastReportedPct + 4 || lastReportedPct < 0)
                            {
                                lastReportedPct = pct;
                                reportProgressPercent(pct);
                            }
                        }
                    }

                    if ((streamFlags & MF_SOURCE_READERF_ENDOFSTREAM) != 0)
                        break;
                }

                if (cancellationToken.IsCancellationRequested)
                    return null;

                if (framesInBin > 0)
                {
                    double midRms = Math.Sqrt(midVocalEnergy / framesInBin);
                    double sideRms = Math.Sqrt(sideVocalEnergy / framesInBin);
                    bassEnvelope.Add((float)Math.Sqrt(bassEnergy / framesInBin));
                    vocalEnvelope.Add((float)Math.Max(0.0, midRms - 0.75 * sideRms));
                    sibilanceEnvelope.Add((float)Math.Sqrt(sibEnergy / framesInBin));
                    zcrEnvelope.Add((float)zcrCount / framesInBin);
                }

                reportProgressPercent?.Invoke(100);
                if (bassEnvelope.Count < 64) return null;

                int actualDurationMs = expectedDurationMs > 2000 ? expectedDurationMs : bassEnvelope.Count * binMs;
                return new AudioAnalysisData(
                    bassEnvelope.ToArray(),
                    vocalEnvelope.ToArray(),
                    binMs,
                    actualDurationMs,
                    sibilanceEnvelope.ToArray(),
                    zcrEnvelope.ToArray());
            }
            catch
            {
                return null;
            }
            finally
            {
                if (actualType != null) Marshal.ReleaseComObject(actualType);
                if (partialType != null) Marshal.ReleaseComObject(partialType);
                if (reader != null) Marshal.ReleaseComObject(reader);
                if (mfStarted)
                {
                    try { MFShutdown(); } catch { }
                }
            }
        }

        [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("2cd2d921-c447-44a7-a13c-4adabfc247e3")]
        private interface IMFAttributes
        {
            [PreserveSig] int GetItem([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, IntPtr pValue);
            [PreserveSig] int GetItemType([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, out int pType);
            [PreserveSig] int CompareItem([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, IntPtr value, [MarshalAs(UnmanagedType.Bool)] out bool pbResult);
            [PreserveSig] int Compare(IMFAttributes pTheirs, int matchType, [MarshalAs(UnmanagedType.Bool)] out bool pbResult);
            [PreserveSig] int GetUINT32([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, out uint punValue);
            [PreserveSig] int GetUINT64([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, out ulong punValue);
            [PreserveSig] int GetDouble([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, out double pfValue);
            [PreserveSig] int GetGUID([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, out Guid pguidValue);
            [PreserveSig] int GetStringLength([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, out uint pcchLength);
            [PreserveSig] int GetString([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, IntPtr pwszValue, uint cchBufSize, out uint pcchLength);
            [PreserveSig] int GetAllocatedString([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, out IntPtr ppwszValue, out uint pcchLength);
            [PreserveSig] int GetBlobSize([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, out uint pcbBlobSize);
            [PreserveSig] int GetBlob([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, IntPtr pBuf, uint cbBufSize, out uint pcbBlobSize);
            [PreserveSig] int GetAllocatedBlob([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, out IntPtr ppBuf, out uint pcbSize);
            [PreserveSig] int GetUnknown([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, [In, MarshalAs(UnmanagedType.LPStruct)] Guid riid, out IntPtr ppv);
            [PreserveSig] int SetItem([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, IntPtr value);
            [PreserveSig] int DeleteItem([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey);
            [PreserveSig] int DeleteAllItems();
            [PreserveSig] int SetUINT32([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, uint unValue);
            [PreserveSig] int SetUINT64([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, ulong unValue);
            [PreserveSig] int SetDouble([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, double fValue);
            [PreserveSig] int SetGUID([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, [In, MarshalAs(UnmanagedType.LPStruct)] Guid guidValue);
            [PreserveSig] int SetString([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, [In, MarshalAs(UnmanagedType.LPWStr)] string wszValue);
            [PreserveSig] int SetBlob([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, IntPtr pBuf, uint cbBufSize);
            [PreserveSig] int SetUnknown([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, [MarshalAs(UnmanagedType.IUnknown)] object pUnknown);
            [PreserveSig] int LockStore();
            [PreserveSig] int UnlockStore();
            [PreserveSig] int GetCount(out uint pcItems);
            [PreserveSig] int GetItemByIndex(uint unIndex, out Guid pguidKey, IntPtr pValue);
            [PreserveSig] int CopyAllItems(IMFAttributes pDest);
        }

        [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("44ae0fa8-ea31-4109-8d2e-4cae4997c555")]
        private interface IMFMediaType : IMFAttributes
        {
            // Inherited IMFAttributes slots must be redeclared in COM interop inheritance
            [PreserveSig] new int GetItem([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, IntPtr pValue);
            [PreserveSig] new int GetItemType([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, out int pType);
            [PreserveSig] new int CompareItem([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, IntPtr value, [MarshalAs(UnmanagedType.Bool)] out bool pbResult);
            [PreserveSig] new int Compare(IMFAttributes pTheirs, int matchType, [MarshalAs(UnmanagedType.Bool)] out bool pbResult);
            [PreserveSig] new int GetUINT32([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, out uint punValue);
            [PreserveSig] new int GetUINT64([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, out ulong punValue);
            [PreserveSig] new int GetDouble([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, out double pfValue);
            [PreserveSig] new int GetGUID([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, out Guid pguidValue);
            [PreserveSig] new int GetStringLength([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, out uint pcchLength);
            [PreserveSig] new int GetString([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, IntPtr pwszValue, uint cchBufSize, out uint pcchLength);
            [PreserveSig] new int GetAllocatedString([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, out IntPtr ppwszValue, out uint pcchLength);
            [PreserveSig] new int GetBlobSize([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, out uint pcbBlobSize);
            [PreserveSig] new int GetBlob([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, IntPtr pBuf, uint cbBufSize, out uint pcbBlobSize);
            [PreserveSig] new int GetAllocatedBlob([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, out IntPtr ppBuf, out uint pcbSize);
            [PreserveSig] new int GetUnknown([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, [In, MarshalAs(UnmanagedType.LPStruct)] Guid riid, out IntPtr ppv);
            [PreserveSig] new int SetItem([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, IntPtr value);
            [PreserveSig] new int DeleteItem([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey);
            [PreserveSig] new int DeleteAllItems();
            [PreserveSig] new int SetUINT32([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, uint unValue);
            [PreserveSig] new int SetUINT64([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, ulong unValue);
            [PreserveSig] new int SetDouble([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, double fValue);
            [PreserveSig] new int SetGUID([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, [In, MarshalAs(UnmanagedType.LPStruct)] Guid guidValue);
            [PreserveSig] new int SetString([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, [In, MarshalAs(UnmanagedType.LPWStr)] string wszValue);
            [PreserveSig] new int SetBlob([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, IntPtr pBuf, uint cbBufSize);
            [PreserveSig] new int SetUnknown([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, [MarshalAs(UnmanagedType.IUnknown)] object pUnknown);
            [PreserveSig] new int LockStore();
            [PreserveSig] new int UnlockStore();
            [PreserveSig] new int GetCount(out uint pcItems);
            [PreserveSig] new int GetItemByIndex(uint unIndex, out Guid pguidKey, IntPtr pValue);
            [PreserveSig] new int CopyAllItems(IMFAttributes pDest);

            [PreserveSig] int GetMajorType(out Guid pguidMajorType);
        }

        [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("c40a00f2-b93a-4d80-ae8c-5a1c634f58e4")]
        private interface IMFSample : IMFAttributes
        {
            [PreserveSig] new int GetItem([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, IntPtr pValue);
            [PreserveSig] new int GetItemType([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, out int pType);
            [PreserveSig] new int CompareItem([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, IntPtr value, [MarshalAs(UnmanagedType.Bool)] out bool pbResult);
            [PreserveSig] new int Compare(IMFAttributes pTheirs, int matchType, [MarshalAs(UnmanagedType.Bool)] out bool pbResult);
            [PreserveSig] new int GetUINT32([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, out uint punValue);
            [PreserveSig] new int GetUINT64([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, out ulong punValue);
            [PreserveSig] new int GetDouble([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, out double pfValue);
            [PreserveSig] new int GetGUID([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, out Guid pguidValue);
            [PreserveSig] new int GetStringLength([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, out uint pcchLength);
            [PreserveSig] new int GetString([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, IntPtr pwszValue, uint cchBufSize, out uint pcchLength);
            [PreserveSig] new int GetAllocatedString([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, out IntPtr ppwszValue, out uint pcchLength);
            [PreserveSig] new int GetBlobSize([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, out uint pcbBlobSize);
            [PreserveSig] new int GetBlob([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, IntPtr pBuf, uint cbBufSize, out uint pcbBlobSize);
            [PreserveSig] new int GetAllocatedBlob([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, out IntPtr ppBuf, out uint pcbSize);
            [PreserveSig] new int GetUnknown([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, [In, MarshalAs(UnmanagedType.LPStruct)] Guid riid, out IntPtr ppv);
            [PreserveSig] new int SetItem([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, IntPtr value);
            [PreserveSig] new int DeleteItem([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey);
            [PreserveSig] new int DeleteAllItems();
            [PreserveSig] new int SetUINT32([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, uint unValue);
            [PreserveSig] new int SetUINT64([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, ulong unValue);
            [PreserveSig] new int SetDouble([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, double fValue);
            [PreserveSig] new int SetGUID([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, [In, MarshalAs(UnmanagedType.LPStruct)] Guid guidValue);
            [PreserveSig] new int SetString([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, [In, MarshalAs(UnmanagedType.LPWStr)] string wszValue);
            [PreserveSig] new int SetBlob([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, IntPtr pBuf, uint cbBufSize);
            [PreserveSig] new int SetUnknown([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, [MarshalAs(UnmanagedType.IUnknown)] object pUnknown);
            [PreserveSig] new int LockStore();
            [PreserveSig] new int UnlockStore();
            [PreserveSig] new int GetCount(out uint pcItems);
            [PreserveSig] new int GetItemByIndex(uint unIndex, out Guid pguidKey, IntPtr pValue);
            [PreserveSig] new int CopyAllItems(IMFAttributes pDest);

            [PreserveSig] int GetSampleFlags(out uint pdwSampleFlags);
            [PreserveSig] int SetSampleFlags(uint dwSampleFlags);
            [PreserveSig] int GetSampleTime(out long phnsSampleTime);
            [PreserveSig] int SetSampleTime(long hnsSampleTime);
            [PreserveSig] int GetSampleDuration(out long phnsSampleDuration);
            [PreserveSig] int SetSampleDuration(long hnsSampleDuration);
            [PreserveSig] int GetBufferCount(out uint pdwBufferCount);
            [PreserveSig] int GetBufferByIndex(uint dwIndex, out IMFMediaBuffer ppBuffer);
            [PreserveSig] int ConvertToContiguousBuffer(out IMFMediaBuffer ppBuffer);
        }

        [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("045fa593-8799-42b8-bc8d-8968c6453507")]
        private interface IMFMediaBuffer
        {
            [PreserveSig] int Lock(out IntPtr ppbBuffer, out int pcbMaxLength, out int pcbCurrentLength);
            [PreserveSig] int Unlock();
            [PreserveSig] int GetCurrentLength(out int pcbCurrentLength);
            [PreserveSig] int SetCurrentLength(int cbCurrentLength);
            [PreserveSig] int GetMaxLength(out int pcbMaxLength);
        }

        [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("70ae66f2-c809-4e4f-8915-bdcb406b7993")]
        private interface IMFSourceReader
        {
            [PreserveSig] int GetStreamSelection(int dwStreamIndex, [MarshalAs(UnmanagedType.Bool)] out bool pfSelected);
            [PreserveSig] int SetStreamSelection(int dwStreamIndex, [MarshalAs(UnmanagedType.Bool)] bool fSelected);
            [PreserveSig] int GetNativeMediaType(int dwStreamIndex, int dwMediaTypeIndex, out IMFMediaType ppMediaType);
            [PreserveSig] int GetCurrentMediaType(int dwStreamIndex, out IMFMediaType ppMediaType);
            [PreserveSig] int SetCurrentMediaType(int dwStreamIndex, IntPtr pdwReserved, IMFMediaType pMediaType);
            [PreserveSig] int SetCurrentPosition([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidTimeFormat, IntPtr varPosition);
            [PreserveSig] int ReadSample(int dwStreamIndex, int dwControlFlags, out int pdwActualStreamIndex, out int pdwStreamFlags, out long pllTimestamp, out IMFSample ppSample);
            [PreserveSig] int Flush(int dwStreamIndex);
            [PreserveSig] int GetServiceForStream(int dwStreamIndex, [In, MarshalAs(UnmanagedType.LPStruct)] Guid guidService, [In, MarshalAs(UnmanagedType.LPStruct)] Guid riid, out IntPtr ppvObject);
            [PreserveSig] int GetPresentationAttribute(int dwStreamIndex, [In, MarshalAs(UnmanagedType.LPStruct)] Guid guidAttribute, IntPtr pvarAttribute);
        }
    }
}
