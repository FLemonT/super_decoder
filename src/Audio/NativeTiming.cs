using System.Runtime.InteropServices;

namespace SuperDecoder;

/// <summary>
/// P/Invoke wrappers for the native timing-recovery kernels in SuperDecoder.Dsp.dll.
/// Each caller owns a preallocated state buffer (zero heap work during streaming).
/// </summary>
internal static unsafe class NativeTiming
{
    internal const int StateDoubles = 160;

    [DllImport("SuperDecoder.Dsp", CallingConvention = CallingConvention.Cdecl)]
    private static extern void sd_sstv_reset(
        double* raw,
        double nominalPeriod,
        double initialPeriod,
        int mode,
        double clockPpm,
        double loopGain,
        int holdoverLines);

    [DllImport("SuperDecoder.Dsp", CallingConvention = CallingConvention.Cdecl)]
    private static extern int sd_sstv_align_update(
        double* raw,
        double lineIndex,
        double lineStart,
        double periodIn,
        int foundSync,
        double measuredEdge,
        double quality,
        double nominalPeriod,
        double syncOffsetNominal,
        int mode,
        double clockPpm,
        double loopGain,
        int holdoverLines,
        double* outLineStart,
        double* outPeriod,
        double* outErrorSamples,
        double* outDriftPpm,
        int* outMissed,
        int* outLocked,
        int* outStepDetected);

    [DllImport("SuperDecoder.Dsp", CallingConvention = CallingConvention.Cdecl)]
    private static extern void sd_fax_reset(
        double* raw,
        double nominalPeriod,
        double initialPeriod,
        int mode,
        double clockPpm,
        double loopGain,
        int holdoverLines);

    [DllImport("SuperDecoder.Dsp", CallingConvention = CallingConvention.Cdecl)]
    private static extern int sd_fax_align_update(
        double* raw,
        double lineIndex,
        int hasMeasurement,
        double phaseErrorSamples,
        double measurementQuality,
        double nominalPeriod,
        double samplesPerLine,
        int mode,
        double clockPpm,
        double loopGain,
        int holdoverLines,
        int qualityLevel,
        int lineWidth,
        double* outSamplesPerLine,
        double* outPhaseNudgeSamples,
        double* outErrorSamples,
        double* outDriftPpm,
        int* outMissed,
        int* outLocked,
        int* outStepDetected);

    [DllImport("SuperDecoder.Dsp", CallingConvention = CallingConvention.Cdecl)]
    private static extern int sd_sstv_extract_channel(
        float* videoRing,
        byte* validRing,
        int ringMask,
        int baseSlot,
        double windowSamples,
        double startRel,
        double durationSamples,
        int width,
        int quality,
        int clampToReady,
        float missingFill,
        int antiTear,
        float* prevClean,
        int hasPrevClean,
        float* outDest,
        byte* outDropMask,
        int* outDropoutPixels);

    [DllImport("SuperDecoder.Dsp", CallingConvention = CallingConvention.Cdecl)]
    private static extern int sd_fax_resample_line(
        float* lumRing,
        byte* dropRing,
        int ringMask,
        int baseSlot,
        double windowSamples,
        double lineStartRel,
        double lineLen,
        int width,
        int quality,
        int antiTear,
        int hasPrevClean,
        float* prevClean,
        float* outLine,
        int* outDropoutPixels);

    public static bool SstvExtractChannel(
        float[] videoRing,
        byte[]? validRing,
        int ringMask,
        int baseSlot,
        double windowSamples,
        double startRel,
        double durationSamples,
        int width,
        int quality,
        bool clampToReady,
        float missingFill,
        bool antiTear,
        float[]? prevClean,
        bool hasPrevClean,
        float[] dest,
        byte[]? dropMask,
        out int dropoutPixels)
    {
        dropoutPixels = 0;
        if (videoRing is null || dest is null || width <= 0 || dest.Length < width)
        {
            return false;
        }

        int drops = 0;
        fixed (float* pVideo = videoRing)
        fixed (byte* pValid = validRing)
        fixed (float* pPrev = prevClean)
        fixed (float* pDest = dest)
        fixed (byte* pDrop = dropMask)
        {
            int result = sd_sstv_extract_channel(
                pVideo,
                pValid,
                ringMask,
                baseSlot,
                windowSamples,
                startRel,
                durationSamples,
                width,
                quality,
                clampToReady ? 1 : 0,
                missingFill,
                antiTear ? 1 : 0,
                pPrev,
                hasPrevClean ? 1 : 0,
                pDest,
                pDrop,
                &drops);
            if (result != 0)
            {
                return false;
            }
        }

        dropoutPixels = drops;
        return true;
    }

