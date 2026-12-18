using System.Text;
using static SuperDecoder.DigitalDsp;

namespace SuperDecoder;

// Streaming international Morse decoder. A narrowband FFT locates the keyed carrier,
// then a quadrature downconverter with a low-pass envelope detector recovers the keying
// waveform with millisecond resolution. Mark and gap runs are normalized against an
// adaptive dot estimate, which allows speeds from about 5 to 50 WPM without manual tuning.
internal sealed class CwDecoder : IDecoder
{
    private const int FftSize = 512;
    private const int FftHop = 128;
    private const int MinBin = 10;  // ~234 Hz
    private const int MaxBin = 61;  // ~1430 Hz
    private const double MinPitchHz = 240.0;
    private const double MaxPitchHz = 1420.0;
    private const double MaxMarkRatio = 12.0;

    private static readonly Dictionary<string, char> Codes = BuildCodes();

    private static Dictionary<string, char> BuildCodes()
    {
        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789.,?/'!=+-@():";
        const string table = ".- -... -.-. -.. . ..-. --. .... .. .--- -.- .-.. -- -. --- .--. --.- .-. ... - ..- ...- .-- -..- -.-- --.. ----- .---- ..--- ...-- ....- ..... -.... --... ---.. ----. .-.-.- --..-- ..--.. -..-. .----. -.-.-- -...- .-.-. -....- .--.-. -.--. -.--.- ---...";
        return table.Split(' ').Zip(alphabet).ToDictionary(x => x.First, x => x.Second);
    }

    private readonly ISink _sink;
    private readonly bool _auto;
    private readonly Tuning _tuning;
    private readonly Telemetry? _telemetry;
    private readonly int _manualPitchHz;
    private readonly int _manualWpm;
    private readonly double _snrThresholdDb;

    // FFT pitch tracker.
    private readonly double[] _window = new double[FftSize];
    private readonly float[] _fftRing = new float[FftSize];
    private readonly double[] _fftRe = new double[FftSize];
    private readonly double[] _fftIm = new double[FftSize];
    private readonly double[] _fftPow = new double[FftSize / 2 + 1];
    private int _fftWrite;
    private long _samplesSeen;
    private int _hopCounter;
    private bool _latched;
    private bool _replayed;
    private double _pitch;
    private double _freqWeightSum;
    private double _freqWeightedSum;
    private int _validPitchFrames;
    private double _snrDb;
    private int _framesSinceTelemetry;
    private double _maxSnrDb;
    private bool _snrMeasured;

    // Samples buffered until the carrier frequency is acquired so no leading mark is lost.
    private readonly List<float> _prebuffer = new(16384);

    // Quadrature envelope detector.
    private Biquad _iLowPass;
    private Biquad _qLowPass;
    private double _oscRe = 1.0;
    private double _oscIm;
    private double _oscStepRe = 1.0;
    private double _oscStepIm;
    private int _oscRenorm;
    private double _envPeak;
    private bool _keyed;
    private long _stateStart;
    private long _envCount;
    private bool _seenTone;

    // Run-length Morse timing.
    private readonly List<(bool Mark, int Length)> _queued = new(8);
    private readonly StringBuilder _letters = new(12);
    private readonly StringBuilder _pendingAuto = new(32);
    private double _dot;
    private int _marks;
    private int _lettersDecoded;
    private int _autoDecoded;
    private bool _wordGapPending;
    private bool _hasAnyOutput;
    private bool _emittedDetect;
    private bool _flushed;

    public CwDecoder(Mode mode, Quality quality, ISink sink)
        : this(mode, quality, sink, new Tuning(), null)
    {
    }

    public CwDecoder(Mode mode, Quality quality, ISink sink, Tuning tuning, Telemetry? telemetry)
    {
        _auto = mode == Mode.Auto;
        _sink = sink;
        _tuning = tuning ?? new Tuning();
        _telemetry = telemetry;
        _manualPitchHz = _tuning.CwPitchHz is >= 250 and <= 1400 ? _tuning.CwPitchHz : 0;
        _manualWpm = _tuning.CwWpm is >= 5 and <= 50 ? _tuning.CwWpm : 0;
        _snrThresholdDb = Math.Clamp(double.IsFinite(_tuning.CwSnrDb) ? _tuning.CwSnrDb : 7.0, 3.0, 24.0);
        if (_manualWpm > 0)
        {
            _dot = 14400.0 / _manualWpm;
        }

        for (int i = 0; i < FftSize; i++)
        {
            _window[i] = 0.5 - 0.5 * Math.Cos(TwoPi * i / (FftSize - 1));
        }

        _iLowPass = Biquad.CreateLowPass(SampleRate, 42.0);
        _qLowPass = Biquad.CreateLowPass(SampleRate, 42.0);

        if (_manualPitchHz > 0)
        {
            _pitch = _manualPitchHz;
            _latched = true;
            _replayed = true;
            SetOscillatorFrequency(_pitch);
        }
    }

