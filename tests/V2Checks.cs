extern alias Bridge;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using SuperDecoder;
using BridgeServer = Bridge::SuperDecoder.BridgeServer;

internal static class V2Checks
{
    private static readonly int Pid = Environment.ProcessId;
    public static void Run(Action<bool,string> check)
    {
        var info = new BridgeProtocol.FrameInfo(48000,127,144800000,"NFM",44,3);
        var header = new byte[48];
        BridgeProtocol.Write(header,info);
        check(BridgeProtocol.Read(header)==info && header.AsSpan(0,4).SequenceEqual("SDB2"u8) &&
            BinaryPrimitives.ReadInt64LittleEndian(header.AsSpan(16))==144800000,"wire header v2");
        foreach (int offset in new[]{0,4,6,8,12,24,32,40})
        {
            var invalid=(byte[])header.Clone();
            invalid.AsSpan(offset,4).Fill(255);
            bool rejected=false;
            try { BridgeProtocol.Read(invalid); } catch (InvalidDataException) { rejected=true; }
            check(rejected,$"reject bad wire field at {offset}");
        }
        check(!typeof(Bank).Assembly.GetReferencedAssemblies().Any(a => a.Name!.StartsWith("SDRSharp")) &&
            !typeof(BridgeServer).Assembly.GetReferencedAssemblies().Any(a => a.Name=="SuperDecoder") &&
            typeof(BridgeServer).Assembly.GetType("SuperDecoder.Bank")==null,"bridge and desktop isolation");

        using (var server=new BridgeServer())
        using (var app=new StudioSession())
        {
            server.SetTuning(14080000,"USB");
            app.Connect(Pid);
            check(SpinWait.SpinUntil(()=>server.Connected,5000),"named pipe connected");
            Send(server);
            check(SpinWait.SpinUntil(()=>app.Read().Text.Contains("HELLO"),4000),
                "bridge to app, decoded RTTY "+app.ConnectionError);
            var first=app.Read();
            check(first.Frequency==14080000 && first.Detector=="USB" && first.Drops==0,
                $"bridge metadata and loss counter, {first.Frequency} {first.Detector} {first.Drops}");
            server.SetTuning(14230000,"LSB");
            var block=new float[960];
            for (int i=0;i<12;i++){server.Offer(block,48000);Thread.Sleep(8);}
            check(SpinWait.SpinUntil(()=>app.Read().Frequency==14230000 && app.Read().Text.Length==0,1500),
                "retune is a discontinuity");
            app.Disconnect();
            for(int j=0;j<20 && server.Connected;j++){server.Offer(block,48000);Thread.Sleep(35);}
            app.Connect(Pid);
            check(SpinWait.SpinUntil(()=>server.Connected,4000),"reconnect to same server");
            Send(server);
            check(SpinWait.SpinUntil(()=>app.Read().Text.Contains("HELLO"),3000),"decode after reconnect");

            app.SetOptions(Mode.CW, Quality.Balanced);
            server.SetTuning(14025000, "CW");
            for (int i = 0; i < 12; i++) { server.Offer(block, 48000); Thread.Sleep(8); }
            bool cwSwitched = SpinWait.SpinUntil(() =>
            {
                Snapshot s = app.Read();
                return s.Frequency == 14025000 && s.Detector == "CW" && s.Text.Length == 0;
            }, 2500);
            check(cwSwitched, "CW 会话切换与元数据就绪 / CW session switch and metadata processed");

            var cwSrc = new Signals(noise: 0.03, rate: 48000);
            cwSrc.Morse(700, 18);
            SendAudio(server, cwSrc.Samples(), 48000, 0.005f);
            bool cwDecoded = SpinWait.SpinUntil(() =>
            {
                Snapshot s = app.Read();
                Diagnostics d = app.Inspect();
                return s.Mode == Mode.CW &&
                       s.Text.Contains("SOS", StringComparison.Ordinal) &&
                       s.CanSave &&
                       d.TrackedMode == Mode.CW &&
                       d.PitchHz > 0;
            }, 5000);
            Snapshot cwSnap = app.Read();
            Diagnostics cwDiag = app.Inspect();
            check(cwDecoded && cwSnap.Frequency == 14025000 && cwSnap.Detector == "CW",
                $"桥接低增益键控 CW 实时解码 / Bridge low-gain keyed CW live decode ({cwSnap.Mode} {cwSnap.Frequency} Hz {cwSnap.Detector}, canSave={cwSnap.CanSave}, text={cwSnap.Text.Trim()})");
            check(cwDiag.TrackedMode == Mode.CW && cwDiag.Locked &&
                  cwDiag.PitchHz is >= 620.0 and <= 760.0 &&
                  cwDiag.Wpm is >= 13.0 and <= 23.0,
                $"桥接低增益 CW 遥测合理 / Bridge low-gain CW telemetry sensible (mode={cwDiag.TrackedMode}, locked={cwDiag.Locked}, pitch={cwDiag.PitchHz:F0} Hz, wpm={cwDiag.Wpm:F1})");
        }
        TvBridgeChecks(check);
        CheckCrossProcess(check);
        Advanced(check);
        TuningChecks(check);
    }

