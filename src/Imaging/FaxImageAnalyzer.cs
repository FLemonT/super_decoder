namespace SuperDecoder;

/// <summary>
/// Lightweight pixel-domain helpers for RadioFax post-processing. The WEFAX dead-sector
/// margin is a stable vertical dark strip roughly 4.2% wide on the left side of a correctly
/// aligned scanline; when the line phase is off it appears anywhere along the circular line.
/// </summary>
internal static class FaxImageAnalyzer
{
    private const double ExpectedMarginFraction = 0.042;
    private const int MinWidth = 24;
    private const int MinHeight = 4;
    private const int MaxSampledRows = 128;
    private const int MaxVerifyRows = 64;
    private const int MaxCoarsePositions = 1024;
    private const int MaxCoarseWidths = 18;
    private const double MinBandScore = 0.22;
    private const double MaxRunnerUpRatio = 0.78;
    private const double MinRunnerUpGap = 0.08;

    /// <summary>
    /// Finds the circular column where the stationary RadioFax black margin starts.
    /// Returns false when no reliable, unambiguous full-height dark strip is present.
    /// </summary>
    public static bool TryFindBlackBarStart(int[] argb, int width, int height, out int barStart)
    {
        barStart = 0;
        if (argb is null || width < MinWidth || height < MinHeight)
        {
            return false;
        }

        long pixelCount = (long)width * height;
        if (pixelCount > argb.Length || width > (int.MaxValue - 1) / 2)
        {
            return false;
        }

        // Sample evenly spaced scanlines spanning [0, height - 1] so analysis stays O(width).
        int sampledRows = Math.Min(height, MaxSampledRows);
        var sampledRowIndices = new int[sampledRows];
        var sum = new double[width];
        var sumSq = new double[width];
        var dark = new double[width];

        for (int i = 0; i < sampledRows; i++)
        {
            int y = (int)((long)i * (height - 1) / (sampledRows - 1));
            sampledRowIndices[i] = y;
            int rowBase = (int)((long)y * width);

            for (int x = 0; x < width; x++)
            {
                double lum = Luminance(argb[rowBase + x]);
                sum[x] += lum;
                sumSq[x] += lum * lum;
                if (lum < 0.45)
                {
                    dark[x] += 1.0;
                }
            }
        }

        var colMean = new double[width];
        var colStd = new double[width];
        var colDark = new double[width];
        double invRows = 1.0 / sampledRows;
        double totalMean = 0.0;
        for (int x = 0; x < width; x++)
        {
            double mean = sum[x] * invRows;
            double variance = Math.Max(0.0, sumSq[x] * invRows - mean * mean);
            colMean[x] = mean;
            colStd[x] = Math.Sqrt(variance);
            colDark[x] = dark[x] * invRows;
            totalMean += mean;
        }

        // Circular prefix sums over two copies of the scanline.
        int doubled = width * 2;
        var prefMean = new double[doubled + 1];
        var prefStd = new double[doubled + 1];
        var prefDark = new double[doubled + 1];
        for (int i = 0; i < doubled; i++)
        {
            int x = i < width ? i : i - width;
            prefMean[i + 1] = prefMean[i] + colMean[x];
            prefStd[i + 1] = prefStd[i] + colStd[x];
            prefDark[i + 1] = prefDark[i] + colDark[x];
        }

        int wMin = Math.Max(3, (int)Math.Round(width * 0.022));
        int wMax = Math.Max(wMin, Math.Min(width / 3, (int)Math.Round(width * 0.075)));
        double expectedWidth = Math.Max(1.0, width * ExpectedMarginFraction);

        int[] candidateWidths = BuildCandidateWidths(wMin, wMax, (int)Math.Round(expectedWidth));
        int xStep = Math.Max(1, width / MaxCoarsePositions);
        int coarseCount = (width + xStep - 1) / xStep;
        var coarseBestScore = new double[coarseCount];
        var coarseBestWidth = new int[coarseCount];
        Array.Fill(coarseBestScore, -1.0);

        double bestScore = -1.0;
        int bestStart = 0;
        int bestWidth = wMin;

        for (int wi = 0; wi < candidateWidths.Length; wi++)
        {
            int w = candidateWidths[wi];
            for (int ci = 0, x0 = 0; ci < coarseCount; ci++, x0 += xStep)
            {
                double score = EvaluateBand(
                    x0, w, width, expectedWidth, totalMean,
                    colMean, prefMean, prefStd, prefDark);

                if (score > coarseBestScore[ci])
                {
                    coarseBestScore[ci] = score;
                    coarseBestWidth[ci] = w;
                }

                if (score > bestScore)
                {
                    bestScore = score;
                    bestStart = x0;
                    bestWidth = w;
                }
            }
        }

        if (bestScore < MinBandScore)
        {
            return false;
        }

        // Local coordinate refinement at step 1 to recover exact edges in O(width / 16) time.
        int wStep = candidateWidths.Length > 1 ? Math.Max(1, (wMax - wMin) / (candidateWidths.Length - 1)) : 1;
        int refineX = Math.Max(4, xStep + wStep / 2);
        int refineW = Math.Max(4, wStep + xStep);

        for (int pass = 0; pass < 2; pass++)
        {
            int baseStart = bestStart;
            int baseWidth = bestWidth;

            // Refine left edge while holding right edge fixed.
            for (int dx = -refineX; dx <= refineX; dx++)
            {
                int candW = baseWidth - dx;
                if (candW < wMin || candW > wMax)
                {
                    continue;
                }

                int candX = Wrap(baseStart + dx, width);
                double score = EvaluateBand(
                    candX, candW, width, expectedWidth, totalMean,
                    colMean, prefMean, prefStd, prefDark);
                if (score > bestScore)
                {
                    bestScore = score;
                    bestStart = candX;
                    bestWidth = candW;
                }
            }

            // Refine right edge while holding left edge fixed.
            baseStart = bestStart;
            baseWidth = bestWidth;
            for (int dw = -refineW; dw <= refineW; dw++)
            {
                int candW = baseWidth + dw;
                if (candW < wMin || candW > wMax)
                {
                    continue;
                }

                double score = EvaluateBand(
                    baseStart, candW, width, expectedWidth, totalMean,
                    colMean, prefMean, prefStd, prefDark);
                if (score > bestScore)
                {
                    bestScore = score;
                    bestWidth = candW;
                }
            }

            // Refine pure horizontal shift with width fixed.
            baseStart = bestStart;
            baseWidth = bestWidth;
            for (int dx = -refineX; dx <= refineX; dx++)
            {
                if (dx == 0)
                {
                    continue;
                }

                int candX = Wrap(baseStart + dx, width);
                double score = EvaluateBand(
                    candX, baseWidth, width, expectedWidth, totalMean,
                    colMean, prefMean, prefStd, prefDark);
                if (score > bestScore)
                {
                    bestScore = score;
                    bestStart = candX;
                }
            }

            refineX = 4;
            refineW = 4;
        }

        // Reject ambiguous images where another disjoint dark strip scores comparably.
        double runnerUpScore = -1.0;
        for (int ci = 0, x0 = 0; ci < coarseCount; ci++, x0 += xStep)
        {
            double s = coarseBestScore[ci];
            if (s <= runnerUpScore || s < 0.0)
            {
                continue;
            }

            int w = coarseBestWidth[ci];
            if (BandsOverlapCircular(x0, w, bestStart, bestWidth, width, margin: 4))
            {
                continue;
            }

            runnerUpScore = s;
        }

        if (runnerUpScore >= bestScore * MaxRunnerUpRatio ||
            (runnerUpScore >= MinBandScore && bestScore - runnerUpScore < MinRunnerUpGap))
        {
            return false;
        }

        // Verify vertical continuity, both-sides contrast, and horizontal position stability across rows.
        if (!VerifyMultiRowStability(argb, width, sampledRowIndices, bestStart, bestWidth))
        {
            return false;
        }

        barStart = bestStart;
        return true;
    }

