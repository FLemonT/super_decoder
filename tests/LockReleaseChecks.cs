using SuperDecoder;

internal static class LockReleaseChecks
{
    public static void Run(Action<bool, string> check)
    {
        CheckResultsLockTextAndNoJump(check);
        CheckResultsLockImagePreserved(check);
        CheckResultsLockRejections(check);
        CheckBankLockMatchesModes(check);
        CheckReceiverAndSessionLock(check);
        CheckCardEligibility(check);
        CheckSstvBankLockIgnoresRivalVisAndContinues(check);
        CheckFaxBankLockIgnoresRivalPhasingAndContinues(check);
    }

    private static void CheckResultsLockTextAndNoJump(Action<bool, string> check)
    {
        var results = new Results(Mode.Auto);
        results.Configure(new Tuning { MinConfidence = 0.55 }, null);
        results.Detect(Mode.Bpsk125, 0.90);
        results.Text(Mode.Bpsk125, "CQ DE TEST125 ");

        Snapshot before = results.Read(14070000, "USB", "SDR#", 0, 0.2, 0, null, false, true, []);
        bool locked = results.LockTo(Mode.Bpsk125);
        check(locked, "Results.LockTo(Bpsk125) succeeds for active Auto detection");

        // Rival stronger candidate must be ignored after lock.
        results.Detect(Mode.Ax25, 0.99);
        results.Text(Mode.Ax25, "RIVAL>APRS:NOJUMP");
        results.Detect(Mode.Bpsk250, 0.99);
        results.Text(Mode.Bpsk250, "OTHER250");
        results.Text(Mode.Bpsk125, "K");

        Snapshot after = results.Read(14070000, "USB", "SDR#", 0, 0.2, 0, null, false, true, []);
        check(after.Mode == Mode.Bpsk125, "Results stays locked on Bpsk125 despite stronger rival");
        check(after.Text == before.Text + "K", "Results preserves prior text and appends locked mode text only");
        check(after.CanSave, "Locked Bpsk125 text snapshot remains card-eligible");
    }

    private static void CheckResultsLockImagePreserved(Action<bool, string> check)
    {
        var results = new Results(Mode.Auto);
        results.Configure(new Tuning { MinConfidence = 0.55 }, null);
        int[] line = [unchecked((int)0xFF112233), unchecked((int)0xFF445566), unchecked((int)0xFF778899), unchecked((int)0xFFAABBCC)];
        results.Detect(Mode.Martin1, 0.92);
        results.Line(Mode.Martin1, 0, 4, line);
        results.Line(Mode.Martin1, 1, 4, line);

        Snapshot before = results.Read(14230000, "USB", "SDR#", 0, 0.3, 0.5, null, false, true, []);
        bool locked = results.LockTo(Mode.Martin1);
        check(locked, "Results.LockTo(Martin1) succeeds for active SSTV image");

        results.Detect(Mode.Ax25, 0.99);
        results.Text(Mode.Ax25, "RIVAL>FRAME:123");

        Snapshot after = results.Read(14230000, "USB", "SDR#", 0, 0.3, 0.5, null, false, true, []);
        check(after.Mode == Mode.Martin1, "Locked Martin1 image does not jump to rival");
        check(after.HasValidImage && after.Width == before.Width && after.Height == before.Height,
            "Locked Martin1 preserves image dimensions");
        check(after.ImageRevision == before.ImageRevision,
            "Locked Martin1 preserves ImageRevision");
        check(after.CanSave, "Locked Martin1 image remains card-eligible");
    }

