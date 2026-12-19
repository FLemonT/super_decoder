using System.Buffers.Binary;
using System.Globalization;

namespace SuperDecoder;

internal static class BridgeProtocol
{
    internal const int HeaderSize = 48;
    internal const int MaxFrames = 4096;
    internal const int MinRate = 8_000;
    internal const int MaxRate = 384_000;
    internal const int TvMinRate = 1_000_000;
    internal const int TvMaxRate = 12_000_000;
    internal const string TvDetector = "ATV";

    private const ushort Version = 2;
    private const int DetectorSize = 8;
    private const byte MinAscii = 0x20;
    private const byte MaxAscii = 0x7E;

    internal readonly record struct FrameInfo(
        int Rate,
        int Frames,
        long Frequency,
        string Detector,
        long Sequence,
        long Drops);

    private static ReadOnlySpan<byte> Magic => "SDB2"u8;

    internal static string PipeName(int pid)
    {
        if (pid <= 0)
            throw new ArgumentOutOfRangeException(nameof(pid), pid, "Process ID must be positive.");

        return "SuperDecoder.v2." + pid.ToString(CultureInfo.InvariantCulture);
    }

    internal static string TvPipeName(int pid)
    {
        if (pid <= 0)
            throw new ArgumentOutOfRangeException(nameof(pid), pid, "Process ID must be positive.");

        return "SuperDecoder.v2." + pid.ToString(CultureInfo.InvariantCulture) + ".tv";
    }

    internal static bool IsTvDetector(string? detector) =>
        string.Equals(detector, TvDetector, StringComparison.Ordinal);

    internal static bool IsRateValid(int rate, string? detector) =>
        IsTvDetector(detector)
            ? rate is >= TvMinRate and <= TvMaxRate
            : rate is >= MinRate and <= MaxRate;

    // Header layout: magic[4], version u16, header size u16, rate i32,
    // frames i32, frequency i64, sequence i64, drops i64, detector[8].
    internal static void Write(Span<byte> header, FrameInfo info)
    {
        if (header.Length < HeaderSize)
            throw new ArgumentException($"Header buffer must contain at least {HeaderSize} bytes.", nameof(header));

        Validate(info);

        Span<byte> destination = header[..HeaderSize];
        Magic.CopyTo(destination[..4]);
        BinaryPrimitives.WriteUInt16LittleEndian(destination.Slice(4, 2), Version);
        BinaryPrimitives.WriteUInt16LittleEndian(destination.Slice(6, 2), (ushort)HeaderSize);
        BinaryPrimitives.WriteInt32LittleEndian(destination.Slice(8, 4), info.Rate);
        BinaryPrimitives.WriteInt32LittleEndian(destination.Slice(12, 4), info.Frames);
        BinaryPrimitives.WriteInt64LittleEndian(destination.Slice(16, 8), info.Frequency);
        BinaryPrimitives.WriteInt64LittleEndian(destination.Slice(24, 8), info.Sequence);
        BinaryPrimitives.WriteInt64LittleEndian(destination.Slice(32, 8), info.Drops);

        Span<byte> detector = destination.Slice(40, DetectorSize);
        detector.Clear();
        for (int i = 0; i < info.Detector.Length; i++)
            detector[i] = (byte)info.Detector[i];
    }

    internal static FrameInfo Read(ReadOnlySpan<byte> header)
    {
        if (header.Length < HeaderSize)
            throw new ArgumentException($"Header buffer must contain at least {HeaderSize} bytes.", nameof(header));

        ReadOnlySpan<byte> source = header[..HeaderSize];

        if (!source[..4].SequenceEqual(Magic))
            throw new InvalidDataException("Invalid frame magic.");

        ushort version = BinaryPrimitives.ReadUInt16LittleEndian(source.Slice(4, 2));
        if (version != Version)
            throw new InvalidDataException($"Unsupported protocol version {version}.");

        ushort declaredHeaderSize = BinaryPrimitives.ReadUInt16LittleEndian(source.Slice(6, 2));
        if (declaredHeaderSize != HeaderSize)
            throw new InvalidDataException($"Unexpected header size {declaredHeaderSize}.");

        int rate = BinaryPrimitives.ReadInt32LittleEndian(source.Slice(8, 4));
        int frames = BinaryPrimitives.ReadInt32LittleEndian(source.Slice(12, 4));
        long frequency = BinaryPrimitives.ReadInt64LittleEndian(source.Slice(16, 8));
        long sequence = BinaryPrimitives.ReadInt64LittleEndian(source.Slice(24, 8));
        long drops = BinaryPrimitives.ReadInt64LittleEndian(source.Slice(32, 8));
        string detector = ReadDetector(source.Slice(40, DetectorSize));

        if (!IsRateValid(rate, detector))
            throw new InvalidDataException($"Frame rate {rate} Hz is out of range.");
        if (frames is < 1 or > MaxFrames)
            throw new InvalidDataException($"Frame count {frames} is out of range.");
        if (frequency < 0)
            throw new InvalidDataException("Frequency cannot be negative.");
        if (sequence is < 0 or > int.MaxValue)
            throw new InvalidDataException("Sequence is out of range.");
        if (drops is < 0 or > int.MaxValue)
            throw new InvalidDataException("Drop count is out of range.");

        return new FrameInfo(rate, frames, frequency, detector, sequence, drops);
    }

    private static void Validate(in FrameInfo info)
    {
        if (!IsRateValid(info.Rate, info.Detector))
        {
            string range = IsTvDetector(info.Detector)
                ? $"Rate must be between {TvMinRate} and {TvMaxRate} Hz for {TvDetector}."
                : $"Rate must be between {MinRate} and {MaxRate} Hz.";
            throw new ArgumentOutOfRangeException(nameof(info), info.Rate, range);
        }
        if (info.Frames is < 1 or > MaxFrames)
            throw new ArgumentOutOfRangeException(nameof(info), info.Frames, $"Frame count must be between 1 and {MaxFrames}.");
        if (info.Frequency < 0)
            throw new ArgumentOutOfRangeException(nameof(info), info.Frequency, "Frequency cannot be negative.");
        if (info.Sequence is < 0 or > int.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(info), info.Sequence, "Sequence is out of range.");
        if (info.Drops is < 0 or > int.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(info), info.Drops, "Drop count is out of range.");

        if (info.Detector is null)
            throw new ArgumentNullException(nameof(info), "Detector cannot be null.");
        if (info.Detector.Length is < 1 or > DetectorSize)
            throw new ArgumentException($"Detector must contain 1 to {DetectorSize} ASCII characters.", nameof(info));
        foreach (char c in info.Detector)
        {
            if (c < MinAscii || c > MaxAscii)
                throw new ArgumentException("Detector must contain printable ASCII characters.", nameof(info));
        }
    }

    private static string ReadDetector(ReadOnlySpan<byte> bytes)
    {
        int length = 0;
        while (length < bytes.Length && bytes[length] != 0)
            length++;

        if (length == 0)
            throw new InvalidDataException("Detector cannot be empty.");

        Span<char> chars = stackalloc char[DetectorSize];
        for (int i = 0; i < length; i++)
        {
            byte value = bytes[i];
            if (value < MinAscii || value > MaxAscii)
                throw new InvalidDataException("Detector contains invalid ASCII characters.");
            chars[i] = (char)value;
        }

        for (int i = length; i < bytes.Length; i++)
        {
            if (bytes[i] != 0)
                throw new InvalidDataException("Detector padding must be zero.");
        }

        return new string(chars[..length]);
    }
}
