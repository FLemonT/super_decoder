using SuperDecoder;

internal static class FaxTimingChecks
{
    private readonly record struct Case(
        string Name,
        AlignmentMode Alignment,
        double ClockPpm,
        double Stretch,
        int Lpm,
        int Lines,
        bool PhaseBars,
        double BandSwing,
        int StartRow,
        double Noise = .012);

    public static void Run(Action<bool, string> check)
    {
        var cases = new Case[]
        {
            new("adaptive nominal", AlignmentMode.Adaptive, 0, 1.0, 120, 80, true, 260, 0),
            new("adaptive +0.2% clock", AlignmentMode.Adaptive, 0, 1.002, 120, 80, true, 260, 0),
            new("stable +0.2% clock", AlignmentMode.Stable, 0, 1.002, 120, 80, true, 260, 0),
            new("manual auto-clock +0.2%", AlignmentMode.Manual, 0, 1.002, 120, 80, true, 260, 0),
            new("manual explicit +2000 ppm", AlignmentMode.Manual, 2000, 1.002, 120, 80, true, 260, 0),
            new("adaptive headerless +0.2%", AlignmentMode.Adaptive, 0, 1.002, 120, 80, false, 260, 16),
            new("manual auto-clock headerless +0.2%", AlignmentMode.Manual, 0, 1.002, 120, 80, false, 260, 24),
            new("adaptive -0.2% clock", AlignmentMode.Adaptive, 0, 0.998, 120, 80, true, 260, 0),
            new("adaptive 240 LPM long page", AlignmentMode.Adaptive, 0, 1.002, 240, 260, true, 260, 0),
        };

        foreach (Case c in cases)
        {
            var signal = new Signals(stretch: c.Stretch, noise: c.Noise);
            signal.FaxRaster(c.Lpm, c.Lines, c.PhaseBars, c.BandSwing);
            Mode mode = c.Lpm switch
            {
                60 => Mode.Fax60,
                90 => Mode.Fax90,
                240 => Mode.Fax240,
                _ => Mode.Fax120
            };
            var tuning = new Tuning { Alignment = c.Alignment, ClockPpm = c.ClockPpm };
            var results = new Results(mode);
            var bank = new Bank(mode, Quality.Balanced, results, tuning: tuning);
            float[] audio = signal.Samples();
            foreach (float[] chunk in audio.Chunk(1000))
            {
                bank.Push(chunk);
            }

            bank.Flush();
            Snapshot snap = results.Read(0, "USB", "Test", 0, 0, 1, null, false, false, []);
            int n = 0;
            double slope = 0.0, rms = 0.0, maxRes = 0.0, maxJump = 0.0;
            bool measured = snap.Argb is not null &&
                            MeasureEdge(snap.Argb, snap.Width, snap.Height, c.StartRow,
                                out n, out slope, out rms, out maxRes, out maxJump);
            if (!measured)
            {
                check(false, $"RadioFax timing {c.Name}: no usable image");
                continue;
            }

            bool good = snap.Mode == mode &&
                        Math.Abs(slope) <= 0.075 &&
                        rms <= 0.70 &&
                        maxRes <= 2.8 &&
                        maxJump <= 1.2 &&
                        n >= c.Lines - c.StartRow - 8;
            check(good,
                $"RadioFax timing {c.Name}: mode={snap.Mode} h={snap.Height} n={n} slope={slope:F3}px/row rms={rms:F2}px maxRes={maxRes:F2}px maxJump={maxJump:F2}px");
        }

        RunWeakMarginAndDropoutChecks(check);
        RunManualClockContractChecks(check);
        RunMultiPageResetCheck(check);
        RunSparseCorrelationChecks(check);
    }

