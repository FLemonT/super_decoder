using SuperDecoder;

internal static class CropRegressionChecks
{
    private static int Gray(int gray) =>
        unchecked((int)(0xFF000000u | ((uint)Math.Clamp(gray, 0, 255) * 0x010101u)));

    private static int GrayAt(Snapshot snapshot, int row, int column) =>
        snapshot.Argb is { } pixels
            ? (pixels[row * snapshot.Width + column] >> 16) & 255
            : -1;

    private static Snapshot Read(Results results) =>
        results.Read(0, "USB", "SDR#", 0, 0, 0, null, false, true, []);

    private static int[] FaxBarLine(int width, int blackStart, int blackWidth, int row)
    {
        int[] line = new int[width];
        for (int x = 0; x < width; x++)
        {
            bool inBar = blackWidth > 0 && ((x - blackStart + width) % width) < blackWidth;
            line[x] = inBar ? Gray(0) : Gray(150 + ((x * 7 + row * 13) % 80));
        }

        return line;
    }

    internal static void Run(Action<bool, string> check)
    {
        FaxRepeatedCropAndImmutability(check);
        SstvRepeatedCropAndImmutability(check);
        FaxAlignCropCombinedAndReset(check);
        BoundedMemoryAndCorrections(check);
        ManualTextModes(check);
    }

    private static void FaxRepeatedCropAndImmutability(Action<bool, string> check)
    {
        const int width = 32;
        const int fullHeight = 2048;
        var fax = new Results(Mode.Fax120);
        int[] line = new int[width];

        for (int y = 0; y < 16; y++)
        {
            Array.Fill(line, Gray(y * 10 + 5));
            fax.Line(Mode.Fax120, y, fullHeight, line);
        }

        Snapshot s0 = Read(fax);
        int cut1 = fax.QuickCrop(4);
        Snapshot s1 = Read(fax);
        int cut2 = fax.QuickCrop(5);
        Snapshot s2 = Read(fax);

        bool repeatedOk = cut1 == 4 && cut2 == 5 &&
            s0.Height == 16 && GrayAt(s0, 0, 0) == 5 &&
            s1.Height == 12 && GrayAt(s1, 0, 0) == 45 &&
            s2.Height == 7 && GrayAt(s2, 0, 0) == 95 && GrayAt(s2, 6, 0) == 155 &&
            s1.ImageRevision != s0.ImageRevision && s2.ImageRevision != s1.ImageRevision;
        check(repeatedOk, $"fax repeated crop preserves old snapshots and bumps revision (cut1={cut1}, cut2={cut2}, h={s2.Height})");

        // Stale row above crop offset is ignored; continued rows append below cropped image.
        Array.Fill(line, Gray(250));
        fax.Line(Mode.Fax120, 3, fullHeight, line);
        Array.Fill(line, Gray(165));
        fax.Line(Mode.Fax120, 16, fullHeight, line);
        Array.Fill(line, Gray(175));
        fax.Line(Mode.Fax120, 17, fullHeight, line);
        Snapshot s3 = Read(fax);

        bool streamOk = s3.Height == 9 &&
            GrayAt(s3, 0, 0) == 95 && GrayAt(s3, 7, 0) == 165 && GrayAt(s3, 8, 0) == 175 &&
            s2.Height == 7 && GrayAt(s2, 0, 0) == 95 && GrayAt(s2, 6, 0) == 155;
        check(streamOk, $"fax continued streaming after repeated crop ignores stale rows and keeps prior snapshot immutable (h={s3.Height})");

        // Clear all rows, continue on same page, then reset on new page (y = 0).
        int cutAll = fax.QuickCrop(100);
        Snapshot cleared = Read(fax);
        int cutEmpty = fax.QuickCrop(1);

        Array.Fill(line, Gray(185));
        fax.Line(Mode.Fax120, 18, fullHeight, line);
        Snapshot resumed = Read(fax);

        Array.Fill(line, Gray(222));
        fax.Line(Mode.Fax120, 0, fullHeight, line);
        Snapshot newPage = Read(fax);

        bool resetOk = cutAll == 9 && cleared.Argb is null && cleared.Height == 0 && cutEmpty == -1 &&
            resumed.Height == 1 && GrayAt(resumed, 0, 0) == 185 &&
            newPage.Height == 1 && GrayAt(newPage, 0, 0) == 222 &&
            newPage.ImageRevision != resumed.ImageRevision &&
            GrayAt(resumed, 0, 0) == 185;
        check(resetOk, $"fax clear-all, same-page resume and new-page reset (cutAll={cutAll}, resumedH={resumed.Height}, newH={newPage.Height})");
    }

