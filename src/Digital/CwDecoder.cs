using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace SuperDecoder;

internal sealed class CwDecoder : IDecoder
{
	private const int ProcessingRate = 4000;

	private const int DownsampleFactor = 3;

	private const int FftSize = 1024;

	private const int FftHop = 512;

	private const int MinBin = 62;

	private const int MaxBin = 358;

	private const double MinPitchHz = 240.0;

	private const double MaxPitchHz = 1400.0;

	private const double MinAutoWpm = 5.0;

	private const double MaxAutoWpm = 45.0;

	private const int PrebufferCapacity = 32000;

	private const int EnvelopeLevelCapacity = 2048;

	private const int EnvelopeWarmupTicks = 300;

	private const int EnvelopeWarmupSamples = 1200;

	private const int MaxPendingRuns = 4096;

	private static readonly Dictionary<string, char> Codes = BuildCodes();

	private readonly ISink _sink;

	private readonly bool _auto;

	private readonly int _manualPitchHz;

	private readonly double _manualWpm;

	private readonly double _snrThresholdDb;

	private readonly Telemetry? _telemetry;

	private readonly double _antiAliasAlpha;

	private double _low1;

	private double _low2;

	private int _decimateCounter;

	private readonly double[] _window = new double[1024];

	private readonly float[] _audioRing = new float[1024];

	private readonly double[] _fftRe = new double[1024];

	private readonly double[] _fftIm = new double[1024];

	private readonly double[] _fftPow = new double[359];

	private readonly double[] _fftScratch = new double[297];

	private readonly double[] _fftFullScratch = new double[512];

	private bool _otherTonePresent;

	private int _audioPos;

	private long _samples4k;

	private double _candidateTone;

	private int _stableTones;

	private bool _toneLocked;

	private bool _replayed;

	private int _missedPitchFrames;

	private double _reacquireTone;

	private int _reacquireCount;

	private long _reacquireStartSample;

	private bool _preserveOutputOnReplay;

	private double _pitch;

	private double _oscRe = 1.0;

	private double _oscIm;

	private double _oscStepRe = 1.0;

	private double _oscStepIm;

	private int _oscRenorm;

	private readonly float[] _prebuffer = new float[32000];

	private int _prebufferWrite;

	private int _prebufferCount;

	private double _lpfAlpha;

	private int _lpfUpdateCountdown;

	private double _i1;

	private double _q1;

	private double _i2;

	private double _q2;

	private double _envSum;

	private int _envSubCount;

	private long _envTicks;

	private readonly float[] _levelRing = new float[2048];

	private readonly float[] _levelScratch = new float[2048];

	private int _levelPos;

	private double _noiseFloor;

	private double _envPeak;

	private double _peakDecay = 0.997;

	private int _decayUpdateCountdown;

	private bool _keyed;

	private int _debounceCount;

	private long _quietTicks;

	private bool _quietReset;

	private int _recoveries;

	private double _snrDb;

	private double _maxSnrDb;

	private bool _snrMeasured;

	private int _framesSinceTelemetry;

	private readonly List<(bool Key, double Seconds)> _pendingRuns = new List<(bool, double)>(256);

	private readonly List<double> _innerScratch = new List<double>(16);

	private readonly List<double> _lettersScratch = new List<double>(16);

	private readonly List<double> _recentMarksScratch = new List<double>(16);

	private readonly List<double> _loScratch = new List<double>(16);

	private readonly List<double> _hiScratch = new List<double>(16);

	private readonly Queue<double> _marks = new Queue<double>(64);

	private readonly Queue<double> _gaps = new Queue<double>(64);

	private readonly StringBuilder _symbol = new StringBuilder(9);

	private readonly StringBuilder _pendingAuto = new StringBuilder(32);

	private bool _timingStarted;

	private bool _timingKey;

	private bool _timingReady;

	private bool _letterSent;

	private bool _wordSent;

	private bool _wordGapPending;

	private bool _hasAnyOutput;

	private double _duration;

	private double _unit = 0.06;

	private double _cutoff = 0.12;

	private double _gapCutoff = 2.0;

	private double _acquisitionUnit;

	private double _acquisitionCutoff;

	private double _relockUnit;

	private long _markSerial;

	private long _relockSerial;

	private int _relockVotes;

	private int _lettersDecoded;

	private int _autoDecoded;

	private bool _flushed;

	private double Wpm
	{
		get
		{
			if (!(_unit > 0.0))
			{
				return 0.0;
			}
			return 1.2 / _unit;
		}
	}

	private static Dictionary<string, char> BuildCodes()
	{
		return ".- -... -.-. -.. . ..-. --. .... .. .--- -.- .-.. -- -. --- .--. --.- .-. ... - ..- ...- .-- -..- -.-- --.. ----- .---- ..--- ...-- ....- ..... -.... --... ---.. ----. .-.-.- --..-- ..--.. -..-. .----. -.-.-- -...- .-.-. -....- .--.-. -.--. -.--.- ---...".Split(' ').Zip("ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789.,?/'!=+-@():").ToDictionary(((string First, char Second) x) => x.First, ((string First, char Second) x) => x.Second);
	}

	public CwDecoder(Mode mode, Quality quality, ISink sink)
		: this(mode, quality, sink, new Tuning(), null)
	{
	}