    private static void RunWeakMarginAndDropoutChecks(Action<bool, string> check)
    {
        var specs = new (string Name, AlignmentMode Alignment, double ClockPpm, double Stretch, bool PartialDropouts, int Lines)[]
        {
            ("adaptive weak/no margin +0.2%", AlignmentMode.Adaptive, 0, 1.002, false, 80),
            ("adaptive weak/no margin -0.2%", AlignmentMode.Adaptive, 0, 0.998, false, 80),
            ("adaptive weak/no margin partial dropouts +0.2%", AlignmentMode.Adaptive, 0, 1.002, true, 80),
            ("manual auto-clock weak/no margin partial dropouts -0.2%", AlignmentMode.Manual, 0, 0.998, true, 80),
        };

        foreach (var s in specs)
        {
            var signal = BuildWeakMarginRaster(120, s.Lines, s.Stretch, noise: 0.012, s.PartialDropouts, bandSwing: 260);
            var tuning = new Tuning { Alignment = s.Alignment, ClockPpm = s.ClockPpm };
            var results = new Results(Mode.Fax120);
            var bank = new Bank(Mode.Fax120, Quality.Balanced, results, tuning: tuning);
            foreach (float[] chunk in signal.Chunk(1000))
            {
                bank.Push(chunk);
            }

            bank.Flush();
            Snapshot snap = results.Read(0, "USB", "Test", 0, 0, 1, null, false, false, []);
            int n = 0;
            double slope = 0, rms = 0, maxRes = 0, maxJump = 0;
            bool measured = snap.Argb is not null &&
                            MeasureEdge(snap.Argb, snap.Width, snap.Height, 0,
                                out n, out slope, out rms, out maxRes, out maxJump);
            if (!measured)
            {
                check(false, $"RadioFax timing {s.Name}: no usable image");
                continue;
            }

            double slopeLimit = s.PartialDropouts ? 0.085 : 0.075;
            double rmsLimit = s.PartialDropouts ? 0.85 : 0.70;
            double maxResLimit = s.PartialDropouts ? 3.2 : 2.8;
            double maxJumpLimit = s.PartialDropouts ? 1.5 : 1.2;
            int minRows = s.PartialDropouts ? s.Lines - 16 : s.Lines - 8;
            bool good = snap.Mode == Mode.Fax120 &&
                        Math.Abs(slope) <= slopeLimit &&
                        rms <= rmsLimit &&
                        maxRes <= maxResLimit &&
                        maxJump <= maxJumpLimit &&
                        n >= minRows;
            check(good,
                $"RadioFax timing {s.Name}: mode={snap.Mode} h={snap.Height} n={n} slope={slope:F3}px/row rms={rms:F2}px maxRes={maxRes:F2}px maxJump={maxJump:F2}px");
        }
    }

    private static float[] BuildWeakMarginRaster(
        int lpm,
        int lines,
        double stretch,
        double noise,
        bool partialDropouts,
        double bandSwing)
    {
        var signal = new Signals(stretch: stretch, noise: noise);
        double line = 60000.0 / lpm;
        for (int i = 0; i < 8; i++)
        {
            signal.Tone(2300, 0.05 * line);
            signal.Tone(1500, 0.95 * line);
        }

        for (int y = 0; y < lines; y++)
        {
            // Omit the stationary x=0 black margin so margin-anchor trimming cannot mask timing drift.
            signal.Tone(2300, 0.18 * line);
            signal.Tone(1500, 0.045 * line);
            signal.Tone(2300, 0.255 * line);
            if (partialDropouts && y % 11 == 5)
            {
                // Carrier dropout mid-line exercises dropout repair and sparse holdover.
                signal.Tone(0, 0.12 * line);
            }
            else
            {
                signal.Tone(1900 + bandSwing * Math.Sin(y * 0.37), 0.12 * line);
            }

            signal.Tone(2300, 0.08 * line);
            signal.Tone(1500, 0.03 * line);
            signal.Tone(2300, 0.29 * line);
        }

        return signal.Samples();
    }