    private static void SstvRepeatedCropAndImmutability(Action<bool, string> check)
    {
        const int width = 16;
        const int fullHeight = 20;
        var sstv = new Results(Mode.Martin1);
        int[] line = new int[width];

        for (int y = 0; y < 6; y++)
        {
            Array.Fill(line, Gray(y * 20 + 10));
            sstv.Line(Mode.Martin1, y, fullHeight, line);
        }

        Snapshot s0 = Read(sstv);
        int cut1 = sstv.QuickCrop(2);
        Snapshot s1 = Read(sstv);
        int cut2 = sstv.QuickCrop(3);
        Snapshot s2 = Read(sstv);

        bool repeatedOk = cut1 == 2 && cut2 == 3 &&
            s0.Height == 20 && GrayAt(s0, 0, 0) == 10 && Math.Abs(s0.Progress - 6.0 / 20.0) < 1e-6 &&
            s1.Height == 18 && s1.Argb?.Length == width * 18 && GrayAt(s1, 0, 0) == 50 && Math.Abs(s1.Progress - 4.0 / 20.0) < 1e-6 &&
            s2.Height == 15 && s2.Argb?.Length == width * 15 && GrayAt(s2, 0, 0) == 110 && Math.Abs(s2.Progress - 1.0 / 20.0) < 1e-6 &&
            s1.ImageRevision != s0.ImageRevision && s2.ImageRevision != s1.ImageRevision;
        check(repeatedOk, $"sstv repeated crop updates height, progress and keeps old snapshots immutable (h1={s1.Height}, h2={s2.Height})");

        // Stale row ignored; continued rows map below cropped top.
        Array.Fill(line, Gray(250));
        sstv.Line(Mode.Martin1, 2, fullHeight, line);
        Array.Fill(line, Gray(130));
        sstv.Line(Mode.Martin1, 6, fullHeight, line);
        Array.Fill(line, Gray(150));
        sstv.Line(Mode.Martin1, 7, fullHeight, line);
        Snapshot s3 = Read(sstv);

        bool streamOk = s3.Height == 15 &&
            GrayAt(s3, 0, 0) == 110 && GrayAt(s3, 1, 0) == 130 && GrayAt(s3, 2, 0) == 150 &&
            Math.Abs(s3.Progress - 3.0 / 20.0) < 1e-6 &&
            GrayAt(s2, 1, 0) == 0;
        check(streamOk, $"sstv continued streaming after repeated crop maps rows and keeps prior snapshot immutable (h={s3.Height})");

        // Crop entire remaining frame, verify late rows ignored, then reset on new frame (y = 0).
        int cutAll = sstv.QuickCrop(15);
        Snapshot cleared = Read(sstv);
        Array.Fill(line, Gray(190));
        sstv.Line(Mode.Martin1, 8, fullHeight, line);
        Snapshot stillCleared = Read(sstv);

        Array.Fill(line, Gray(210));
        sstv.Line(Mode.Martin1, 0, fullHeight, line);
        Snapshot nextFrame = Read(sstv);

        bool resetOk = cutAll == 15 && cleared.Argb is null && stillCleared.Argb is null &&
            nextFrame.Height == fullHeight && nextFrame.Argb?.Length == width * fullHeight &&
            GrayAt(nextFrame, 0, 0) == 210 && GrayAt(nextFrame, 1, 0) == 0 &&
            Math.Abs(nextFrame.Progress - 1.0 / 20.0) < 1e-6 &&
            nextFrame.ImageRevision != s3.ImageRevision;
        check(resetOk, $"sstv crop-all suppresses remaining lines and resets on new frame (cutAll={cutAll}, nextH={nextFrame.Height})");
    }