	public CwDecoder(Mode mode, Quality quality, ISink sink, Tuning tuning, Telemetry? telemetry)
	{
		_auto = mode == Mode.Auto;
		_sink = sink;
		if ((object)tuning == null)
		{
			tuning = new Tuning();
		}
		_telemetry = telemetry;
		int cwPitchHz = tuning.CwPitchHz;
		_manualPitchHz = ((cwPitchHz >= 250 && cwPitchHz <= 1400) ? tuning.CwPitchHz : 0);
		cwPitchHz = tuning.CwWpm;
		_manualWpm = ((cwPitchHz >= 5 && cwPitchHz <= 50) ? tuning.CwWpm : 0);
		_snrThresholdDb = Math.Clamp(double.IsFinite(tuning.CwSnrDb) ? tuning.CwSnrDb : 7.0, 3.0, 24.0);
		for (int i = 0; i < 1024; i++)
		{
			_window[i] = 0.5 - 0.5 * Math.Cos(Math.PI * 2.0 * (double)i / 1023.0);
		}
		_antiAliasAlpha = 1.0 - Math.Exp(-0.890117918517108);
		_lpfAlpha = 1.0 - Math.Exp(Math.PI * -9.0 / 200.0);
		ResetTiming(_manualWpm);
		_pitch = ((_manualPitchHz > 0) ? ((double)_manualPitchHz) : 0.0);
	}

	public void Push(ReadOnlySpan<float> samples)
	{
		if (_flushed)
		{
			return;
		}
		for (int i = 0; i < samples.Length; i++)
		{
			float num = (float.IsFinite(samples[i]) ? samples[i] : 0f);
			_low1 += _antiAliasAlpha * ((double)num - _low1);
			_low2 += _antiAliasAlpha * (_low1 - _low2);
			if (++_decimateCounter >= 3)
			{
				_decimateCounter = 0;
				Process4kSample((float)_low2);
			}
		}
	}

	public void Flush()
	{
		if (_flushed)
		{
			return;
		}
		_flushed = true;
		if (_toneLocked)
		{
			if (_timingStarted && _timingKey)
			{
				AdvanceTiming(key: false, 0.0);
			}
			if (!_timingReady && _acquisitionUnit > 0.0)
			{
				_unit = _acquisitionUnit;
				_cutoff = ((_acquisitionCutoff > 0.0) ? _acquisitionCutoff : (2.0 * _unit));
				_timingReady = true;
				ReplayPending();
			}
			if (_timingReady && !_letterSent)
			{
				EmitLetter();
			}
			EmitPendingAuto(force: true);
			UpdateTelemetry();
		}
	}

	private void Process4kSample(float sample)
	{
		bool toneLocked = _toneLocked;
		AppendPrebuffer(sample);
		_audioRing[_audioPos] = sample;
		if (++_audioPos == 1024)
		{
			_audioPos = 0;
		}
		_samples4k++;
		if ((_samples4k < 1024 || _samples4k % 512 != 0L || !FindTone()) && _toneLocked)
		{
			if (!_replayed)
			{
				_replayed = true;
				ReplayPrebuffer();
			}
			else if (toneLocked)
			{
				ProcessEnvelopeSample(sample);
			}
		}
	}

	private void AppendPrebuffer(float sample)
	{
		_prebuffer[_prebufferWrite] = sample;
		if (++_prebufferWrite == 32000)
		{
			_prebufferWrite = 0;
		}
		if (_prebufferCount < 32000)
		{
			_prebufferCount++;
		}
	}

	private void ReplayPrebuffer()
	{
		ReplayPrebufferSamples(_prebufferCount, _preserveOutputOnReplay);
		_preserveOutputOnReplay = false;
	}

	private void ReplayPrebufferSamples(int count, bool preserveOutput)
	{
		ResetEnvelopeState();
		ResetTiming(_manualWpm, preserveOutput);
		int num = Math.Clamp(count, 0, _prebufferCount);
		int num2 = (_prebufferWrite - num + 32000) % 32000;
		for (int i = 0; i < num; i++)
		{
			ProcessEnvelopeSample(_prebuffer[(num2 + i) % 32000]);
		}
	}

	private void UnlockToneForReacquire()
	{
		if (_timingReady && !_letterSent)
		{
			EmitLetter();
		}
		_toneLocked = false;
		_replayed = false;
		_stableTones = 0;
		_candidateTone = 0.0;
		_otherTonePresent = false;
		_missedPitchFrames = 0;
		_reacquireCount = 0;
		_reacquireTone = 0.0;
		_reacquireStartSample = 0L;
		_prebufferCount = Math.Min(_prebufferCount, 4000);
		_preserveOutputOnReplay = _hasAnyOutput;
		_recoveries++;
		UpdateTelemetry();
	}

	private int ReacquireReplaySamples()
	{
		long val = ((_reacquireStartSample > 0 && _samples4k > _reacquireStartSample) ? (_samples4k - _reacquireStartSample) : ((long)_missedPitchFrames * 512L));
		long val2 = (long)Math.Max(1, _missedPitchFrames - 1) * 512L;
		long val3 = Math.Min(val, val2) + 1200;
		return (int)Math.Min(_prebufferCount, Math.Min(val3, 32000L));
	}

	private void ReacquirePitch(double newPitch, int replaySamples)
	{
		if (_timingReady && !_letterSent)
		{
			EmitLetter();
		}
		_pitch = newPitch;
		_toneLocked = true;
		_replayed = true;
		_otherTonePresent = false;
		_missedPitchFrames = 0;
		_reacquireCount = 0;
		_reacquireTone = 0.0;
		_reacquireStartSample = 0L;
		_recoveries++;
		ReplayPrebufferSamples(replaySamples, _hasAnyOutput);
		UpdateTelemetry();
	}