    private static void RunManualClockContractChecks(Action<bool, string> check)
    {
        // Manual zero must auto-track -0.2% drift just like Adaptive.
        var autoNeg = new Signals(stretch: 0.998, noise: 0.012);
        autoNeg.FaxRaster(120, 80, phaseBars: true, bandSwing: 260);
        Snapshot autoSnap = RunBank(Mode.Fax120, new Tuning { Alignment = AlignmentMode.Manual, ClockPpm = 0 }, autoNeg.Samples());
        bool autoOk = autoSnap.Argb is not null &&
                      MeasureEdge(autoSnap.Argb, autoSnap.Width, autoSnap.Height, 0,
                          out int an, out double aSlope, out double aRms, out double aMaxRes, out double aMaxJump) &&
                      autoSnap.Mode == Mode.Fax120 &&
                      Math.Abs(aSlope) <= 0.075 &&
                      aRms <= 0.70 &&
                      aMaxRes <= 2.8 &&
                      aMaxJump <= 1.2 &&
                      an >= 72;
        check(autoOk, $"RadioFax timing manual auto-clock -0.2%: mode={autoSnap.Mode} h={autoSnap.Height} ok={autoOk}");

        // Manual nonzero must stay strictly locked to the configured ppm (must NOT auto-track mismatch).
        var strictCases = new (string Name, double ClockPpm, double MinSlope, double MaxSlope)[]
        {
            ("manual explicit +2000 ppm strict on nominal", 2000.0, -4.8, -2.5),
            ("manual explicit -2000 ppm strict on nominal", -2000.0, 2.5, 4.8),
        };

        foreach (var sc in strictCases)
        {
            var sig = new Signals(stretch: 1.0, noise: 0.012);
            sig.FaxRaster(120, 56, phaseBars: true, bandSwing: 260);
            Snapshot snap = RunBank(Mode.Fax120, new Tuning { Alignment = AlignmentMode.Manual, ClockPpm = sc.ClockPpm }, sig.Samples());
            int n = 0;
            double slope = 0, rms = 0;
            bool measured = snap.Argb is not null &&
                            MeasureEdge(snap.Argb, snap.Width, snap.Height, 0,
                                out n, out slope, out rms, out _, out _);
            bool good = measured &&
                        snap.Mode == Mode.Fax120 &&
                        slope >= sc.MinSlope &&
                        slope <= sc.MaxSlope &&
                        rms <= 1.2 &&
                        n >= 40;
            check(good,
                $"RadioFax timing {sc.Name}: mode={snap.Mode} n={ (measured ? n : 0) } slope={ (measured ? slope : 0):F3}px/row rms={ (measured ? rms : 0):F2}px");
        }
    }

    private static void RunMultiPageResetCheck(Action<bool, string> check)
    {
        var page1 = new Signals(stretch: 1.002, noise: 0.012);
        page1.FaxRaster(120, 48, phaseBars: true, bandSwing: 260);

        // ~900 ms APT Stop (450 Hz) triggers ResetForNewPage on the same decoder instance.
        var stop = new Signals(stretch: 1.0, noise: 0.012);
        for (int i = 0; i < 405; i++)
        {
            stop.Tone(2300, 1000.0 / 900.0);
            stop.Tone(1500, 1000.0 / 900.0);
        }

        var page2 = new Signals(stretch: 0.998, noise: 0.012);
        page2.FaxRaster(120, 64, phaseBars: true, bandSwing: 260);

        var results = new Results(Mode.Fax120);
        var bank = new Bank(Mode.Fax120, Quality.Balanced, results, tuning: new Tuning { Alignment = AlignmentMode.Adaptive });
        foreach (float[] chunk in page1.Samples().Chunk(1000)) bank.Push(chunk);
        foreach (float[] chunk in stop.Samples().Chunk(1000)) bank.Push(chunk);
        foreach (float[] chunk in page2.Samples().Chunk(1000)) bank.Push(chunk);
        bank.Flush();

        Snapshot snap = results.Read(0, "USB", "Test", 0, 0, 1, null, false, false, []);
        int n = 0;
        double slope = 0, rms = 0, maxRes = 0, maxJump = 0;
        bool measured = snap.Argb is not null &&
                        MeasureEdge(snap.Argb, snap.Width, snap.Height, 0,
                            out n, out slope, out rms, out maxRes, out maxJump);
        bool good = measured &&
                    snap.Mode == Mode.Fax120 &&
                    Math.Abs(slope) <= 0.09 &&
                    rms <= 0.90 &&
                    maxRes <= 3.5 &&
                    maxJump <= 1.5 &&
                    n >= 44;
        check(good,
            $"RadioFax timing same-decoder multi-page reset (+2000->APT450->-2000 ppm): mode={snap.Mode} h={snap.Height} n={ (measured ? n : 0) } slope={ (measured ? slope : 0):F3}px/row rms={ (measured ? rms : 0):F2}px maxRes={ (measured ? maxRes : 0):F2}px maxJump={ (measured ? maxJump : 0):F2}px");
    }

