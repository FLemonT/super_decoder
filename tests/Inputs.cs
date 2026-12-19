using SuperDecoder;
using System.Runtime.InteropServices;

internal sealed class Inputs : IDecoder
{
    readonly List<float> data = [];
    public void Push(ReadOnlySpan<float> samples) => data.AddRange(samples);
    public void Flush() { }

    static double Rms(Inputs s) => Math.Sqrt(s.data.Skip(200).Take(9000).Select(x=>(double)x*x).Average());

    public static void Run(string folder, Action<bool,string> check)
    {
        foreach (var rate in new[] {8000,12000,44100,48000,192000})
        {
            var sig=new Signals(rate:rate,noise:0);
            sig.Tone(1900,1000);
            var dst=new Inputs();
            var converter=new AudioConverter(rate,dst);
            foreach(var part in sig.Samples().Chunk(317)) converter.Push(part);
            converter.Flush();
            check(Math.Abs(dst.data.Count-12000)<150 && Math.Abs(Rms(dst)-.389)<.04,
                $"resample {rate} => {dst.data.Count}, RMS {Rms(dst):F4}");
        }
        var high=new Signals(rate:48000,noise:0); high.Tone(13900,1000);
        var output=new Inputs();
        var conv=new AudioConverter(48000,output); conv.Push(high.Samples()); conv.Flush();
        check(Rms(output)<.004,$"rejected 13.9 kHz alias, RMS {Rms(output):F6}");

        var file=Path.Combine(folder,"test.raw");
        TestIq(file,check);
        TestRawTap(check);
        var rtty=new Signals(rate:48000); rtty.Rtty(45.4545);
        float[] samples=rtty.Samples();
        File.WriteAllBytes(file,MemoryMarshal.AsBytes(samples.AsSpan()).ToArray());
        long hz=14080000;
        using var rx=new Receiver(()=>(hz,"USB"));
        rx.Import(file,InputKind.Float32,48000);
        WaitForFile(rx,check);
        var result=rx.Read();
        check(result.Text.Contains("HELLO") && result.Frequency==0,"raw file auto detection " + result.Mode);
        var bundle=Cards.Save(folder,result,"round-trip",CardFormat.HtmlWithAudio,CardTemplate.Field);
        rx.Import(Path.Combine(bundle,"audio.wav"),InputKind.Wav,0);
        WaitForFile(rx,check);
        check(rx.Read().Text==result.Text && rx.Read().Mode==result.Mode,"saved WAV decodes back to same ITA2 message");
        using(var writer=new BinaryWriter(File.Create(file)))
        {
            writer.Write("RIFF"u8); writer.Write(36+4*samples.Length); writer.Write("WAVEfmt "u8);
            writer.Write(16); writer.Write((short)1); writer.Write((short)2); writer.Write(48000); writer.Write(192000);
            writer.Write((short)4); writer.Write((short)16); writer.Write("data"u8); writer.Write(samples.Length*4);
            foreach (float v in samples) { writer.Write((short)(v*30000)); writer.Write((short)(v*30000)); }
        }
        rx.Import(file,InputKind.Wav,0);
        WaitForFile(rx,check);
        check(rx.Read().Text.Contains("HELLO"),"stereo WAV auto detection");
        File.WriteAllBytes(file,"RIFF"u8.ToArray());
        rx.Import(file,InputKind.Wav,0);
        SpinWait.SpinUntil(()=>!rx.Read().Importing,3000);
        check(rx.Read().Error != null,"truncated WAV");
        rx.Start();
        var stereo=samples.SelectMany(v=>new[]{v,v}).ToArray();
        var original=(float[])stereo.Clone();
        for(int pos=0; pos<stereo.Length;)
        {
            int block=Math.Min(4096,stereo.Length-pos);
            rx.Offer(stereo.AsSpan(pos,block),48000);
            pos+=block;
            Thread.Sleep(3);
        }
        bool live=SpinWait.SpinUntil(()=>rx.Read().Text.Contains("HELLO"),3000);
        check(live && rx.Read().Frequency==hz && rx.Read().Drops==0 && stereo.SequenceEqual(original),"receiver ingress, unmodified buffers and no drops");
        var before=rx.Read();
        hz+=100;
        check(rx.Read().Text=="" && rx.Read().Frequency==hz && rx.Read().Audio==null &&
            before.Audio is {Samples: >0},"retune clears live audio and result, old snapshot stays usable");
        rx.Pause();

        using var control=new DecoderPanel(rx);
        control.CreateControl();
        foreach (var child in Descendants(control)) child.CreateControl();
        foreach (var size in new[] {new Size(280,540),new Size(360,940)})
        {
            control.Size=size;
            control.PerformLayout();
            Application.DoEvents();
            using var view=new Bitmap(size.Width,size.Height);
            control.DrawToBitmap(view,new Rectangle(Point.Empty,size));
            string? preview=Environment.GetEnvironmentVariable("SUPERDECODER_PREVIEW");
            if (preview!=null) view.Save(preview+size.Width+".png",System.Drawing.Imaging.ImageFormat.Png);
            var viewport=(Panel)control.Controls[0];
            var boxes=Descendants(control).OfType<ComboBox>().Where(c=>c.DropDownStyle==ComboBoxStyle.DropDownList).ToArray();
            check(boxes.Length==6 && boxes.All(c=>c.SelectedIndex>=0 && c.Text.Length>0),
                $"panel selectors {size.Width} " + string.Join(" / ",boxes.Select(c=>c.Text)));
            check(!viewport.HorizontalScroll.Visible,$"panel {size.Width}, client {viewport.ClientSize.Width}, content {viewport.Controls[0].Width}");
        }

        var selectors=Descendants(control).OfType<ComboBox>().Where(c=>c.DropDownStyle==ComboBoxStyle.DropDownList).ToArray();
        var rateBox=Descendants(control).OfType<ComboBox>().First(c=>c.DropDownStyle==ComboBoxStyle.DropDown);
        var categoryBox=selectors[0];
        var variantBox=selectors[1];
        var inputKindBox=selectors[5];

        categoryBox.SelectedIndex=Array.IndexOf(UiStrings.AllModeFamilies,ModeFamily.Sstv);
        Application.DoEvents();
        bool sstvOk=variantBox.Items.Count==UiStrings.GetFamilyModes(ModeFamily.Sstv).Length &&
            variantBox.SelectedIndex==0 && variantBox.Enabled && variantBox.Text.Length>0;

        categoryBox.SelectedIndex=Array.IndexOf(UiStrings.AllModeFamilies,ModeFamily.RadioFax);
        Application.DoEvents();
        bool faxOk=variantBox.Items.Count==5 && variantBox.SelectedIndex==0 && variantBox.Enabled && variantBox.Text.Length>0;

        categoryBox.SelectedIndex=Array.IndexOf(UiStrings.AllModeFamilies,ModeFamily.AnalogTv);
        Application.DoEvents();
        bool tvOk=variantBox.Items.Count==3 && variantBox.SelectedIndex==0 && variantBox.Enabled &&
            inputKindBox.Items.Count==UiStrings.TvInputKinds.Length && inputKindBox.SelectedIndex>=0 && inputKindBox.Text.Length>0 &&
            rateBox.Enabled && int.TryParse(rateBox.Text,out int tvRate) && tvRate is >= 1_000_000 and <= 12_000_000;

        categoryBox.SelectedIndex=Array.IndexOf(UiStrings.AllModeFamilies,ModeFamily.Ft8);
        Application.DoEvents();
        bool ft8Ok=variantBox.Items.Count==1 && variantBox.SelectedIndex==0 && variantBox.Text.Length>0 &&
            inputKindBox.Items.Count==UiStrings.AllInputKinds.Length;

        categoryBox.SelectedIndex=Array.IndexOf(UiStrings.AllModeFamilies,ModeFamily.Bpsk);
        Application.DoEvents();
        bool bpskOk=variantBox.Items.Count==UiStrings.GetFamilyModes(ModeFamily.Bpsk).Length &&
            variantBox.SelectedIndex==0 && variantBox.Enabled &&
            UiStrings.GetFamilyModes(ModeFamily.Bpsk).Contains(Mode.Bpsk125) &&
            UiStrings.GetFamilyModes(ModeFamily.Bpsk).Contains(Mode.Bpsk250);

        categoryBox.SelectedIndex=Array.IndexOf(UiStrings.AllModeFamilies,ModeFamily.Navtex);
        Application.DoEvents();
        bool navtexOk=variantBox.Items.Count==1 && variantBox.SelectedIndex==0 && variantBox.Text.Length>0;

        categoryBox.SelectedIndex=0;
        Application.DoEvents();
        bool autoOk=variantBox.Items.Count==1 && variantBox.SelectedIndex==0 && variantBox.Text.Length>0;

        check(sstvOk && faxOk && tvOk && ft8Ok && bpskOk && navtexOk && autoOk,
            $"panel category switching sstv={sstvOk} fax={faxOk} tv={tvOk} ft8={ft8Ok} bpsk={bpskOk} navtex={navtexOk} auto={autoOk}");
    }