    public void Push(ReadOnlySpan<float> samples)
    {
        if (_flushed)
        {
            return;
        }

        for (int i = 0; i < samples.Length; i++)
        {
            float raw = float.IsFinite(samples[i]) ? samples[i] : 0f;

            if (_latched)
            {
                ProcessEnvelope(raw);
            }
            else if (_prebuffer.Count < (int)(SampleRate * 3.0))
            {
                _prebuffer.Add(raw);
            }

            UpdatePitchTracker(raw);

            if (_latched && !_replayed)
            {
                ReplayPrebuffer();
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
        if (!_latched)
        {
            return;
        }

        if (_keyed)
        {
            AddRun(mark: true, (int)(_envCount - _stateStart));
            _keyed = false;
            _stateStart = _envCount;
        }

        if (_seenTone)
        {
            // Force completion of the final letter without producing a trailing word space.
            AddRun(mark: false, 1_000_000);
        }

        if (_queued.Count > 0 && _dot <= 0.0)
        {
            BootstrapDot();
        }
        else if (_dot > 0 && _queued.Count > 0)
        {
            var pending = _queued.ToArray();
            _queued.Clear();
            foreach (var run in pending)
            {
                ProcessRun(run.Mark, run.Length);
            }
        }

        EndLetter();
        EmitPendingAuto(force: true);
        UpdateTelemetry();
    }

    private void ReplayPrebuffer()
    {
        _latched = true;
        _replayed = true;
        _iLowPass = Biquad.CreateLowPass(SampleRate, 42.0);
        _qLowPass = Biquad.CreateLowPass(SampleRate, 42.0);
        _envPeak = 0.0;
        _keyed = false;
        _seenTone = false;
        _stateStart = 0;
        _envCount = 0;
        _oscRe = 1.0;
        _oscIm = 0.0;
        _oscRenorm = 0;
        SetOscillatorFrequency(_pitch);

        foreach (float sample in _prebuffer)
        {
            ProcessEnvelope(sample);
        }

        _prebuffer.Clear();
    }

    private void UpdatePitchTracker(float sample)
    {
        _fftRing[_fftWrite] = sample;
        if (++_fftWrite == FftSize)
        {
            _fftWrite = 0;
        }

        _samplesSeen++;
        if (_samplesSeen < FftSize)
        {
            return;
        }

        if (++_hopCounter < FftHop)
        {
            return;
        }

        _hopCounter = 0;

        double energy = 0.0;
        for (int i = 0; i < FftSize; i++)
        {
            int idx = _fftWrite + i;
            if (idx >= FftSize) idx -= FftSize;
            double s = _fftRing[idx];
            energy += s * s;
            _fftRe[i] = s * _window[i];
            _fftIm[i] = 0.0;
        }

        if (energy < 1e-8)
        {
            return;
        }

        Fft(_fftRe, _fftIm);

        int bestBin = -1;
        double bestPower = 0.0;
        double bandTotal = 0.0;
        for (int k = MinBin; k <= MaxBin; k++)
        {
            double p = _fftRe[k] * _fftRe[k] + _fftIm[k] * _fftIm[k];
            _fftPow[k] = p;
            bandTotal += p;
            if (p > bestPower)
            {
                bestPower = p;
                bestBin = k;
            }
        }

        if (bestBin < 0 || bandTotal <= 1e-12 || bestPower <= 0.0)
        {
            _framesSinceTelemetry++;
            return;
        }

        double ratio = bestPower / bandTotal;
        double otherMean = (bandTotal - bestPower) / Math.Max(1, MaxBin - MinBin);
        double snrDb = 10.0 * Math.Log10(bestPower / Math.Max(otherMean, 1e-20));
        _framesSinceTelemetry++;

        if (_manualPitchHz > 0)
        {
            _snrMeasured = true;
            if (double.IsFinite(snrDb) && snrDb >= _snrThresholdDb && ratio >= 0.24)
            {
                if (_snrDb <= 0.0) _snrDb = snrDb;
                else _snrDb = 0.92 * _snrDb + 0.08 * snrDb;
                if (snrDb > _maxSnrDb) _maxSnrDb = snrDb;
            }

            if (_framesSinceTelemetry >= 40)
            {
                _framesSinceTelemetry = 0;
                UpdateTelemetry();
            }
            return;
        }

        if (!double.IsFinite(snrDb) || snrDb < Math.Max(_snrThresholdDb, 9.0) || ratio < 0.24)
        {
            return;
        }

        double left = bestBin > MinBin ? _fftPow[bestBin - 1] : bestPower;
        double right = bestBin < MaxBin ? _fftPow[bestBin + 1] : bestPower;
        double delta = ParabolicPeakOffset(left, bestPower, right);
        double freq = (bestBin + delta) * SampleRate / FftSize;
        if (!(freq >= MinPitchHz && freq <= MaxPitchHz))
        {
            return;
        }

        if (_snrDb <= 0.0)
        {
            _snrDb = snrDb;
        }
        else
        {
            _snrDb = 0.92 * _snrDb + 0.08 * snrDb;
        }

        if (snrDb > _maxSnrDb) _maxSnrDb = snrDb;

        if (!_latched)
        {
            double weight = bestPower * ratio;
            _freqWeightedSum += freq * weight;
            _freqWeightSum += weight;
            _validPitchFrames++;
            if (_validPitchFrames >= 2 && _freqWeightSum > 0.0)
            {
                _pitch = _freqWeightedSum / _freqWeightSum;
                if (_pitch >= MinPitchHz && _pitch <= MaxPitchHz)
                {
                    _latched = true;
                }
            }
            return;
        }

        if (Math.Abs(freq - _pitch) < 18.0 && ratio > 0.24)
        {
            _pitch = 0.92 * _pitch + 0.08 * freq;
            SetOscillatorFrequency(_pitch);
        }

        if (_framesSinceTelemetry >= 40)
        {
            _framesSinceTelemetry = 0;
            UpdateTelemetry();
        }
    }

    private void SetOscillatorFrequency(double frequency)
    {
        (double sin, double cos) = Math.SinCos(TwoPi * frequency / SampleRate);
        _oscStepRe = cos;
        _oscStepIm = sin;
    }

    private void ProcessEnvelope(float sample)
    {
        double i = sample * _oscRe;
        double q = -sample * _oscIm;

        double nextRe = _oscRe * _oscStepRe - _oscIm * _oscStepIm;
        double nextIm = _oscRe * _oscStepIm + _oscIm * _oscStepRe;
        _oscRe = nextRe;
        _oscIm = nextIm;
        if ((++_oscRenorm & 1023) == 0)
        {
            double norm = Math.Sqrt(_oscRe * _oscRe + _oscIm * _oscIm);
            if (norm > 0.0)
            {
                _oscRe /= norm;
                _oscIm /= norm;
            }
        }

        i = _iLowPass.Step(i);
        q = _qLowPass.Step(q);
        double mag = Math.Sqrt(i * i + q * q);

        if (mag > _envPeak)
        {
            _envPeak = mag;
        }
        else
        {
            _envPeak *= 0.99994;
        }

        bool on = false;
        if (_envPeak > 0.085)
        {
            double high = Math.Max(0.052, 0.42 * _envPeak);
            double low = Math.Max(0.028, 0.22 * _envPeak);
            on = _keyed ? mag > low : mag > high;
        }

        long pos = _envCount++;
        if (on)
        {
            if (!_keyed)
            {
                if (_seenTone)
                {
                    int gap = (int)Math.Min(int.MaxValue / 2, pos - _stateStart);
                    if (gap >= 24) AddRun(mark: false, gap);
                }
                else
                {
                    _seenTone = true;
                }

                _keyed = true;
                _stateStart = pos;
            }
        }
        else if (_keyed)
        {
            int mark = (int)Math.Min(int.MaxValue / 2, pos - _stateStart);
            AddRun(mark: true, mark);
            _keyed = false;
            _stateStart = pos;
        }
    }

    private void AddRun(bool mark, int length)
    {
        if (length < 24)
        {
            return;
        }

        if (_dot <= 0.0)
        {
            _queued.Add((mark, length));
            if (_queued.Count >= 3)
            {
                BootstrapDot();
            }
            return;
        }

        ProcessRun(mark, length);
    }

    private void BootstrapDot()
    {
        if (_dot > 0.0 || _queued.Count == 0)
        {
            return;
        }

        int minimum = int.MaxValue;
        foreach (var run in _queued)
        {
            if (run.Length < minimum) minimum = run.Length;
        }

        double estimated = Math.Clamp(minimum, 180.0, 3600.0);
        _dot = estimated;
        if (_manualWpm > 0)
        {
            _dot = 14400.0 / _manualWpm;
        }

        var pending = _queued.ToArray();
        _queued.Clear();
        foreach (var run in pending)
        {
            ProcessRun(run.Mark, run.Length);
        }
    }

    private void ProcessRun(bool mark, int length)
    {
        if (_dot <= 0.0)
        {
            return;
        }
        if (_manualWpm > 0)
        {
            _dot = 14400.0 / _manualWpm;
        }

        if (mark)
        {
            if (length > MaxMarkRatio * _dot)
            {
                // Continuous carrier or noise burst, not a Morse element.
                _letters.Clear();
                return;
            }

            bool dash = length > 2.0 * _dot;
            if (_manualWpm <= 0 && _dot > 0.0)
            {
                if (!dash && length < 1.65 * _dot && length > 0.55 * _dot)
                {
                    _dot = 0.90 * _dot + 0.10 * length;
                }
                else if (dash && length < 3.6 * _dot && length > 2.2 * _dot)
                {
                    _dot = 0.98 * _dot + 0.02 * (length / 3.0);
                }
            }

            _marks++;
            if (_letters.Length < 8)
            {
                _letters.Append(dash ? '-' : '.');
            }

            return;
        }

        if (_manualWpm <= 0 && length < 1.65 * _dot && length > 0.6 * _dot && _letters.Length > 0)
        {
            _dot = 0.99 * _dot + 0.01 * length;
        }

        if (_letters.Length > 0)
        {
            if (length > 5.0 * _dot)
            {
                EndLetter();
                _wordGapPending = true;
            }
            else if (length > 2.0 * _dot)
            {
                EndLetter();
            }
        }
        else if (_hasAnyOutput && length > 5.0 * _dot)
        {
            _wordGapPending = true;
        }
    }

    private void EndLetter()
    {
        if (_letters.Length == 0)
        {
            return;
        }

        string code = _letters.ToString();
        _letters.Clear();
        if (!Codes.TryGetValue(code, out char decoded))
        {
            return;
        }

        if (_manualPitchHz > 0 && _snrMeasured && _maxSnrDb < _snrThresholdDb)
        {
            return;
        }

        bool prefixSpace = _wordGapPending && _hasAnyOutput;
        _wordGapPending = false;
        _hasAnyOutput = true;
        _lettersDecoded++;

        double confidence = _snrDb > 0.0 ? Math.Clamp(0.78 + 0.01 * Math.Min(20.0, _snrDb), 0.78, 0.98) : 0.8;

        if (!_auto)
        {
            string piece = prefixSpace ? " " + decoded : decoded.ToString();
            _sink.Detect(Mode.CW, confidence);
            _sink.Text(Mode.CW, piece);
            return;
        }

        if (prefixSpace)
        {
            _pendingAuto.Append(' ');
        }

        _pendingAuto.Append(decoded);
        _autoDecoded++;
        if (_autoDecoded >= 2)
        {
            EmitPendingAuto(force: false);
        }

        UpdateTelemetry();
    }

    private void EmitPendingAuto(bool force)
    {
        if (!_auto || _pendingAuto.Length == 0)
        {
            return;
        }

        if (!force && _autoDecoded < 2)
        {
            return;
        }

        double confidence = _snrDb > 0.0 ? Math.Clamp(0.78 + 0.01 * Math.Min(20.0, _snrDb), 0.78, 0.98) : 0.8;
        if (!_emittedDetect || force)
        {
            _sink.Detect(Mode.CW, confidence);
            _emittedDetect = true;
        }

        _sink.Text(Mode.CW, _pendingAuto.ToString());
        _pendingAuto.Clear();
    }

    private void UpdateTelemetry()
    {
        if (_telemetry is null || !_latched)
        {
            return;
        }

        double wpm = _dot > 0.0 ? 14400.0 / _dot : (_manualWpm > 0 ? _manualWpm : 0.0);
        double snr = _snrDb > 0.0 ? _snrDb : _maxSnrDb;
        _telemetry.Morse(_pitch, wpm, snr);
    }
}