    private static void TuningChecks(Action<bool,string> check)
    {
        var sanitized=StudioSettingsStore.Sanitize(new Tuning{
            Alignment=(AlignmentMode)99,ClockPpm=99999,PhaseMs=-999,LoopGain=9,HoldoverLines=99,
            CwPitchHz=100,CwWpm=1,CwSnrDb=1,GateDb=5,MinConfidence=9});
        check(sanitized.Alignment==AlignmentMode.Adaptive && sanitized.ClockPpm==6000 && sanitized.PhaseMs==-100 &&
            sanitized.LoopGain==2 && sanitized.HoldoverLines==40 && sanitized.CwPitchHz==250 && sanitized.CwWpm==5 &&
            sanitized.CwSnrDb==3 && sanitized.GateDb==-20 && sanitized.MinConfidence==.95,
            "advanced settings sanitize documented ranges");

        var sig=new Signals(noise:.05);
        sig.Morse(700,18);
        var output=new Results(Mode.Auto);
        var bank=new Bank(Mode.Auto,Quality.Balanced,output,tuning:new Tuning{CwPitchHz=700,CwWpm=18});
        foreach(var chunk in sig.Samples().Chunk(373)) bank.Push(chunk);
        bank.Flush();
        var cw=output.Read(0,"USB","Test",0,0,0,null,false,false,[]);
        var metrics=bank.Metrics.Read();
        check(cw.Mode==Mode.CW && cw.Text.Contains("SOS") && Math.Abs(metrics.PitchHz-700)<30 && Math.Abs(metrics.Wpm-18)<3,
            $"manual CW pitch/speed tuning => {cw.Text} ({metrics.PitchHz:F0}/{metrics.Wpm:F1})");

        var img=new Signals(stretch:1.002,noise:.025);
        img.Martin(10,true);
        var blocked=new Results(Mode.Martin1);
        var noHeaderless=new Bank(Mode.Martin1,Quality.Detail,blocked,tuning:new Tuning{Headerless=false});
        foreach(var chunk in img.Samples().Chunk(499)) noHeaderless.Push(chunk);
        noHeaderless.Flush();
        check(!blocked.Read(0,"USB","Test",0,0,0,null,false,false,[]).CanSave,
            "headerless=false rejects headerless SSTV lock until VIS");
    }

    public static void Send(BridgeServer server)
    {
        var src=new Signals(rate:48000);
        src.Rtty(45.4545);
        SendAudio(server, src.Samples(), 48000, 1f);
    }

    private static void SendAudio(BridgeServer server, ReadOnlySpan<float> audio, int rate, float gain)
    {
        var frame=new float[3840];
        for(int pos=0;pos<audio.Length;)
        {
            int n=Math.Min(frame.Length/2,audio.Length-pos);
            for (int k=0;k<n;k++)
            {
                float sample=audio[pos+k]*gain;
                frame[2*k]=sample;
                frame[2*k+1]=sample;
            }
            server.Offer(frame.AsSpan(0,n*2),rate);
            pos+=n;
            Thread.Sleep(6);
        }
    }