	private bool FindTone()
	{
		double num = 0.0;
		int audioPos = _audioPos;
		for (int i = 0; i < 1024; i++)
		{
			double num2 = _audioRing[(audioPos + i) & 0x3FF];
			num += num2 * num2;
			_fftRe[i] = num2 * _window[i];
			_fftIm[i] = 0.0;
		}
		if (num < 1E-18)
		{
			_stableTones = 0;
			_otherTonePresent = false;
			if (_toneLocked)
			{
				_missedPitchFrames++;
				if (_manualPitchHz == 0 && _missedPitchFrames >= 24 && !_keyed)
				{
					UnlockToneForReacquire();
				}
			}
			_framesSinceTelemetry++;
			if (!_toneLocked)
			{
				PublishNotLockedTelemetry();
			}
			else if (_framesSinceTelemetry >= 8)
			{
				_framesSinceTelemetry = 0;
				UpdateTelemetry();
			}
			return false;
		}
		DigitalDsp.Fft(_fftRe, _fftIm);
		int num3 = 62;
		double num4 = -1.0;
		int num5 = 0;
		for (int j = 62; j <= 358; j++)
		{
			double num6 = _fftRe[j] * _fftRe[j] + _fftIm[j] * _fftIm[j];
			_fftPow[j] = num6;
			_fftScratch[num5++] = num6;
			if (num6 > num4)
			{
				num4 = num6;
				num3 = j;
			}
		}
		int num7 = 56;
		double num8 = -1.0;
		int num9 = 0;
		for (int k = 56; k < 512; k++)
		{
			double num10 = _fftRe[k] * _fftRe[k] + _fftIm[k] * _fftIm[k];
			_fftFullScratch[num9++] = num10;
			if (num10 > num8)
			{
				num8 = num10;
				num7 = k;
			}
		}
		Array.Sort(_fftFullScratch, 0, num9);
		double num11 = _fftFullScratch[num9 / 2];
		double num12 = 10.0 * Math.Log10((num8 + 1E-24) / (num11 + 1E-24));
		double num13 = (double)(num7 * 4000) / 1024.0;
		double num14 = (_toneLocked ? _pitch : ((_manualPitchHz > 0) ? ((double)_manualPitchHz) : 0.0));
		double num15 = Math.Max(_snrThresholdDb + 8.0, 16.0);
		_otherTonePresent = num12 >= num15 && num14 > 0.0 && Math.Abs(num13 - num14) > 60.0;
		Array.Sort(_fftScratch, 0, num5);
		double num16 = _fftScratch[num5 / 2];
		bool flag = false;
		if (_toneLocked)
		{
			int num17 = Math.Clamp((int)Math.Round(_pitch * 1024.0 / 4000.0), 62, 358);
			double num18 = 0.0;
			for (int l = Math.Max(62, num17 - 1); l <= Math.Min(358, num17 + 1); l++)
			{
				if (_fftPow[l] > num18)
				{
					num18 = _fftPow[l];
				}
			}
			double num19 = 10.0 * Math.Log10((num18 + 1E-24) / (num16 + 1E-24));
			double num20 = (_keyed ? Math.Max(_snrThresholdDb - 1.0, 5.0) : Math.Max(_snrThresholdDb + 3.0, 10.0));
			flag = num18 > 1E-16 && num19 >= num20;
			if (flag)
			{
				_missedPitchFrames = 0;
				_reacquireCount = 0;
				_reacquireTone = 0.0;
				_reacquireStartSample = 0L;
			}
			else
			{
				_missedPitchFrames++;
			}
		}
		int num21 = Math.Max(62, num3 - 16);
		int num22 = Math.Min(358, num3 + 16);
		int num23 = 0;
		for (int m = num21; m <= num22; m++)
		{
			if (Math.Abs(m - num3) > 3)
			{
				_fftScratch[num23++] = _fftPow[m];
			}
		}
		double val = 0.0;
		if (num23 > 0)
		{
			Array.Sort(_fftScratch, 0, num23);
			val = _fftScratch[num23 / 2];
		}
		double num24 = Math.Max(num16, val);
		double num25 = 10.0 * Math.Log10((num4 + 1E-24) / (num24 + 1E-24));
		double num26 = 0.0;
		for (int n = 62; n <= 358; n++)
		{
			if (Math.Abs(n - num3) > 10 && _fftPow[n] > num26)
			{
				num26 = _fftPow[n];
			}
		}
		bool flag2 = num4 > 1E-16 && num25 >= Math.Max(_snrThresholdDb, 6.0) && num4 >= num8 * 0.2;
		bool flag3 = flag2 && num25 >= Math.Max(_snrThresholdDb, 13.0) && num4 >= num26 * 2.5;
		_framesSinceTelemetry++;
		if (_manualPitchHz > 0)
		{
			int num27 = Math.Clamp((int)Math.Round((double)(_manualPitchHz * 1024) / 4000.0), 62, 358);
			int num28 = Math.Max(62, num27 - 8);
			int num29 = Math.Min(358, num27 + 8);
			int num30 = num27;
			double num31 = 0.0;
			for (int num32 = num28; num32 <= num29; num32++)
			{
				if (_fftPow[num32] > num31)
				{
					num31 = _fftPow[num32];
					num30 = num32;
				}
			}
			int num33 = 0;
			for (int num34 = Math.Max(62, num30 - 16); num34 <= Math.Min(358, num30 + 16); num34++)
			{
				if (Math.Abs(num34 - num30) > 3)
				{
					_fftScratch[num33++] = _fftPow[num34];
				}
			}
			double val2 = 0.0;
			if (num33 > 0)
			{
				Array.Sort(_fftScratch, 0, num33);
				val2 = _fftScratch[num33 / 2];
			}
			double num35 = Math.Max(num16, val2);
			double num36 = 10.0 * Math.Log10((num31 + 1E-24) / (num35 + 1E-24));
			double left = ((num30 > 62) ? Math.Sqrt(_fftPow[num30 - 1]) : Math.Sqrt(num31));
			double num37 = Math.Sqrt(num31);
			double right = ((num30 < 358) ? Math.Sqrt(_fftPow[num30 + 1]) : num37);
			double num38 = ((double)num30 + DigitalDsp.ParabolicPeakOffset(left, num37, right)) * 4000.0 / 1024.0;
			if (num31 > 1E-16 && num36 >= Math.Max(_snrThresholdDb, 9.0) && Math.Abs(num38 - (double)_manualPitchHz) <= 32.0)
			{
				_snrMeasured = true;
				_snrDb = ((_snrDb <= 0.0) ? num36 : (0.88 * _snrDb + 0.12 * num36));
				if (num36 > _maxSnrDb)
				{
					_maxSnrDb = num36;
				}
				if (!_toneLocked)
				{
					if (Math.Abs(num38 - _candidateTone) < 12.0)
					{
						_stableTones++;
						_candidateTone = 0.7 * _candidateTone + 0.3 * num38;
					}
					else
					{
						_candidateTone = num38;
						_stableTones = 1;
					}
					if (_stableTones >= 3)
					{
						_pitch = _candidateTone;
						_toneLocked = true;
						_replayed = false;
						_missedPitchFrames = 0;
						SetOscillatorFrequency(_pitch);
					}
				}
				else if (Math.Abs(num38 - _pitch) < 18.0)
				{
					_pitch = 0.9 * _pitch + 0.1 * num38;
					SetOscillatorFrequency(_pitch);
				}
				else if (!flag)
				{
					if (Math.Abs(num38 - _reacquireTone) < 12.0)
					{
						_reacquireCount++;
						_reacquireTone = 0.7 * _reacquireTone + 0.3 * num38;
					}
					else
					{
						_reacquireTone = num38;
						_reacquireCount = 1;
						_reacquireStartSample = _samples4k - 1024;
					}
					if (_missedPitchFrames >= 6 && _reacquireCount >= 3)
					{
						ReacquirePitch(_reacquireTone, ReacquireReplaySamples());
						return true;
					}
				}
			}
			else
			{
				_stableTones = 0;
			}
			if (_framesSinceTelemetry >= 8)
			{
				_framesSinceTelemetry = 0;
				UpdateTelemetry();
			}
			return false;
		}
		if (!flag2 || (!_toneLocked && !flag3))
		{
			_stableTones = 0;
			_candidateTone = 0.0;
			if (_toneLocked && !flag && _missedPitchFrames >= 24 && !_keyed)
			{
				UnlockToneForReacquire();
			}
			if (!_toneLocked)
			{
				PublishNotLockedTelemetry();
			}
			else if (_framesSinceTelemetry >= 8)
			{
				_framesSinceTelemetry = 0;
				UpdateTelemetry();
			}
			return false;
		}
		double left2 = ((num3 > 62) ? Math.Sqrt(_fftPow[num3 - 1]) : Math.Sqrt(num4));
		double num39 = Math.Sqrt(num4);
		double right2 = ((num3 < 358) ? Math.Sqrt(_fftPow[num3 + 1]) : num39);
		double num40 = DigitalDsp.ParabolicPeakOffset(left2, num39, right2);
		double num41 = ((double)num3 + num40) * 4000.0 / 1024.0;
		if (!(num41 >= 240.0) || !(num41 <= 1400.0))
		{
			_stableTones = 0;
			return false;
		}
		_snrMeasured = true;
		_snrDb = ((_snrDb <= 0.0) ? num25 : (0.88 * _snrDb + 0.12 * num25));
		if (num25 > _maxSnrDb)
		{
			_maxSnrDb = num25;
		}
		if (!_toneLocked)
		{
			if (_stableTones > 0 && Math.Abs(num41 - _candidateTone) < 8.0)
			{
				_stableTones++;
				_candidateTone = 0.7 * _candidateTone + 0.3 * num41;
			}
			else
			{
				_candidateTone = num41;
				_stableTones = 1;
			}
			if (_stableTones >= 3)
			{
				_pitch = _candidateTone;
				_toneLocked = true;
				_replayed = false;
				_missedPitchFrames = 0;
				SetOscillatorFrequency(_pitch);
				_otherTonePresent = num12 >= num15 && Math.Abs(num13 - _pitch) > 60.0;
			}
		}
		else
		{
			_otherTonePresent = num12 >= num15 && Math.Abs(num13 - _pitch) > 60.0;
			if (Math.Abs(num41 - _pitch) < 18.0 && (flag || _keyed || num25 >= Math.Max(_snrThresholdDb + 3.0, 10.0)))
			{
				_pitch = 0.9 * _pitch + 0.1 * num41;
				SetOscillatorFrequency(_pitch);
				_missedPitchFrames = 0;
				_reacquireCount = 0;
				_reacquireTone = 0.0;
				_reacquireStartSample = 0L;
			}
			else if (!flag)
			{
				if (flag3)
				{
					if (_reacquireCount > 0 && Math.Abs(num41 - _reacquireTone) < 8.0)
					{
						_reacquireCount++;
						_reacquireTone = 0.7 * _reacquireTone + 0.3 * num41;
					}
					else
					{
						_reacquireTone = num41;
						_reacquireCount = 1;
						_reacquireStartSample = _samples4k - 1024;
					}
					if (_missedPitchFrames >= 6 && _reacquireCount >= 3)
					{
						ReacquirePitch(_reacquireTone, ReacquireReplaySamples());
						return true;
					}
				}
				if (_missedPitchFrames >= 24 && !_keyed && _reacquireCount < 2)
				{
					UnlockToneForReacquire();
				}
			}
			else
			{
				_reacquireCount = 0;
				_reacquireTone = 0.0;
				_reacquireStartSample = 0L;
			}
		}
		if (_framesSinceTelemetry >= 8)
		{
			_framesSinceTelemetry = 0;
			UpdateTelemetry();
		}
		return false;
	}

