using SuperDecoder;

internal static class FamilyChecks
{
    public static void Run(Action<bool, string> check)
    {
        FamilyLockChecks(check);
        NoiseFallbackBeforeFlushChecks(check);
        FallbackToRealSwitchChecks(check);
        HighMinConfidenceHandoffChecks(check);
        DirectFamilyResultsChecks(check);
        DisabledFallbackAndSinkChecks(check);
        RestrictionChecks(check);
    }

    private static Snapshot Read(Results results) =>
        results.Read(14230000, "USB", "Test", 0, 0, 1, null, false, false, []);

    private static void Feed(Bank bank, float[] audio)
    {
        int pos = 0;
        var rand = new Random(17);
        while (pos < audio.Length)
        {
            int block = Math.Min(rand.Next(64, 1536), audio.Length - pos);
            bank.Push(audio.AsSpan(pos, block));
            pos += block;
        }
    }

    private static (Snapshot Display, Snapshot Primary, Bank Bank) Decode(
        Mode mode,
        float[] audio,
        Tuning? tuning = null,
        Quality quality = Quality.Balanced,
        bool flush = true)
    {
        var primary = new Results(ModeRules.ForResults(mode));
        var bank = new Bank(mode, quality, primary, tuning: tuning);
        Feed(bank, audio);
        if (flush)
        {
            bank.Flush();
        }

        Snapshot displaySnap = Read(bank.DisplayResults ?? primary);
        Snapshot primarySnap = Read(primary);
        return (displaySnap, primarySnap, bank);
    }

    private static float[] MakeNoise(double ms, double level = 0.35)
    {
        var s = new Signals(noise: level);
        s.Tone(0, ms);
        return s.Samples();
    }