    public static bool FaxResampleLine(
        float[] lumRing,
        byte[] dropRing,
        int ringMask,
        int baseSlot,
        double windowSamples,
        double lineStartRel,
        double lineLen,
        int width,
        int quality,
        bool antiTear,
        bool hasPrevClean,
        float[] prevClean,
        float[] outLine,
        out int dropoutPixels)
    {
        dropoutPixels = 0;
        if (lumRing is null || dropRing is null || outLine is null || width <= 0 || outLine.Length < width)
        {
            return false;
        }

        int drops = 0;
        fixed (float* pLum = lumRing)
        fixed (byte* pDropRing = dropRing)
        fixed (float* pPrev = prevClean)
        fixed (float* pOut = outLine)
        {
            int result = sd_fax_resample_line(
                pLum,
                pDropRing,
                ringMask,
                baseSlot,
                windowSamples,
                lineStartRel,
                lineLen,
                width,
                quality,
                antiTear ? 1 : 0,
                hasPrevClean ? 1 : 0,
                pPrev,
                pOut,
                &drops);
            if (result != 0)
            {
                return false;
            }
        }

        dropoutPixels = drops;
        return true;
    }

    public static void SstvReset(
        double[] state,
        double nominalPeriod,
        double initialPeriod,
        int mode,
        double clockPpm,
        double loopGain,
        int holdoverLines)
    {
        fixed (double* p = state)
        {
            sd_sstv_reset(p, nominalPeriod, initialPeriod, mode, clockPpm, loopGain, holdoverLines);
        }
    }

    public static bool SstvAlignUpdate(
        double[] state,
        double lineIndex,
        ref double lineStart,
        ref double period,
        bool foundSync,
        double measuredEdge,
        double quality,
        double nominalPeriod,
        double syncOffsetNominal,
        int mode,
        double clockPpm,
        double loopGain,
        int holdoverLines,
        out double errorSamples,
        out double driftPpm,
        out int missed,
        out int locked,
        out bool stepDetected)
    {
        double outLineStart = 0;
        double outPeriod = 0;
        double outError = 0;
        double outDrift = 0;
        int outMissed = 0;
        int outLocked = 0;
        int outStep = 0;
        fixed (double* p = state)
        {
            int result = sd_sstv_align_update(
                p,
                lineIndex,
                lineStart,
                period,
                foundSync ? 1 : 0,
                measuredEdge,
                quality,
                nominalPeriod,
                syncOffsetNominal,
                mode,
                clockPpm,
                loopGain,
                holdoverLines,
                &outLineStart,
                &outPeriod,
                &outError,
                &outDrift,
                &outMissed,
                &outLocked,
                &outStep);
            if (result != 0)
            {
                errorSamples = 0;
                driftPpm = 0;
                missed = 0;
                locked = 0;
                stepDetected = false;
                return false;
            }
        }

        lineStart = outLineStart;
        period = outPeriod;
        errorSamples = outError;
        driftPpm = outDrift;
        missed = outMissed;
        locked = outLocked;
        stepDetected = outStep != 0;
        return true;
    }

    public static void FaxReset(
        double[] state,
        double nominalPeriod,
        double initialPeriod,
        int mode,
        double clockPpm,
        double loopGain,
        int holdoverLines)
    {
        fixed (double* p = state)
        {
            sd_fax_reset(p, nominalPeriod, initialPeriod, mode, clockPpm, loopGain, holdoverLines);
        }
    }

    public static bool FaxAlignUpdate(
        double[] state,
        double lineIndex,
        bool hasMeasurement,
        double phaseErrorSamples,
        double measurementQuality,
        double nominalPeriod,
        ref double samplesPerLine,
        int mode,
        double clockPpm,
        double loopGain,
        int holdoverLines,
        int qualityLevel,
        int lineWidth,
        out double phaseNudgeSamples,
        out double errorSamples,
        out double driftPpm,
        out int missed,
        out int locked,
        out bool stepDetected)
    {
        double outSamplesPerLine = 0;
        double outNudge = 0;
        double outError = 0;
        double outDrift = 0;
        int outMissed = 0;
        int outLocked = 0;
        int outStep = 0;
        fixed (double* p = state)
        {
            int result = sd_fax_align_update(
                p,
                lineIndex,
                hasMeasurement ? 1 : 0,
                phaseErrorSamples,
                measurementQuality,
                nominalPeriod,
                samplesPerLine,
                mode,
                clockPpm,
                loopGain,
                holdoverLines,
                qualityLevel,
                lineWidth,
                &outSamplesPerLine,
                &outNudge,
                &outError,
                &outDrift,
                &outMissed,
                &outLocked,
                &outStep);
            if (result != 0)
            {
                phaseNudgeSamples = 0;
                errorSamples = 0;
                driftPpm = 0;
                missed = 0;
                locked = 0;
                stepDetected = false;
                return false;
            }
        }

        samplesPerLine = outSamplesPerLine;
        phaseNudgeSamples = outNudge;
        errorSamples = outError;
        driftPpm = outDrift;
        missed = outMissed;
        locked = outLocked;
        stepDetected = outStep != 0;
        return true;
    }
}
