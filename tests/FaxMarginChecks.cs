using System.Diagnostics;
using SuperDecoder;

internal static class FaxMarginChecks
{
    public static void Run(Action<bool, string> check)
    {
        PositiveRealLikeChecks(check);
        NegativeMapContentChecks(check);
        BogusSizeChecks(check);
        WideImagePerformanceChecks(check);
    }

    private static int Gray(int value) =>
        unchecked((int)(0xFF000000u | ((uint)Math.Clamp(value, 0, 255) * 0x010101u)));

    private static int[] CreateImage(int width, int height, int backgroundGray)
    {
        var pixels = new int[width * height];
        Array.Fill(pixels, Gray(backgroundGray));
        return pixels;
    }

    private static void DrawCircularBar(int[] pixels, int width, int height, int startX, int barWidth, int gray, int startRow = 0, int endRow = -1)
    {
        int lastRow = endRow < 0 ? height : Math.Min(height, endRow);
        int color = Gray(gray);
        for (int y = Math.Max(0, startRow); y < lastRow; y++)
        {
            int rowBase = y * width;
            for (int dx = 0; dx < barWidth; dx++)
            {
                int x = (startX + dx) % width;
                if (x < 0) x += width;
                pixels[rowBase + x] = color;
            }
        }
    }

    private static void PositiveRealLikeChecks(Action<bool, string> check)
    {
        // 1. Weather-map-like chart with diagonal isobars, horizontal grid lines, a legend box, and a shifted margin.
        const int width = 1000;
        const int height = 64;
        const int barStart = 340;
        const int barWidth = 42;
        int[] map = CreateImage(width, height, 220);
        for (int y = 0; y < height; y++)
        {
            int rowBase = y * width;
            // Horizontal latitude lines on a few rows.
            if (y % 16 == 8)
            {
                for (int x = 0; x < width; x++) map[rowBase + x] = Gray(40);
            }

            // Diagonal isobar curves across the chart.
            int iso1 = (120 + y * 5) % width;
            int iso2 = (700 - y * 4 + width) % width;
            for (int k = 0; k < 3; k++)
            {
                map[rowBase + (iso1 + k) % width] = Gray(30);
                map[rowBase + (iso2 + k) % width] = Gray(35);
            }
        }

        // Partial-height dark legend box in top-right should not fool the margin locator.
        DrawCircularBar(map, width, height, 780, 50, 20, startRow: 4, endRow: 22);
        // True full-height WEFAX dead-sector black margin.
        DrawCircularBar(map, width, height, barStart, barWidth, 12);

        bool foundMap = FaxImageAnalyzer.TryFindBlackBarStart(map, width, height, out int mapStart);
        check(foundMap && Math.Abs(mapStart - barStart) <= 1,
            $"real-like weather map locates black margin (found={foundMap}, start={mapStart}, expected={barStart})");

        // 2. Already aligned margin at x = 0.
        int[] aligned = CreateImage(width, 48, 210);
        DrawCircularBar(aligned, width, 48, 0, barWidth, 10);
        bool foundZero = FaxImageAnalyzer.TryFindBlackBarStart(aligned, width, 48, out int zeroStart);
        check(foundZero && zeroStart == 0,
            $"aligned margin at x=0 is detected cleanly (found={foundZero}, start={zeroStart})");

        // 3. Wrapped across the scanline seam (both mid-split and 1-px before seam).
        foreach (int wrapStart in new[] { width - 18, width - 1 })
        {
            int[] wrapped = CreateImage(width, 32, 205);
            DrawCircularBar(wrapped, width, 32, wrapStart, barWidth, 8);
            bool foundWrap = FaxImageAnalyzer.TryFindBlackBarStart(wrapped, width, 32, out int detectedWrap);
            check(foundWrap && detectedWrap == wrapStart,
                $"wrap-seam margin at x={wrapStart} detected (found={foundWrap}, start={detectedWrap})");
        }

        // 4. Noisy HF reception: additive noise, soft 2-px edges, and ~11% static burst scanlines.
        const int noisyStart = 610;
        const int noisyWidth = 44;
        int[] noisy = new int[width * height];
        var rng = new Random(42);
        for (int y = 0; y < height; y++)
        {
            int rowBase = y * width;
            bool staticBurst = (y % 9) == 4;
            for (int x = 0; x < width; x++)
            {
                if (staticBurst)
                {
                    noisy[rowBase + x] = Gray(rng.Next(0, 256));
                    continue;
                }

                int rel = (x - noisyStart + width) % width;
                int baseGray;
                if (rel < noisyWidth)
                {
                    baseGray = 25;
                }
                else if (rel == width - 1 || rel == noisyWidth)
                {
                    baseGray = 115;
                }
                else
                {
                    baseGray = 205;
                }

                int jitter = rng.Next(-42, 43);
                noisy[rowBase + x] = Gray(baseGray + jitter);
            }
        }

        bool foundNoisy = FaxImageAnalyzer.TryFindBlackBarStart(noisy, width, height, out int detectedNoisy);
        check(foundNoisy && Math.Abs(detectedNoisy - noisyStart) <= 3,
            $"noisy HF fax with static bursts and soft edges detected (found={foundNoisy}, start={detectedNoisy}, expected={noisyStart})");
    }

