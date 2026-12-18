using static SuperDecoder.DigitalDsp;

namespace SuperDecoder;

// Streaming signal analyzer feeding the telemetry spectrum and per-family hints.
// Runs on the decoder worker; every buffer is preallocated and reused so steady-state
// analysis performs no managed allocations.
internal sealed class SignalAnalyzer
{
    private const int FftSize = 512;
    private const int Bins = FftSize / 2; // 256 bins covering 0..6 kHz at 12 kHz sample rate
    private const int HopSize = 256;
    private const int FamilyCount = 7;
    private const int HistoryFrames = 96;
    private const int StaleActiveAgeFrames = 72; // ~1.54 s without an active frame
    private const int MaxPeaks = 8;
    private const float SpectrumFloorDb = -160f;
    private const double NeutralScore = 0.5;
    private const double BinHz = SampleRate / FftSize;
    private const double PeakMarginLinear = 1.9952623149688795; // 10^(3/10) (+3 dB above gate)
    private const double MinTonalConcentration = 0.14;

    private static readonly double[] Window = CreateHannWindow();
    private static readonly double WindowSumSq = ComputeSumSq(Window);
    private static readonly double PowerNorm = 2.0 / (FftSize * WindowSumSq);
    private static readonly double HalfPowerNorm = PowerNorm * 0.5;
    private static readonly int[] BitRev = CreateBitRevTable();
    private static readonly double[] TwiddleRe = CreateTwiddleTable(isSin: false);
    private static readonly double[] TwiddleIm = CreateTwiddleTable(isSin: true);

    private readonly Tuning tuning;
    private readonly Telemetry telemetry;
    private readonly float[] ring = new float[FftSize];
    private readonly double[] re = new double[FftSize];
    private readonly double[] im = new double[FftSize];
    private readonly float[] spectrumDb = new float[Bins];
    private readonly double[] powers = new double[Bins];
    private readonly double[] scores = new double[FamilyCount];
    private readonly double[] peakFreqs = new double[MaxPeaks];
    private readonly double[] peakPowers = new double[MaxPeaks];

    // Rolling per-frame summary: frame power plus up to three strongest peaks and DTMF flag.
    private readonly double[] historyPower = new double[HistoryFrames];
    private readonly double[] historyFreq1 = new double[HistoryFrames];
    private readonly double[] historyFreq2 = new double[HistoryFrames];
    private readonly double[] historyFreq3 = new double[HistoryFrames];
    private readonly double[] historyRel1 = new double[HistoryFrames];
    private readonly double[] historyRel2 = new double[HistoryFrames];
    private readonly double[] historyRel3 = new double[HistoryFrames];
    private readonly byte[] historyDtmf = new byte[HistoryFrames];

    private double cachedRawGateDb = double.NaN;
    private double cachedGateDb;
    private double cachedGatePower;
    private double cachedPeakPowerThreshold;
    private double cachedGateEnergyThreshold;
    private float cachedSpectrumGateFloor;

    private int historyIndex;
    private int historyCount;
    private int consecutiveIdleFrames;
    private int writeIndex;
    private int samplesSinceFft;

    public SignalAnalyzer(Tuning? tuning, Telemetry telemetry)
    {
        this.tuning = tuning ?? new Tuning();
        this.telemetry = telemetry ?? throw new ArgumentNullException(nameof(telemetry));

        RefreshGateConstants();
        Array.Fill(spectrumDb, SpectrumFloorDb);
        Array.Fill(scores, NeutralScore);
    }

    private static double[] CreateHannWindow()
    {
        var w = new double[FftSize];
        for (int i = 0; i < FftSize; i++)
        {
            w[i] = 0.5 - 0.5 * Math.Cos(TwoPi * i / (FftSize - 1));
        }

        return w;
    }

    private static double ComputeSumSq(double[] values)
    {
        double acc = 0.0;
        for (int i = 0; i < values.Length; i++)
        {
            acc += values[i] * values[i];
        }

        return acc;
    }