    private static double EvaluateBand(
        int x0,
        int w,
        int width,
        double expectedWidth,
        double totalMean,
        double[] colMean,
        double[] prefMean,
        double[] prefStd,
        double[] prefDark)
    {
        double sumMean = prefMean[x0 + w] - prefMean[x0];
        double bandMean = sumMean / w;
        if (bandMean > 0.38)
        {
            return -1.0;
        }

        double bandStd = (prefStd[x0 + w] - prefStd[x0]) / w;
        if (bandStd > 0.24)
        {
            return -1.0;
        }

        double bandDark = (prefDark[x0 + w] - prefDark[x0]) / w;
        if (bandDark < 0.60)
        {
            return -1.0;
        }

        // Require interior uniformity so two parallel thin lines cannot masquerade as a solid margin.
        int third = Math.Max(1, w / 3);
        int midLen = Math.Max(1, w - 2 * third);
        double leftThirdMean = (prefMean[x0 + third] - prefMean[x0]) / third;
        double midThirdMean = (prefMean[x0 + third + midLen] - prefMean[x0 + third]) / midLen;
        double rightThirdMean = (prefMean[x0 + w] - prefMean[x0 + w - third]) / third;
        double maxThirdMean = Math.Max(leftThirdMean, Math.Max(midThirdMean, rightThirdMean));
        if (maxThirdMean > 0.46 || maxThirdMean - bandMean > 0.18)
        {
            return -1.0;
        }

        double restMean = (totalMean - sumMean) / Math.Max(1, width - w);
        double globalContrast = restMean - bandMean;
        if (globalContrast < 0.14)
        {
            return -1.0;
        }

        // Require signed positive contrast against BOTH flanks (full shoulder and immediate skirt).
        int flankW = Math.Clamp(w / 2, 3, Math.Max(3, width / 16));
        int nearFlankW = Math.Clamp(w / 4, 2, flankW);

        int leftStart = Wrap(x0 - flankW, width);
        int rightStart = Wrap(x0 + w, width);
        double leftFlankMean = (prefMean[leftStart + flankW] - prefMean[leftStart]) / flankW;
        double rightFlankMean = (prefMean[rightStart + flankW] - prefMean[rightStart]) / flankW;
        double minSideContrast = Math.Min(leftFlankMean - bandMean, rightFlankMean - bandMean);
        if (minSideContrast < 0.14)
        {
            return -1.0;
        }

        int nearLeftStart = Wrap(x0 - nearFlankW, width);
        double nearLeftMean = (prefMean[nearLeftStart + nearFlankW] - prefMean[nearLeftStart]) / nearFlankW;
        double nearRightMean = (prefMean[rightStart + nearFlankW] - prefMean[rightStart]) / nearFlankW;
        double minNearContrast = Math.Min(nearLeftMean - bandMean, nearRightMean - bandMean);
        if (minNearContrast < 0.10)
        {
            return -1.0;
        }

        double leftStep = Math.Max(0.0, colMean[Wrap(x0 - 1, width)] - colMean[x0]);
        double rightStep = Math.Max(0.0, colMean[rightStart] - colMean[Wrap(x0 + w - 1, width)]);
        double edgeScore = Math.Clamp(0.5 * (leftStep + rightStep) * 1.8, 0.0, 1.0);

        double stability = Math.Clamp(1.0 - bandStd / 0.28, 0.0, 1.0);
        double darkness = Math.Clamp((0.44 - bandMean) / 0.38, 0.0, 1.0);
        double sideContrast = Math.Clamp(minSideContrast / 0.45, 0.0, 1.0);
        double globalContrastScore = Math.Clamp(globalContrast / 0.45, 0.0, 1.0);
        double widthFit = Math.Clamp(
            1.0 - Math.Abs(w - expectedWidth) / Math.Max(1.0, expectedWidth * 0.75),
            0.0,
            1.0);

        return darkness * (0.25 + 0.75 * stability) *
            (0.32 * sideContrast + 0.23 * globalContrastScore + 0.20 * edgeScore + 0.15 * widthFit + 0.10 * bandDark);
    }