    private static void NegativeMapContentChecks(Action<bool, string> check)
    {
        const int width = 1000;
        const int height = 64;

        // 1. Wide dark region (25% of width): only one-sided contrast at each edge.
        int[] wideDark = CreateImage(width, height, 215);
        DrawCircularBar(wideDark, width, height, 200, 250, 10);
        check(!FaxImageAnalyzer.TryFindBlackBarStart(wideDark, width, height, out _),
            "rejects wide dark region lacking two-sided margin width");

        // 2. Slightly overwide dark block (11% of width).
        int[] overwide = CreateImage(width, height, 215);
        DrawCircularBar(overwide, width, height, 400, 110, 10);
        check(!FaxImageAnalyzer.TryFindBlackBarStart(overwide, width, height, out _),
            "rejects overwide 11% dark block");

        // 3. Ambiguous duplicate bars of equal strength.
        int[] duplicate = CreateImage(width, height, 215);
        DrawCircularBar(duplicate, width, height, 200, 42, 10);
        DrawCircularBar(duplicate, width, height, 680, 42, 10);
        check(!FaxImageAnalyzer.TryFindBlackBarStart(duplicate, width, height, out _),
            "rejects ambiguous image with two equal dark bars");

        // 4. Periodic vertical stripes / grid.
        int[] stripes = CreateImage(width, height, 215);
        for (int s = 0; s < 5; s++)
        {
            DrawCircularBar(stripes, width, height, s * 200 + 30, 40, 15);
        }

        check(!FaxImageAnalyzer.TryFindBlackBarStart(stripes, width, height, out _),
            "rejects periodic vertical stripes");

        // 5. Partial-height dark box (top 55% only, e.g. map title/legend block).
        int[] partial = CreateImage(width, height, 215);
        DrawCircularBar(partial, width, height, 320, 42, 10, startRow: 0, endRow: 35);
        check(!FaxImageAnalyzer.TryFindBlackBarStart(partial, width, height, out _),
            "rejects partial-height dark box");

        // 6. Slanted / diagonal dark band drifting across rows.
        int[] slanted = CreateImage(width, height, 215);
        for (int y = 0; y < height; y++)
        {
            int x0 = 300 + (y * 28) / (height - 1);
            DrawCircularBar(slanted, width, height, x0, 42, 10, startRow: y, endRow: y + 1);
        }

        check(!FaxImageAnalyzer.TryFindBlackBarStart(slanted, width, height, out _),
            "rejects slanted diagonal dark feature");

        // 7. Step-shifted bar (unstable horizontal position between top and bottom halves).
        int[] stepShifted = CreateImage(width, height, 215);
        DrawCircularBar(stepShifted, width, height, 300, 42, 10, startRow: 0, endRow: height / 2);
        DrawCircularBar(stepShifted, width, height, 330, 42, 10, startRow: height / 2, endRow: height);
        check(!FaxImageAnalyzer.TryFindBlackBarStart(stepShifted, width, height, out _),
            "rejects step-shifted unstable dark bar");

        // 8. Two parallel thin vertical lines with bright interior.
        int[] parallel = CreateImage(width, height, 215);
        DrawCircularBar(parallel, width, height, 400, 6, 10);
        DrawCircularBar(parallel, width, height, 436, 6, 10);
        check(!FaxImageAnalyzer.TryFindBlackBarStart(parallel, width, height, out _),
            "rejects hollow pair of parallel thin vertical lines");

        // 9. Smooth horizontal luminance gradient.
        int[] gradient = new int[width * height];
        for (int y = 0; y < height; y++)
        {
            int rowBase = y * width;
            for (int x = 0; x < width; x++)
            {
                int g = (int)Math.Round(127.5 * (1.0 + Math.Cos(2.0 * Math.PI * x / width)));
                gradient[rowBase + x] = Gray(g);
            }
        }

        check(!FaxImageAnalyzer.TryFindBlackBarStart(gradient, width, height, out _),
            "rejects smooth horizontal gradient");

        // 10. Weak low-contrast gray dip.
        int[] weak = CreateImage(width, height, 140);
        DrawCircularBar(weak, width, height, 350, 42, 115);
        check(!FaxImageAnalyzer.TryFindBlackBarStart(weak, width, height, out _),
            "rejects weak low-contrast gray band");

        // 11. Pure black, pure white, and broadband random noise.
        check(!FaxImageAnalyzer.TryFindBlackBarStart(CreateImage(width, height, 0), width, height, out _),
            "rejects solid black image");
        check(!FaxImageAnalyzer.TryFindBlackBarStart(CreateImage(width, height, 255), width, height, out _),
            "rejects solid white image");

        var rng = new Random(123);
        int[] pureNoise = new int[width * height];
        for (int i = 0; i < pureNoise.Length; i++) pureNoise[i] = Gray(rng.Next(0, 256));
        check(!FaxImageAnalyzer.TryFindBlackBarStart(pureNoise, width, height, out _),
            "rejects broadband random noise");
    }