    private static void CheckResultsLockRejections(Action<bool, string> check)
    {
        var results = new Results(Mode.Auto);
        results.Configure(new Tuning { MinConfidence = 0.55 }, null);
        results.Detect(Mode.Navtex, 0.85);
        results.Text(Mode.Navtex, "ZCZC AA01\r\n");

        check(!results.LockTo(Mode.Auto), "Results.LockTo rejects Mode.Auto");
        check(!results.LockTo(Mode.SstvAuto), "Results.LockTo rejects family mode SstvAuto");
        check(!results.LockTo(Mode.BpskAuto), "Results.LockTo rejects family mode BpskAuto");
        check(!results.LockTo(Mode.AnalogTv), "Results.LockTo rejects AnalogTv");
        check(!results.LockTo(Mode.Tv625), "Results.LockTo rejects Tv625");
        check(!results.LockTo(Mode.LiveDigitalTv), "Results.LockTo rejects LiveDigitalTv");
        check(!results.LockTo((Mode)999), "Results.LockTo rejects unknown enum value");
        check(!results.LockTo(Mode.Bpsk125), "Results.LockTo rejects mismatched inactive mode");
        check(results.LockTo(Mode.Navtex), "Results.LockTo accepts active NAVTEX");
        check(!results.LockTo(Mode.CW), "Results.LockTo rejects switching lock to another mode");
    }

    private static void CheckBankLockMatchesModes(Action<bool, string> check)
    {
        foreach (Mode target in new[] { Mode.Navtex, Mode.Bpsk125, Mode.Bpsk250 })
        {
            var results = new Results(Mode.Auto);
            var bank = new Bank(Mode.Auto, Quality.Balanced, results, captureAudio: true, tuning: new Tuning());
            results.Detect(target, 0.90);
            results.Text(target, "MSG ");
            bool locked = results.LockTo(target);
            bank.LockTo(target);
            results.Detect(Mode.CW, 0.99);
            results.Text(Mode.CW, "NOISE");
            Snapshot snap = results.Read(0, "USB", "SDR#", 0, 0, 0, null, false, true, []);
            check(locked && snap.Mode == target && snap.Text == "MSG ",
                $"Bank+Results lock preserves {target} and blocks rival output");
            check(bank.History is not null, $"Bank lock keeps audio history for {target}");
        }
    }

    private static void CheckReceiverAndSessionLock(Action<bool, string> check)
    {
        using var rx = new Receiver(static () => (0L, "USB"), new Tuning(), watchTuning: false);
        check(!rx.LockMode(Mode.Auto), "Receiver.LockMode rejects Auto");
        check(!rx.LockMode(Mode.AnalogTv), "Receiver.LockMode rejects AnalogTv");
        check(!rx.LockMode((Mode)999), "Receiver.LockMode rejects unknown mode");
        check(!rx.LockMode(Mode.Navtex), "Receiver.LockMode returns false when NAVTEX is not active");

        using var studio = new StudioSession();
        check(!studio.LockMode(Mode.Auto), "StudioSession.LockMode rejects Auto");
        check(!studio.LockMode(Mode.AnalogTv), "StudioSession.LockMode rejects AnalogTv");
        check(!studio.LockMode((Mode)999), "StudioSession.LockMode rejects unknown mode");
        check(!studio.LockMode(Mode.Bpsk125), "StudioSession.LockMode returns false when Bpsk125 is not active");
        studio.SetOptions(Mode.AnalogTv, Quality.Balanced);
        studio.SetOptions(Mode.Auto, Quality.Balanced);
        check(studio.Read().Mode == Mode.Auto, "StudioSession transitions cleanly TV -> Auto");
    }

    private static void CheckCardEligibility(Action<bool, string> check)
    {
        check(ModeRules.IsCardMode(Mode.Navtex), "NAVTEX is card-eligible");
        check(ModeRules.IsCardMode(Mode.Bpsk125), "BPSK125 is card-eligible");
        check(ModeRules.IsCardMode(Mode.Bpsk250), "BPSK250 is card-eligible");
        check(ModeRules.IsCardMode(Mode.Martin1), "Martin1 is card-eligible");
        check(ModeRules.IsCardMode(Mode.Fax120), "Fax120 is card-eligible");
        check(!ModeRules.IsCardMode(Mode.Ft8), "FT8 is excluded from cards");
        check(!ModeRules.IsCardMode(Mode.Ft4), "FT4 is excluded from cards");
        check(!ModeRules.IsCardMode(Mode.AnalogTv), "AnalogTv is excluded from cards");
        check(!ModeRules.IsCardMode(Mode.Tv625), "Tv625 is excluded from cards");
        check(!ModeRules.IsCardMode(Mode.Tv525), "Tv525 is excluded from cards");
        check(!ModeRules.IsCardMode(Mode.LiveDigitalTv), "LiveDigitalTv is excluded from cards");
    }