    private static void TvBridgeChecks(Action<bool,string> check)
    {
        const int tvRate = 2_000_000;
        const int framesPerChunk = BridgeProtocol.MaxFrames;
        const long tvCenterHz = 434_000_000L;
        const long audioRecoveryHz = 14_080_000L;

        using var audioServer = new BridgeServer();
        using var tvServer = new BridgeServer(true);
        using var app = new StudioSession();

        audioServer.SetTuning(audioRecoveryHz, "USB");
        tvServer.SetTuning(tvCenterHz, BridgeProtocol.TvDetector);

        app.Connect(Pid);
        check(SpinWait.SpinUntil(() => audioServer.Connected && app.Connected, 5000),
            $"TV 模式切换前音频桥接已连接 / Audio bridge connected before TV switch ({app.ConnectionError ?? "ok"})");

        app.SetOptions(Mode.Tv625, Quality.Eco);
        var audioProbe = new float[960];
        for (int j = 0; j < 20 && audioServer.Connected; j++)
        {
            audioServer.Offer(audioProbe, 48000);
            Thread.Sleep(25);
        }

        bool tvConnected = SpinWait.SpinUntil(() => tvServer.Connected && app.Connected, 5000);
        check(tvConnected,
            $"TV 原始桥接服务端直连成功 / Raw TV BridgeServer(true) connected ({app.ConnectionError ?? "ok"})");

        var iq = new float[framesPerChunk * 2];
        var rng = new Random(625);
        double phase = 0.0;
        const double toneInc = 2.0 * Math.PI * 15_625.0 / tvRate;
        bool tvProduced = false;
        var watch = Stopwatch.StartNew();
        for (int chunk = 0; tvConnected && watch.ElapsedMilliseconds < 8000; chunk++)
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

            tvServer.Offer(iq, tvRate);
            if ((chunk & 3) == 3)
            {
                Thread.Sleep(2);
                Snapshot candidate = app.Read();
                if (candidate.Argb is { Length: > 0 } &&
                    candidate.Width > 0 &&
                    candidate.Height > 0 &&
                    candidate.Argb.Length >= candidate.Width * candidate.Height &&
                    ModeRules.IsTv(candidate.Mode) &&
                    candidate.Frequency == tvCenterHz)
                {
                    tvProduced = true;
                    break;
                }
            }
        }

        Snapshot tvFrame = app.Read();
        bool validTvFrame = tvProduced &&
            tvFrame.Argb is { Length: > 0 } &&
            tvFrame.Width > 0 &&
            tvFrame.Height > 0 &&
            tvFrame.Argb.Length >= tvFrame.Width * tvFrame.Height &&
            ModeRules.IsTv(tvFrame.Mode) &&
            !tvFrame.CanSave;
        check(validTvFrame,
            $"TV 桥接服务端实时产出有效图像帧 / Raw TV BridgeServer(true) produced valid frame ({tvFrame.Mode} {tvFrame.Width}x{tvFrame.Height}, canSave={tvFrame.CanSave})");
        check(tvFrame.Frequency == tvCenterHz && tvFrame.Detector == BridgeProtocol.TvDetector,
            $"TV 桥接服务端帧携带中心频率与检波器 / Raw TV BridgeServer(true) frame metadata ({tvFrame.Frequency} Hz {tvFrame.Detector})");

        app.SetOptions(Mode.Auto, Quality.Balanced);
        for (int j = 0; j < 20 && tvServer.Connected; j++)
        {
            tvServer.Offer(iq.AsSpan(0, 512), tvRate);
            Thread.Sleep(25);
        }

        bool audioReconnected = SpinWait.SpinUntil(() => audioServer.Connected && app.Connected, 5000);
        check(audioReconnected,
            $"退出 TV 模式后恢复音频桥接连接 / Audio bridge reconnected after leaving TV ({app.ConnectionError ?? "ok"})");

