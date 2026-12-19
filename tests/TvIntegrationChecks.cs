using System.Buffers.Binary;
using System.Globalization;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using SuperDecoder;

internal static class TvIntegrationChecks
{
    private const int TvRate = 2_000_000;
    private const long CenterFrequencyHz = 434_000_000L;

    public static void Run(Action<bool, string> check)
    {
        ArgumentNullException.ThrowIfNull(check);

        string tempDir = Directory.CreateTempSubdirectory("superdecoder-tv-").FullName;
        try
        {
            CheckTuningDefaults(check);
            CheckProtocol(check);
            CheckLiveTvPipe(tempDir, check);
            CheckTvFileImports(tempDir, check);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static void CheckTuningDefaults(Action<bool, string> check)
    {
        var tuning = new Tuning();
        check(
            tuning.ImmediateImage && !tuning.TvFm && !tuning.TvInvert,
            $"TV 默认调谐参数 / TV default tuning flags (ImmediateImage={tuning.ImmediateImage}, TvFm={tuning.TvFm}, TvInvert={tuning.TvInvert})");
    }

    private static void CheckProtocol(Action<bool, string> check)
    {
        int pid = Environment.ProcessId;
        string audioPipe = BridgeProtocol.PipeName(pid);
        string tvPipe = BridgeProtocol.TvPipeName(pid);
        check(
            !string.IsNullOrWhiteSpace(tvPipe) &&
            !string.Equals(tvPipe, audioPipe, StringComparison.OrdinalIgnoreCase) &&
            tvPipe.Contains(pid.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal),
            $"TV 独立命名管道名 / TV named pipe name ({tvPipe})");

        bool invalidPidRejected = false;
        try { BridgeProtocol.TvPipeName(0); }
        catch (ArgumentOutOfRangeException) { invalidPidRejected = true; }
        check(invalidPidRejected, "TV 管道名拒绝无效 PID / TvPipeName rejects non-positive PID");

        var header = new byte[BridgeProtocol.HeaderSize];
        foreach (int rate in new[] { 1_000_000, TvRate, 12_000_000 })
        {
            var info = new BridgeProtocol.FrameInfo(rate, BridgeProtocol.MaxFrames, CenterFrequencyHz, "ATV", 7, 1);
            BridgeProtocol.Write(header, info);
            BridgeProtocol.FrameInfo parsed = BridgeProtocol.Read(header);
            bool ok = parsed == info &&
                header.AsSpan(0, 4).SequenceEqual("SDB2"u8) &&
                BinaryPrimitives.ReadInt64LittleEndian(header.AsSpan(16, 8)) == CenterFrequencyHz;
            check(ok, $"ATV 协议头往返 {rate} Hz / ATV wire header round-trip {rate} Hz");
        }

        // ATV must still respect 12 MS/s upper bound and 4096 max frames.
        bool atvTooFastRejected = false;
        try
        {
            BridgeProtocol.Write(header, new BridgeProtocol.FrameInfo(12_000_001, 256, CenterFrequencyHz, "ATV", 0, 0));
        }
        catch (ArgumentOutOfRangeException) { atvTooFastRejected = true; }
        catch (ArgumentException) { atvTooFastRejected = true; }
        check(atvTooFastRejected, "ATV 拒绝超过 12 MS/s 采样率 / ATV rejects rates above 12 MS/s");

        bool atvTooManyFramesRejected = false;
        try
        {
            BridgeProtocol.Write(header, new BridgeProtocol.FrameInfo(TvRate, BridgeProtocol.MaxFrames + 1, CenterFrequencyHz, "ATV", 0, 0));
        }
        catch (ArgumentOutOfRangeException) { atvTooManyFramesRejected = true; }
        catch (ArgumentException) { atvTooManyFramesRejected = true; }
        check(atvTooManyFramesRejected, "ATV 拒绝超过 4096 帧 / ATV rejects frame counts above 4096");

        // Non-ATV detectors must reject wideband TV sample rates on both Write and Read.
        var atvBaseHeader = new byte[BridgeProtocol.HeaderSize];
        BridgeProtocol.Write(atvBaseHeader, new BridgeProtocol.FrameInfo(TvRate, 1024, CenterFrequencyHz, "ATV", 1, 0));

        foreach (string detector in new[] { "USB", "NFM", "RAW" })
        {
            bool writeRejected = false;
            try
            {
                BridgeProtocol.Write(header, new BridgeProtocol.FrameInfo(TvRate, 1024, CenterFrequencyHz, detector, 1, 0));
            }
            catch (ArgumentOutOfRangeException) { writeRejected = true; }
            catch (ArgumentException) { writeRejected = true; }

            var patched = (byte[])atvBaseHeader.Clone();
            Span<byte> detSpan = patched.AsSpan(40, 8);
            detSpan.Clear();
            for (int i = 0; i < detector.Length; i++)
                detSpan[i] = (byte)detector[i];

            bool readRejected = false;
            try { BridgeProtocol.Read(patched); }
            catch (InvalidDataException) { readRejected = true; }

            check(
                writeRejected && readRejected,
                $"非 ATV 检波器 {detector} 拒绝 2 MS/s 高采样率 / Non-ATV detector {detector} rejects 2 MS/s high rate");
        }
    }

    private static void CheckLiveTvPipe(string tempDir, Action<bool, string> check)
    {
        const int framesPerChunk = BridgeProtocol.MaxFrames;
        string pipeName = BridgeProtocol.TvPipeName(Environment.ProcessId);

        using var server = new NamedPipeServerStream(
            pipeName,
            PipeDirection.Out,
            1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using var serverCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        bool serverConnected = false;

        Task serverTask = Task.Run(async () =>
        {
            CancellationToken ct = serverCts.Token;
            try
            {
                await server.WaitForConnectionAsync(ct).ConfigureAwait(false);
                Volatile.Write(ref serverConnected, true);

                var txBuffer = new byte[BridgeProtocol.HeaderSize + framesPerChunk * 2 * sizeof(float)];
                var iq = new float[framesPerChunk * 2];
                var rng = new Random(625);
                double phase = 0.0;
                const double toneInc = 2.0 * Math.PI * 15_625.0 / TvRate;
                long sequence = 0;

                while (!ct.IsCancellationRequested && server.IsConnected)
                {
                    for (int i = 0; i < framesPerChunk; i++)
                    {
                        double env = 0.55 + 0.35 * Math.Sin(phase);
                        double noiseI = (rng.NextDouble() * 2.0 - 1.0) * 0.06;
                        double noiseQ = (rng.NextDouble() * 2.0 - 1.0) * 0.06;
                        iq[2 * i] = (float)(env * Math.Cos(phase * 3.0) + noiseI);
                        iq[2 * i + 1] = (float)(env * Math.Sin(phase * 3.0) + noiseQ);
                        phase += toneInc;
                        if (phase > 2.0 * Math.PI) phase -= 2.0 * Math.PI;
                    }

                    BridgeProtocol.Write(
                        txBuffer.AsSpan(0, BridgeProtocol.HeaderSize),
                        new BridgeProtocol.FrameInfo(TvRate, framesPerChunk, CenterFrequencyHz, "ATV", sequence, 0));
                    MemoryMarshal.AsBytes(iq.AsSpan()).CopyTo(txBuffer.AsSpan(BridgeProtocol.HeaderSize));
                    await server.WriteAsync(txBuffer, ct).ConfigureAwait(false);

                    sequence = sequence >= int.MaxValue ? 0 : sequence + 1;
                    if ((sequence & 3) == 0)
                        await Task.Delay(1, ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) { }
            catch (IOException) { }
            catch (ObjectDisposedException) { }
        });

        using var session = new StudioSession();
        try
        {
            session.SetOptions(Mode.Tv625, Quality.Eco);
            session.Connect(Environment.ProcessId);

            bool connected = SpinWait.SpinUntil(() => Volatile.Read(ref serverConnected) && session.Connected, 5000);
            check(connected, $"TV 命名管道连接成功 / TV named pipe connected ({session.ConnectionError ?? "ok"})");

            bool produced = SpinWait.SpinUntil(() =>
            {
                Snapshot s = session.Read();
                return s.Argb is { Length: > 0 } && s.Width > 0 && s.Height > 0;
            }, 8000);

            Snapshot frame = session.Read();
            bool validFrame = produced &&
                frame.Argb is { Length: > 0 } &&
                frame.Width > 0 &&
                frame.Height > 0 &&
                frame.Argb.Length >= frame.Width * frame.Height &&
                ModeRules.IsTv(frame.Mode);

            check(
                validFrame,
                $"TV 自由运行实时产出图像帧 / Live TV produces free-running frame ({frame.Mode} {frame.Width}x{frame.Height})");
            check(
                frame.Frequency == CenterFrequencyHz,
                $"TV 帧携带中心频率 / Live TV frame carries center frequency ({frame.Frequency} Hz)");

            string cardDir = Path.Combine(tempDir, "tv-live-cards");
            Directory.CreateDirectory(cardDir);
            bool saveRejected = false;
            try { Cards.Save(cardDir, frame, "tv-note"); }
            catch (InvalidOperationException) { saveRejected = true; }

            check(
                !frame.CanSave && saveRejected && Directory.GetFiles(cardDir).Length == 0,
                "TV 实时帧禁止保存卡片 / Live TV frame cannot be saved as a card");
        }
        finally
        {
            session.Disconnect();
            serverCts.Cancel();
            try { server.Dispose(); } catch { }
            try { serverTask.Wait(3000); } catch { }
        }
    }

    private static void CheckTvFileImports(string tempDir, Action<bool, string> check)
    {
        const int tvSamples = 200_000; // 100 ms at 2 MS/s (~2.5 PAL 625-line frames)

        string pcmCompositePath = Path.Combine(tempDir, "tv-composite-2msps.raw");
        WriteCompositePcm16(pcmCompositePath, tvSamples, TvRate);

        string iq8Path = Path.Combine(tempDir, "tv-iq8-2msps.raw");
        WriteTvIq8(iq8Path, tvSamples, TvRate);

        string wavAudioPath = Path.Combine(tempDir, "audio-only-48k.wav");
        WriteMonoWav16(wavAudioPath, 48_000, 4800);

        string pcmAudioPath = Path.Combine(tempDir, "audio-only-48k.raw");
        WriteAudioPcm16(pcmAudioPath, 48_000, 4800);

        using var session = new StudioSession();
        session.SetOptions(Mode.Tv625, Quality.Eco);

        // 1. Pcm16 normalized composite video at 2 MS/s (1-12 MS/s).
        session.Import(pcmCompositePath, InputKind.Pcm16, TvRate);
        bool pcmDone = SpinWait.SpinUntil(() => !session.Read().Importing, 10_000);
        Snapshot pcmSnap = session.Read();
        check(
            pcmDone &&
            pcmSnap.Error is null &&
            pcmSnap.Argb is { Length: > 0 } &&
            pcmSnap.Width > 0 &&
            pcmSnap.Height > 0 &&
            ModeRules.IsTv(pcmSnap.Mode) &&
            !pcmSnap.CanSave,
            $"TV 导入 Pcm16 归一化复合视频 2 MS/s / TV import Pcm16 normalized composite 2 MS/s ({pcmSnap.Mode} {pcmSnap.Width}x{pcmSnap.Height}, err={pcmSnap.Error ?? "none"})");

        // 2. Raw IQ8Fm at 2 MS/s in TV mode.
        session.Import(iq8Path, InputKind.IQ8Fm, TvRate);
        bool iqDone = SpinWait.SpinUntil(() => !session.Read().Importing, 10_000);
        Snapshot iqSnap = session.Read();
        check(
            iqDone &&
            iqSnap.Error is null &&
            iqSnap.Argb is { Length: > 0 } &&
            iqSnap.Width > 0 &&
            iqSnap.Height > 0 &&
            ModeRules.IsTv(iqSnap.Mode) &&
            !iqSnap.CanSave,
            $"TV 导入原始 IQ8Fm 2 MS/s / TV import raw IQ8Fm 2 MS/s ({iqSnap.Mode} {iqSnap.Width}x{iqSnap.Height}, err={iqSnap.Error ?? "none"})");

        // 3. Reject audio-only inputs (WAV and 48 kHz Pcm16) in TV mode.
        session.Import(wavAudioPath, InputKind.Wav, 0);
        bool wavDone = SpinWait.SpinUntil(() => !session.Read().Importing, 5000);
        Snapshot wavSnap = session.Read();
        check(
            wavDone && !string.IsNullOrWhiteSpace(wavSnap.Error),
            $"TV 模式拒绝纯音频 WAV / TV mode rejects audio-only WAV ({wavSnap.Error ?? "no error"})");

        session.Import(pcmAudioPath, InputKind.Pcm16, 48_000);
        bool lowRateDone = SpinWait.SpinUntil(() => !session.Read().Importing, 5000);
        Snapshot lowRateSnap = session.Read();
        check(
            lowRateDone && !string.IsNullOrWhiteSpace(lowRateSnap.Error),
            $"TV 模式拒绝低采样率纯音频 Pcm16 / TV mode rejects low-rate audio-only Pcm16 ({lowRateSnap.Error ?? "no error"})");
    }

    // Synthetic 625-line composite video baseband: H-sync, V-sync broad pulses, blanking, and luma bars.
    private static float CompositeSampleAt(int index, int rate)
    {
        int samplesPerLine = Math.Max(16, (int)Math.Round(rate / 15_625.0));
        int line = (index / samplesPerLine) % 625;
        int pos = index % samplesPerLine;
        double u = pos / (double)samplesPerLine;

        bool vSync = line < 5 || (line >= 312 && line < 317);
        if (vSync)
            return u < 0.85 ? -0.85f : -0.30f;

        if (u < 0.075) return -0.85f; // H-sync tip
        if (u < 0.18 || u > 0.97) return -0.30f; // Blanking porches

        int bar = (int)((u - 0.18) / (0.79 / 8.0));
        return -0.20f + Math.Clamp(bar, 0, 7) * (1.0f / 7.0f);
    }

    private static void WriteCompositePcm16(string path, int samples, int rate)
    {
        var bytes = new byte[samples * sizeof(short)];
        Span<byte> span = bytes;
        for (int i = 0; i < samples; i++)
        {
            float level = CompositeSampleAt(i, rate);
            short sample = (short)Math.Clamp((int)Math.Round(level * 32767.0), short.MinValue, short.MaxValue);
            BinaryPrimitives.WriteInt16LittleEndian(span.Slice(i * 2, 2), sample);
        }
        File.WriteAllBytes(path, bytes);
    }

    private static void WriteTvIq8(string path, int samples, int rate)
    {
        var bytes = new byte[samples * 2];
        double phase = 0.0;
        double carrierInc = 2.0 * Math.PI * 25_000.0 / rate;
        for (int i = 0; i < samples; i++)
        {
            // Negative AM-VSB modulation: sync tip has highest carrier envelope, white has lowest.
            float composite = CompositeSampleAt(i, rate);
            double norm = Math.Clamp((composite + 0.85) / 1.65, 0.0, 1.0);
            double env = 0.95 - 0.75 * norm;
            double iVal = env * Math.Cos(phase);
            double qVal = env * Math.Sin(phase);
            bytes[2 * i] = (byte)Math.Clamp((int)Math.Round(128.0 + iVal * 120.0), 0, 255);
            bytes[2 * i + 1] = (byte)Math.Clamp((int)Math.Round(128.0 + qVal * 120.0), 0, 255);
            phase += carrierInc;
            if (phase > 2.0 * Math.PI) phase -= 2.0 * Math.PI;
        }
        File.WriteAllBytes(path, bytes);
    }

    private static void WriteMonoWav16(string path, int rate, int samples)
    {
        using var writer = new BinaryWriter(File.Create(path));
        int dataBytes = samples * 2;
        writer.Write("RIFF"u8);
        writer.Write(36 + dataBytes);
        writer.Write("WAVEfmt "u8);
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)1);
        writer.Write(rate);
        writer.Write(rate * 2);
        writer.Write((short)2);
        writer.Write((short)16);
        writer.Write("data"u8);
        writer.Write(dataBytes);
        for (int i = 0; i < samples; i++)
        {
            double v = Math.Sin(2.0 * Math.PI * 1000.0 * i / rate);
            writer.Write((short)(v * 20000.0));
        }
    }

    private static void WriteAudioPcm16(string path, int rate, int samples)
    {
        var bytes = new byte[samples * sizeof(short)];
        Span<byte> span = bytes;
        for (int i = 0; i < samples; i++)
        {
            short sample = (short)(Math.Sin(2.0 * Math.PI * 1000.0 * i / rate) * 20000.0);
            BinaryPrimitives.WriteInt16LittleEndian(span.Slice(i * 2, 2), sample);
        }
        File.WriteAllBytes(path, bytes);
    }
}