    private static void FamilyLockChecks(Action<bool, string> check)
    {
        var sstvMartin = new Signals();
        sstvMartin.Vis(44);
        sstvMartin.Martin(10);
        var (dM1, _, bM1) = Decode(Mode.SstvAuto, sstvMartin.Samples());
        check(dM1.Mode == Mode.Martin1 && dM1.Argb is not null && !bM1.IsProvisional && ReferenceEquals(bM1.DisplayResults, bM1.Results),
            $"SstvAuto locks Martin1 (mode={dM1.Mode}, prov={bM1.IsProvisional}, {dM1.Width}x{dM1.Height})");

        var sstvRobot = new Signals();
        sstvRobot.Robot(16);
        var (dR36, _, bR36) = Decode(Mode.SstvAuto, sstvRobot.Samples());
        check(dR36.Mode == Mode.Robot36 && dR36.Argb is not null && !bR36.IsProvisional && ReferenceEquals(bR36.DisplayResults, bR36.Results),
            $"SstvAuto locks headerless Robot36 (mode={dR36.Mode}, prov={bR36.IsProvisional}, {dR36.Width}x{dR36.Height})");

        var fax120 = new Signals();
        fax120.Fax(120, true);
        var (dF120, _, bF120) = Decode(Mode.FaxAuto, fax120.Samples());
        check(dF120.Mode == Mode.Fax120 && dF120.Argb is not null && dF120.Height > 0 && !bF120.IsProvisional && ReferenceEquals(bF120.DisplayResults, bF120.Results),
            $"FaxAuto locks Fax120 (mode={dF120.Mode}, prov={bF120.IsProvisional}, h={dF120.Height})");

        var fax90 = new Signals();
        fax90.Fax(90, false);
        var (dF90, _, bF90) = Decode(Mode.FaxAuto, fax90.Samples());
        check(dF90.Mode == Mode.Fax90 && dF90.Argb is not null && dF90.Height > 0 && !bF90.IsProvisional && ReferenceEquals(bF90.DisplayResults, bF90.Results),
            $"FaxAuto locks headerless Fax90 (mode={dF90.Mode}, prov={bF90.IsProvisional}, h={dF90.Height})");

        foreach (int lpm in new[] { 60, 240 })
        {
            var withBars = new Signals();
            withBars.Fax(lpm, true);
            var (dWithBars, _, bWithBars) = Decode(Mode.FaxAuto, withBars.Samples());
            check(dWithBars.Mode == (lpm == 60 ? Mode.Fax60 : Mode.Fax240) &&
                  dWithBars.Argb is not null && dWithBars.Height > 0 &&
                  !bWithBars.IsProvisional && ReferenceEquals(bWithBars.DisplayResults, bWithBars.Results),
                $"FaxAuto locks Fax{lpm} with phasing bars (mode={dWithBars.Mode}, prov={bWithBars.IsProvisional}, h={dWithBars.Height})");

            var headerless = new Signals(noise: 0.01);
            headerless.Fax(lpm, false);
            var (dHeaderless, _, bHeaderless) = Decode(Mode.FaxAuto, headerless.Samples());
            check(dHeaderless.Mode == (lpm == 60 ? Mode.Fax60 : Mode.Fax240) &&
                  dHeaderless.Argb is not null && dHeaderless.Height > 0 &&
                  !bHeaderless.IsProvisional && ReferenceEquals(bHeaderless.DisplayResults, bHeaderless.Results),
                $"FaxAuto locks headerless Fax{lpm} (mode={dHeaderless.Mode}, prov={bHeaderless.IsProvisional}, h={dHeaderless.Height})");
        }

        var rtty45 = new Signals();
        rtty45.Rtty(45.4545);
        var (dR45, _, bR45) = Decode(Mode.RttyAuto, rtty45.Samples());
        check(dR45.Mode == Mode.Rtty45 && dR45.Text.Contains("HELLO", StringComparison.OrdinalIgnoreCase) && !bR45.IsProvisional && ReferenceEquals(bR45.DisplayResults, bR45.Results),
            $"RttyAuto locks Rtty45 (mode={dR45.Mode}, text={dR45.Text.Trim()})");

        var rtty75 = new Signals();
        rtty75.Rtty(75);
        var (dR75, _, _) = Decode(Mode.RttyAuto, rtty75.Samples());
        check(dR75.Mode == Mode.Rtty75 && dR75.Text.Contains("HELLO", StringComparison.OrdinalIgnoreCase),
            $"RttyAuto locks Rtty75 (mode={dR75.Mode}, text={dR75.Text.Trim()})");

        var bpsk31 = new Signals();
        bpsk31.Psk(31.25);
        var (dP31, _, bP31) = Decode(Mode.BpskAuto, bpsk31.Samples());
        check(dP31.Mode == Mode.Bpsk31 && dP31.Text.Contains("test", StringComparison.OrdinalIgnoreCase) && !bP31.IsProvisional && ReferenceEquals(bP31.DisplayResults, bP31.Results),
            $"BpskAuto locks Bpsk31 (mode={dP31.Mode}, text={dP31.Text.Trim()})");

        var bpsk63 = new Signals();
        bpsk63.Psk(62.5);
        var (dP63, _, _) = Decode(Mode.BpskAuto, bpsk63.Samples());
        check(dP63.Mode == Mode.Bpsk63 && dP63.Text.Contains("test", StringComparison.OrdinalIgnoreCase),
            $"BpskAuto locks Bpsk63 (mode={dP63.Mode}, text={dP63.Text.Trim()})");
    }