	private void SetOscillatorFrequency(double frequency)
	{
		(double Sin, double Cos) tuple = Math.SinCos(Math.PI * 2.0 * frequency / 4000.0);
		double item = tuple.Sin;
		double item2 = tuple.Cos;
		_oscStepRe = item2;
		_oscStepIm = item;
	}

	private void ResetEnvelopeState()
	{
		_lpfAlpha = 1.0 - Math.Exp(Math.PI * -9.0 / 200.0);
		_lpfUpdateCountdown = 0;
		_i1 = (_q1 = (_i2 = (_q2 = 0.0)));
		_oscRe = 1.0;
		_oscIm = 0.0;
		_oscRenorm = 0;
		SetOscillatorFrequency(_pitch);
		_envSum = 0.0;
		_envSubCount = 0;
		_envTicks = 0L;
		Array.Clear(_levelRing, 0, _levelRing.Length);
		_levelPos = 0;
		_noiseFloor = 0.0;
		_envPeak = 0.0;
		_peakDecay = 0.997;
		_decayUpdateCountdown = 0;
		_keyed = false;
		_debounceCount = 0;
		_quietTicks = 0L;
		_quietReset = false;
	}

	private void ProcessEnvelopeSample(float sample)
	{
		double num = (double)sample * _oscRe;
		double num2 = (double)(0f - sample) * _oscIm;
		double oscRe = _oscRe * _oscStepRe - _oscIm * _oscStepIm;
		double oscIm = _oscRe * _oscStepIm + _oscIm * _oscStepRe;
		_oscRe = oscRe;
		_oscIm = oscIm;
		if ((++_oscRenorm & 0x3FF) == 0)
		{
			double num3 = Math.Sqrt(_oscRe * _oscRe + _oscIm * _oscIm);
			if (num3 > 0.0)
			{
				_oscRe /= num3;
				_oscIm /= num3;
			}
		}
		if (--_lpfUpdateCountdown <= 0)
		{
			double num4 = (_timingReady ? Wpm : 0.0);
			double num5 = (_timingReady ? Math.Clamp(num4 * 4.0, 90.0, 500.0) : 90.0);
			_lpfAlpha = 1.0 - Math.Exp(Math.PI * -2.0 * num5 / 4000.0);
			_lpfUpdateCountdown = 64;
		}
		_i1 += _lpfAlpha * (num - _i1);
		_q1 += _lpfAlpha * (num2 - _q1);
		_i2 += _lpfAlpha * (_i1 - _i2);
		_q2 += _lpfAlpha * (_q1 - _q2);
		_envSum += Math.Sqrt(_i2 * _i2 + _q2 * _q2);
		if (++_envSubCount >= 4)
		{
			float x = (float)(_envSum * 0.25);
			_envSum = 0.0;
			_envSubCount = 0;
			ProcessEnvelopeTick(x);
		}
	}