    private static int[] CreateBitRevTable()
    {
        var table = new int[FftSize];
        int j = 0;
        for (int i = 1; i < FftSize; i++)
        {
            int bit = FftSize >> 1;
            while ((j & bit) != 0)
            {
                j ^= bit;
                bit >>= 1;
            }

            j ^= bit;
            table[i] = j;
        }

        return table;
    }

    private static double[] CreateTwiddleTable(bool isSin)
    {
        var table = new double[Bins];
        for (int k = 0; k < Bins; k++)
        {
            double angle = -TwoPi * k / FftSize;
            table[k] = isSin ? Math.Sin(angle) : Math.Cos(angle);
        }

        return table;
    }

    private void RefreshGateConstants()
    {
        double raw = tuning.GateDb;
        if (raw == cachedRawGateDb)
        {
            return;
        }

        cachedRawGateDb = raw;
        cachedGateDb = double.IsFinite(raw) ? Math.Clamp(raw, -120.0, -20.0) : -70.0;
        cachedGatePower = Math.Pow(10.0, cachedGateDb / 10.0);
        cachedPeakPowerThreshold = cachedGatePower * PeakMarginLinear;
        cachedGateEnergyThreshold = cachedGatePower * WindowSumSq;
        cachedSpectrumGateFloor = (float)Math.Max(SpectrumFloorDb, cachedGateDb);
    }

    public void Push(ReadOnlySpan<float> samples)
    {
        int pos = 0;
        while (pos < samples.Length)
        {
            int toHop = HopSize - samplesSinceFft;
            int toWrap = FftSize - writeIndex;
            int count = Math.Min(samples.Length - pos, Math.Min(toHop, toWrap));
            for (int i = 0; i < count; i++)
            {
                float v = samples[pos + i];
                ring[writeIndex + i] = float.IsFinite(v) ? v : 0f;
            }

            pos += count;
            writeIndex += count;
            if (writeIndex == FftSize) writeIndex = 0;

            samplesSinceFft += count;
            if (samplesSinceFft == HopSize)
            {
                samplesSinceFft = 0;
                Analyze();
            }
        }
    }

    private void Analyze()
    {
        RefreshGateConstants();

        double energy = 0.0;
        for (int i = 0; i < FftSize; i++)
        {
            double s = ring[i];
            energy += s * s;
        }

        double meanPower = energy / FftSize;
        if (meanPower <= 1e-14 || energy < cachedGateEnergyThreshold)
        {
            Array.Fill(spectrumDb, meanPower <= 1e-14 ? SpectrumFloorDb : cachedSpectrumGateFloor);
            Array.Fill(scores, NeutralScore);
            RecordIdleFrame();
            telemetry.Spectrum(spectrumDb, scores);
            return;
        }

        // Load rolling window in chronological order, apply Hann window, and bit-reverse in one pass.
        int first = writeIndex;
        int tail = FftSize - first;
        for (int i = 0; i < tail; i++)
        {
            re[BitRev[i]] = ring[first + i] * Window[i];
        }

        for (int i = 0; i < first; i++)
        {
            int n = tail + i;
            re[BitRev[n]] = ring[i] * Window[n];
        }

        Array.Clear(im);
        RunFft512();

        double gatePower = cachedGatePower;
        float gateFloor = cachedSpectrumGateFloor;
        double totalActive = 0.0;
        int activeBins = 0;

        for (int k = 0; k < Bins; k++)
        {
            double magSq = re[k] * re[k] + im[k] * im[k];
            // The Nyquist bin (256) is outside the displayed range 0..255.
            double p = k == 0 ? magSq * HalfPowerNorm : magSq * PowerNorm;
            powers[k] = p;
            if (p < gatePower)
            {
                spectrumDb[k] = gateFloor;
            }
            else
            {
                double db = 10.0 * Math.Log10(p);
                spectrumDb[k] = (float)Math.Clamp(db, -160.0, 60.0);
                totalActive += p;
                activeBins++;
            }
        }

        if (activeBins == 0 || totalActive <= 0.0)
        {
            Array.Fill(scores, NeutralScore);
            RecordIdleFrame();
            telemetry.Spectrum(spectrumDb, scores);
            return;
        }

        int peakCount = FindPeaks(cachedPeakPowerThreshold);
        if (peakCount == 0)
        {
            Array.Fill(scores, NeutralScore);
            RecordIdleFrame();
            telemetry.Spectrum(spectrumDb, scores);
            return;
        }

        consecutiveIdleFrames = 0;
        bool currentDtmf = IsDtmfPeakPair(peakCount, totalActive);
        RecordHistoryFrame(meanPower, peakCount, totalActive, currentDtmf);
        ClassifyFamilyScores(peakCount, totalActive, activeBins, currentDtmf);
        telemetry.Spectrum(spectrumDb, scores);
    }

