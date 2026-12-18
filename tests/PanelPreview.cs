using SuperDecoder;

// The panel receives the very same decoded SSTV pixels that the color-bar test asserts on.
internal sealed class PanelPreview(Snapshot reception) : IReceiver
{
    public Snapshot Read()=>reception;
    public void Start() { }
    public void Pause() { }
    public void SetOptions(Mode mode,Quality quality) { }
    public void Reset() { }
    public void Import(string path,InputKind kind,int sampleRate) => throw new NotSupportedException();
    public void CancelImport() { }
    public string Save(Snapshot snapshot,string notes,CardFormat format,CardTemplate template) => throw new NotSupportedException();
    public string CardDirectory => string.Empty;

    public static void Render(Snapshot reception,float[] samples)
    {
        var path=Environment.GetEnvironmentVariable("SUPERDECODER_PREVIEW");
        if (path==null) return;
        IReceiver input=new PanelPreview(reception with {Running=true,Source="SDR#",Wave=samples[^256..],Level=.389});
        foreach (UiLanguage language in Enum.GetValues<UiLanguage>())
        {
            using var control=new DecoderPanel(input,language);
            if (language==UiLanguage.En)
            {
                control.BackColor=Color.FromArgb(25,31,40);
                control.ForeColor=Color.WhiteSmoke;
            }
            control.Size=new Size(356,896);
            control.CreateControl();
            Application.DoEvents();
            using var view=new Bitmap(control.Width,control.Height);
            control.DrawToBitmap(view,new Rectangle(Point.Empty,control.Size));
            view.Save(path+language+".png",System.Drawing.Imaging.ImageFormat.Png);
        }
    }
}