    static IEnumerable<Control> Descendants(Control root)
    {
        foreach (Control c in root.Controls)
        {
            yield return c;
            foreach (var child in Descendants(c)) yield return child;
        }
    }

    static void TestIq(string file, Action<bool,string> check)
    {
        foreach (InputKind kind in new[]{InputKind.IQ16Fm,InputKind.IQ8Fm,InputKind.IQFloatFm,InputKind.IQ16Usb,InputKind.IQ16Lsb})
        {
            const int rate=192000;
            double phase=0;
            using (var w=new BinaryWriter(File.Create(file)))
            for (int t=0;t<rate;t++)
            {
                double tone=2*Math.PI*1700*t/rate;
                phase+=2*Math.PI*2200*Math.Sin(tone)/rate;
                double a=kind==InputKind.IQ16Usb ? tone : kind==InputKind.IQ16Lsb ? -tone : phase;
                void Write(double v)
                {
                    if (kind==InputKind.IQ8Fm) w.Write((byte)(128+v*120));
                    else if (kind==InputKind.IQFloatFm) w.Write((float)v);
                    else w.Write((short)(v*30000));
                }
                Write(Math.Cos(a)); Write(Math.Sin(a));
            }
            var output=new Inputs();
            AudioFile.Decode(file,kind,rate,output,_=>{},CancellationToken.None);
            double x=0,y=0,power=0;
            for (int t=600;t<11400;t++)
            {
                double angle=2*Math.PI*1700*t/12000;
                double v=output.data[t];
                x+=v*Math.Cos(angle); y+=v*Math.Sin(angle); power+=v*v;
            }
            double purity=2*(x*x+y*y)/(10800*power);
            check(output.data.Count==12000 && purity>.98 && power>10,$"{kind}, audio purity {purity:P2}");
        }
    }

