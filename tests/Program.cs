using System.Diagnostics;
using System.Runtime.InteropServices;
using SuperDecoder;

internal static class Program
{
    static int failures;
    static void Check(bool good,string name)
    {
        Console.WriteLine((good ? "PASS " : "FAIL ") + name);
        if (!good) failures++;
    }

    static Snapshot Decode(Mode mode, float[] audio, Quality quality=Quality.Balanced)
    {
        var results = new Results(mode);
        var decoder = new Bank(mode,quality,results);
        int pos=0;
        var rand=new Random(9);
        while (pos<audio.Length)
        {
            int block=Math.Min(rand.Next(1,1719),audio.Length-pos);
            decoder.Push(audio.AsSpan(pos,block));
            pos+=block;
        }
        decoder.Flush();
        return results.Read(14230000,"USB","Test",0,0,1,null,false,false,[]);
    }
    static void Expect(Mode expected, Action<Signals> make, string contains="", bool auto=true, double stretch=1, double noise=.01)
    {
        var signal=new Signals(stretch,noise);
        make(signal);
        var result=Decode(auto ? Mode.Auto : expected,signal.Samples());
        bool picture = expected is >= Mode.Martin1 and <= Mode.Fax240;
        string text = result.Text.ReplaceLineEndings(" ");
        Check(result.Mode == expected && (picture ? result.Argb != null : text.Contains(contains,StringComparison.OrdinalIgnoreCase)),
            $"{expected} auto={auto} got {result.Mode} {result.Confidence:P0} {result.Width}x{result.Height} {text[..Math.Min(60,text.Length)]}");
    }

    static void Image(string folder)
    {
        var bars=new Signals(1.0003,.025);
        bars.Bars();
        var full=Decode(Mode.Auto,bars.Samples());
        PanelPreview.Render(full,bars.Samples());
        CardChecks.Run(folder,full,Check);
        Check(full.Mode==Mode.Martin1 && full.Argb is { Length: 81920 } rgb &&
            (rgb[320*80+220]&0xffffff)>0xde0000 && (rgb[320*80+220]&65535)<0x2020 &&
            (rgb[320*250+300]&255)>220,"full Martin 1 VIS, color order and final row");
        var signal=new Signals(1.001,.04);
        signal.Tone(1777,183); signal.Martin(20,true);
        foreach (Quality q in Enum.GetValues<Quality>())
        {
            var result=Decode(Mode.Auto,signal.Samples(),q);
            List<int> edges=[];
            if (result.Argb is { } pixels && result.Width == 320)
            for (int row=0;row<result.Height;row++)
            {
                int x=row*320;
                if (((pixels[x+240]>>16)&255) < 180 || (pixels[x+240]&65535)>0x5555) continue;
                for(int i=80;i<220;i++) if (((pixels[x+i]>>16)&255)>128) { edges.Add(i); break; }
            }
            Check(result.Mode==Mode.Martin1 && edges.Count>=12 && edges.All(x=>Math.Abs(x-160)<=6),
                $"{q} late start, 1000 ppm, sync loss, red edges {result.Mode} [{string.Join(',',edges)}]");
        }
        Expect(Mode.Martin2,s=>{s.Vis(40);s.Martin(6,false,true);});
        Expect(Mode.Robot36,s=>s.Robot(16));
        Expect(Mode.Robot72,s=>s.Robot72());
        Expect(Mode.Scottie1,s=>s.Scottie(138.240));
        Expect(Mode.Scottie2,s=>s.Scottie(88.064));
        Expect(Mode.ScottieDx,s=>s.Scottie(345.600));
        Expect(Mode.PD50,s=>s.Pd(320,.286));
        Expect(Mode.PD90,s=>s.Pd(320,.532));
        Expect(Mode.PD120,s=>s.Pd(640,.190));
        Expect(Mode.PD160,s=>s.Pd(512,.382));
        Expect(Mode.PD180,s=>s.Pd(640,.286));
        Expect(Mode.PD240,s=>s.Pd(640,.382));
        Expect(Mode.PD290,s=>s.Pd(800,.286));
        Expect(Mode.Fax120,s=>s.Fax(120,true));
        Expect(Mode.Fax120,s=>s.Fax(120,false));
        Expect(Mode.Fax60,s=>s.Fax(60,false));
        Expect(Mode.Fax90,s=>s.Fax(90,false));
        Expect(Mode.Fax240,s=>s.Fax(240,false));
        Expect(Mode.Fax60,s=>s.Fax(60,true),auto:false);
        Expect(Mode.Fax90,s=>s.Fax(90,true),auto:false);
        Expect(Mode.Fax240,s=>s.Fax(240,true),auto:false);
    }

