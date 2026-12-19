using System.Buffers.Binary;

namespace SuperDecoder;

internal static class AnalogTvFile
{
    internal const int MinSampleRate = 1_000_000;
    internal const int MaxSampleRate = 12_000_000;
    private const int BlockFrames = 16_384;

    internal static bool IsSupportedInputKind(InputKind kind) =>
        kind is InputKind.IQ8Fm or InputKind.IQ16Fm or InputKind.IQFloatFm or InputKind.Pcm16 or InputKind.Float32;

    internal static bool IsSupportedRate(int sampleRate) =>
        sampleRate is >= MinSampleRate and <= MaxSampleRate;

    internal static void ValidateInput(InputKind kind, int sampleRate)
    {
        if (kind == InputKind.Wav)
        {
            throw new InvalidDataException(
                "Analog TV import does not support WAV files; use raw I/Q (IQ8/IQ16/IQFloat) or composite video (PCM16/Float32) at 1–12 MS/s. / 模拟电视导入不支持 WAV 文件；请使用 1–12 MS/s 的原始 I/Q（IQ8/IQ16/IQFloat）或复合视频（PCM16/Float32）文件。");
        }

        if (!IsSupportedInputKind(kind))
        {
            throw new InvalidDataException(
                $"Unsupported Analog TV input format '{kind}'; expected raw I/Q (IQ8Fm, IQ16Fm, IQFloatFm) or composite video (Pcm16, Float32). / 不支持的模拟电视输入格式“{kind}”；仅支持原始 I/Q（IQ8Fm、IQ16Fm、IQFloatFm）或复合视频（Pcm16、Float32）。");
        }

        if (!IsSupportedRate(sampleRate))
        {
            throw new InvalidDataException(
                $"Analog TV sample rate {sampleRate} Hz is out of range; expected 1,000,000–12,000,000 Hz (1–12 MS/s). / 模拟电视采样率 {sampleRate} Hz 超出范围；要求为 1,000,000–12,000,000 Hz（1–12 MS/s）。");
        }
    }

    public static void Decode(
        string path,
        InputKind kind,
        int sampleRate,
        AnalogTvDecoder decoder,
        Action<double> progress,
        CancellationToken token)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(decoder);
        ArgumentNullException.ThrowIfNull(progress);
        token.ThrowIfCancellationRequested();
        ValidateInput(kind, sampleRate);

        bool isIq = kind is InputKind.IQ8Fm or InputKind.IQ16Fm or InputKind.IQFloatFm;
        int align = kind switch
        {
            InputKind.IQ8Fm => 2,
            InputKind.IQ16Fm => 4,
            InputKind.IQFloatFm => 8,
            InputKind.Pcm16 => 2,
            InputKind.Float32 => 4,
            _ => throw new InvalidDataException(
                $"Unsupported Analog TV input format '{kind}'. / 不支持的模拟电视输入格式“{kind}”。")
        };

        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.SequentialScan);
        long totalBytes = stream.Length;
        if (totalBytes == 0)
        {
            throw new InvalidDataException("Analog TV file is empty. / 模拟电视文件为空。");
        }

        if (totalBytes % align != 0)
        {
            throw new InvalidDataException(
                $"Analog TV file is truncated or misaligned ({totalBytes} bytes is not a multiple of {align}-byte frames). / 模拟电视文件被截断或帧未对齐（{totalBytes} 字节不是 {align} 字节帧长的整数倍）。");
        }

        byte[] raw = new byte[BlockFrames * align];
        float[] buffer = new float[isIq ? BlockFrames * 2 : BlockFrames];
        long left = totalBytes;

        while (left > 0)
        {
            token.ThrowIfCancellationRequested();
            int count = (int)Math.Min(left, raw.Length);
            try
            {
                stream.ReadExactly(raw.AsSpan(0, count));
            }
            catch (EndOfStreamException ex)
            {
                throw new InvalidDataException(
                    "Analog TV file ended unexpectedly (truncated). / 模拟电视文件意外结束（已截断）。", ex);
            }

            int sampleCount = ConvertBlock(raw.AsSpan(0, count), kind, buffer);
            if (isIq)
                decoder.PushIq(buffer.AsSpan(0, sampleCount));
            else
                decoder.PushVideo(buffer.AsSpan(0, sampleCount));

            left -= count;
            progress(Math.Clamp(1.0 - left / (double)totalBytes, 0.0, 1.0));
        }

        token.ThrowIfCancellationRequested();
        decoder.Flush();
    }

    private static int ConvertBlock(ReadOnlySpan<byte> raw, InputKind kind, float[] dst)
    {
        switch (kind)
        {
            case InputKind.IQ8Fm:
            {
                int n = raw.Length;
                for (int j = 0; j < n; j++)
                    dst[j] = (raw[j] - 128) * (1f / 128f);
                return n;
            }
            case InputKind.IQ16Fm:
            case InputKind.Pcm16:
            {
                int n = raw.Length / 2;
                for (int j = 0; j < n; j++)
                    dst[j] = BinaryPrimitives.ReadInt16LittleEndian(raw.Slice(j * 2, 2)) * (1f / 32768f);
                return n;
            }
            case InputKind.IQFloatFm:
            case InputKind.Float32:
            {
                int n = raw.Length / 4;
                for (int j = 0; j < n; j++)
                {
                    float v = BinaryPrimitives.ReadSingleLittleEndian(raw.Slice(j * 4, 4));
                    dst[j] = float.IsFinite(v) ? Math.Clamp(v, -16f, 16f) : 0f;
                }
                return n;
            }
            default:
                throw new InvalidDataException(
                    $"Unsupported Analog TV input format '{kind}'. / 不支持的模拟电视输入格式“{kind}”。");
        }
    }
}
