using System.Runtime.InteropServices;

namespace SuperDecoder;

/// <summary>
/// Headless CLI self-test (--self-test). Runs with no UI, file, or settings side effects.
/// Verifies real native DSP resampling + spectral peak detection, required NativeTiming exports,
/// and real native FT library loading + silent-slot decode.
/// </summary>
internal static class LaunchSelfTest
{
    private const string NativeLibraryName = "SuperDecoder.Dsp";
    private const string FtxLibraryName = "SuperDecoder.Ftx";
    private const string FtxDecodeExportName = "sd_ftx_decode";
    private const int FtxSlotSamples = 180_000; // 15 s at 12 kHz (one FT8 slot)
    private const int FtxOutputCapacity = 4_096;
    private const int InputSampleRate = 48_000;
    private const double ToneHz = 1_000.0;
    private const int InputSamples = 24_000; // 0.5 s at 48 kHz -> ~6,000 samples at 12 kHz
    private const int ChunkSize = 1_024;
    private const float ToneAmplitude = 0.5f;

    private static readonly string[] RequiredTimingExports =
    [
        "sd_sstv_reset",
        "sd_sstv_align_update",
        "sd_fax_reset",
        "sd_fax_align_update",
        "sd_sstv_extract_channel",
        "sd_fax_resample_line"
    ];

    public static int Run()
    {
        try
        {
            if (!VerifyNativeTimingExports(out string? exportError))
            {
                WriteFailure(exportError ?? "Native export verification failed.");
                return 1;
            }

            if (!VerifyDspPipeline(out string? dspError))
            {
                WriteFailure(dspError ?? "DSP pipeline verification failed.");
                return 2;
            }

            if (!VerifyFtxLibrary(out string? ftxError))
            {
                WriteFailure(ftxError ?? "FT native library verification failed.");
                return 3;
            }

            return 0;
        }
        catch (Exception ex)
        {
            WriteFailure(ex.Message);
            return 4;
        }
    }

    private static bool VerifyNativeTimingExports(out string? error)
    {
        error = null;
        if (!NativeLibrary.TryLoad(NativeLibraryName, typeof(LaunchSelfTest).Assembly, null, out nint handle))
        {
            error = $"Unable to load native library '{NativeLibraryName}'.";
            return false;
        }

        try
        {
            foreach (string exportName in RequiredTimingExports)
            {
                if (!NativeLibrary.TryGetExport(handle, exportName, out nint address) || address == 0)
                {
                    error = $"Missing required native export '{exportName}' in '{NativeLibraryName}'.";
                    return false;
                }
            }

            return true;
        }
        finally
        {
            NativeLibrary.Free(handle);
        }
    }