    static void Digital()
    {
        var low=new Signals();
        var high=new Signals();
        foreach (int row in new[]{697,770,852,941})
        foreach (int column in new[]{1209,1336,1477,1633})
        {
            low.Tone(row,90); low.Tone(0,65);
            high.Tone(column,90); high.Tone(0,65);
        }
        var keys=Decode(Mode.Auto,low.Samples().Zip(high.Samples(),(a,b)=>(a+b)*.5f).ToArray());
        Check(keys.Text=="123A456B789C*0#D", $"DTMF all keys {keys.Mode} {keys.Text}");
        Expect(Mode.CW,s=>s.Morse(700,18),"SOS");
        Expect(Mode.CW,s=>s.Morse(850,24),"SOS",false);
        Expect(Mode.Rtty45,s=>s.Rtty(45.4545),"HELLO");
        Expect(Mode.Rtty50,s=>s.Rtty(50,true),"HELLO");
        Expect(Mode.Rtty75,s=>s.Rtty(75),"HELLO");
        Expect(Mode.Bpsk31,s=>s.Psk(31.25),"test");
        Expect(Mode.Bpsk63,s=>s.Psk(62.5),"test");
        Expect(Mode.Bpsk31,s=>s.Psk(31.25,4),"test",noise:.05);
        Expect(Mode.Ax25,s=>s.Packet(false),"HELLO");
        var bad=new Signals(); bad.Packet(true);
        Check(!Decode(Mode.Ax25,bad.Samples()).CanSave,"AX.25 invalid FCS");
        var mixed=new Signals();
        mixed.Packet(false); mixed.Tone(0,7000); mixed.Rtty(45.4545);
        var switched=Decode(Mode.Auto,mixed.Samples());
        Check(switched.Mode==Mode.Rtty45 && switched.Text.Contains("HELLO"),"auto re-acquisition after idle");
        foreach (int freq in new[]{0,700,1200,1900})
        {
            var noise=new Signals(noise:freq==0 ? .5 : .01);
            noise.Tone(freq,15000);
            var r=Decode(Mode.Auto,noise.Samples());
            Check(!r.CanSave,$"reject {freq} Hz / noise, got {r.Mode} {r.Text[..Math.Min(24,r.Text.Length)]}");
        }
    }

    static void Storage(string folder)
    {
        var fax=new Results(Mode.Fax120);
        Snapshot Page()=>fax.Read(0,"USB","SDR#",0,0,0,null,false,true,[]);
        fax.Line(Mode.Fax120,0,2048,[-1,-1]);
        var a=Page();
        fax.Line(Mode.Fax120,1,2048,[-1,-1]);
        var b=Page();
        fax.Line(Mode.Fax120,0,2048,[-2,-2]);
        var c=Page();
        Check(ReferenceEquals(a.Argb,b.Argb) && b.Height==2 && c.Height==1 && b.Argb![0]==-1 && c.Argb![0]==-2,"fax append and immutable saved page");
        Snapshot snap=new(14230000,"USB","Test",Mode.Martin1,1,"<script>abc",[-1],1,1,0,0,1,null,false,false,[]);
        string card=Cards.Save(folder,snap,"<script>alert(1)</script>");
        string contents=File.ReadAllText(card);
        Check(contents.Contains("data:image/png") && !contents.Contains("<script>") && contents.Contains("alert"),"self-contained HTML / escaped notes");
        var tv=snap with {Mode=Mode.LiveDigitalTv};
        bool refused=false;
        try { Cards.Save(folder,tv,""); } catch (Exception) {refused=true;}
        Check(!tv.CanSave && refused && Directory.GetFiles(folder).Length==1,"TV blocked by UI and storage");
    }