    private static void NoiseFallbackBeforeFlushChecks(Action<bool, string> check)
    {
        float[] noise = MakeNoise(3000);
        var immediate = new Tuning { ImmediateImage = true };

        var (faxDisp, faxPrim, faxBank) = Decode(Mode.FaxAuto, noise, immediate, flush: false);
        int faxCropped = faxBank.DisplayResults?.QuickCrop(1) ?? -1;
        check(faxBank.IsProvisional && !ReferenceEquals(faxBank.DisplayResults, faxBank.Results) &&
              faxDisp.Mode == Mode.Fax120 && faxDisp.Argb is not null && faxDisp.Height > 0 &&
              faxPrim.Argb is null && faxCropped >= 1,
            $"FaxAuto renders provisional Fax120 before Flush without polluting primary (prov={faxBank.IsProvisional}, mode={faxDisp.Mode}, h={faxDisp.Height}, crop={faxCropped})");

        var (sstvDisp, sstvPrim, sstvBank) = Decode(Mode.SstvAuto, noise, immediate, flush: false);
        check(sstvBank.IsProvisional && !ReferenceEquals(sstvBank.DisplayResults, sstvBank.Results) &&
              sstvDisp.Mode == Mode.Martin1 && sstvDisp.Argb is not null && sstvDisp.Height > 0 &&
              sstvPrim.Argb is null,
            $"SstvAuto renders provisional Martin1 before Flush without polluting primary (prov={sstvBank.IsProvisional}, mode={sstvDisp.Mode}, h={sstvDisp.Height})");

        var (fixedDisp, fixedPrim, fixedBank) = Decode(Mode.Robot36, noise, immediate, flush: false);
        check(fixedBank.IsProvisional && !ReferenceEquals(fixedBank.DisplayResults, fixedBank.Results) &&
              fixedDisp.Mode == Mode.Robot36 && fixedDisp.Argb is not null && fixedDisp.Height > 0 &&
              fixedPrim.Argb is null,
            $"fixed SSTV renders provisional image before Flush without polluting primary (prov={fixedBank.IsProvisional}, mode={fixedDisp.Mode}, h={fixedDisp.Height})");
    }

    private static void FallbackToRealSwitchChecks(Action<bool, string> check)
    {
        var immediate = new Tuning { ImmediateImage = true };

        // FaxAuto: noise -> provisional Fax120 -> real Fax90 retires fallback.
        var faxPrimary = new Results(ModeRules.ForResults(Mode.FaxAuto));
        var faxBank = new Bank(Mode.FaxAuto, Quality.Balanced, faxPrimary, tuning: immediate);
        Feed(faxBank, MakeNoise(2500));
        bool faxWasProvisional = faxBank.IsProvisional && !ReferenceEquals(faxBank.DisplayResults, faxBank.Results) &&
                                 Read(faxBank.DisplayResults!).Mode == Mode.Fax120 && Read(faxPrimary).Argb is null;
        var fax90 = new Signals();
        fax90.Fax(90, true);
        Feed(faxBank, fax90.Samples());
        faxBank.Flush();
        Snapshot faxFinal = Read(faxBank.DisplayResults!);
        check(faxWasProvisional && !faxBank.IsProvisional && ReferenceEquals(faxBank.DisplayResults, faxBank.Results) &&
              faxFinal.Mode == Mode.Fax90 && faxFinal.Argb is not null && faxFinal.Height > 0,
            $"FaxAuto switches cleanly from provisional Fax120 to real Fax90 (wasProv={faxWasProvisional}, nowProv={faxBank.IsProvisional}, mode={faxFinal.Mode})");

        // SstvAuto: noise -> provisional Martin1 -> real Martin2 retires fallback.
        var sstvPrimary = new Results(ModeRules.ForResults(Mode.SstvAuto));
        var sstvBank = new Bank(Mode.SstvAuto, Quality.Balanced, sstvPrimary, tuning: immediate);
        Feed(sstvBank, MakeNoise(2000));
        bool sstvWasProvisional = sstvBank.IsProvisional && !ReferenceEquals(sstvBank.DisplayResults, sstvBank.Results) &&
                                  Read(sstvBank.DisplayResults!).Mode == Mode.Martin1 && Read(sstvPrimary).Argb is null;
        var m2 = new Signals();
        m2.Vis(40);
        m2.Martin(8, false, true);
        Feed(sstvBank, m2.Samples());
        sstvBank.Flush();
        Snapshot sstvFinal = Read(sstvBank.DisplayResults!);
        check(sstvWasProvisional && !sstvBank.IsProvisional && ReferenceEquals(sstvBank.DisplayResults, sstvBank.Results) &&
              sstvFinal.Mode == Mode.Martin2 && sstvFinal.Argb is not null && sstvFinal.Height > 0,
            $"SstvAuto switches cleanly from provisional Martin1 to real Martin2 (wasProv={sstvWasProvisional}, nowProv={sstvBank.IsProvisional}, mode={sstvFinal.Mode})");

        // Fixed SSTV: noise -> provisional Martin1 -> real Martin1 retires fallback.
        var fixedPrimary = new Results(ModeRules.ForResults(Mode.Martin1));
        var fixedBank = new Bank(Mode.Martin1, Quality.Balanced, fixedPrimary, tuning: immediate);
        Feed(fixedBank, MakeNoise(2000));
        bool fixedWasProvisional = fixedBank.IsProvisional && !ReferenceEquals(fixedBank.DisplayResults, fixedBank.Results) &&
                                   Read(fixedPrimary).Argb is null;
        var m1 = new Signals();
        m1.Vis(44);
        m1.Martin(8);
        Feed(fixedBank, m1.Samples());
        fixedBank.Flush();
        Snapshot fixedFinal = Read(fixedBank.DisplayResults!);
        check(fixedWasProvisional && !fixedBank.IsProvisional && ReferenceEquals(fixedBank.DisplayResults, fixedBank.Results) &&
              fixedFinal.Mode == Mode.Martin1 && fixedFinal.Argb is not null && fixedFinal.Height > 0,
            $"fixed Martin1 switches cleanly from provisional to real lock (wasProv={fixedWasProvisional}, nowProv={fixedBank.IsProvisional}, mode={fixedFinal.Mode})");
    }

