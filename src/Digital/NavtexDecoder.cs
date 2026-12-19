using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text;
using static SuperDecoder.DigitalDsp;

namespace SuperDecoder;

// NAVTEX / SITOR-B (CCIR 476, 100 Bd, 170 Hz FSK). The lower tone (1615 Hz) is the
// CCIR "Y" unit and the upper tone (1785 Hz) is "B"; each seven-unit word has three Y
// and four B units. Phasing alternates PHASING-2 (DX) and PHASING-1 (RX), while traffic
// is sent twice with a two-pair (five slot) time-diversity delay. The decoder tracks
// symbol timing from transitions, acquires on the phasing preamble, combines DX/RX
// copies, and formats ZCZC ... NNNN bulletins.
internal sealed class NavtexDecoder : IDecoder
{
    private const double SampleRate = 12000.0;
    private const double MarkHz = 1615.0;   // Y / mark (lower tone)
    private const double SpaceHz = 1785.0;  // B / space (upper tone)
    private const double NominalCenterHz = 1700.0;
    private const double MaxTuneOffsetHz = 220.0;
    private const int SymbolSamples = 120;  // 100 Bd
    private const int FilterWindow = 96;    // 8 ms matched window
    private const int FftSize = 512;
    private const int FftHop = 256;
    private const int FftMinBin = 48;
    private const int FftMaxBin = 112;
    private const int PhasingBits = 56;     // four 14-bit phasing pairs
    private const int MaxPhasingErrors = 6;
    private const int SoftWindow = 160;

    private const int CodePhasing1 = 0x07; // BBBBYYY
    private const int CodePhasing2 = 0x4C; // YBBYYBB
    private const int CodeIdleBeta = 0x19; // BBYYBBY
    private const int CodeLtrs = 0x52;     // YBYBBYB
    private const int CodeFigs = 0x49;     // YBBYBBY
    private const int CodeSpace = 0x62;    // YYBBBYB
    private const int CodeCr = 0x70;       // YYYBBBB
    private const int CodeLf = 0x64;       // YYBBYBB

    private static readonly string[] PhasingPatterns = ["1001100", "0000111"];
    private static readonly ulong PhasingMask = (1UL << PhasingBits) - 1UL;
    private static readonly ulong PhasingTarget = BuildPhasingTarget();

    // (transmitted B/Y string, letter, figure). B = high tone = bit 0, Y = low tone = bit 1.
    private static readonly (string Pattern, char Letter, char Figure)[] TrafficTable =
    [
        ("BBBYYYB", 'A', '-'),
        ("YBYYBBB", 'B', '?'),
        ("BYBBBYY", 'C', ':'),
        ("BBYYBYB", 'D', '\0'),
        ("YBBYBYB", 'E', '3'),
        ("BBYBBYY", 'F', '\0'),
        ("BYBYBBY", 'G', '\0'),
        ("BYYBYBB", 'H', '\0'),
        ("BYBBYYB", 'I', '8'),
        ("BBBYBYY", 'J', '\0'),
        ("YBBBBYY", 'K', '('),
        ("BYBYYBB", 'L', ')'),
        ("BYYBBBY", 'M', '.'),
        ("BYYBBYB", 'N', ','),
        ("BYYYBBB", 'O', '9'),
        ("BYBBYBY", 'P', '0'),
        ("YBBBYBY", 'Q', '1'),
        ("BYBYBYB", 'R', '4'),
        ("BBYBYYB", 'S', '\''),
        ("YYBYBBB", 'T', '5'),
        ("YBBBYYB", 'U', '7'),
        ("YYBBBBY", 'V', '='),
        ("BBBYYBY", 'W', '2'),
        ("YBYBBBY", 'X', '/'),
        ("BBYBYBY", 'Y', '6'),
        ("BBYYYBB", 'Z', '+'),
        ("YYYBBBB", '\n', '\n'),
        ("YYBBYBB", '\n', '\n'),
        ("YBYBBYB", '\0', '\0'), // LTRS
        ("YBBYBBY", '\0', '\0'), // FIGS
        ("YYBBBYB", ' ', ' '),
        ("YBYBYBB", '\0', '\0')  // CCIR char 32 / NUL
    ];