    private static void RunSparseCorrelationChecks(Action<bool, string> check)
    {
        const double nom = 6000.0;

        // 1. Two disagreeing measurements (|15 - (-15)| = 30 > nom*0.0020 = 12) must be rejected.
        var state = new double[NativeTiming.StateDoubles];
        NativeTiming.FaxReset(state, nom, nom, (int)AlignmentMode.Adaptive, 0.0, 1.0, 10);
        double period = nom;
        double nudge = 0.0;
        bool ok = NativeTiming.FaxAlignUpdate(state, 0, true, 15.0, 0.85, nom, ref period, 0, 0.0, 1.0, 10, 1, 1810, out nudge, out _, out _, out _, out _, out _)
               && NativeTiming.FaxAlignUpdate(state, 1, true, -15.0, 0.85, nom, ref period, 0, 0.0, 1.0, 10, 1, 1810, out nudge, out _, out _, out _, out _, out _)
               && NativeTiming.FaxAlignUpdate(state, 2, false, 0.0, 0.0, nom, ref period, 0, 0.0, 1.0, 10, 1, 1810, out nudge, out _, out _, out _, out _, out _)
               && NativeTiming.FaxAlignUpdate(state, 3, false, 0.0, 0.0, nom, ref period, 0, 0.0, 1.0, 10, 1, 1810, out nudge, out _, out _, out _, out _, out _);
        check(ok && Math.Abs(period - nom) < 1e-9 && Math.Abs(nudge) < 1e-9,
            $"RadioFax sparse gating rejects 2-sample outlier pair: ok={ok} dPeriod={period - nom:F3} nudge={nudge:F3}");

        // 2. Two agreeing measurements (|8 - 6| = 2 <= 12) must be accepted.
        NativeTiming.FaxReset(state, nom, nom, (int)AlignmentMode.Adaptive, 0.0, 1.0, 10);
        period = nom;
        ok = NativeTiming.FaxAlignUpdate(state, 0, true, 6.0, 0.85, nom, ref period, 0, 0.0, 1.0, 10, 1, 1810, out nudge, out _, out _, out _, out _, out _)
          && NativeTiming.FaxAlignUpdate(state, 1, true, 8.0, 0.85, nom, ref period, 0, 0.0, 1.0, 10, 1, 1810, out nudge, out _, out _, out _, out _, out _)
          && NativeTiming.FaxAlignUpdate(state, 2, false, 0.0, 0.0, nom, ref period, 0, 0.0, 1.0, 10, 1, 1810, out nudge, out _, out _, out _, out _, out _)
          && NativeTiming.FaxAlignUpdate(state, 3, false, 0.0, 0.0, nom, ref period, 0, 0.0, 1.0, 10, 1, 1810, out nudge, out _, out _, out _, out _, out _);
        check(ok && period > nom + 1.0,
            $"RadioFax sparse gating accepts 2-sample agreeing pair: ok={ok} dPeriod={period - nom:F3}");

        // 3. Single low-quality measurement (q = 0.65 < 0.72) must be rejected.
        NativeTiming.FaxReset(state, nom, nom, (int)AlignmentMode.Adaptive, 0.0, 1.0, 10);
        period = nom;
        ok = NativeTiming.FaxAlignUpdate(state, 0, true, 8.0, 0.65, nom, ref period, 0, 0.0, 1.0, 10, 1, 1810, out nudge, out _, out _, out _, out _, out _)
          && NativeTiming.FaxAlignUpdate(state, 1, false, 0.0, 0.0, nom, ref period, 0, 0.0, 1.0, 10, 1, 1810, out nudge, out _, out _, out _, out _, out _)
          && NativeTiming.FaxAlignUpdate(state, 2, false, 0.0, 0.0, nom, ref period, 0, 0.0, 1.0, 10, 1, 1810, out nudge, out _, out _, out _, out _, out _)
          && NativeTiming.FaxAlignUpdate(state, 3, false, 0.0, 0.0, nom, ref period, 0, 0.0, 1.0, 10, 1, 1810, out nudge, out _, out _, out _, out _, out _);
        check(ok && Math.Abs(period - nom) < 1e-9 && Math.Abs(nudge) < 1e-9,
            $"RadioFax sparse gating rejects low-quality single sample: ok={ok} dPeriod={period - nom:F3} nudge={nudge:F3}");

        // 4. Single high-quality measurement (q = 0.85 >= 0.72) accepted at reduced gain vs 3-sample block.
        NativeTiming.FaxReset(state, nom, nom, (int)AlignmentMode.Adaptive, 0.0, 1.0, 10);
        double singlePeriod = nom;
        ok = NativeTiming.FaxAlignUpdate(state, 0, true, 8.0, 0.85, nom, ref singlePeriod, 0, 0.0, 1.0, 10, 1, 1810, out _, out _, out _, out _, out _, out _)
          && NativeTiming.FaxAlignUpdate(state, 1, false, 0.0, 0.0, nom, ref singlePeriod, 0, 0.0, 1.0, 10, 1, 1810, out _, out _, out _, out _, out _, out _)
          && NativeTiming.FaxAlignUpdate(state, 2, false, 0.0, 0.0, nom, ref singlePeriod, 0, 0.0, 1.0, 10, 1, 1810, out _, out _, out _, out _, out _, out _)
          && NativeTiming.FaxAlignUpdate(state, 3, false, 0.0, 0.0, nom, ref singlePeriod, 0, 0.0, 1.0, 10, 1, 1810, out _, out _, out _, out _, out _, out _);

        NativeTiming.FaxReset(state, nom, nom, (int)AlignmentMode.Adaptive, 0.0, 1.0, 10);
        double fullPeriod = nom;
        bool okFull = NativeTiming.FaxAlignUpdate(state, 0, true, 8.0, 0.85, nom, ref fullPeriod, 0, 0.0, 1.0, 10, 1, 1810, out _, out _, out _, out _, out _, out _)
                   && NativeTiming.FaxAlignUpdate(state, 1, true, 8.0, 0.85, nom, ref fullPeriod, 0, 0.0, 1.0, 10, 1, 1810, out _, out _, out _, out _, out _, out _)
                   && NativeTiming.FaxAlignUpdate(state, 2, true, 8.0, 0.85, nom, ref fullPeriod, 0, 0.0, 1.0, 10, 1, 1810, out _, out _, out _, out _, out _, out _)
                   && NativeTiming.FaxAlignUpdate(state, 3, false, 0.0, 0.0, nom, ref fullPeriod, 0, 0.0, 1.0, 10, 1, 1810, out _, out _, out _, out _, out _, out _);
        double singleDelta = singlePeriod - nom;
        double fullDelta = fullPeriod - nom;
        check(ok && okFull && singleDelta > 0.5 && singleDelta < fullDelta,
            $"RadioFax sparse gating halves single high-quality sample: single={singleDelta:F3} full={fullDelta:F3}");

        // 5. Resetting lineIndex to 0 clears stale partial block history before next block.
        NativeTiming.FaxReset(state, nom, nom, (int)AlignmentMode.Adaptive, 0.0, 1.0, 10);
        period = nom;
        ok = NativeTiming.FaxAlignUpdate(state, 0, true, -35.0, 0.85, nom, ref period, 0, 0.0, 1.0, 10, 1, 1810, out _, out _, out _, out _, out _, out _)
          && NativeTiming.FaxAlignUpdate(state, 0, true, 6.0, 0.85, nom, ref period, 0, 0.0, 1.0, 10, 1, 1810, out _, out _, out _, out _, out _, out _)
          && NativeTiming.FaxAlignUpdate(state, 1, true, 6.0, 0.85, nom, ref period, 0, 0.0, 1.0, 10, 1, 1810, out _, out _, out _, out _, out _, out _)
          && NativeTiming.FaxAlignUpdate(state, 2, false, 0.0, 0.0, nom, ref period, 0, 0.0, 1.0, 10, 1, 1810, out _, out _, out _, out _, out _, out _)
          && NativeTiming.FaxAlignUpdate(state, 3, false, 0.0, 0.0, nom, ref period, 0, 0.0, 1.0, 10, 1, 1810, out _, out _, out _, out _, out _, out _);
        check(ok && period > nom + 1.0,
            $"RadioFax timing lineIndex reset discards stale partial block: ok={ok} dPeriod={period - nom:F3}");
    }