    private static void HighMinConfidenceHandoffChecks(Action<bool, string> check)
    {
        var strict = new Tuning { ImmediateImage = true, MinConfidence = 0.95 };
        int[] row = new int[16];
        Array.Fill(row, unchecked((int)0xFF808080));

        // FaxAuto: primary line below MinConfidence must not retire fallback; later Detect confirms lock.
        var faxPrimary = new Results(Mode.FaxAuto);
        faxPrimary.Configure(strict, null);
        var faxAcq = new ImageAcquisition(Mode.FaxAuto, Quality.Balanced, faxPrimary, strict);
        faxAcq.PushFallback(MakeNoise(2500));
        faxAcq.PrimarySink.Detect(Mode.Fax90, 0.60);
        faxAcq.PrimarySink.Line(Mode.Fax90, 0, 8, row);
        Snapshot faxMidDisp = Read(faxAcq.DisplayResults);
        Snapshot faxMidPrim = Read(faxPrimary);
        bool faxKeptFallback = faxAcq.IsProvisional &&
                               !ReferenceEquals(faxAcq.DisplayResults, faxPrimary) &&
                               faxMidPrim.Mode == Mode.Auto &&
                               faxMidPrim.Argb is null &&
                               faxMidDisp.Mode == Mode.Fax120 &&
                               faxMidDisp.Argb is not null &&
                               faxMidDisp.Height > 0;
        faxAcq.PrimarySink.Detect(Mode.Fax90, 0.98);
        Snapshot faxLocked = Read(faxAcq.DisplayResults);
        bool faxRetiredOnDetect = !faxAcq.IsProvisional &&
                                  ReferenceEquals(faxAcq.DisplayResults, faxPrimary) &&
                                  faxLocked.Mode == Mode.Fax90 &&
                                  faxLocked.Argb is not null &&
                                  faxLocked.Height > 0;
        check(faxKeptFallback && faxRetiredOnDetect,
            $"FaxAuto keeps fallback under high MinConfidence until Detect confirms lock (kept={faxKeptFallback}, retired={faxRetiredOnDetect}, mode={faxLocked.Mode})");

        // SstvAuto: primary line below MinConfidence must not retire fallback; later Detect confirms lock.
        var sstvPrimary = new Results(Mode.SstvAuto);
        sstvPrimary.Configure(strict, null);
        var sstvAcq = new ImageAcquisition(Mode.SstvAuto, Quality.Balanced, sstvPrimary, strict);
        sstvAcq.PushFallback(MakeNoise(2000));
        sstvAcq.PrimarySink.Detect(Mode.Martin2, 0.60);
        sstvAcq.PrimarySink.Line(Mode.Martin2, 0, 8, row);
        Snapshot sstvMidDisp = Read(sstvAcq.DisplayResults);
        Snapshot sstvMidPrim = Read(sstvPrimary);
        bool sstvKeptFallback = sstvAcq.IsProvisional &&
                                !ReferenceEquals(sstvAcq.DisplayResults, sstvPrimary) &&
                                sstvMidPrim.Mode == Mode.Auto &&
                                sstvMidPrim.Argb is null &&
                                sstvMidDisp.Mode == Mode.Martin1 &&
                                sstvMidDisp.Argb is not null &&
                                sstvMidDisp.Height > 0;
        sstvAcq.PrimarySink.Detect(Mode.Martin2, 0.98);
        Snapshot sstvLocked = Read(sstvAcq.DisplayResults);
        bool sstvRetiredOnDetect = !sstvAcq.IsProvisional &&
                                   ReferenceEquals(sstvAcq.DisplayResults, sstvPrimary) &&
                                   sstvLocked.Mode == Mode.Martin2 &&
                                   sstvLocked.Argb is not null &&
                                   sstvLocked.Height > 0;
        check(sstvKeptFallback && sstvRetiredOnDetect,
            $"SstvAuto keeps fallback under high MinConfidence until Detect confirms lock (kept={sstvKeptFallback}, retired={sstvRetiredOnDetect}, mode={sstvLocked.Mode})");

        // Detect without any primary image line must not retire fallback even in fixed SSTV mode.
        var fixedPrimary = new Results(Mode.Martin1);
        fixedPrimary.Configure(strict, null);
        var fixedAcq = new ImageAcquisition(Mode.Martin1, Quality.Balanced, fixedPrimary, strict);
        fixedAcq.PushFallback(MakeNoise(2000));
        fixedAcq.PrimarySink.Detect(Mode.Martin1, 0.99);
        check(fixedAcq.IsProvisional &&
              !ReferenceEquals(fixedAcq.DisplayResults, fixedPrimary) &&
              Read(fixedPrimary).Argb is null &&
              Read(fixedAcq.DisplayResults).Argb is not null,
            $"Detect alone without primary line keeps provisional fallback active (prov={fixedAcq.IsProvisional})");

        // End-to-end Bank with MinConfidence=1.0 never goes blank if primary stays Mode.Auto.
        var maxConf = new Tuning { ImmediateImage = true, MinConfidence = 1.0 };
        var faxBankPrimary = new Results(Mode.FaxAuto);
        var faxBank = new Bank(Mode.FaxAuto, Quality.Balanced, faxBankPrimary, tuning: maxConf);
        Feed(faxBank, MakeNoise(2500));
        var headerlessFax90 = new Signals(noise: 0.2);
        headerlessFax90.Fax(90, false);
        Feed(faxBank, headerlessFax90.Samples());
        faxBank.Flush();
        Snapshot faxBankDisp = Read(faxBank.DisplayResults!);
        Snapshot faxBankPrim = Read(faxBankPrimary);
        bool faxBankValid = faxBankDisp.Argb is not null && faxBankDisp.Height > 0 &&
                            (faxBankPrim.Mode == Mode.Auto
                                ? faxBank.IsProvisional && !ReferenceEquals(faxBank.DisplayResults, faxBank.Results) && faxBankPrim.Argb is null
                                : !faxBank.IsProvisional && ReferenceEquals(faxBank.DisplayResults, faxBank.Results) && faxBankPrim.Argb is not null);
        check(faxBankValid,
            $"FaxAuto with MinConfidence=1.0 avoids blank display (prov={faxBank.IsProvisional}, primMode={faxBankPrim.Mode}, dispMode={faxBankDisp.Mode})");

        var sstvBankPrimary = new Results(Mode.SstvAuto);
        var sstvBank = new Bank(Mode.SstvAuto, Quality.Balanced, sstvBankPrimary, tuning: maxConf);
        Feed(sstvBank, MakeNoise(2000));
        var headerlessRobot = new Signals(noise: 0.2);
        headerlessRobot.Robot(16);
        Feed(sstvBank, headerlessRobot.Samples());
        sstvBank.Flush();
        Snapshot sstvBankDisp = Read(sstvBank.DisplayResults!);
        Snapshot sstvBankPrim = Read(sstvBankPrimary);
        bool sstvBankValid = sstvBankDisp.Argb is not null && sstvBankDisp.Height > 0 &&
                             (sstvBankPrim.Mode == Mode.Auto
                                 ? sstvBank.IsProvisional && !ReferenceEquals(sstvBank.DisplayResults, sstvBank.Results) && sstvBankPrim.Argb is null
                                 : !sstvBank.IsProvisional && ReferenceEquals(sstvBank.DisplayResults, sstvBank.Results) && sstvBankPrim.Argb is not null);
        check(sstvBankValid,
            $"SstvAuto with MinConfidence=1.0 avoids blank display (prov={sstvBank.IsProvisional}, primMode={sstvBankPrim.Mode}, dispMode={sstvBankDisp.Mode})");
    }