    private static readonly char[] LetterByCode = new char[128];
    private static readonly char[] FigureByCode = new char[128];
    private static readonly bool[] TrafficCodeFlags = new bool[128];
    private static readonly int[] TrafficWords = BuildTrafficWords();

    private static ulong BuildPhasingTarget()
    {
        ulong target = 0;
        for (int pair = 0; pair < PhasingBits / 14; pair++)
        {
            foreach (string pattern in PhasingPatterns)
            {
                foreach (char c in pattern)
                {
                    target = (target << 1) | (c == '1' ? 1UL : 0UL);
                }
            }
        }

        return target;
    }

    private static int EncodePattern(string pattern)
    {
        int code = 0;
        foreach (char c in pattern)
        {
            code = (code << 1) | (c == 'Y' ? 1 : 0);
        }

        return code;
    }

    private static int[] BuildTrafficWords()
    {
        var codes = new List<int> { CodeLtrs, CodeFigs, CodeSpace, CodeCr, CodeLf };
        foreach (var entry in TrafficTable)
        {
            int code = EncodePattern(entry.Pattern);
            LetterByCode[code] = entry.Letter;
            FigureByCode[code] = entry.Figure;
            TrafficCodeFlags[code] = true;
            if (!codes.Contains(code))
            {
                codes.Add(code);
            }
        }

        // Keep all printable traffic codes (including controls) for soft-decision recovery.
        return codes.ToArray();
    }

    private readonly ISink _sink;
    private readonly bool _auto;

    // Two-tone quadrature matched filters (sliding 8 ms boxes).
    private Phasor _lowOsc = Phasor.Create(MarkHz, SampleRate);
    private Phasor _highOsc = Phasor.Create(SpaceHz, SampleRate);
    private readonly double[] _lowI = new double[FilterWindow];
    private readonly double[] _lowQ = new double[FilterWindow];
    private readonly double[] _highI = new double[FilterWindow];
    private readonly double[] _highQ = new double[FilterWindow];
    private int _filterPos;
    private double _sumLowI, _sumLowQ, _sumHighI, _sumHighQ;
    private double _soft;

    // Spectral tuning aid.
    private readonly double[] _fftRe = new double[FftSize];
    private readonly double[] _fftIm = new double[FftSize];
    private readonly double[] _fftWindow = new double[FftSize];
    private readonly double[] _fftHist = new double[FftSize / 2];
    private readonly float[] _rawHistory = new float[FftSize];
    private int _rawPos;
    private int _rawCount;
    private long _sampleIndex;
    private int _fftFrames;
    private int _tuneFrames;
    private double _tuneOffsetHz;

    // Symbol timing PLL and soft value ring.
    private readonly float[] _softRing = new float[1024];
    private long _softWriteIndex;
    private double _bitPeriod = SymbolSamples;
    private double _phase;
    private double _nextDecision;
    private bool _timingInitialized;
    private int _lastSign;
    private long _lastEdgeSample = long.MinValue / 2;
    private int _absenceSamples;

    // Bit/phasing acquisition and pair decoding.
    private ulong _bitWindow;
    private int _windowCount;
    private bool _locked;
    private bool _inverted;
    private int _pairBit;
    private int _dxCode;
    private int _rxCode;
    private readonly float[] _dxSoft = new float[7];
    private readonly float[] _rxSoft = new float[7];
    private int _dxSoftPos;
    private int _idleDxCount;
    private int _pairsSinceLock;
    private int _validWordRing;
    private int _validWordCount;

    // DX history for time-diversity combination: slot A is two pairs behind.
    private bool _pendingAExists;
    private int _pendingACode;
    private bool _pendingBExists;
    private int _pendingBCode;
    private readonly float[] _pendingASoft = new float[7];
    private readonly float[] _pendingBSoft = new float[7];

    // Text state.
    private readonly StringBuilder _emitBuffer = new();
    private readonly char[] _lookahead = new char[4];
    private int _lookLen;
    private bool _figures;
    private char _lastEmitted;
    private bool _hasEmitted;
    private bool _hasMeaningfulText;
    private bool _suppressLf;