	private void ProcessEnvelopeTick(float x)
	{
		_levelRing[_levelPos] = x;
		if (++_levelPos == 2048)
		{
			_levelPos = 0;
		}
		_envTicks++;
		if ((_envTicks & 0x3F) == 0L || (_noiseFloor == 0.0 && (_envTicks & 0x1F) == 0L))
		{
			int num = (int)Math.Min(_envTicks, 2048L);
			if (_envTicks < 2048)
			{
				Array.Copy(_levelRing, _levelScratch, num);
			}
			else
			{
				Array.Copy(_levelRing, _levelScratch, 2048);
				num = 2048;
			}
			Array.Sort(_levelScratch, 0, num);
			double p20 = _levelScratch[(int)((double)num * 0.2)];
			if (p20 == 0.0)
			{
				int firstNz = 0;
				while (firstNz < num && _levelScratch[firstNz] <= 0f)
				{
					firstNz++;
				}
				int nzCount = num - firstNz;
				if (nzCount >= 32)
				{
					double nzLow = _levelScratch[firstNz + (int)((double)nzCount * 0.2)];
					double nzHigh = _levelScratch[firstNz + (int)((double)nzCount * 0.9)];
					if (nzLow > 0.0 && nzHigh > 0.0)
					{
						if (nzLow < nzHigh * 0.22)
						{
							p20 = nzLow;
						}
						else if (nzLow < nzHigh * 0.85 && HasNoiseFluctuation(num, nzHigh * 0.08))
						{
							p20 = nzLow;
						}
					}
				}
			}
			_noiseFloor = p20;
		}
		if (--_decayUpdateCountdown <= 0)
		{
			double num2 = (_timingReady ? Wpm : 0.0);
			double num3 = (_timingReady ? Math.Clamp(1800.0 / num2, 30.0, 300.0) : 300.0);
			_peakDecay = Math.Exp(-1.0 / num3);
			_decayUpdateCountdown = 32;
		}
		_envPeak = Math.Max(x, _envPeak * _peakDecay);
		double num4 = Math.Max(_envPeak - _noiseFloor, 1E-12);
		double val = _noiseFloor + num4 * (_keyed ? 0.22 : 0.38);
		bool flag = _manualWpm <= 0.0 || (_manualWpm >= 5.0 && _manualWpm <= 45.0);
		bool flag2 = (double)x > Math.Max(val, _noiseFloor * (flag ? 3.0 : 5.0)) && _envPeak > _noiseFloor * (flag ? 4.0 : 6.0) && _envPeak > 1E-09 && _toneLocked;
		if (_otherTonePresent)
		{
			flag2 = _keyed;
		}
		int num5 = (_timingReady ? Math.Clamp((int)(144.0 / Math.Max(1.0, Wpm)), 2, 12) : (flag ? 6 : 2));
		if (flag2 != _keyed)
		{
			if (++_debounceCount >= num5)
			{
				_keyed = flag2;
				_debounceCount = 0;
			}
		}
		else
		{
			_debounceCount = 0;
		}
		if (_envTicks >= 300)
		{
			AdvanceTiming(_keyed, 0.001);
		}
		if (_keyed)
		{
			_quietTicks = 0L;
			_quietReset = false;
		}
		else if (++_quietTicks > 12000 && !_quietReset && _timingReady)
		{
			ResetTiming(_manualWpm, _hasAnyOutput);
			_quietReset = true;
			_recoveries++;
			UpdateTelemetry();
		}
	}