    private static void CheckSstvBankLockIgnoresRivalVisAndContinues(Action<bool, string> check)
    {
        var tuning = new Tuning { ImmediateImage = false, MinConfidence = 0.55 };
        var results = new Results(Mode.SstvAuto);
        var bank = new Bank(Mode.SstvAuto, Quality.Balanced, results, captureAudio: true, tuning: tuning);

        var initial = new Signals(noise: 0.005);
        initial.Vis(44); // Martin1
        initial.Martin(8);
        bank.Push(initial.Samples());

        Snapshot before = results.Read(14230000, "USB", "SDR#", 0, 0.3, 0.5, null, false, true, []);
        bool locked = before.Mode == Mode.Martin1 && before.HasValidImage && results.LockTo(Mode.Martin1);
        check(locked, "SSTV Auto acquires Martin1 image and locks in-place");
        if (!locked) return;

        bank.LockTo(Mode.Martin1);

        var rivalAndResume = new Signals(noise: 0.005);
        rivalAndResume.Vis(60); // Scottie1 rival header must be ignored after lock
        rivalAndResume.Scottie(138.240);
        rivalAndResume.Vis(44); // Martin1 resumes
        rivalAndResume.Martin(6);
        bank.Push(rivalAndResume.Samples());

        Snapshot after = results.Read(14230000, "USB", "SDR#", 0, 0.3, 1.0, null, false, true, []);
        check(after.Mode == Mode.Martin1 && after.HasValidImage,
            "Locked SSTV bank ignores rival Scottie1 VIS and preserves Martin1");
        check(after.ImageRevision > before.ImageRevision,
            "Locked SSTV bank continues updating Martin1 image after rival VIS");
        check(bank.History is not null, "Locked SSTV bank retains audio history");
    }

    private static void CheckFaxBankLockIgnoresRivalPhasingAndContinues(Action<bool, string> check)
    {
        var tuning = new Tuning { ImmediateImage = false, MinConfidence = 0.55 };
        var results = new Results(Mode.FaxAuto);
        var bank = new Bank(Mode.FaxAuto, Quality.Balanced, results, captureAudio: true, tuning: tuning);

        var initial = new Signals(noise: 0.005);
        initial.FaxRaster(120, 8, phaseBars: true);
        bank.Push(initial.Samples());

        Snapshot before = results.Read(12750000, "USB", "SDR#", 0, 0.3, 0.5, null, false, true, []);
        bool locked = before.Mode == Mode.Fax120 && before.HasValidImage && results.LockTo(Mode.Fax120);
        check(locked, "Fax Auto acquires Fax120 image and locks in-place");
        if (!locked) return;

        bank.LockTo(Mode.Fax120);

        var rival = new Signals(noise: 0.005);
        rival.FaxRaster(240, 8, phaseBars: true);
        bank.Push(rival.Samples());
        Snapshot mid = results.Read(12750000, "USB", "SDR#", 0, 0.3, 0.75, null, false, true, []);
        check(mid.Mode == Mode.Fax120 && mid.HasValidImage,
            "Locked Fax bank ignores rival Fax240 phasing and stays on Fax120");

        var resume = new Signals(noise: 0.005);
        resume.FaxRaster(120, 8, phaseBars: false);
        bank.Push(resume.Samples());
        Snapshot after = results.Read(12750000, "USB", "SDR#", 0, 0.3, 1.0, null, false, true, []);
        check(after.Mode == Mode.Fax120 && after.HasValidImage &&
              after.Height > mid.Height && after.ImageRevision >= mid.ImageRevision,
            "Locked Fax bank continues updating Fax120 image after rival phasing");
        check(bank.History is not null, "Locked Fax bank retains audio history");
    }
}