    public NavtexDecoder(Mode mode, Quality quality, ISink sink)
    {
        _sink = sink;
        _auto = mode == Mode.Auto;
        for (int i = 0; i < FftSize; i++)
        {
            _fftWindow[i] = 0.5 - 0.5 * Math.Cos(2.0 * Math.PI * i / (FftSize - 1));
        }
    }

    public void Push(ReadOnlySpan<float> samples)
    {
        foreach (float raw in samples)
        {
            double x = DigitalDsp.Sanitize(raw);
            UpdateTuningSpectrum(x);
            UpdateDemodulator(x);

            if (!_timingInitialized)
            {
                continue;
            }

            // Emit every symbol whose center is now available.
            int guard = 0;
            while (_sampleIndex >= _nextDecision && guard++ < 4)
            {
                long index = (long)Math.Round(_nextDecision);
                float decision = ReadSoftIndex(index);
                EmitBit(decision);
                _nextDecision += _bitPeriod;
            }
        }
    }

    public void Flush()
    {
        if (_locked)
        {
            if (_pendingAExists && IsTrafficWord(_pendingACode))
            {
                DecodeTrafficWord(_pendingACode);
            }

            if (_pendingBExists && IsTrafficWord(_pendingBCode))
            {
                DecodeTrafficWord(_pendingBCode);
            }

            _pendingAExists = false;
            _pendingBExists = false;
        }

        FlushLookahead();
        FlushEmit();
        if (_hasMeaningfulText)
        {
            _sink.Detect(Mode.Navtex, 0.85);
        }
    }

    private void UpdateTuningSpectrum(double x)
    {
        _rawHistory[_rawPos] = (float)x;
        _rawPos = (_rawPos + 1) & (FftSize - 1);
        if (_rawCount < FftSize)
        {
            _rawCount++;
        }

        _sampleIndex++;
        if (_rawCount < FftSize || (_sampleIndex & (FftHop - 1)) != 0)
        {
            return;
        }

        int start = (_rawPos - FftSize) & (FftSize - 1);
        double rawPower = 0.0;
        for (int i = 0; i < FftSize; i++)
        {
            double s = _rawHistory[(start + i) & (FftSize - 1)];
            rawPower += s * s;
            _fftRe[i] = s * _fftWindow[i];
            _fftIm[i] = 0.0;
        }

        if (rawPower <= 1e-12)
        {
            return;
        }

        DigitalDsp.Fft(_fftRe.AsSpan(), _fftIm.AsSpan());
        _fftFrames++;
        double frameTotal = 0.0;
        for (int k = FftMinBin; k <= FftMaxBin; k++)
        {
            double p = _fftRe[k] * _fftRe[k] + _fftIm[k] * _fftIm[k];
            frameTotal += p;
        }

        if (frameTotal <= 1e-18)
        {
            return;
        }

        // Exponentially smoothed spectral histogram.
        for (int k = FftMinBin; k <= FftMaxBin; k++)
        {
            double p = (_fftRe[k] * _fftRe[k] + _fftIm[k] * _fftIm[k]) / frameTotal;
            _fftHist[k] = _fftHist[k] * 0.82 + p * 0.18;
        }

        // Search for a balanced 170 Hz pair around the expected 1700 Hz centre.
        // Update quickly during acquisition, then freeze once traffic is locked.
        bool search = !_locked || _pairsSinceLock < 2;
        int stride = _tuneFrames < 24 ? 4 : 16;
        if (!search || (_fftFrames % stride) != 0)
        {
            return;
        }

        _tuneFrames++;
        double bestScore = 0.0;
        double bestCenter = 0.0;
        int bestLo = -1, bestHi = -1;
        double rangeSum = 0.0;
        int rangeCount = 0;
        for (int k = FftMinBin; k <= FftMaxBin; k++)
        {
            rangeSum += _fftHist[k];
            rangeCount++;
        }

        double noise = rangeSum / Math.Max(1, rangeCount);
        const double binHz = SampleRate / FftSize;
        for (int lo = FftMinBin; lo <= FftMaxBin - 7; lo++)
        {
            for (int delta = 7; delta <= 8; delta++)
            {
                int hi = lo + delta;
                if (hi > FftMaxBin)
                {
                    continue;
                }

                double a = _fftHist[lo];
                double b = _fftHist[hi];
                if (a <= 0.0 || b <= 0.0)
                {
                    continue;
                }

                double weak = Math.Min(a, b);
                double strong = Math.Max(a, b);
                if (weak / strong < 0.28)
                {
                    continue;
                }

                double center = (lo + hi) * 0.5 * binHz;
                if (center < NominalCenterHz - MaxTuneOffsetHz || center > NominalCenterHz + MaxTuneOffsetHz)
                {
                    continue;
                }

                double score = Math.Sqrt(a * b) / (strong + 1e-30);
                if (score > bestScore)
                {
                    bestScore = score;
                    bestCenter = center;
                    bestLo = lo;
                    bestHi = hi;
                }
            }
        }

        if (bestLo < 0 || Math.Min(_fftHist[bestLo], _fftHist[bestHi]) < noise * 6.0)
        {
            return;
        }

        // Refine center using the weighted centroid of each tone's neighborhood.
        double fLo = RefineToneHz(bestLo);
        double fHi = RefineToneHz(bestHi);
        double estimate = 0.5 * ((fLo + fHi) - (MarkHz + SpaceHz));
        if (!double.IsFinite(estimate))
        {
            return;
        }

        estimate = Math.Clamp(estimate, -MaxTuneOffsetHz, MaxTuneOffsetHz);
        if (Math.Abs(fHi - fLo - (SpaceHz - MarkHz)) > 55.0)
        {
            return;
        }

        if (Math.Abs(estimate - _tuneOffsetHz) >= 18.0)
        {
            _tuneOffsetHz = estimate;
            _lowOsc.SetFrequency(MarkHz + _tuneOffsetHz, SampleRate);
            _highOsc.SetFrequency(SpaceHz + _tuneOffsetHz, SampleRate);
            ResetMatchedFilter();
        }
    }