    private void RunFft512()
    {
        // Stage 1 (len = 2): imaginary part is still zero, twiddle is (1, 0).
        for (int i = 0; i < FftSize; i += 2)
        {
            double a = re[i];
            double b = re[i + 1];
            re[i] = a + b;
            re[i + 1] = a - b;
        }

        for (int len = 4; len <= FftSize; len <<= 1)
        {
            int half = len >> 1;
            int step = FftSize / len;
            for (int i = 0; i < FftSize; i += len)
            {
                int tw = 0;
                for (int k = 0; k < half; k++, tw += step)
                {
                    int u = i + k;
                    int v = u + half;
                    double wRe = TwiddleRe[tw];
                    double wIm = TwiddleIm[tw];
                    double rv = re[v];
                    double iv = im[v];
                    double tRe = wRe * rv - wIm * iv;
                    double tIm = wRe * iv + wIm * rv;
                    re[v] = re[u] - tRe;
                    im[v] = im[u] - tIm;
                    re[u] += tRe;
                    im[u] += tIm;
                }
            }
        }
    }

    private void RecordIdleFrame()
    {
        if (consecutiveIdleFrames < HistoryFrames)
        {
            consecutiveIdleFrames++;
        }

        if (consecutiveIdleFrames >= HistoryFrames)
        {
            historyCount = 0;
            historyIndex = 0;
        }
        else
        {
            RecordHistoryFrame(0.0, 0, 0.0);
        }
    }

    private int FindPeaks(double minPeakPower)
    {
        int count = 0;
        Span<bool> used = stackalloc bool[Bins];
        for (int p = 0; p < MaxPeaks; p++)
        {
            int best = -1;
            double bestPower = 0.0;
            for (int k = 2; k < Bins - 2; k++)
            {
                if (used[k]) continue;
                double v = powers[k];
                if (v < minPeakPower || v <= bestPower) continue;
                if (v < powers[k - 1] || v < powers[k + 1]) continue;
                best = k;
                bestPower = v;
            }

            if (best < 0) break;
            for (int k = Math.Max(0, best - 2); k <= Math.Min(Bins - 1, best + 2); k++) used[k] = true;

            double delta = ParabolicPeakOffset(powers[best - 1], powers[best], powers[best + 1]);
            peakFreqs[count] = (best + delta) * BinHz;
            peakPowers[count] = bestPower;
            count++;
        }

        return count;
    }

    private static bool Near(double hz, double target, double tol) => Math.Abs(hz - target) <= tol;

    private static bool IsDtmfRow(double hz) =>
        Near(hz, 697, 22) || Near(hz, 770, 22) || Near(hz, 852, 22) || Near(hz, 941, 22);

    private static bool IsDtmfCol(double hz) =>
        Near(hz, 1209, 22) || Near(hz, 1336, 22) || Near(hz, 1477, 22) || Near(hz, 1633, 22);