    static void Bench()
    {
        float[] block = new float[1200];
        var rand=new Random(24);
        for(int i=0;i<block.Length;i++) block[i]=rand.NextSingle()-.5f;
        foreach(Quality q in Enum.GetValues<Quality>())
        {
            var bank=new Bank(Mode.Auto,q,new Results(Mode.Auto),captureAudio:true);
            for(int i=0;i<100;i++) bank.Push(block);
            var watch=Stopwatch.StartNew();
            long before=GC.GetAllocatedBytesForCurrentThread();
            for(int i=0;i<600;i++) bank.Push(block);
            long bytes=GC.GetAllocatedBytesForCurrentThread()-before;
            watch.Stop();
            Console.WriteLine($"Auto {q}: 60 s / {watch.Elapsed.TotalSeconds:F3} s, {60/watch.Elapsed.TotalSeconds:F1}x real time, {bytes} allocated bytes");
            Check(watch.Elapsed.TotalSeconds<60,"real-time DSP");
        }
    }

    [STAThread]
    public static int Main(string[] args)
    {
        if (args is ["--send"]) return V2Checks.Feed();
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);
        string nativeDir = Path.GetFullPath(Path.Combine(".local","native",
            "win-"+ RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant()));
        string dspNative = Path.Combine(nativeDir,"SuperDecoder.Dsp.dll");
        string ftxNative = Path.Combine(nativeDir,"SuperDecoder.Ftx.dll");
        DllImportResolver resolve = (name,_,_) =>
            name.StartsWith("SuperDecoder.Dsp", StringComparison.OrdinalIgnoreCase) ? NativeLibrary.Load(dspNative) :
            name.StartsWith("SuperDecoder.Ftx", StringComparison.OrdinalIgnoreCase) ? NativeLibrary.Load(ftxNative) :
            IntPtr.Zero;
        NativeLibrary.SetDllImportResolver(typeof(Bank).Assembly,resolve);
        NativeLibrary.SetDllImportResolver(typeof(Program).Assembly,resolve);
        string folder=Directory.CreateTempSubdirectory("superdecoder-").FullName;
        try
        {
            Image(folder);
            Digital();
            Storage(folder);
            Inputs.Run(folder,Check);
            ReplayChecks.Run(Check);
            V2Checks.Run(Check);
            PanelPreview.ReleaseChecks(Check);
            V2FeatureChecks.Run(Check);
            CwLiveChecks.Run(Check);
            FaxMarginChecks.Run(Check);
            CropRegressionChecks.Run(Check);
            FaxTimingChecks.Run(Check);
            FamilyChecks.Run(Check);
            SstvFreeChecks.Run(Check);
            FtxChecks.Run(Check);
            DigitalModeChecks.Run(Check);
            DigitalReleaseChecks.Run(Check);
            LockReleaseChecks.Run(Check);
            AnalogTvChecks.Run(Check);
            PolicyChecks.Run(Check);
            TvIntegrationChecks.Run(Check);
            Check(MorseSweep.Run() > 24,"CW speed and pitch sweep improves over v1.1 baseline");
            Bench();
        }
        finally { Directory.Delete(folder,true); }
        Console.WriteLine($"Failures: {failures}");
        return failures==0 ? 0 : 1;
    }
}