    private static bool VerifyMultiRowStability(
        int[] argb,
        int width,
        int[] sampledRowIndices,
        int barStart,
        int barWidth)
    {
        int verifyCount = Math.Min(sampledRowIndices.Length, MaxVerifyRows);
        if (verifyCount < MinHeight)
        {
            return false;
        }

        int flankW = Math.Clamp(barWidth / 2, 3, Math.Max(3, width / 16));
        int searchPad = Math.Clamp(barWidth / 2, 3, Math.Max(3, width / 20));
        int maxPadAndFlank = Math.Max(2, (width - barWidth) / 2);
        if (flankW + searchPad > maxPadAndFlank)
        {
            flankW = Math.Max(2, Math.Min(flankW, maxPadAndFlank / 2));
            searchPad = Math.Max(1, maxPadAndFlank - flankW);
        }

        int winLen = barWidth + 2 * (flankW + searchPad);
        int winOrigin = Wrap(barStart - searchPad - flankW, width);
        int dStep = Math.Max(1, searchPad / 16);
        int dSteps = searchPad / dStep;
        var rowPref = new double[winLen + 1];

        int segmentCount = verifyCount >= 6 ? 3 : 2;
        var segTotal = new int[segmentCount];
        var segSupported = new int[segmentCount];

        int supportedRows = 0;
        double sumDeltaSq = 0.0;
        int halfIndex = verifyCount / 2;
        double topDeltaSum = 0.0;
        int topDeltaCount = 0;
        double bottomDeltaSum = 0.0;
        int bottomDeltaCount = 0;

        for (int i = 0; i < verifyCount; i++)
        {
            int sampleIdx = verifyCount == sampledRowIndices.Length
                ? i
                : (int)((long)i * (sampledRowIndices.Length - 1) / (verifyCount - 1));
            int y = sampledRowIndices[sampleIdx];
            int rowBase = (int)((long)y * width);

            // Build circular prefix sums over the local window [winOrigin, winOrigin + winLen).
            rowPref[0] = 0.0;
            int firstSpan = Math.Min(winLen, width - winOrigin);
            for (int k = 0; k < firstSpan; k++)
            {
                rowPref[k + 1] = rowPref[k] + Luminance(argb[rowBase + winOrigin + k]);
            }

            for (int k = firstSpan; k < winLen; k++)
            {
                rowPref[k + 1] = rowPref[k] + Luminance(argb[rowBase + (k - firstSpan)]);
            }

            int nominalPos = searchPad + flankW;
            double bandMean = (rowPref[nominalPos + barWidth] - rowPref[nominalPos]) / barWidth;
            double leftMean = (rowPref[nominalPos] - rowPref[nominalPos - flankW]) / flankW;
            double rightMean = (rowPref[nominalPos + barWidth + flankW] - rowPref[nominalPos + barWidth]) / flankW;
            double minContrast = Math.Min(leftMean - bandMean, rightMean - bandMean);

            int seg = Math.Min(segmentCount - 1, i * segmentCount / verifyCount);
            segTotal[seg]++;

            if (bandMean <= 0.46 && minContrast >= 0.12)
            {
                supportedRows++;
                segSupported[seg]++;

                // Locate best local bar offset on this row to detect slant, drift, or jitter.
                int bestD = 0;
                double bestRowScore = double.NegativeInfinity;
                for (int k = -dSteps; k <= dSteps; k++)
                {
                    int d = k * dStep;
                    int pos = nominalPos + d;
                    double bMean = (rowPref[pos + barWidth] - rowPref[pos]) / barWidth;
                    double lMean = (rowPref[pos] - rowPref[pos - flankW]) / flankW;
                    double rMean = (rowPref[pos + barWidth + flankW] - rowPref[pos + barWidth]) / flankW;
                    double rowScore = Math.Min(lMean - bMean, rMean - bMean) - 0.5 * bMean;
                    if (rowScore > bestRowScore + 1e-9 ||
                        (Math.Abs(rowScore - bestRowScore) <= 1e-9 && Math.Abs(d) < Math.Abs(bestD)))
                    {
                        bestRowScore = rowScore;
                        bestD = d;
                    }
                }

                sumDeltaSq += (double)bestD * bestD;
                if (i < halfIndex)
                {
                    topDeltaSum += bestD;
                    topDeltaCount++;
                }
                else
                {
                    bottomDeltaSum += bestD;
                    bottomDeltaCount++;
                }
            }
        }

        if ((double)supportedRows / verifyCount < 0.72)
        {
            return false;
        }

        for (int s = 0; s < segmentCount; s++)
        {
            if (segTotal[s] > 0 && (double)segSupported[s] / segTotal[s] < 0.50)
            {
                return false;
            }
        }

        if (topDeltaCount == 0 || bottomDeltaCount == 0)
        {
            return false;
        }

        double rmsDelta = Math.Sqrt(sumDeltaSq / supportedRows);
        double drift = Math.Abs((bottomDeltaSum / bottomDeltaCount) - (topDeltaSum / topDeltaCount));
        double maxRms = Math.Max(2.0, barWidth * 0.15);
        double maxDrift = Math.Max(2.5, barWidth * 0.16);

        return rmsDelta <= maxRms && drift <= maxDrift;
    }