	private bool HasNoiseFluctuation(int count, double minSwing)
	{
		int start = ((_envTicks < 2048L) ? 0 : _levelPos);
		int reversals = 0;
		int direction = 0;
		bool hasExtreme = false;
		double extreme = 0.0;
		for (int i = 0; i < count; i++)
		{
			double v = _levelRing[(start + i) & 0x7FF];
			if (v <= 0.0)
			{
				continue;
			}
			if (!hasExtreme)
			{
				extreme = v;
				hasExtreme = true;
				continue;
			}
			double delta = v - extreme;
			if (direction == 0)
			{
				if (delta >= minSwing)
				{
					direction = 1;
					extreme = v;
				}
				else if (delta <= -minSwing)
				{
					direction = -1;
					extreme = v;
				}
			}
			else if (direction > 0)
			{
				if (v > extreme)
				{
					extreme = v;
				}
				else if (extreme - v >= minSwing)
				{
					direction = -1;
					extreme = v;
					if (++reversals >= 4)
					{
						return true;
					}
				}
			}
			else
			{
				if (v < extreme)
				{
					extreme = v;
				}
				else if (v - extreme >= minSwing)
				{
					direction = 1;
					extreme = v;
					if (++reversals >= 4)
					{
						return true;
					}
				}
			}
		}
		return false;
	}

	private void ResetTiming(double manualWpm, bool preserveOutput = false)
	{
		_timingStarted = false;
		_timingKey = false;
		_hasAnyOutput = preserveOutput && _hasAnyOutput;
		_wordGapPending = _hasAnyOutput;
		_timingReady = manualWpm > 0.0;
		_unit = ((manualWpm > 0.0) ? (1.2 / Math.Clamp(manualWpm, 3.0, 200.0)) : 0.06);
		_cutoff = 2.0 * _unit;
		_gapCutoff = 2.0;
		_duration = 0.0;
		_marks.Clear();
		_gaps.Clear();
		_pendingRuns.Clear();
		_symbol.Clear();
		_acquisitionUnit = 0.0;
		_acquisitionCutoff = 0.0;
		_relockUnit = 0.0;
		_markSerial = 0L;
		_relockSerial = 0L;
		_relockVotes = 0;
		_letterSent = false;
		_wordSent = false;
	}

	private void AdvanceTiming(bool key, double seconds)
	{
		if (!_timingStarted)
		{
			if (!key)
			{
				return;
			}
			_timingStarted = true;
			_timingKey = true;
			_duration = 0.0;
		}
		if (key != _timingKey)
		{
			(bool, double) item = (_timingKey, _duration);
			if (_timingKey && _duration >= 0.003 && _duration <= 1.3)
			{
				_marks.Enqueue(_duration);
				if (_marks.Count > 64)
				{
					_marks.Dequeue();
				}
				_markSerial++;
			}
			else if (!_timingKey && _duration >= 0.003 && _duration < 1.5)
			{
				_gaps.Enqueue(_duration);
				if (_gaps.Count > 64)
				{
					_gaps.Dequeue();
				}
			}
			EstimateTiming();
			if (!_timingReady)
			{
				if (_pendingRuns.Count >= 4096)
				{
					_pendingRuns.RemoveRange(0, 2048);
				}
				_pendingRuns.Add(item);
			}
			else
			{
				ConsumeRun(item.Item1, item.Item2);
			}
			_timingKey = key;
			_duration = 0.0;
		}
		_duration += seconds;
		AcquireTiming();
		if (_timingReady && !_timingKey)
		{
			ConsumeGap(_duration);
		}
		if (_timingReady && !_timingKey && _relockVotes >= 4 && _duration > Math.Max(_unit, _relockUnit) * 2.2)
		{
			_unit = _relockUnit;
			_cutoff = 2.0 * _unit;
			_gapCutoff = 2.0;
			_relockUnit = 0.0;
			_relockVotes = 0;
		}
	}

