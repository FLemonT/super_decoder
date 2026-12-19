using System;

namespace SuperDecoder;

internal sealed class SignalAnalyzer
{
	private const int FftSize = 512;

	private const int Bins = 256;

	private const int HopSize = 256;

	private const int FamilyCount = 7;

	private const int HistoryFrames = 96;

	private const int StaleActiveAgeFrames = 72;

	private const int MaxPeaks = 8;

	private const float SpectrumFloorDb = -160f;

	private const double NeutralScore = 0.5;

	private const double BinHz = 23.4375;

	private const double PeakMarginLinear = 1.9952623149688795;

	private const double MinTonalConcentration = 0.14;

	private static readonly double[] Window = CreateHannWindow();

	private static readonly double WindowSumSq = ComputeSumSq(Window);

	private static readonly double PowerNorm = 2.0 / (512.0 * WindowSumSq);

	private static readonly double HalfPowerNorm = PowerNorm * 0.5;

	private static readonly int[] BitRev = CreateBitRevTable();

	private static readonly double[] TwiddleRe = CreateTwiddleTable(isSin: false);

	private static readonly double[] TwiddleIm = CreateTwiddleTable(isSin: true);

	private readonly Tuning tuning;

	private readonly Telemetry telemetry;

	private readonly float[] ring = new float[512];

	private readonly double[] re = new double[512];

	private readonly double[] im = new double[512];

	private readonly float[] spectrumDb = new float[256];

	private readonly double[] powers = new double[256];

	private readonly double[] scores = new double[7];

	private readonly double[] peakFreqs = new double[8];

	private readonly double[] peakPowers = new double[8];

	private readonly double[] historyPower = new double[96];

	private readonly double[] historyFreq1 = new double[96];

	private readonly double[] historyFreq2 = new double[96];

	private readonly double[] historyFreq3 = new double[96];

	private readonly double[] historyRel1 = new double[96];

	private readonly double[] historyRel2 = new double[96];

	private readonly double[] historyRel3 = new double[96];