    private static void FaxAlignCropCombinedAndReset(Action<bool, string> check)
    {
        const int width = 1000;
        const int barStart = 300;
        const int barWidth = 42;
        const int fullHeight = 2048;

        var fax = new Results(Mode.Fax120);
        for (int y = 0; y < 16; y++)
        {
            fax.Line(Mode.Fax120, y, fullHeight, FaxBarLine(width, barStart, barWidth, y));
        }

        Snapshot beforeAlign = Read(fax);
        int shift1 = fax.QuickAlignFax();
        Snapshot afterAlign = Read(fax);
        int shift2 = fax.QuickAlignFax();
        Snapshot afterSecondAlign = Read(fax);

        bool alignOk = shift1 == barStart && shift2 == 0 &&
            GrayAt(beforeAlign, 4, barStart + 4) < 20 &&
            GrayAt(afterAlign, 4, 4) < 20 && GrayAt(afterAlign, 4, barWidth + 5) > 100 &&
            afterAlign.ImageRevision != beforeAlign.ImageRevision &&
            afterSecondAlign.ImageRevision == afterAlign.ImageRevision;
        check(alignOk, $"fax quick align keeps old snapshot immutable, bumps revision, and is idempotent (s1={shift1}, s2={shift2})");

        // Repeated crop after align preserves shift for continued rows, even after clearing all rows.
        int c1 = fax.QuickCrop(4);
        int c2 = fax.QuickCrop(4);
        fax.Line(Mode.Fax120, 16, fullHeight, FaxBarLine(width, barStart, barWidth, 16));
        Snapshot afterCropStream = Read(fax);

        int cAll = fax.QuickCrop(100);
        fax.Line(Mode.Fax120, 17, fullHeight, FaxBarLine(width, barStart, barWidth, 17));
        Snapshot afterClearStream = Read(fax);

        bool combinedOk = c1 == 4 && c2 == 4 && cAll == 9 &&
            afterCropStream.Height == 9 && GrayAt(afterCropStream, 8, 4) < 20 && GrayAt(afterCropStream, 8, barWidth + 5) > 100 &&
            afterClearStream.Height == 1 && GrayAt(afterClearStream, 0, 4) < 20 && GrayAt(afterClearStream, 0, barWidth + 5) > 100;
        check(combinedOk, $"fax quick align persists across repeated crop and clear-all resume (h1={afterCropStream.Height}, h2={afterClearStream.Height})");

        // New page (y = 0) resets both crop offset and horizontal align shift.
        int[] marker = new int[width];
        Array.Fill(marker, Gray(10));
        marker[500] = Gray(220);
        fax.Line(Mode.Fax120, 0, fullHeight, marker);
        Snapshot newPage = Read(fax);
        check(newPage.Height == 1 && GrayAt(newPage, 0, 500) == 220 && newPage.ImageRevision != afterClearStream.ImageRevision,
            $"fax new page resets both quick crop and quick align shift (h={newPage.Height}, marker={GrayAt(newPage, 0, 500)})");
    }

    private static void BoundedMemoryAndCorrections(Action<bool, string> check)
    {
        const int width = 32;
        const int fullHeight = 2048;
        var fax = new Results(Mode.Fax120);
        int[] line = new int[width];

        // Grow fax buffer past 128 rows (capacity 256), then crop down to 10 rows and verify shrinkage.
        for (int y = 0; y < 200; y++)
        {
            Array.Fill(line, Gray(y % 200));
            fax.Line(Mode.Fax120, y, fullHeight, line);
        }

        Snapshot grown = Read(fax);
        int grownCapRows = (grown.Argb?.Length ?? 0) / width;

        fax.QuickCrop(190);
        Snapshot shrunk = Read(fax);
        int shrunkCapRows = (shrunk.Argb?.Length ?? 0) / width;

        // Clear all rows and append one row: capacity must start small again (64), not stay at 256.
        fax.QuickCrop(10);
        Snapshot empty = Read(fax);
        Array.Fill(line, Gray(88));
        fax.Line(Mode.Fax120, 200, fullHeight, line);
        Snapshot restarted = Read(fax);
        int restartedCapRows = (restarted.Argb?.Length ?? 0) / width;

        bool boundedOk = grownCapRows == 256 &&
            shrunk.Height == 10 && shrunkCapRows == 64 &&
            empty.Argb is null &&
            restarted.Height == 1 && restartedCapRows == 64;
        check(boundedOk, $"fax quick crop bounds backing buffer memory (grown={grownCapRows}, shrunk={shrunkCapRows}, restarted={restartedCapRows})");

        // In-place row correction clones buffer so published snapshot stays immutable and bumps revision.
        Array.Fill(line, Gray(99));
        fax.Line(Mode.Fax120, 200, fullHeight, line);
        Snapshot corrected = Read(fax);
        check(GrayAt(restarted, 0, 0) == 88 && GrayAt(corrected, 0, 0) == 99 &&
              !ReferenceEquals(restarted.Argb, corrected.Argb) &&
              corrected.ImageRevision != restarted.ImageRevision,
            "fax row correction keeps prior snapshot immutable and bumps revision");
    }

    private static void ManualTextModes(Action<bool, string> check)
    {
        static void VerifyManualText(Mode mode, Action<bool, string> check)
        {
            var results = new Results(mode);
            results.Detect(mode, 0.85);
            results.Text(mode, "CQ K1ABC FN42\n");
            Snapshot snap = Read(results);
            check(snap.Mode == mode && snap.Text == "CQ K1ABC FN42\n" && snap.Confidence >= 0.80 &&
                  results.QuickCrop(1) == -1 && results.QuickAlignFax() == -1,
                $"manual text mode {mode} produces text cleanly and rejects image quick tools");
        }

        VerifyManualText(Mode.CW, check);

        foreach (string name in new[] { "Ft8", "Ft4" })
        {
            if (Enum.TryParse(name, out Mode mode))
            {
                VerifyManualText(mode, check);
            }
        }
    }
}