    private static void BogusSizeChecks(Action<bool, string> check)
    {
        int[] small = new int[64];
        check(!FaxImageAnalyzer.TryFindBlackBarStart(null!, 100, 10, out _),
            "guards null pixel buffer");
        check(!FaxImageAnalyzer.TryFindBlackBarStart(small, 0, 10, out _),
            "guards zero width");
        check(!FaxImageAnalyzer.TryFindBlackBarStart(small, -100, 10, out _),
            "guards negative width");
        check(!FaxImageAnalyzer.TryFindBlackBarStart(small, 100, 0, out _),
            "guards zero height");
        check(!FaxImageAnalyzer.TryFindBlackBarStart(small, 100, -5, out _),
            "guards negative height");
        check(!FaxImageAnalyzer.TryFindBlackBarStart(new int[16 * 16], 16, 16, out _),
            "guards too-narrow width < 24");
        check(!FaxImageAnalyzer.TryFindBlackBarStart(new int[100 * 3], 100, 3, out _),
            "guards too-short height < 4");
        check(!FaxImageAnalyzer.TryFindBlackBarStart(new int[100 * 5], 100, 10, out _),
            "guards truncated buffer smaller than width*height");
        check(!FaxImageAnalyzer.TryFindBlackBarStart(small, 100_000, 100_000, out _),
            "guards int overflow in width*height");
        check(!FaxImageAnalyzer.TryFindBlackBarStart(small, int.MaxValue, 4, out _),
            "guards int.MaxValue width");
    }

    private static void WideImagePerformanceChecks(Action<bool, string> check)
    {
        const int wideWidth = 16384;
        const int wideHeight = 16;
        const int wideStart = 7123;
        const int wideBarWidth = 688; // ~4.2%

        int[] wide = CreateImage(wideWidth, wideHeight, 210);
        DrawCircularBar(wide, wideWidth, wideHeight, wideStart, wideBarWidth, 12);

        var sw = Stopwatch.StartNew();
        bool found = FaxImageAnalyzer.TryFindBlackBarStart(wide, wideWidth, wideHeight, out int detected);
        sw.Stop();

        check(found && Math.Abs(detected - wideStart) <= 2 && sw.ElapsedMilliseconds < 1000,
            $"very wide image ({wideWidth}x{wideHeight}) avoids O(width^2) and finds margin (found={found}, start={detected}, expected={wideStart}, ms={sw.ElapsedMilliseconds})");
    }
}