    private double RefineToneHz(int bin)
    {
        double sum = 0.0, weighted = 0.0;
        for (int k = Math.Max(FftMinBin, bin - 2); k <= Math.Min(FftMaxBin, bin + 2); k++)
        {
            double w = _fftHist[k] * _fftHist[k];
            sum += w;
            weighted += w * k;
        }

        double centerBin = sum > 1e-30 ? weighted / sum : bin;
        return centerBin * (SampleRate / FftSize);
    }

    private void ResetMatchedFilter()
    {
        Array.Clear(_lowI);
        Array.Clear(_lowQ);
        Array.Clear(_highI);
        Array.Clear(_highQ);
        _sumLowI = _sumLowQ = _sumHighI = _sumHighQ = 0.0;
        _filterPos = 0;
    }

    private void UpdateDemodulator(double x)
    {
        _lowOsc.Next(out double lc, out double ls);
        _highOsc.Next(out double hc, out double hs);

        double li = x * lc;
        double lq = -x * ls;
        double hi = x * hc;
        double hq = -x * hs;

        int pos = _filterPos;
        _sumLowI += li - _lowI[pos];
        _sumLowQ += lq - _lowQ[pos];
        _sumHighI += hi - _highI[pos];
        _sumHighQ += hq - _highQ[pos];
        _lowI[pos] = li;
        _lowQ[pos] = lq;
        _highI[pos] = hi;
        _highQ[pos] = hq;
        _filterPos = (pos + 1) & (FilterWindow - 1);

        double lowPower = _sumLowI * _sumLowI + _sumLowQ * _sumLowQ;
        double highPower = _sumHighI * _sumHighI + _sumHighQ * _sumHighQ;
        double total = lowPower + highPower;
        _soft = total > 1e-12 ? (lowPower - highPower) / total : 0.0;

        float soft = (float)_soft;
        _softRing[(int)(_softWriteIndex & (_softRing.Length - 1))] = soft;
        _softWriteIndex++;

        // Matched-filter power for a real FSK tone is orders of magnitude above
        // the noise floor. Keep noise from steering the symbol PLL before a
        // transmission starts; once locked, brief fades simply stop timing updates.
        if (total >= 0.20)
        {
            _absenceSamples = 0;
            UpdateSymbolTiming();
        }
        else if (!_locked && ++_absenceSamples >= SymbolSamples * 2)
        {
            _absenceSamples = SymbolSamples * 2;
            _timingInitialized = false;
            _lastSign = 0;
            _lastEdgeSample = long.MinValue / 2;
            _bitPeriod = SymbolSamples;
            _phase = 0.0;
            _nextDecision = 0.0;
            _bitWindow = 0;
            _windowCount = 0;
        }
    }