	private void EstimateTiming()
	{
		if (_manualWpm > 0.0)
		{
			return;
		}
		if (_timingReady && _gaps.Count >= 12)
		{
			List<double> innerScratch = _innerScratch;
			List<double> lettersScratch = _lettersScratch;
			innerScratch.Clear();
			lettersScratch.Clear();
			double num = _unit * 4.5;
			double num2 = 0.0;
			foreach (double gap in _gaps)
			{
				if (gap > _unit * 0.55 && gap < _unit * 4.5)
				{
					num = Math.Min(num, gap);
					num2 = Math.Max(num2, gap);
				}
			}
			for (int i = 0; i < 6; i++)
			{
				innerScratch.Clear();
				lettersScratch.Clear();
				double num3 = (num + num2) * 0.5;
				foreach (double gap2 in _gaps)
				{
					if (!(gap2 <= _unit * 0.55) && !(gap2 >= _unit * 4.5))
					{
						((gap2 < num3) ? innerScratch : lettersScratch).Add(gap2);
					}
				}
				if (innerScratch.Count < 4 || lettersScratch.Count < 4)
				{
					break;
				}
				num = Median(innerScratch);
				num2 = Median(lettersScratch);
			}
			if (innerScratch.Count >= 4 && lettersScratch.Count >= 4 && num2 / num > 1.4 && num2 / num < 4.0)
			{
				_gapCutoff = Math.Clamp((num + num2) / (2.0 * _unit), 1.25, 2.6);
			}
		}
		if (!_timingReady)
		{
			_acquisitionUnit = 0.0;
		}
		if (_marks.Count < (_timingReady ? 4 : 3))
		{
			return;
		}
		List<double> recentMarksScratch = _recentMarksScratch;
		recentMarksScratch.Clear();
		int num4 = Math.Max(0, _marks.Count - 16);
		int num5 = 0;
		foreach (double mark in _marks)
		{
			if (num5++ >= num4)
			{
				recentMarksScratch.Add(mark);
			}
		}
		if (_timingReady && _markSerial != _relockSerial)
		{
			_relockSerial = _markSerial;
			double num6 = RecentUnit(recentMarksScratch, relock: true);
			if (num6 > 0.0 && (num6 < _unit * 0.7 || num6 > _unit * 1.4))
			{
				_relockVotes = ((!(_relockUnit > 0.0) || !(Math.Abs(num6 / _relockUnit - 1.0) < 0.12)) ? 1 : (_relockVotes + 1));
				_relockUnit = num6;
			}
			else
			{
				_relockUnit = 0.0;
				_relockVotes = 0;
			}
		}
		double num7 = RecentUnit(recentMarksScratch, relock: false);
		if (num7 > 0.0)
		{
			if (!_timingReady)
			{
				_acquisitionUnit = num7;
				_acquisitionCutoff = 2.0 * num7;
			}
			else
			{
				_unit = num7;
				_cutoff = 2.0 * num7;
			}
		}
		else
		{
			if (_timingReady)
			{
				return;
			}
			recentMarksScratch.Sort();
			double num8 = recentMarksScratch[0];
			double num9 = recentMarksScratch[recentMarksScratch.Count - 1];
			for (int j = 0; j < 8; j++)
			{
				List<double> loScratch = _loScratch;
				List<double> hiScratch = _hiScratch;
				loScratch.Clear();
				hiScratch.Clear();
				double num10 = (num8 + num9) * 0.5;
				foreach (double item in recentMarksScratch)
				{
					if (item < num10)
					{
						loScratch.Add(item);
					}
					else
					{
						hiScratch.Add(item);
					}
				}
				if (loScratch.Count == 0 || hiScratch.Count == 0)
				{
					break;
				}
				num8 = Median(loScratch);
				num9 = Median(hiScratch);
			}
			if (!(num9 / num8 > 1.8) || !(num9 / num8 < 5.5) || !(num8 >= 0.004) || !(num9 <= 1.3))
			{
				return;
			}
			double num11 = Math.Clamp((num8 + num9 / 3.0) * 0.5, 0.006, 0.4);
			if (num11 < 0.026666656666666663 || num11 > 0.24000000999999999)
			{
				return;
			}
			int num12 = 0;
			int num13 = 0;
			foreach (double item2 in recentMarksScratch)
			{
				if (item2 >= num11 * 0.55 && item2 <= num11 * 1.55)
				{
					num12++;
				}
				if (item2 >= num11 * 2.2 && item2 <= num11 * 3.8)
				{
					num13++;
				}
			}
			int num14 = 0;
			num5 = 0;
			foreach (double gap3 in _gaps)
			{
				if (num5++ >= _gaps.Count - 16 && gap3 >= num11 * 0.55 && gap3 <= num11 * 1.6)
				{
					num14++;
				}
			}
			if (recentMarksScratch.Count >= 8 && num12 >= 3 && num13 >= 3 && num14 >= 3 && (double)(num12 + num13) >= (double)recentMarksScratch.Count * 0.75)
			{
				double num15 = _marks.Last();
				if (!(num15 < num11 * 0.55) && !(num15 > num11 * 3.8))
				{
					_acquisitionUnit = num11;
					_acquisitionCutoff = (num8 + num9) * 0.5;
				}
			}
		}
	}

	private double RecentUnit(List<double> marks, bool relock)
	{
		if (marks.Count < (relock ? 16 : 8))
		{
			return 0.0;
		}
		double num = double.PositiveInfinity;
		double result = 0.0;
		double unit = _unit;
		for (double num2 = 5.0; num2 <= 45.0; num2 += 0.5)
		{
			double num3 = 1.2 / num2;
			if (_timingReady && !relock && (num3 < unit * 0.7 || num3 > unit * 1.4))
			{
				continue;
			}
			int num4 = 0;
			int num5 = 0;
			int num6 = 0;
			int num7 = 0;
			double num8 = 0.0;
			foreach (double mark in marks)
			{
				double num9 = mark / num3;
				if (num9 >= 0.55 && num9 <= 1.55)
				{
					num4++;
				}
				if (num9 >= 2.2 && num9 <= 3.8)
				{
					num5++;
				}
				if (num9 > 4.3)
				{
					num7++;
				}
				double num10 = Math.Min(Math.Abs(num9 - 1.0), Math.Abs(num9 - 3.0));
				num8 += Math.Min(num10 * num10, 1.0);
			}
			int num11 = 0;
			foreach (double gap in _gaps)
			{
				if (num11++ >= _gaps.Count - 16 && gap >= num3 * 0.55 && gap <= num3 * 1.6)
				{
					num6++;
				}
			}
			if (num7 < 2 && num4 >= 3 && num5 >= 3 && num6 >= 3 && !((double)(num4 + num5) < (double)marks.Count * 0.75) && (!relock || (num6 >= 6 && !((double)(num4 + num5) < (double)marks.Count * 0.9) && !(num8 / (double)marks.Count > 0.12))))
			{
				double num12 = marks[marks.Count - 1];
				if (!(num12 < num3 * 0.55) && !(num12 > num3 * 3.8) && num8 < num)
				{
					num = num8;
					result = num3;
				}
			}
		}
		return result;
	}