    private static bool VerifyDspPipeline(out string? error)
    {
        error = null;

        var results = new Results(Mode.Auto);
        var bank = new Bank(Mode.Auto, Quality.Balanced, results, captureAudio: false, tuning: new Tuning());
        var probe = new DownsampleProbeDecoder(bank);
        var converter = new AudioConverter(InputSampleRate, probe);

        float[] buffer = new float[ChunkSize];
        double phaseStep = 2.0 * Math.PI * ToneHz / InputSampleRate;
        int generated = 0;

        while (generated < InputSamples)
        {
            int count = Math.Min(ChunkSize, InputSamples - generated);
            for (int i = 0; i < count; i++)
            {
                buffer[i] = (float)(ToneAmplitude * Math.Sin(phaseStep * (generated + i)));
            }

            converter.Push(buffer.AsSpan(0, count));
            generated += count;
        }

        converter.Flush();

        int expectedOutput = InputSamples * AudioConverter.TargetSampleRate / InputSampleRate;
        if (probe.NonFiniteCount > 0)
        {
            error = "Resampler produced non-finite samples.";
            return false;
        }

        if (Math.Abs(probe.SampleCount - expectedOutput) > 256)
        {
            error = $"Unexpected downsampled length: {probe.SampleCount} (expected ~{expectedOutput}).";
            return false;
        }

        double rms = probe.SampleCount > 0 ? Math.Sqrt(probe.SumSquares / probe.SampleCount) : 0.0;
        if (probe.PeakAbs < 0.2f || rms < 0.15 || !double.IsFinite(bank.Level) || bank.Level < 0.1)
        {
            error = $"Downsampled signal energy too low (peak={probe.PeakAbs:F3}, rms={rms:F3}, level={bank.Level:F3}).";
            return false;
        }

        Diagnostics diagnostics = bank.Metrics.Read();
        float[] spectrum = diagnostics.Spectrum;
        if (spectrum is null || spectrum.Length == 0)
        {
            error = "Telemetry spectrum was not populated.";
            return false;
        }

        int peakBin = 0;
        float peakDb = float.NegativeInfinity;
        for (int k = 1; k < spectrum.Length; k++)
        {
            if (spectrum[k] > peakDb)
            {
                peakDb = spectrum[k];
                peakBin = k;
            }
        }

        double binWidthHz = AudioConverter.TargetSampleRate / (double)(spectrum.Length * 2);
        double peakHz = peakBin * binWidthHz;
        if (!float.IsFinite(peakDb) || peakDb < -30f || Math.Abs(peakHz - ToneHz) > 60.0)
        {
            error = $"Spectral peak mismatch: {peakHz:F1} Hz at {peakDb:F1} dB (expected near {ToneHz:F0} Hz).";
            return false;
        }

        Snapshot snapshot = results.Read(
            frequency: 0,
            detector: string.Empty,
            source: "SelfTest",
            drops: 0,
            level: bank.Level,
            progress: 1.0,
            error: null,
            importing: false,
            running: false,
            wave: bank.Wave());

        if (snapshot.Wave.Length == 0)
        {
            error = "Snapshot wave buffer was empty.";
            return false;
        }

        return true;
    }

    private static unsafe bool VerifyFtxLibrary(out string? error)
    {
        error = null;
        if (!NativeLibrary.TryLoad(FtxLibraryName, typeof(LaunchSelfTest).Assembly, null, out nint handle))
        {
            error = $"Unable to load native library '{FtxLibraryName}'.";
            return false;
        }

        try
        {
            if (!NativeLibrary.TryGetExport(handle, FtxDecodeExportName, out nint address) || address == 0)
            {
                error = $"Missing required native export '{FtxDecodeExportName}' in '{FtxLibraryName}'.";
                return false;
            }

            var decode = (delegate* unmanaged[Cdecl]<float*, int, int, int, byte*, int, int>)address;
            float[] silentSlot = new float[FtxSlotSamples];
            byte[] output = new byte[FtxOutputCapacity];

            int decodedBytes;
            fixed (float* samplesPtr = silentSlot)
            fixed (byte* outputPtr = output)
            {
                decodedBytes = decode(samplesPtr, silentSlot.Length, 0, 1, outputPtr, output.Length);
            }

            if (decodedBytes < 0)
            {
                error = $"Native FT decoder returned error code {decodedBytes} for a 15 s silent slot.";
                return false;
            }

            if (decodedBytes != 0)
            {
                error = $"Native FT decoder returned {decodedBytes} bytes for a 15 s silent slot (expected 0 messages).";
                return false;
            }

            return true;
        }
        finally
        {
            NativeLibrary.Free(handle);
        }
    }

    private static void WriteFailure(string message)
    {
        try
        {
            Console.Error.WriteLine("Self-test failed: " + message);
        }
        catch
        {
            // Ignore when stderr is unavailable in WinExe mode.
        }
    }

    private sealed class DownsampleProbeDecoder(IDecoder inner) : IDecoder
    {
        public int SampleCount { get; private set; }
        public int NonFiniteCount { get; private set; }
        public float PeakAbs { get; private set; }
        public double SumSquares { get; private set; }

        public void Push(ReadOnlySpan<float> samples)
        {
            for (int i = 0; i < samples.Length; i++)
            {
                float s = samples[i];
                if (!float.IsFinite(s))
                {
                    NonFiniteCount++;
                    continue;
                }

                float abs = MathF.Abs(s);
                if (abs > PeakAbs)
                {
                    PeakAbs = abs;
                }

                SumSquares += (double)s * s;
            }

            SampleCount += samples.Length;
            inner.Push(samples);
        }

        public void Flush() => inner.Flush();
    }
}