    private static Snapshot RunBank(Mode mode, Tuning tuning, float[] audio)
    {
        var results = new Results(mode);
        var bank = new Bank(mode, Quality.Balanced, results, tuning: tuning);
        foreach (float[] chunk in audio.Chunk(1000))
        {
            bank.Push(chunk);
        }

        bank.Flush();
        return results.Read(0, "USB", "Test", 0, 0, 1, null, false, false, []);
    }

    private static bool MeasureEdge(
        int[] pixels,
        int width,
        int height,
        int startRow,
        out int count,
        out double slope,
        out double rms,
        out double maxRes,
        out double maxJump)
    {
        count = 0;
        slope = rms = maxRes = maxJump = 0.0;
        if (pixels is null || width < 100 || height <= 0)
        {
            return false;
        }

        int firstRow = Math.Clamp(startRow, 0, height - 1);
        int prevEdge = -1;
        var edges = new List<(int Y, double X)>();
        for (int y = firstRow; y < height; y++)
        {
            int baseOff = y * width;
            int lo = prevEdge < 0 ? (int)(width * 0.08) : Math.Max(5, prevEdge - 8);
            int hi = prevEdge < 0 ? (int)(width * 0.35) : Math.Min(width - 6, prevEdge + 8);
            int best = -1;
            for (int x = lo; x < hi; x++)
            {
                int left = (GrayAt(pixels, baseOff, x - 4) + GrayAt(pixels, baseOff, x - 8)) / 2;
                int right = (GrayAt(pixels, baseOff, x + 4) + GrayAt(pixels, baseOff, x + 8)) / 2;
                int cur = GrayAt(pixels, baseOff, x);
                if (left > 160 && right < 100 && cur < 140)
                {
                    best = x;
                    break;
                }
            }

            if (best < 0)
            {
                continue;
            }

            int r = best;
            while (r > 1 && GrayAt(pixels, baseOff, r) < 128)
            {
                r--;
            }

            double g0 = GrayAt(pixels, baseOff, r);
            double g1 = GrayAt(pixels, baseOff, Math.Min(width - 1, r + 1));
            double frac = g0 > g1
                ? Math.Clamp((g0 - 128.0) / (g0 - g1), 0.0, 1.0)
                : 0.0;
            edges.Add((y, r + frac));
            prevEdge = (int)Math.Round(r + frac);
        }

        count = edges.Count;
        if (count < 12)
        {
            return false;
        }

        double sx = 0, sy = 0, sxx = 0, sxy = 0;
        foreach (var (y, x) in edges)
        {
            sx += y;
            sy += x;
            sxx += y * y;
            sxy += y * x;
        }

        double denom = count * sxx - sx * sx;
        slope = Math.Abs(denom) > 1e-9 ? (count * sxy - sx * sy) / denom : 0.0;
        double intercept = (sy - slope * sx) / count;
        double sumSq = 0.0;
        double prev = edges[0].X;
        double jumpSum = 0.0;
        for (int i = 0; i < count; i++)
        {
            double res = edges[i].X - (intercept + slope * edges[i].Y);
            sumSq += res * res;
            maxRes = Math.Max(maxRes, Math.Abs(res));
            if (i > 0)
            {
                double jump = Math.Abs(edges[i].X - prev);
                jumpSum += jump;
                maxJump = Math.Max(maxJump, jump);
                prev = edges[i].X;
            }
        }

        rms = Math.Sqrt(sumSq / count);
        return true;
    }

    private static int GrayAt(int[] pixels, int rowBase, int x) =>
        pixels[rowBase + x] & 0xff;
}