    static void TestRawTap(Action<bool,string> check)
    {
        const int rate=48000;
        var source=new Signals(rate:rate);
        source.Rtty(45.4545);
        var audio=source.Samples();
        var iq=new float[audio.Length*2];
        double phase=0;
        for(int j=0;j<audio.Length;j++)
        {
            phase+=audio[j]*.3;
            iq[2*j]=(float)Math.Cos(phase);
            iq[2*j+1]=(float)Math.Sin(phase);
        }
        var raw=new RawDemodulator(rate);
        var results=new Results(Mode.Auto);
        var converter=new AudioConverter(rate,new Bank(Mode.Auto,Quality.Eco,results));
        float[] scratch=new float[977];
        for(int j=0;j<audio.Length;j+=scratch.Length)
        {
            int n=Math.Min(scratch.Length,audio.Length-j);
            raw.Demodulate(iq.AsSpan(2*j,2*n),scratch.AsSpan(0,n));
            converter.Push(scratch.AsSpan(0,n));
        }
        converter.Flush();
        var decoded=results.Read(0,"RAW","SDR#",0,0,0,null,false,true,[]);
        check(decoded.Mode==Mode.Rtty45 && decoded.Text.Contains("HELLO"),"live RAW IQ -> FM -> ITA2");
    }
    static void WaitForFile(Receiver rx, Action<bool,string> check)
    {
        bool done=SpinWait.SpinUntil(()=>!rx.Read().Importing,5000);
        check(done && rx.Read().Progress==1 && rx.Read().Error==null, "import completed " + rx.Read().Error);
    }
}