    private void UpdateSymbolTiming()
    {
        int sign;
        if (_soft >= 0.08)
        {
            sign = 1;
        }
        else if (_soft <= -0.08)
        {
            sign = -1;
        }
        else
        {
            return;
        }

        if (_lastSign == 0)
        {
            _lastSign = sign;
            return;
        }

        if (sign == _lastSign)
        {
            return;
        }

        long edge = (long)(_softWriteIndex - 1);
        _lastSign = sign;
        if (edge - _lastEdgeSample < 24)
        {
            return;
        }

        _lastEdgeSample = edge;
        if (!_timingInitialized)
        {
            _timingInitialized = true;
            _phase = edge;
            _nextDecision = _phase + 0.5 * _bitPeriod;
            return;
        }

        double k = Math.Round((edge - _phase) / _bitPeriod);
        double error = edge - (_phase + k * _bitPeriod);
        if (Math.Abs(error) > _bitPeriod * 0.38)
        {
            return;
        }

        double phaseStep = 0.10 * error;
        _phase += phaseStep;
        _bitPeriod = Math.Clamp(_bitPeriod + 0.0015 * error, SymbolSamples - 3.0, SymbolSamples + 3.0);
        _nextDecision += phaseStep;
    }

    private float ReadSoftIndex(long index)
    {
        long age = _softWriteIndex - 1 - index;
        if (age < 0)
        {
            return (float)_soft;
        }

        if (age >= SoftWindow)
        {
            return 0f;
        }

        return _softRing[(int)(index & (_softRing.Length - 1))];
    }

    private void EmitBit(float softDecision)
    {
        if (_locked && _inverted)
        {
            softDecision = -softDecision;
        }

        int bit = softDecision > 0f ? 1 : 0;

        // Keep the sliding 56-bit window for phasing acquisition.
        _bitWindow = ((_bitWindow << 1) | (uint)bit) & PhasingMask;
        if (_windowCount < PhasingBits)
        {
            _windowCount++;
        }

        if (!_locked)
        {
            if (_windowCount == PhasingBits)
            {
                int mismatches = BitOperations.PopCount(_bitWindow ^ PhasingTarget);
                if (mismatches <= MaxPhasingErrors)
                {
                    BeginLock(inverted: false);
                }
                else if (PhasingBits - mismatches <= MaxPhasingErrors)
                {
                    BeginLock(inverted: true);
                }
            }

            return;
        }

        if (_pairBit < 7)
        {
            _dxCode = (_dxCode << 1) | bit;
            _dxSoft[_dxSoftPos++] = softDecision;
            if (_pairBit == 6)
            {
                _dxSoftPos = 0;
            }

            _pairBit++;
            return;
        }

        _rxCode = (_rxCode << 1) | bit;
        _rxSoft[_pairBit - 7] = softDecision;
        _pairBit++;
        if (_pairBit < 14)
        {
            return;
        }

        _pairBit = 0;
        ProcessPair(_dxCode, _rxCode, _dxSoft, _rxSoft);
        _dxCode = 0;
        _rxCode = 0;
    }

    private void BeginLock(bool inverted)
    {
        _locked = true;
        _inverted = inverted;
        _pairBit = 0;
        _dxCode = 0;
        _rxCode = 0;
        _dxSoftPos = 0;
        _idleDxCount = 0;
        _pairsSinceLock = 0;
        _validWordRing = 0;
        _validWordCount = 0;
        _pendingAExists = false;
        _pendingBExists = false;
        _figures = false;
        _suppressLf = false;
        _sink.Detect(Mode.Navtex, 0.62);
    }