    private static void DirectFamilyResultsChecks(Action<bool, string> check)
    {
        var immediate = new Tuning { ImmediateImage = true };

        // Direct new Results(Mode.SstvAuto): noise stays tentative Martin1 fallback; real Martin1 confirms lock.
        var sstvDirect = new Results(Mode.SstvAuto);
        var sstvBank = new Bank(Mode.SstvAuto, Quality.Balanced, sstvDirect, tuning: immediate);
        Feed(sstvBank, MakeNoise(2000));
        Snapshot sstvNoiseDisp = Read(sstvBank.DisplayResults!);
        Snapshot sstvNoisePrim = Read(sstvDirect);
        bool sstvTentative = sstvBank.IsProvisional &&
                             !ReferenceEquals(sstvBank.DisplayResults, sstvDirect) &&
                             sstvNoiseDisp.Mode == Mode.Martin1 &&
                             sstvNoiseDisp.Argb is not null &&
                             sstvNoisePrim.Mode == Mode.Auto &&
                             sstvNoisePrim.Argb is null;
        var m1 = new Signals();
        m1.Vis(44);
        m1.Martin(8);
        Feed(sstvBank, m1.Samples());
        sstvBank.Flush();
        Snapshot sstvFinal = Read(sstvBank.DisplayResults!);
        Snapshot sstvPrimFinal = Read(sstvDirect);
        check(sstvTentative && !sstvBank.IsProvisional && ReferenceEquals(sstvBank.DisplayResults, sstvDirect) &&
              sstvFinal.Mode == Mode.Martin1 && sstvFinal.Argb is not null && sstvFinal.Height > 0 &&
              sstvPrimFinal.Mode == Mode.Martin1 && sstvPrimFinal.Argb is not null,
            $"direct new Results(SstvAuto) separates tentative fallback from confirmed Martin1 lock (tentative={sstvTentative}, prov={sstvBank.IsProvisional}, mode={sstvFinal.Mode})");

        // Direct new Results(Mode.FaxAuto): noise stays tentative Fax120 fallback; real Fax120 confirms lock.
        var faxDirect = new Results(Mode.FaxAuto);
        var faxBank = new Bank(Mode.FaxAuto, Quality.Balanced, faxDirect, tuning: immediate);
        Feed(faxBank, MakeNoise(2500));
        Snapshot faxNoiseDisp = Read(faxBank.DisplayResults!);
        Snapshot faxNoisePrim = Read(faxDirect);
        bool faxTentative = faxBank.IsProvisional &&
                            !ReferenceEquals(faxBank.DisplayResults, faxDirect) &&
                            faxNoiseDisp.Mode == Mode.Fax120 &&
                            faxNoiseDisp.Argb is not null &&
                            faxNoisePrim.Mode == Mode.Auto &&
                            faxNoisePrim.Argb is null;
        var fax120 = new Signals();
        fax120.Fax(120, true);
        Feed(faxBank, fax120.Samples());
        faxBank.Flush();
        Snapshot faxFinal = Read(faxBank.DisplayResults!);
        Snapshot faxPrimFinal = Read(faxDirect);
        check(faxTentative && !faxBank.IsProvisional && ReferenceEquals(faxBank.DisplayResults, faxDirect) &&
              faxFinal.Mode == Mode.Fax120 && faxFinal.Argb is not null && faxFinal.Height > 0 &&
              faxPrimFinal.Mode == Mode.Fax120 && faxPrimFinal.Argb is not null,
            $"direct new Results(FaxAuto) separates tentative fallback from confirmed Fax120 lock (tentative={faxTentative}, prov={faxBank.IsProvisional}, mode={faxFinal.Mode})");

        // Direct new Results(RttyAuto / BpskAuto) also normalize cleanly.
        var rttyDirect = new Results(Mode.RttyAuto);
        var rttyBank = new Bank(Mode.RttyAuto, Quality.Balanced, rttyDirect);
        var rtty45 = new Signals();
        rtty45.Rtty(45.4545);
        Feed(rttyBank, rtty45.Samples());
        rttyBank.Flush();
        Snapshot rttySnap = Read(rttyDirect);
        check(rttySnap.Mode == Mode.Rtty45 && rttySnap.Text.Contains("HELLO", StringComparison.OrdinalIgnoreCase),
            $"direct new Results(RttyAuto) locks Rtty45 (mode={rttySnap.Mode}, text={rttySnap.Text.Trim()})");

        var bpskDirect = new Results(Mode.BpskAuto);
        var bpskBank = new Bank(Mode.BpskAuto, Quality.Balanced, bpskDirect);
        var bpsk31 = new Signals();
        bpsk31.Psk(31.25);
        Feed(bpskBank, bpsk31.Samples());
        bpskBank.Flush();
        Snapshot bpskSnap = Read(bpskDirect);
        check(bpskSnap.Mode == Mode.Bpsk31 && bpskSnap.Text.Contains("test", StringComparison.OrdinalIgnoreCase),
            $"direct new Results(BpskAuto) locks Bpsk31 (mode={bpskSnap.Mode}, text={bpskSnap.Text.Trim()})");
    }