    private bool IsDtmfPeakPair(int peakCount, double totalActive)
    {
        if (peakCount < 2 || totalActive <= 0.0) return false;
        int limit = Math.Min(peakCount, 4);
        for (int i = 0; i < limit; i++)
        {
            for (int j = i + 1; j < limit; j++)
            {
                double pi = peakPowers[i] / totalActive;
                double pj = peakPowers[j] / totalActive;
                if (pi < 0.08 || pj < 0.08) continue;
                if (Math.Max(pi, pj) > Math.Min(pi, pj) * 4.5) continue;
                double fi = peakFreqs[i];
                double fj = peakFreqs[j];
                if ((IsDtmfRow(fi) && IsDtmfCol(fj)) || (IsDtmfRow(fj) && IsDtmfCol(fi)))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private void RecordHistoryFrame(double power, int peakCount, double totalActive, bool dtmf = false)
    {
        historyPower[historyIndex] = power;
        historyFreq1[historyIndex] = peakCount > 0 ? peakFreqs[0] : 0.0;
        historyFreq2[historyIndex] = peakCount > 1 ? peakFreqs[1] : 0.0;
        historyFreq3[historyIndex] = peakCount > 2 ? peakFreqs[2] : 0.0;
        historyRel1[historyIndex] = peakCount > 0 && totalActive > 0.0 ? Math.Clamp(peakPowers[0] / totalActive, 0.0, 1.0) : 0.0;
        historyRel2[historyIndex] = peakCount > 1 && totalActive > 0.0 ? Math.Clamp(peakPowers[1] / totalActive, 0.0, 1.0) : 0.0;
        historyRel3[historyIndex] = peakCount > 2 && totalActive > 0.0 ? Math.Clamp(peakPowers[2] / totalActive, 0.0, 1.0) : 0.0;
        historyDtmf[historyIndex] = dtmf ? (byte)1 : (byte)0;
        historyIndex++;
        if (historyIndex >= HistoryFrames) historyIndex = 0;
        if (historyCount < HistoryFrames) historyCount++;
    }

    private void ClassifyFamilyScores(int peakCount, double totalActive, int activeBins, bool currentDtmf)
    {
        // Neutral baseline keeps unseen/noisy frames from penalizing detections.
        double sstv = 0.5, fax = 0.5, cw = 0.5, rtty = 0.5, bpsk = 0.5, ax25 = 0.5, dtmf = 0.5;

        if (peakCount == 0 || totalActive <= 0.0 || activeBins == 0)
        {
            for (int i = 0; i < FamilyCount; i++) scores[i] = 0.5;
            return;
        }

        if (currentDtmf)
        {
            dtmf = 0.88;
        }

        if (historyCount >= 2 && ClassifyTemporal(ref sstv, ref fax, ref cw, ref rtty, ref bpsk, ref ax25, ref dtmf))
        {
            scores[0] = ClampScore(sstv);
            scores[1] = ClampScore(fax);
            scores[2] = ClampScore(cw);
            scores[3] = ClampScore(rtty);
            scores[4] = ClampScore(bpsk);
            scores[5] = ClampScore(ax25);
            scores[6] = ClampScore(dtmf);
            return;
        }

        // Very short streams: fall back to the current frame's peak relations.
        double strongest = peakPowers[0];
        double dominance = strongest / Math.Max(1e-20, totalActive);
        if (dominance < MinTonalConcentration)
        {
            for (int i = 0; i < FamilyCount; i++) scores[i] = NeutralScore;
            if (currentDtmf) scores[6] = ClampScore(dtmf);
            return;
        }

        double secondRatio = peakCount > 1 ? peakPowers[1] / Math.Max(1e-20, strongest) : 0.0;
        double f0 = peakFreqs[0];
        double f1 = peakCount > 1 ? peakFreqs[1] : 0.0;
        double low = Math.Min(f0, f1);
        double high = Math.Max(f0, f1);
        double shift = high - low;

        if (peakCount >= 2 && secondRatio >= 0.25 && low >= 850 && high <= 3150 &&
            (Near(shift, 170, 25) || Near(shift, 425, 30) || Near(shift, 850, 40)))
        {
            rtty = 0.80;
        }

        if (peakCount >= 2 &&
            ((Near(f0, 1200, 55) && Near(f1, 2200, 55)) || (Near(f1, 1200, 55) && Near(f0, 2200, 55))) &&
            secondRatio >= 0.02)
        {
            ax25 = 0.82;
        }

        if (f0 >= 240 && f0 <= 1420 && dominance >= 0.45 && peakCount <= 2)
        {
            cw = 0.62;
        }

        if (f0 >= 880 && f0 <= 1120)
        {
            for (int p = 1; p < Math.Min(peakCount, 4); p++)
            {
                double df = Math.Abs(peakFreqs[p] - f0);
                if (df >= 20 && df <= 160 && peakPowers[p] >= 0.05 * strongest)
                {
                    bpsk = 0.68;
                    break;
                }
            }
        }

        if (peakCount >= 3)
        {
            int subcarrierPeaks = 0;
            for (int p = 0; p < peakCount; p++)
            {
                if (peakFreqs[p] >= 1000 && peakFreqs[p] <= 2450) subcarrierPeaks++;
            }

            if (subcarrierPeaks >= 2)
            {
                sstv = 0.62;
                fax = 0.62;
            }
        }

        scores[0] = ClampScore(sstv);
        scores[1] = ClampScore(fax);
        scores[2] = ClampScore(cw);
        scores[3] = ClampScore(rtty);
        scores[4] = ClampScore(bpsk);
        scores[5] = ClampScore(ax25);
        scores[6] = ClampScore(dtmf);
    }

    private bool ClassifyTemporal(
        ref double sstv,
        ref double fax,
        ref double cw,
        ref double rtty,
        ref double bpsk,
        ref double ax25,
        ref double dtmf)
    {
        const int MaxClusters = 12;
        Span<double> clusterFreq = stackalloc double[MaxClusters];
        Span<double> clusterWeight = stackalloc double[MaxClusters];
        int clusterCount = 0;
        double totalWeight = 0.0;
        double maxPower = 0.0;
        double sumPower = 0.0;
        int dtmfFrames = 0;

        for (int i = 0; i < historyCount; i++)
        {
            int idx = historyIndex - 1 - i;
            if (idx < 0) idx += HistoryFrames;
            double p = historyPower[idx];
            if (p > maxPower) maxPower = p;
            sumPower += p;
            if (historyDtmf[idx] != 0) dtmfFrames++;
        }

        if (maxPower <= 0.0)
        {
            return false;
        }

        double activeThreshold = Math.Max(maxPower * 0.02, cachedGatePower * 4.0);
        double keyingThreshold = Math.Max(maxPower * 0.25, activeThreshold);
        int activeFrames = 0;
        int newestActiveAge = int.MaxValue;
        double activePowerSum = 0.0;
        int envelopeTransitions = 0;
        bool prevKeyed = false;
        bool hasPrevKeyed = false;

        for (int i = 0; i < historyCount; i++)
        {
            int idx = historyIndex - 1 - i;
            if (idx < 0) idx += HistoryFrames;
            double p = historyPower[idx];
            bool keyed = p >= keyingThreshold;
            if (hasPrevKeyed && keyed != prevKeyed)
            {
                envelopeTransitions++;
            }

            prevKeyed = keyed;
            hasPrevKeyed = true;

            if (p < activeThreshold)
            {
                continue;
            }

            if (newestActiveAge == int.MaxValue)
            {
                newestActiveAge = i;
            }

            activeFrames++;
            activePowerSum += p;

            AddPeakCluster(historyFreq1[idx], historyRel1[idx], clusterFreq, clusterWeight, ref clusterCount, ref totalWeight, MaxClusters);
            AddPeakCluster(historyFreq2[idx], historyRel2[idx], clusterFreq, clusterWeight, ref clusterCount, ref totalWeight, MaxClusters);
            AddPeakCluster(historyFreq3[idx], historyRel3[idx], clusterFreq, clusterWeight, ref clusterCount, ref totalWeight, MaxClusters);
        }

        if (activeFrames == 0 || newestActiveAge >= StaleActiveAgeFrames)
        {
            return true;
        }

        if (clusterCount == 0 || totalWeight <= 0.0 || totalWeight < activeFrames * MinTonalConcentration)
        {
            return true;
        }

        // Sort clusters by descending weight.
        for (int a = 0; a < clusterCount - 1; a++)
        {
            for (int b = a + 1; b < clusterCount; b++)
            {
                if (clusterWeight[b] > clusterWeight[a])
                {
                    (clusterWeight[a], clusterWeight[b]) = (clusterWeight[b], clusterWeight[a]);
                    (clusterFreq[a], clusterFreq[b]) = (clusterFreq[b], clusterFreq[a]);
                }
            }
        }

        double f0 = clusterFreq[0];
        double share0 = clusterWeight[0] / totalWeight;
        double activity = activeFrames / (double)Math.Max(1, historyCount);
        double averagePower = sumPower / Math.Max(1, historyCount);
        double crest = maxPower / Math.Max(averagePower, 1e-30);
        double activeAverage = activePowerSum / Math.Max(1, activeFrames);
        double activeCrest = maxPower / Math.Max(activeAverage, 1e-30);

        // DTMF: row+column pairs occurred in the recent window (or in the current frame).
        if (dtmfFrames >= 1 && (dtmfFrames >= 2 || dtmfFrames >= historyCount * 0.08))
        {
            dtmf = Math.Max(dtmf, 0.88);
        }

        int significantClusters = 0;
        for (int c = 0; c < clusterCount; c++)
        {
            if (clusterWeight[c] >= totalWeight * 0.06) significantClusters++;
        }

        // RTTY: exactly two dominant frequency clusters separated by a standard FSK shift.
        int rttyA = -1, rttyB = -1;
        double rttyCombined = 0.0;
        for (int a = 0; a < clusterCount && a < 8; a++)
        {
            for (int b = a + 1; b < clusterCount && b < 8; b++)
            {
                double fa = clusterFreq[a];
                double fb = clusterFreq[b];
                double low = Math.Min(fa, fb);
                double high = Math.Max(fa, fb);
                double shift = high - low;
                if (low < 750 || high > 3300) continue;
                if (!(Near(shift, 170, 24) || Near(shift, 425, 30) || Near(shift, 850, 40))) continue;
                double wa = clusterWeight[a];
                double wb = clusterWeight[b];
                double ratio = Math.Min(wa, wb) / Math.Max(wa, wb);
                if (ratio < 0.15) continue;
                double combined = wa + wb;
                if (combined > rttyCombined)
                {
                    rttyCombined = combined;
                    rttyA = a;
                    rttyB = b;
                }
            }
        }

        bool rttyPair = rttyA >= 0 && significantClusters <= 2 && rttyCombined >= totalWeight * 0.55;
        if (rttyPair)
        {
            rtty = 0.84;
            double fa = clusterFreq[rttyA];
            double fb = clusterFreq[rttyB];
            if (Near(Math.Min(fa, fb), 2125, 140) || Near(Math.Max(fa, fb), 2295, 140) ||
                Near(Math.Min(fa, fb), 1700, 150) && Near(Math.Max(fa, fb), 2125, 150))
            {
                rtty = 0.87;
            }
        }

        // AX.25 Bell 202: energy at 2200 Hz with a smaller but distinct 1200 Hz component.
        int ax25High = -1, ax25Low = -1;
        for (int c = 0; c < clusterCount; c++)
        {
            if (ax25High < 0 && Near(clusterFreq[c], 2200, 60)) ax25High = c;
            if (ax25Low < 0 && Near(clusterFreq[c], 1200, 65)) ax25Low = c;
        }

        bool ax25Pair = ax25High >= 0 && ax25Low >= 0 &&
            clusterWeight[ax25Low] >= clusterWeight[ax25High] * 0.008 &&
            clusterWeight[ax25High] + clusterWeight[ax25Low] >= totalWeight * 0.30;
        if (ax25Pair)
        {
            ax25 = 0.88;
        }

        int subcarrierClusters = 0;
        int strongSubcarrierClusters = 0;
        double syncClusterShare = 0.0;
        double faxExtremeShare = 0.0;
        bool hasFaxBlack = false;
        bool hasFaxWhite = false;
        double highSubcarrierShare = 0.0;
        for (int c = 0; c < clusterCount; c++)
        {
            double freq = clusterFreq[c];
            double share = clusterWeight[c] / totalWeight;
            if (freq >= 1000 && freq <= 2450 && share >= 0.015)
            {
                subcarrierClusters++;
                highSubcarrierShare += share;
                if (share >= 0.035) strongSubcarrierClusters++;
            }

            if (freq >= 1080 && freq <= 1380)
            {
                syncClusterShare += share;
            }

            if (share >= 0.05)
            {
                if (Near(freq, 1500, 90))
                {
                    hasFaxBlack = true;
                    faxExtremeShare += share;
                }
                else if (Near(freq, 2300, 90))
                {
                    hasFaxWhite = true;
                    faxExtremeShare += share;
                }
            }
        }

        // CW: one stable narrow keyed carrier, with repeated off gaps or envelope swing.
        bool cwHigh = false;
        bool envelopeKeyed = envelopeTransitions >= 2 &&
            (activity < 0.97 || crest > 1.30 || (activity < 1.0 && activeCrest > 1.18));
        if (!rttyPair && !ax25Pair && f0 >= 240 && f0 <= 1420 && share0 >= 0.50 &&
            significantClusters <= 2 && envelopeKeyed && dtmf < 0.7)
        {
            cw = 0.84;
            cwHigh = true;
        }

        // BPSK: constant-envelope carrier near 1000 Hz with symmetric phase-keying sidebands.
        bool bpskCandidate = false;
        if (!cwHigh && !rttyPair && !ax25Pair && dtmf < 0.7 && activity >= 0.85 && crest <= 1.35 &&
            f0 >= 820 && f0 <= 1180)
        {
            for (int c = 1; c < clusterCount; c++)
            {
                double df = Math.Abs(clusterFreq[c] - f0);
                double share = clusterWeight[c] / totalWeight;
                if (df >= 18 && df <= 170 && share >= 0.04)
                {
                    bpskCandidate = true;
                    break;
                }
            }
        }

        if (bpskCandidate)
        {
            bpsk = 0.78;
            cw = Math.Min(cw, 0.50);
        }

        // Image modes (SSTV / WEFAX): many subcarrier clusters or broad 1000..2450 modulation.
        if (!rttyPair && !ax25Pair && dtmf < 0.7 && !cwHigh)
        {
            bool sstvSyncEvidence = syncClusterShare >= 0.0001 && highSubcarrierShare >= 0.35 &&
                (strongSubcarrierClusters >= 2 || subcarrierClusters >= 3);
            bool imageMultiCluster = strongSubcarrierClusters >= 3 && highSubcarrierShare >= 0.45;
            bool faxTwoLevel = hasFaxBlack && hasFaxWhite && faxExtremeShare >= 0.50 && highSubcarrierShare >= 0.55;

            if (sstvSyncEvidence)
            {
                sstv = 0.84;
                fax = 0.68;
            }
            else if (imageMultiCluster || faxTwoLevel)
            {
                fax = 0.84;
                sstv = 0.68;
            }
            else if (strongSubcarrierClusters >= 2 && highSubcarrierShare >= 0.40)
            {
                fax = 0.70;
                sstv = 0.70;
            }
        }

        // Keep non-matching families at neutral so they neither boost nor punish marginal detections.
        return true;
    }

    private static void AddPeakCluster(
        double freq,
        double rel,
        Span<double> clusterFreq,
        Span<double> clusterWeight,
        ref int clusterCount,
        ref double totalWeight,
        int maxClusters)
    {
        if (freq <= 150.0 || rel < 0.025)
        {
            return;
        }

        totalWeight += rel;
        int match = -1;
        for (int c = 0; c < clusterCount; c++)
        {
            if (Math.Abs(clusterFreq[c] - freq) <= 35.0)
            {
                match = c;
                break;
            }
        }

        if (match >= 0)
        {
            double w = clusterWeight[match] + rel;
            clusterFreq[match] = (clusterFreq[match] * clusterWeight[match] + freq * rel) / w;
            clusterWeight[match] = w;
        }
        else if (clusterCount < maxClusters)
        {
            clusterFreq[clusterCount] = freq;
            clusterWeight[clusterCount] = rel;
            clusterCount++;
        }
    }

    private static double ClampScore(double value) => Math.Clamp(value, 0.30, 0.90);
}