    private static int[] BuildCandidateWidths(int wMin, int wMax, int expected)
    {
        int span = wMax - wMin;
        if (span <= MaxCoarseWidths)
        {
            var all = new int[span + 1];
            for (int i = 0; i <= span; i++)
            {
                all[i] = wMin + i;
            }

            return all;
        }

        var set = new SortedSet<int> { wMin, wMax };
        if (expected >= wMin && expected <= wMax)
        {
            set.Add(expected);
        }

        for (int i = 1; i < MaxCoarseWidths; i++)
        {
            int w = wMin + (int)Math.Round((double)span * i / MaxCoarseWidths);
            set.Add(w);
        }

        var result = new int[set.Count];
        set.CopyTo(result);
        return result;
    }

    private static bool BandsOverlapCircular(int xA, int wA, int xB, int wB, int width, int margin)
    {
        long twoWidth = 2L * width;
        long centerA = (2L * xA + wA) % twoWidth;
        long centerB = (2L * xB + wB) % twoWidth;
        long diff = Math.Abs(centerA - centerB);
        long circDist = Math.Min(diff, twoWidth - diff);
        return circDist < (long)wA + wB + 2L * margin;
    }

    private static int Wrap(int x, int width)
    {
        int r = x % width;
        return r < 0 ? r + width : r;
    }

    private static double Luminance(int argb)
    {
        int r = (argb >> 16) & 0xFF;
        int g = (argb >> 8) & 0xFF;
        int b = argb & 0xFF;
        return (77 * r + 150 * g + 29 * b) * (1.0 / (256.0 * 255.0));
    }
}