    private static void DisabledFallbackAndSinkChecks(Action<bool, string> check)
    {
        float[] noise = MakeNoise(2500);
        var disabled = new Tuning { ImmediateImage = false };

        foreach (Mode mode in new[] { Mode.FaxAuto, Mode.SstvAuto, Mode.Martin1 })
        {
            var (disp, _, bank) = Decode(mode, noise, disabled, flush: false);
            check(!bank.IsProvisional && ReferenceEquals(bank.DisplayResults, bank.Results) && disp.Argb is null,
                $"ImmediateImage=false disables provisional fallback for {mode}");
        }

        // Manual fixed Fax renders immediately through primary without creating a fallback.
        var (fixedFax, _, fixedFaxBank) = Decode(Mode.Fax120, noise, new Tuning { ImmediateImage = true }, flush: false);
        check(!fixedFaxBank.IsProvisional && ReferenceEquals(fixedFaxBank.DisplayResults, fixedFaxBank.Results) &&
              fixedFax.Mode == Mode.Fax120 && fixedFax.Argb is not null && fixedFax.Height > 0,
            $"manual Fax120 renders immediately without provisional fallback (prov={fixedFaxBank.IsProvisional}, h={fixedFax.Height})");

        // Global Auto does not enable provisional image fallback.
        var (globalAuto, _, globalBank) = Decode(Mode.Auto, noise, new Tuning { ImmediateImage = true }, flush: false);
        check(!globalBank.IsProvisional && ReferenceEquals(globalBank.DisplayResults, globalBank.Results) && globalAuto.Argb is null,
            "global Auto keeps provisional fallback disabled");

        // Non-Results sink never creates fallback.
        var customSink = new CountingSink();
        var customBank = new Bank(Mode.FaxAuto, Quality.Balanced, customSink, tuning: new Tuning { ImmediateImage = true });
        Feed(customBank, noise);
        check(customBank.Results is null && customBank.DisplayResults is null && !customBank.IsProvisional,
            "provisional fallback restricted to Results sinks only");
    }