    private void ProcessPair(int dx, int rx, float[] dxSoft, float[] rxSoft)
    {
        _pairsSinceLock++;
        bool dxValid = IsValidWord(dx);
        bool rxValid = IsValidWord(rx);
        bool dxPhasing = dx == CodePhasing2;
        bool rxPhasing = rx == CodePhasing1;
        bool isPhasingPair = dxPhasing && rxPhasing;

        // Record constant-ratio reliability (count each valid copy).
        PushValidity(dxValid);
        PushValidity(rxValid);

        if (isPhasingPair)
        {
            // Still inside a phasing preamble or inter-message phasing.
            _idleDxCount = 0;
            _pendingAExists = false;
            _pendingBExists = false;
            ReportLockConfidence(0.68);
            return;
        }

        // Combine RX (current) with DX from two pairs earlier, even when the DX
        // copy was invalid: the RX copy must still be allowed to recover it.
        if (_pendingAExists)
        {
            CombineAndEmit(_pendingACode, _pendingASoft, rx, rxSoft, rxValid);
        }

        // Advance the two-pair diversity queue.
        _pendingAExists = _pendingBExists;
        _pendingACode = _pendingBCode;
        Array.Copy(_pendingBSoft, _pendingASoft, 7);
        _pendingBExists = true;
        _pendingBCode = dx;
        Array.Copy(dxSoft, _pendingBSoft, 7);

        if (dx == CodePhasing1)
        {
            _idleDxCount++;
            if (_idleDxCount >= 2)
            {
                FinishEmission();
                return;
            }

            ReportLockConfidence(0.9);
            return;
        }

        _idleDxCount = 0;

        // Loss of lock if neither copy is a constant-ratio word for long enough.
        if (_validWordCount >= 24)
        {
            double ratio = BitOperations.PopCount((uint)_validWordRing) / (double)_validWordCount;
            if (ratio < 0.34 && _pairsSinceLock > 18)
            {
                Unlock();
                return;
            }
        }

        double avg = _validWordCount > 0
            ? BitOperations.PopCount((uint)_validWordRing) / (double)_validWordCount
            : 0.0;
        ReportLockConfidence(Math.Clamp(0.62 + 0.34 * avg, 0.62, 0.96));
    }

    private void PushValidity(bool valid)
    {
        _validWordRing = (_validWordRing << 1) | (valid ? 1 : 0);
        if (_validWordCount < 32)
        {
            _validWordCount++;
        }
    }

    private void ReportLockConfidence(double confidence)
    {
        if (_auto || _hasMeaningfulText)
        {
            _sink.Detect(Mode.Navtex, confidence);
        }
    }

    private void CombineAndEmit(int dxCode, float[] dxSoft, int rxCode, float[] rxSoft, bool rxValid)
    {
        bool dxValid = IsTrafficWord(dxCode);

        if (dxValid && rxValid && IsTrafficWord(rxCode))
        {
            if (dxCode == rxCode)
            {
                DecodeTrafficWord(dxCode);
                return;
            }

            // Two valid but conflicting copies: mark unresolved with a space.
            DecodeTrafficWord(CodeSpace);
            return;
        }

        if (dxValid)
        {
            DecodeTrafficWord(dxCode);
            return;
        }

        if (rxValid && IsTrafficWord(rxCode))
        {
            DecodeTrafficWord(rxCode);
            return;
        }

        // Do not fabricate a traffic character via soft-decision recovery when
        // either copy is a known phasing or idle control word.
        if (dxCode == CodePhasing1 || dxCode == CodePhasing2 ||
            rxCode == CodePhasing1 || rxCode == CodePhasing2)
        {
            return;
        }

        // Both hard copies invalid: recover the most likely valid traffic word from soft bits.
        int bestCode = -1;
        double bestScore = double.NegativeInfinity;
        double secondScore = double.NegativeInfinity;
        foreach (int candidate in TrafficWords)
        {
            double score = 0.0;
            for (int i = 0; i < 7; i++)
            {
                bool bit = ((candidate >> (6 - i)) & 1) != 0;
                double s = dxSoft[i] + rxSoft[i];
                score += bit ? s : -s;
            }

            if (score > bestScore)
            {
                secondScore = bestScore;
                bestScore = score;
                bestCode = candidate;
            }
            else if (score > secondScore)
            {
                secondScore = score;
            }
        }

        if (bestCode >= 0 && bestScore - secondScore >= 1.0 && bestScore > 1.2)
        {
            DecodeTrafficWord(bestCode);
        }
    }