        audioServer.SetTuning(audioRecoveryHz, "USB");
        Send(audioServer);
        bool audioRecovered = SpinWait.SpinUntil(() =>
        {
            Snapshot s = app.Read();
            return s.Frequency == audioRecoveryHz &&
                   s.Detector == "USB" &&
                   s.Text.Contains("HELLO", StringComparison.Ordinal) &&
                   s.CanSave;
        }, 5000);
        Snapshot recovered = app.Read();
        check(audioRecovered,
            $"退出 TV 模式后恢复正常音频解码 / Normal audio decoding recovered after TV ({recovered.Mode} {recovered.Frequency} Hz {recovered.Detector}, canSave={recovered.CanSave}, text={recovered.Text.Trim()})");
    }

    internal static int Feed()
    {
        using var server=new BridgeServer();
        server.SetTuning(7074000,"USB");
        if (!SpinWait.SpinUntil(()=>server.Connected,12000)) return 2;
        Send(server);
        Thread.Sleep(1500);
        return 0;
    }

    private static void CheckCrossProcess(Action<bool,string> check)
    {
        if (RuntimeInformation.ProcessArchitecture!=Architecture.X64) return;
        string runtime=Path.GetFullPath(".local/runtime86/dotnet.exe");
        if (!File.Exists(runtime)) { Console.WriteLine("SKIP optional x86 sender test"); return; }
        using var proc=Process.Start(new ProcessStartInfo(runtime) {
            ArgumentList={typeof(V2Checks).Assembly.Location,"--send"},UseShellExecute=false,CreateNoWindow=true })!;
        using var app=new StudioSession();
        app.Connect(proc.Id);
        bool ok=SpinWait.SpinUntil(()=>app.Read().Text.Contains("HELLO") && app.Read().Frequency==7074000,10000);
        app.Disconnect();
        check(proc.WaitForExit(5000) && proc.ExitCode==0 && ok,"x86 bridge process -> x64 desktop decoder");
    }

    private static void Advanced(Action<bool,string> check)
    {
        foreach (var (pitch,wpm) in new[]{(430,8),(710,15),(970,26),(1100,35)})
        {
            var sig=new Signals(noise:.10);
            sig.Morse(pitch,wpm);
            var output=new Results(Mode.Auto);
            var bank=new Bank(Mode.Auto,Quality.Balanced,output);
            foreach(var chunk in sig.Samples().Chunk(373)) bank.Push(chunk);
            bank.Flush();
            var rx=output.Read(0,"CW","Test",0,0,0,null,false,false,[]);
            var d=bank.Metrics.Read();
            check(rx.Mode==Mode.CW && rx.Text.Contains("SOS"),
                $"noisy CW {pitch} Hz {wpm} WPM => {rx.Text} ({d.PitchHz:F0}/{d.Wpm:F1})");
        }
        var captured=new Results(Mode.Auto);
        var spectral=new Bank(Mode.Auto,Quality.Balanced,captured);
        var tone=new Signals(noise:0);
        tone.Tone(1500,1200);
        foreach(var chunk in tone.Samples().Chunk(517)) spectral.Push(chunk);
        var data=spectral.Metrics.Read();
        check(data.Spectrum.Length==256 && Math.Abs(Array.IndexOf(data.Spectrum,data.Spectrum.Max())-64)<=1,
            "native spectral peak ±1 bin");
        foreach (var pair in new[]{(1275,1445),(2205,2375),(1700,2125)})
        {
            var signal=new Signals(noise:.035);
            signal.Rtty(45.4545,markHz:pair.Item1,spaceHz:pair.Item2);
            var output=new Results(Mode.Auto);
            var bank=new Bank(Mode.Auto,Quality.Balanced,output);
            foreach (var chunk in signal.Samples().Chunk(569)) bank.Push(chunk);
            bank.Flush();
            var rx=output.Read(0,"USB","Test",0,0,0,null,false,false,[]);
            check(rx.Text.Contains("HELLO"),$"RTTY acquire {pair} => {rx.Mode} {rx.Text}");
        }
        foreach (var setting in new[]{AlignmentMode.Adaptive,AlignmentMode.Stable,AlignmentMode.Manual})
        {
            var sig=new Signals(stretch:1.002,noise:.025);
            sig.Martin(35,true);
            var output=new Results(Mode.Martin1);
            var bank=new Bank(Mode.Martin1,Quality.Detail,output,tuning:new Tuning { Alignment=setting, ClockPpm=setting==AlignmentMode.Manual ? 2000 : 0 });
            foreach(var chunk in sig.Samples().Chunk(499)) bank.Push(chunk);
            bank.Flush();
            var rx=output.Read(0,"USB","Test",0,0,0,null,false,false,[]);
            var metrics=bank.Metrics.Read();
            int lines=0;
            for(int i=0;rx.Argb!=null && i<rx.Height;i++)
                if (((rx.Argb[i*rx.Width+150]>>16)&255)<55 && ((rx.Argb[i*rx.Width+170]>>16)&255)>200) lines++;
            check(lines>=27,$"{setting} SSTV +2000ppm, recovered {lines} lines; estimated {metrics.DriftPpm:F1}ppm");
        }
    }
}