    private static void RestrictionChecks(Action<bool, string> check)
    {
        var noImmediate = new Tuning { ImmediateImage = false };

        var rtty = new Signals();
        rtty.Rtty(45.4545);
        var (rttyInBpsk, _, _) = Decode(Mode.BpskAuto, rtty.Samples(), noImmediate);
        check(rttyInBpsk.Mode == Mode.Auto && string.IsNullOrWhiteSpace(rttyInBpsk.Text),
            $"BpskAuto ignores RTTY signal (mode={rttyInBpsk.Mode})");

        var bpsk = new Signals();
        bpsk.Psk(31.25);
        var (bpskInRtty, _, _) = Decode(Mode.RttyAuto, bpsk.Samples(), noImmediate);
        check(bpskInRtty.Mode == Mode.Auto && string.IsNullOrWhiteSpace(bpskInRtty.Text),
            $"RttyAuto ignores BPSK signal (mode={bpskInRtty.Mode})");

        var cw = new Signals();
        cw.Morse(700, 18);
        var (cwInRtty, _, _) = Decode(Mode.RttyAuto, cw.Samples(), noImmediate);
        check(cwInRtty.Mode == Mode.Auto && string.IsNullOrWhiteSpace(cwInRtty.Text),
            $"RttyAuto ignores CW signal (mode={cwInRtty.Mode})");

        var fax = new Signals();
        fax.Fax(120, true);
        var (faxInSstv, _, _) = Decode(Mode.SstvAuto, fax.Samples(), noImmediate);
        check(faxInSstv.Mode == Mode.Auto && faxInSstv.Argb is null,
            $"SstvAuto ignores WEFAX signal (mode={faxInSstv.Mode})");

        var sstv = new Signals();
        sstv.Vis(44);
        sstv.Martin(10);
        var (sstvInFax, _, _) = Decode(Mode.FaxAuto, sstv.Samples(), noImmediate);
        check(sstvInFax.Mode == Mode.Auto && sstvInFax.Argb is null,
            $"FaxAuto ignores SSTV signal (mode={sstvInFax.Mode})");

        foreach (Mode tvMode in new[] { Mode.AnalogTv, Mode.Tv625, Mode.Tv525 })
        {
            bool rejected = false;
            try
            {
                _ = new Bank(tvMode, Quality.Balanced, new Results(Mode.Auto));
            }
            catch (ArgumentOutOfRangeException)
            {
                rejected = true;
            }

            check(rejected, $"Bank rejects TV bypass mode {tvMode}");
        }

        float[] quiet = MakeNoise(500, 0.01);
        foreach (Mode ftMode in new[] { Mode.Ft8, Mode.Ft4 })
        {
            var (ftSnap, _, ftBank) = Decode(ftMode, quiet);
            check(!ftBank.IsProvisional && ReferenceEquals(ftBank.DisplayResults, ftBank.Results) && ftSnap.Mode == ftMode,
                $"Bank instantiates FtxDecoder for {ftMode} without provisional fallback");
        }
    }

    private sealed class CountingSink : ISink
    {
        public void Detect(Mode mode, double confidence) { }
        public void Line(Mode mode, int y, int height, ReadOnlySpan<int> argb) { }
        public void Text(Mode mode, string text) { }
    }
}
