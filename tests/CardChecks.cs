using System.Drawing.Imaging;
using SuperDecoder;

internal static class CardChecks
{
    public static void Run(string root, Snapshot bars, Action<bool,string> check)
    {
        string folder = Directory.CreateDirectory(Path.Combine(root, "export-tests")).FullName;
        var preview = Environment.GetEnvironmentVariable("SUPERDECODER_PREVIEW");
        var when = new DateTimeOffset(2026,12,18,7,45,0,TimeSpan.Zero);
        var history = new AudioHistory();
        var message = new Signals();
        message.Rtty(45.4545, message:"CQ CQ CQ DE TEST\r\nGOOD COPY   THANK YOU\r\nEND OF TRANSMISSION");
        var log = new Results(Mode.Auto);
        var bank = new Bank(Mode.Auto,Quality.Eco,log,captureAudio:true);
        var audio = message.Samples();
        foreach (var chunk in audio.Chunk(1200)) bank.Push(chunk);
        float[] silence=new float[1200];
        for(int i=0;i<85;i++) bank.Push(silence);
        var messageCard = log.Read(14080000,"USB","SDR#",0,0,1,null,false,false,[]);
        check(messageCard.Text.Contains("END OF TRANSMISSION") && bank.History!.Capture()!.Samples<audio.Length+36000,
            "hold the decoded message through trailing silence");
        foreach (var chunk in audio.Chunk(1200)) bank.Push(chunk);
        check(bank.History!.Capture()!.Samples==2*audio.Length+85*1200,"subsequent transmission resumes recording");
        history.Append([0, .5f, -.5f, 1f, -1f]);
        var clip = history.Capture()!;
        var all = new HashSet<int>();
        foreach (var template in Enum.GetValues<CardTemplate>())
        {
            var png = Cards.Save(folder,bars,"not rendered",CardFormat.Png,template);
            using var image = new Bitmap(png);
            all.Add(image.GetPixel(28,28).ToArgb());
            var html = File.ReadAllText(Cards.Save(folder,bars,"<test>",CardFormat.Html,template));
            string bundle = Cards.Save(folder,bars with { Audio=clip },"<test>",CardFormat.HtmlWithAudio,template);
            string page = File.ReadAllText(Path.Combine(bundle,"index.html"));
            check(Path.GetExtension(png)==".png" && image.Width>=bars.Width && image.Height>bars.Height &&
                html.Contains("&lt;test&gt;") && !html.Contains("<audio") && html.Contains("data:image/png") &&
                page.Contains("src=\"audio.wav\"") && page.Contains("data:image/png") &&
                Directory.GetFiles(bundle).Length==2 && File.Exists(Path.Combine(bundle,"audio.wav")),
                "three export formats / "+template);
            if (preview != null)
            {
                using var sample = Cards.RenderPng(bars,when,template);
                sample.Save(preview+template+".png",ImageFormat.Png);
                using var textSample = Cards.RenderPng(messageCard,when,template);
                textSample.Save(preview+template+"-text.png",ImageFormat.Png);
            }
        }
        check(all.Count==Enum.GetValues<CardTemplate>().Length,"distinct template backgrounds");
        var textOnly = bars with { Argb=null,Width=0,Height=0,Mode=Mode.CW,Text="CQ CQ DE TEST\r\n训练信号   TEST  73" };
        using var text = new Bitmap(Cards.Save(folder,textOnly,"",CardFormat.Png,CardTemplate.Midnight));
        check(text.Height>240 && text.Height<600,"multiline text-only PNG");
        string live = Path.Combine(folder,"early.wav");
        var block = Enumerable.Repeat(.25f,AudioHistory.Rate).ToArray();
        for (int i=0;i<303;i++) history.Append(block);
        history.Append([-.25f]);
        clip.WriteWave(live);
        using var reader=new BinaryReader(File.OpenRead(live));
        reader.BaseStream.Position=44;
        check(reader.BaseStream.Length==54 && reader.ReadInt16()==0 && reader.ReadInt16()==16384 &&
            reader.ReadInt16()==-16384 && reader.ReadInt16()==short.MaxValue && reader.ReadInt16()==short.MinValue,
            "audio clip remains immutable after ring wrap, PCM saturation");
        var late = history.Capture()!;
        string longCard = Cards.Save(folder,textOnly with {Audio=late},"",CardFormat.HtmlWithAudio);
        using var wav = new BinaryReader(File.OpenRead(Path.Combine(longCard,"audio.wav")));
        wav.BaseStream.Position=44;
        short first=wav.ReadInt16();
        wav.BaseStream.Position=wav.BaseStream.Length-2;
        check(late.Truncated && first==8192 && wav.ReadInt16()==-8192 &&
            wav.BaseStream.Length==44+2*AudioHistory.Rate*AudioHistory.Seconds &&
            File.ReadAllText(Path.Combine(longCard,"index.html")).Contains("Last 5 minutes"),
            "five-minute WAV bound and trim notice");
        int entries=Directory.GetFileSystemEntries(folder).Length;
        int blocked=0;
        foreach (var format in Enum.GetValues<CardFormat>())
        {
            try { Cards.Save(folder,bars with { Mode=Mode.LiveDigitalTv, Audio=clip },"",format); }
            catch (InvalidOperationException) { blocked++; }
        }
        try { Cards.Save(folder,bars,"",CardFormat.HtmlWithAudio); }
        catch (InvalidOperationException) { blocked++; }
        try { Cards.Save(folder,textOnly with {Text=new string('\n',2000)},"",CardFormat.Png); }
        catch (InvalidOperationException) { blocked++; }
        check(blocked==5 && Directory.GetFileSystemEntries(folder).Length==entries,
            "TV, missing audio and oversized PNG blocked with no partial files");
    }
}