	private readonly byte[] historyDtmf = new byte[96];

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
		this.telemetry = telemetry ?? throw new ArgumentNullException("telemetry");
		RefreshGateConstants();
		Array.Fill(spectrumDb, -160f);
		Array.Fill(scores, 0.5);
	}

	private static double[] CreateHannWindow()
	{
		double[] array = new double[512];
		for (int i = 0; i < 512; i++)
		{
			array[i] = 0.5 - 0.5 * Math.Cos(Math.PI * 2.0 * (double)i / 511.0);
		}
		return array;
	}

	private static double ComputeSumSq(double[] values)
	{
		double num = 0.0;
		for (int i = 0; i < values.Length; i++)
		{
			num += values[i] * values[i];
		}
		return num;
	}

	private static int[] CreateBitRevTable()
	{
		int[] array = new int[512];
		int num = 0;
		for (int i = 1; i < 512; i++)
		{
			int num2 = 256;
			while ((num & num2) != 0)
			{
				num ^= num2;
				num2 >>= 1;
			}
			num = (array[i] = num ^ num2);
		}
		return array;
	}

	private static double[] CreateTwiddleTable(bool isSin)
	{
		double[] array = new double[256];
		for (int i = 0; i < 256; i++)
		{
			double num = Math.PI * -2.0 * (double)i / 512.0;
			array[i] = (isSin ? Math.Sin(num) : Math.Cos(num));
		}
		return array;
	}

	private void RefreshGateConstants()
	{
		double gateDb = tuning.GateDb;
		if (gateDb != cachedRawGateDb)
		{
			cachedRawGateDb = gateDb;
			cachedGateDb = (double.IsFinite(gateDb) ? Math.Clamp(gateDb, -120.0, -20.0) : (-70.0));
			cachedGatePower = Math.Pow(10.0, cachedGateDb / 10.0);
			cachedPeakPowerThreshold = cachedGatePower * 1.9952623149688795;
			cachedGateEnergyThreshold = cachedGatePower * WindowSumSq;
			cachedSpectrumGateFloor = (float)Math.Max(-160.0, cachedGateDb);
		}
	}

	public void Push(ReadOnlySpan<float> samples)
	{
		int num = 0;
		while (num < samples.Length)
		{
			int val = 256 - samplesSinceFft;
			int val2 = 512 - writeIndex;
			int num2 = Math.Min(samples.Length - num, Math.Min(val, val2));
			for (int i = 0; i < num2; i++)
			{
				float num3 = samples[num + i];
				ring[writeIndex + i] = (float.IsFinite(num3) ? num3 : 0f);
			}
			num += num2;
			writeIndex += num2;
			if (writeIndex == 512)
			{
				writeIndex = 0;
			}
			samplesSinceFft += num2;
			if (samplesSinceFft == 256)
			{
				samplesSinceFft = 0;
				Analyze();
			}
		}
	}

	private void Analyze()
	{
		RefreshGateConstants();
		double num = 0.0;
		for (int i = 0; i < 512; i++)
		{
			double num2 = ring[i];
			num += num2 * num2;
		}
		double num3 = num / 512.0;
		if (num3 <= 1E-14 || num < cachedGateEnergyThreshold)
		{
			Array.Fill(spectrumDb, (num3 <= 1E-14) ? (-160f) : cachedSpectrumGateFloor);
			Array.Fill(scores, 0.5);
			RecordIdleFrame();
			telemetry.Spectrum(spectrumDb, scores);
			return;
		}
		int num4 = writeIndex;
		int num5 = 512 - num4;
		for (int j = 0; j < num5; j++)
		{
			re[BitRev[j]] = (double)ring[num4 + j] * Window[j];
		}
		for (int k = 0; k < num4; k++)
		{
			int num6 = num5 + k;
			re[BitRev[num6]] = (double)ring[k] * Window[num6];
		}
		Array.Clear(im);
		RunFft512();
		double num7 = cachedGatePower;
		float num8 = cachedSpectrumGateFloor;
		double num9 = 0.0;
		int num10 = 0;
		for (int l = 0; l < 256; l++)
		{
			double num11 = re[l] * re[l] + im[l] * im[l];
			double num12 = ((l == 0) ? (num11 * HalfPowerNorm) : (num11 * PowerNorm));
			powers[l] = num12;
			if (num12 < num7)
			{
				spectrumDb[l] = num8;
				continue;
			}
			double value = 10.0 * Math.Log10(num12);
			spectrumDb[l] = (float)Math.Clamp(value, -160.0, 60.0);
			num9 += num12;
			num10++;
		}
		if (num10 == 0 || num9 <= 0.0)
		{
			Array.Fill(scores, 0.5);
			RecordIdleFrame();
			telemetry.Spectrum(spectrumDb, scores);
			return;
		}
		int num13 = FindPeaks(cachedPeakPowerThreshold);
		if (num13 == 0)
		{
			Array.Fill(scores, 0.5);
			RecordIdleFrame();
			telemetry.Spectrum(spectrumDb, scores);
		}
		else
		{
			consecutiveIdleFrames = 0;
			bool flag = IsDtmfPeakPair(num13, num9);
			RecordHistoryFrame(num3, num13, num9, flag);
			ClassifyFamilyScores(num13, num9, num10, flag);
			telemetry.Spectrum(spectrumDb, scores);
		}
	}

	private void RunFft512()
	{
		for (int i = 0; i < 512; i += 2)
		{
			double num = re[i];
			double num2 = re[i + 1];
			re[i] = num + num2;
			re[i + 1] = num - num2;
		}
		for (int num3 = 4; num3 <= 512; num3 <<= 1)
		{
			int num4 = num3 >> 1;
			int num5 = 512 / num3;
			for (int j = 0; j < 512; j += num3)
			{
				int num6 = 0;
				int num7 = 0;
				while (num7 < num4)
				{
					int num8 = j + num7;
					int num9 = num8 + num4;
					double num10 = TwiddleRe[num6];
					double num11 = TwiddleIm[num6];
					double num12 = re[num9];
					double num13 = im[num9];
					double num14 = num10 * num12 - num11 * num13;
					double num15 = num10 * num13 + num11 * num12;
					re[num9] = re[num8] - num14;
					im[num9] = im[num8] - num15;
					re[num8] += num14;
					im[num8] += num15;
					num7++;
					num6 += num5;
				}
			}
		}
	}

	private void RecordIdleFrame()
	{
		if (consecutiveIdleFrames < 96)
		{
			consecutiveIdleFrames++;
		}
		if (consecutiveIdleFrames >= 96)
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
		int num = 0;
		Span<bool> span = stackalloc bool[256];
		for (int i = 0; i < 8; i++)
		{
			int num2 = -1;
			double num3 = 0.0;
			for (int j = 2; j < 254; j++)
			{
				if (!span[j])
				{
					double num4 = powers[j];
					if (!(num4 < minPeakPower) && !(num4 <= num3) && !(num4 < powers[j - 1]) && !(num4 < powers[j + 1]))
					{
						num2 = j;
						num3 = num4;
					}
				}
			}
			if (num2 < 0)
			{
				break;
			}
			for (int k = Math.Max(0, num2 - 2); k <= Math.Min(255, num2 + 2); k++)
			{
				span[k] = true;
			}
			double num5 = DigitalDsp.ParabolicPeakOffset(powers[num2 - 1], powers[num2], powers[num2 + 1]);
			peakFreqs[num] = ((double)num2 + num5) * 23.4375;
			peakPowers[num] = num3;
			num++;
		}
		return num;
	}

	private static bool Near(double hz, double target, double tol)
	{
		return Math.Abs(hz - target) <= tol;
	}

	private static bool IsDtmfRow(double hz)
	{
		if (!Near(hz, 697.0, 22.0) && !Near(hz, 770.0, 22.0) && !Near(hz, 852.0, 22.0))
		{
			return Near(hz, 941.0, 22.0);
		}
		return true;
	}

	private static bool IsDtmfCol(double hz)
	{
		if (!Near(hz, 1209.0, 22.0) && !Near(hz, 1336.0, 22.0) && !Near(hz, 1477.0, 22.0))
		{
			return Near(hz, 1633.0, 22.0);
		}
		return true;
	}

	private bool IsDtmfPeakPair(int peakCount, double totalActive)
	{
		if (peakCount < 2 || totalActive <= 0.0)
		{
			return false;
		}
		int num = Math.Min(peakCount, 4);
		for (int i = 0; i < num; i++)
		{
			for (int j = i + 1; j < num; j++)
			{
				double num2 = peakPowers[i] / totalActive;
				double num3 = peakPowers[j] / totalActive;
				if (!(num2 < 0.08) && !(num3 < 0.08) && !(Math.Max(num2, num3) > Math.Min(num2, num3) * 4.5))
				{
					double hz = peakFreqs[i];
					double hz2 = peakFreqs[j];
					if ((IsDtmfRow(hz) && IsDtmfCol(hz2)) || (IsDtmfRow(hz2) && IsDtmfCol(hz)))
					{
						return true;
					}
				}
			}
		}
		return false;
	}

	private void RecordHistoryFrame(double power, int peakCount, double totalActive, bool dtmf = false)
	{
		historyPower[historyIndex] = power;
		historyFreq1[historyIndex] = ((peakCount > 0) ? peakFreqs[0] : 0.0);
		historyFreq2[historyIndex] = ((peakCount > 1) ? peakFreqs[1] : 0.0);
		historyFreq3[historyIndex] = ((peakCount > 2) ? peakFreqs[2] : 0.0);
		historyRel1[historyIndex] = ((peakCount > 0 && totalActive > 0.0) ? Math.Clamp(peakPowers[0] / totalActive, 0.0, 1.0) : 0.0);
		historyRel2[historyIndex] = ((peakCount > 1 && totalActive > 0.0) ? Math.Clamp(peakPowers[1] / totalActive, 0.0, 1.0) : 0.0);
		historyRel3[historyIndex] = ((peakCount > 2 && totalActive > 0.0) ? Math.Clamp(peakPowers[2] / totalActive, 0.0, 1.0) : 0.0);
		historyDtmf[historyIndex] = (dtmf ? ((byte)1) : ((byte)0));
		historyIndex++;
		if (historyIndex >= 96)
		{
			historyIndex = 0;
		}
		if (historyCount < 96)
		{
			historyCount++;
		}
	}

	private void ClassifyFamilyScores(int peakCount, double totalActive, int activeBins, bool currentDtmf)
	{
		double sstv = 0.5;
		double fax = 0.5;
		double cw = 0.5;
		double rtty = 0.5;
		double bpsk = 0.5;
		double ax = 0.5;
		double dtmf = 0.5;
		if (peakCount == 0 || totalActive <= 0.0 || activeBins == 0)
		{
			for (int i = 0; i < 7; i++)
			{
				scores[i] = 0.5;
			}
			return;
		}
		if (currentDtmf)
		{
			dtmf = 0.88;
		}
		if (historyCount >= 2 && ClassifyTemporal(ref sstv, ref fax, ref cw, ref rtty, ref bpsk, ref ax, ref dtmf))
		{
			scores[0] = ClampScore(sstv);
			scores[1] = ClampScore(fax);
			scores[2] = ClampScore(cw);
			scores[3] = ClampScore(rtty);
			scores[4] = ClampScore(bpsk);
			scores[5] = ClampScore(ax);
			scores[6] = ClampScore(dtmf);
			return;
		}
		double num = peakPowers[0];
		double num2 = num / Math.Max(1E-20, totalActive);
		if (num2 < 0.14)
		{
			for (int j = 0; j < 7; j++)
			{
				scores[j] = 0.5;
			}
			if (currentDtmf)
			{
				scores[6] = ClampScore(dtmf);
			}
			return;
		}
		double num3 = ((peakCount > 1) ? (peakPowers[1] / Math.Max(1E-20, num)) : 0.0);
		double num4 = peakFreqs[0];
		double num5 = ((peakCount > 1) ? peakFreqs[1] : 0.0);
		double num6 = Math.Min(num4, num5);
		double num7 = Math.Max(num4, num5);
		double hz = num7 - num6;
		if (peakCount >= 2 && num3 >= 0.25 && num6 >= 850.0 && num7 <= 3150.0 && (Near(hz, 170.0, 25.0) || Near(hz, 425.0, 30.0) || Near(hz, 850.0, 40.0)))
		{
			rtty = 0.8;
		}
		if (peakCount >= 2 && ((Near(num4, 1200.0, 55.0) && Near(num5, 2200.0, 55.0)) || (Near(num5, 1200.0, 55.0) && Near(num4, 2200.0, 55.0))) && num3 >= 0.02)
		{
			ax = 0.82;
		}
		if (num4 >= 240.0 && num4 <= 1420.0 && num2 >= 0.45 && peakCount <= 2)
		{
			cw = 0.62;
		}
		if (num4 >= 880.0 && num4 <= 1120.0)
		{
			for (int k = 1; k < Math.Min(peakCount, 4); k++)
			{
				double num8 = Math.Abs(peakFreqs[k] - num4);
				if (num8 >= 20.0 && num8 <= 160.0 && peakPowers[k] >= 0.05 * num)
				{
					bpsk = 0.68;
					break;
				}
			}
		}
		if (peakCount >= 3)
		{
			int num9 = 0;
			for (int l = 0; l < peakCount; l++)
			{
				if (peakFreqs[l] >= 1000.0 && peakFreqs[l] <= 2450.0)
				{
					num9++;
				}
			}
			if (num9 >= 2)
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
		scores[5] = ClampScore(ax);
		scores[6] = ClampScore(dtmf);
	}

	private bool ClassifyTemporal(ref double sstv, ref double fax, ref double cw, ref double rtty, ref double bpsk, ref double ax25, ref double dtmf)
	{
		Span<double> clusterFreq = stackalloc double[12];
		Span<double> clusterWeight = stackalloc double[12];
		int clusterCount = 0;
		double totalWeight = 0.0;
		double num = 0.0;
		double num2 = 0.0;
		int num3 = 0;
		for (int i = 0; i < historyCount; i++)
		{
			int num4 = historyIndex - 1 - i;
			if (num4 < 0)
			{
				num4 += 96;
			}
			double num5 = historyPower[num4];
			if (num5 > num)
			{
				num = num5;
			}
			num2 += num5;
			if (historyDtmf[num4] != 0)
			{
				num3++;
			}
		}
		if (num <= 0.0)
		{
			return false;
		}
		double num6 = Math.Max(num * 0.02, cachedGatePower * 4.0);
		double num7 = Math.Max(num * 0.25, num6);
		int num8 = 0;
		int num9 = int.MaxValue;
		double num10 = 0.0;
		int num11 = 0;
		bool flag = false;
		bool flag2 = false;
		for (int j = 0; j < historyCount; j++)
		{
			int num12 = historyIndex - 1 - j;
			if (num12 < 0)
			{
				num12 += 96;
			}
			double num13 = historyPower[num12];
			bool flag3 = num13 >= num7;
			if (flag2 && flag3 != flag)
			{
				num11++;
			}
			flag = flag3;
			flag2 = true;
			if (!(num13 < num6))
			{
				if (num9 == int.MaxValue)
				{
					num9 = j;
				}
				num8++;
				num10 += num13;
				AddPeakCluster(historyFreq1[num12], historyRel1[num12], clusterFreq, clusterWeight, ref clusterCount, ref totalWeight, 12);
				AddPeakCluster(historyFreq2[num12], historyRel2[num12], clusterFreq, clusterWeight, ref clusterCount, ref totalWeight, 12);
				AddPeakCluster(historyFreq3[num12], historyRel3[num12], clusterFreq, clusterWeight, ref clusterCount, ref totalWeight, 12);
			}
		}
		if (num8 == 0 || num9 >= 72)
		{
			return true;
		}
		if (clusterCount == 0 || totalWeight <= 0.0 || totalWeight < (double)num8 * 0.14)
		{
			return true;
		}
		for (int k = 0; k < clusterCount - 1; k++)
		{
			for (int l = k + 1; l < clusterCount; l++)
			{
				if (clusterWeight[l] > clusterWeight[k])
				{
					ref double reference = ref clusterWeight[k];
					ref double reference2 = ref clusterWeight[l];
					double num14 = clusterWeight[l];
					double num15 = clusterWeight[k];
					reference = num14;
					reference2 = num15;
					reference = ref clusterFreq[k];
					ref double reference3 = ref clusterFreq[l];
					num15 = clusterFreq[l];
					num14 = clusterFreq[k];
					reference = num15;
					reference3 = num14;
				}
			}
		}
		double num16 = clusterFreq[0];
		double num17 = clusterWeight[0] / totalWeight;
		double num18 = (double)num8 / (double)Math.Max(1, historyCount);
		double val = num2 / (double)Math.Max(1, historyCount);
		double num19 = num / Math.Max(val, 1E-30);
		double val2 = num10 / (double)Math.Max(1, num8);
		double num20 = num / Math.Max(val2, 1E-30);
		if (num3 >= 1 && (num3 >= 2 || (double)num3 >= (double)historyCount * 0.08))
		{
			dtmf = Math.Max(dtmf, 0.88);
		}
		int num21 = 0;
		for (int m = 0; m < clusterCount; m++)
		{
			if (clusterWeight[m] >= totalWeight * 0.06)
			{
				num21++;
			}
		}
		int num22 = -1;
		int index = -1;
		double num23 = 0.0;
		for (int n = 0; n < clusterCount && n < 8; n++)
		{
			for (int num24 = n + 1; num24 < clusterCount && num24 < 8; num24++)
			{
				double val3 = clusterFreq[n];
				double val4 = clusterFreq[num24];
				double num25 = Math.Min(val3, val4);
				double num26 = Math.Max(val3, val4);
				double hz = num26 - num25;
				if (num25 < 750.0 || num26 > 3300.0 || (!Near(hz, 170.0, 24.0) && !Near(hz, 425.0, 30.0) && !Near(hz, 850.0, 40.0)))
				{
					continue;
				}
				double num27 = clusterWeight[n];
				double num28 = clusterWeight[num24];
				if (!(Math.Min(num27, num28) / Math.Max(num27, num28) < 0.15))
				{
					double num29 = num27 + num28;
					if (num29 > num23)
					{
						num23 = num29;
						num22 = n;
						index = num24;
					}
				}
			}
		}
		bool flag4 = num22 >= 0 && num21 <= 2 && num23 >= totalWeight * 0.55;
		if (flag4)
		{
			rtty = 0.84;
			double val5 = clusterFreq[num22];
			double val6 = clusterFreq[index];
			if (Near(Math.Min(val5, val6), 2125.0, 140.0) || Near(Math.Max(val5, val6), 2295.0, 140.0) || (Near(Math.Min(val5, val6), 1700.0, 150.0) && Near(Math.Max(val5, val6), 2125.0, 150.0)))
			{
				rtty = 0.87;
			}
		}
		int num30 = -1;
		int num31 = -1;
		for (int num32 = 0; num32 < clusterCount; num32++)
		{
			if (num30 < 0 && Near(clusterFreq[num32], 2200.0, 60.0))
			{
				num30 = num32;
			}
			if (num31 < 0 && Near(clusterFreq[num32], 1200.0, 65.0))
			{
				num31 = num32;
			}
		}
		bool flag5 = num30 >= 0 && num31 >= 0 && clusterWeight[num31] >= clusterWeight[num30] * 0.008 && clusterWeight[num30] + clusterWeight[num31] >= totalWeight * 0.3;
		if (flag5)
		{
			ax25 = 0.88;
		}
		int num33 = 0;
		int num34 = 0;
		double num35 = 0.0;
		double num36 = 0.0;
		bool flag6 = false;
		bool flag7 = false;
		double num37 = 0.0;
		for (int num38 = 0; num38 < clusterCount; num38++)
		{
			double num39 = clusterFreq[num38];
			double num40 = clusterWeight[num38] / totalWeight;
			if (num39 >= 1000.0 && num39 <= 2450.0 && num40 >= 0.015)
			{
				num33++;
				num37 += num40;
				if (num40 >= 0.035)
				{
					num34++;
				}
			}
			if (num39 >= 1080.0 && num39 <= 1380.0)
			{
				num35 += num40;
			}
			if (num40 >= 0.05)
			{
				if (Near(num39, 1500.0, 90.0))
				{
					flag6 = true;
					num36 += num40;
				}
				else if (Near(num39, 2300.0, 90.0))
				{
					flag7 = true;
					num36 += num40;
				}
			}
		}
		bool flag8 = false;
		bool flag9 = num11 >= 2 && (num18 < 0.97 || num19 > 1.3 || (num18 < 1.0 && num20 > 1.18));
		if (!flag4 && !flag5 && num16 >= 240.0 && num16 <= 1420.0 && num17 >= 0.5 && num21 <= 2 && flag9 && dtmf < 0.7)
		{
			cw = 0.84;
			flag8 = true;
		}
		bool flag10 = false;
		if (!flag8 && !flag4 && !flag5 && dtmf < 0.7 && num18 >= 0.85 && num19 <= 1.35 && num16 >= 820.0 && num16 <= 1180.0)
		{
			for (int num41 = 1; num41 < clusterCount; num41++)
			{
				double num42 = Math.Abs(clusterFreq[num41] - num16);
				double num43 = clusterWeight[num41] / totalWeight;
				if (num42 >= 18.0 && num42 <= 170.0 && num43 >= 0.04)
				{
					flag10 = true;
					break;
				}
			}
		}
		if (flag10)
		{
			bpsk = 0.78;
			cw = Math.Min(cw, 0.5);
		}
		if (!flag4 && !flag5 && dtmf < 0.7 && !flag8)
		{
			bool flag11 = num35 >= 0.0001 && num37 >= 0.35 && (num34 >= 2 || num33 >= 3);
			bool flag12 = num34 >= 3 && num37 >= 0.45;
			bool flag13 = flag6 && flag7 && num36 >= 0.5 && num37 >= 0.55;
			if (flag11)
			{
				sstv = 0.84;
				fax = 0.68;
			}
			else if (flag12 || flag13)
			{
				fax = 0.84;
				sstv = 0.68;
			}
			else if (num34 >= 2 && num37 >= 0.4)
			{
				fax = 0.7;
				sstv = 0.7;
			}
		}
		return true;
	}

	private static void AddPeakCluster(double freq, double rel, Span<double> clusterFreq, Span<double> clusterWeight, ref int clusterCount, ref double totalWeight, int maxClusters)
	{
		if (freq <= 150.0 || rel < 0.025)
		{
			return;
		}
		totalWeight += rel;
		int num = -1;
		for (int i = 0; i < clusterCount; i++)
		{
			if (Math.Abs(clusterFreq[i] - freq) <= 35.0)
			{
				num = i;
				break;
			}
		}
		if (num >= 0)
		{
			double num2 = clusterWeight[num] + rel;
			clusterFreq[num] = (clusterFreq[num] * clusterWeight[num] + freq * rel) / num2;
			clusterWeight[num] = num2;
		}
		else if (clusterCount < maxClusters)
		{
			clusterFreq[clusterCount] = freq;
			clusterWeight[clusterCount] = rel;
			clusterCount++;
		}
	}

	private static double ClampScore(double value)
	{
		return Math.Clamp(value, 0.3, 0.9);
	}
}