	private static double Median(List<double> values)
	{
		if (values.Count == 0)
		{
			return 0.0;
		}
		values.Sort();
		return values[values.Count / 2];
	}

	private void AcquireTiming()
	{
		if (!_timingReady && !_timingKey && !(_acquisitionUnit <= 0.0) && !(_duration <= _acquisitionUnit * 2.2))
		{
			_unit = _acquisitionUnit;
			_cutoff = ((_acquisitionCutoff > 0.0) ? _acquisitionCutoff : (2.0 * _unit));
			_timingReady = true;
			ReplayPending();
			ConsumeGap(_duration);
			UpdateTelemetry();
		}
	}

	private void ReplayPending()
	{
		bool flag = false;
		foreach (var pendingRun in _pendingRuns)
		{
			if (!flag && pendingRun.Key && pendingRun.Seconds >= _unit * 0.55 && pendingRun.Seconds <= _unit * 3.8)
			{
				flag = true;
			}
			if (flag)
			{
				ConsumeRun(pendingRun.Key, pendingRun.Seconds);
			}
		}
		_pendingRuns.Clear();
	}

	private void ConsumeRun(bool mark, double seconds)
	{
		if (mark)
		{
			if (!(seconds < Math.Max(0.002, _unit * 0.18)))
			{
				if (seconds > _unit * 7.0 || _symbol.Length >= 9)
				{
					_symbol.Clear();
					return;
				}
				_symbol.Append((seconds < _cutoff) ? '.' : '-');
				_letterSent = false;
				_wordSent = false;
			}
		}
		else
		{
			ConsumeGap(seconds);
		}
	}

	private void ConsumeGap(double seconds)
	{
		if (seconds > _unit * _gapCutoff && !_letterSent)
		{
			EmitLetter();
		}
		if (seconds > _unit * 5.0 && !_wordSent)
		{
			if (_hasAnyOutput)
			{
				_wordGapPending = true;
			}
			_wordSent = true;
		}
	}

	private void EmitLetter()
	{
		_letterSent = true;
		if (_symbol.Length == 0)
		{
			return;
		}
		string key = _symbol.ToString();
		_symbol.Clear();
		if (!Codes.TryGetValue(key, out var value) || (_manualPitchHz > 0 && _snrMeasured && _maxSnrDb < _snrThresholdDb))
		{
			return;
		}
		bool flag = _wordGapPending && _hasAnyOutput;
		_wordGapPending = false;
		_hasAnyOutput = true;
		_lettersDecoded++;
		double confidence = ((_snrDb > 0.0) ? Math.Clamp(0.78 + 0.01 * Math.Min(20.0, _snrDb), 0.78, 0.98) : 0.8);
		if (!_auto)
		{
			string text;
			if (!flag)
			{
				text = value.ToString();
			}
			else
			{
				char reference = ' ';
				ReadOnlySpan<char> readOnlySpan = new ReadOnlySpan<char>(ref reference);
				char reference2 = value;
				text = string.Concat(readOnlySpan, new ReadOnlySpan<char>(ref reference2));
			}
			string text2 = text;
			_sink.Detect(Mode.CW, confidence);
			_sink.Text(Mode.CW, text2);
			UpdateTelemetry();
		}
		else
		{
			if (flag)
			{
				_pendingAuto.Append(' ');
			}
			_pendingAuto.Append(value);
			_autoDecoded++;
			if (_autoDecoded >= 2)
			{
				EmitPendingAuto(force: false);
			}
			UpdateTelemetry();
		}
	}

	private void EmitPendingAuto(bool force)
	{
		if (_auto && _pendingAuto.Length != 0 && (force || _autoDecoded >= 2))
		{
			double confidence = ((_snrDb > 0.0) ? Math.Clamp(0.78 + 0.01 * Math.Min(20.0, _snrDb), 0.78, 0.98) : 0.8);
			_sink.Detect(Mode.CW, confidence);
			_sink.Text(Mode.CW, _pendingAuto.ToString());
			_pendingAuto.Clear();
		}
	}

	private void PublishNotLockedTelemetry()
	{
		if (_telemetry != null && !_auto)
		{
			_telemetry.Alignment(Mode.CW, 0.0, 0.0, 0, locked: false);
		}
	}

	private void UpdateTelemetry()
	{
		if (_telemetry != null)
		{
			bool flag = _toneLocked && _timingReady;
			double snrDb = ((_snrDb > 0.0) ? _snrDb : _maxSnrDb);
			if (flag)
			{
				_telemetry.Morse(_pitch, Wpm, snrDb);
			}
			if (flag || !_auto)
			{
				_telemetry.Alignment(Mode.CW, 0.0, 0.0, _recoveries, flag);
			}
		}
	}
}