    private static bool IsValidWord(int code) =>
        code >= 0 && code < 128 && BitOperations.PopCount((uint)code) == 3;

    private static bool IsTrafficWord(int code) =>
        code >= 0 && code < 128 && TrafficCodeFlags[code];

    private void DecodeTrafficWord(int code)
    {
        if (code == CodeLtrs)
        {
            _figures = false;
            return;
        }

        if (code == CodeFigs)
        {
            _figures = true;
            return;
        }

        if (code == CodeSpace)
        {
            PushDecodedChar(' ');
            return;
        }

        if (code == CodeCr)
        {
            PushDecodedChar('\n');
            _suppressLf = true;
            return;
        }

        if (code == CodeLf)
        {
            if (!_suppressLf)
            {
                PushDecodedChar('\n');
            }

            _suppressLf = false;
            return;
        }

        _suppressLf = false;
        char c = _figures ? FigureByCode[code] : LetterByCode[code];
        if (c != '\0')
        {
            PushDecodedChar(c);
        }
    }

    private void PushDecodedChar(char c)
    {
        if (_lookLen == 4)
        {
            FlushOneLookahead();
        }

        _lookahead[_lookLen++] = c;
        CheckFraming();
        FlushEmit();
    }

    private void CheckFraming()
    {
        if (_lookLen == 4)
        {
            if (_lookahead[0] == 'Z' && _lookahead[1] == 'C' &&
                _lookahead[2] == 'Z' && _lookahead[3] == 'C')
            {
                if (_hasEmitted && _lastEmitted != '\n')
                {
                    EmitChar('\n');
                }

                EmitChar('Z');
                EmitChar('C');
                EmitChar('Z');
                EmitChar('C');
                _lookLen = 0;
                return;
            }

            if (_lookahead[0] == 'N' && _lookahead[1] == 'N' &&
                _lookahead[2] == 'N' && _lookahead[3] == 'N')
            {
                EmitChar('N');
                EmitChar('N');
                EmitChar('N');
                EmitChar('N');
                EmitChar('\n');
                _lookLen = 0;
                return;
            }

            FlushOneLookahead();
        }
    }

    private void FlushOneLookahead()
    {
        if (_lookLen <= 0)
        {
            return;
        }

        char c = _lookahead[0];
        for (int i = 1; i < _lookLen; i++)
        {
            _lookahead[i - 1] = _lookahead[i];
        }

        _lookLen--;
        EmitChar(c);
        // After shifting, a new window may complete ZCZC/NNNN.
        if (_lookLen == 4)
        {
            CheckFraming();
        }
    }

    private void FlushLookahead()
    {
        while (_lookLen > 0)
        {
            FlushOneLookahead();
        }
    }

    private void EmitChar(char c)
    {
        if (c == '\n')
        {
            if (!_hasEmitted || _lastEmitted == '\n')
            {
                return;
            }
        }

        _emitBuffer.Append(c);
        _lastEmitted = c;
        _hasEmitted = true;
        if (!char.IsWhiteSpace(c))
        {
            _hasMeaningfulText = true;
        }
    }

    private void FlushEmit()
    {
        if (_emitBuffer.Length == 0)
        {
            return;
        }

        string text = _emitBuffer.ToString();
        _emitBuffer.Clear();
        _sink.Text(Mode.Navtex, text);
    }

    private void FinishEmission()
    {
        FlushLookahead();
        FlushEmit();
        Unlock();
    }

    private void Unlock()
    {
        _locked = false;
        _inverted = false;
        _pairBit = 0;
        _dxCode = 0;
        _rxCode = 0;
        _dxSoftPos = 0;
        _idleDxCount = 0;
        _pairsSinceLock = 0;
        _validWordRing = 0;
        _validWordCount = 0;
        _pendingAExists = false;
        _pendingBExists = false;
        _figures = false;
        _suppressLf = false;
        _bitWindow = 0;
        _windowCount = 0;
    }
}
