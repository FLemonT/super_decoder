using System.Text;
using static SuperDecoder.DigitalDsp;

namespace SuperDecoder;

// 10.67 ms FFT frames with ~5 ms hops. Reject broadband energy and follow one keyed pitch.
internal sealed class CwDecoder : IDecoder
{
    private static readonly Dictionary<string,char> Codes=BuildCodes();
    private static Dictionary<string,char> BuildCodes()
    {
        const string alphabet="ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789.,?/'!=+-@():";
        const string table=".- -... -.-. -.. . ..-. --. .... .. .--- -.- .-.. -- -. --- .--. --.- .-. ... - ..- ...- .-- -..- -.-- --.. ----- .---- ..--- ...-- ....- ..... -.... --... ---.. ----. .-.-.- --..-- ..--.. -..-. .----. -.-.-- -...- .-.-. -....- .--.-. -.--. -.--.- ---...";
        return table.Split(' ').Zip(alphabet).ToDictionary(x=>x.First,x=>x.Second);
    }
    private readonly double[] frame=new double[128], real=new double[128], imag=new double[128];
    private readonly StringBuilder letters=new(), pending=new();
    private readonly ISink sink;
    private readonly bool auto;
    private int pos, run, marks, lastChange;
    private double pitch, peak, dot=13;
    private bool keyed, locked, spaced=true;

    public CwDecoder(Mode mode,Quality quality, ISink sink)
    {
        auto=mode==Mode.Auto;
        this.sink=sink;
    }

    public void Push(ReadOnlySpan<float> samples)
    {
        foreach (float v in samples)
        {
            frame[pos++]=v;
            if (pos<128) continue;
            frame.CopyTo(real,0);
            Array.Clear(imag);
            frame.AsSpan(64).CopyTo(frame);
            pos=64;
            double power=0;
            foreach(double s in real) power+=s*s;
            Fft(real,imag);
            int best=3;
            for(int k=2;k<=15;k++)
            {
                real[k]=real[k]*real[k]+imag[k]*imag[k];
                if (k<=14 && real[k]>real[best]) best=k;
            }
            double energy=real[best-1]+real[best]+real[best+1];
            double tone=best+ParabolicPeakOffset(real[best-1],real[best],real[best+1]);
            bool clean=power>1e-10 && energy>power*43 && (pitch==0 || Math.Abs(pitch-tone)<1.25);
            peak=Math.Max(peak*.985,clean ? energy : 0);
            bool on=clean && energy>peak*(keyed ? .12 : .25);
            if (on) pitch=pitch==0 ? tone : .9*pitch+.1*tone;
            if (on!=keyed)
            {
                if (keyed) EndMark();
                keyed=on;
                run=0;
            }
            run=Math.Min(run+1,10000);
            if (!keyed)
            {
                if (run>2*dot) EndLetter();
                if (run>5.1*dot && !spaced) { pending.Append(' '); spaced=true; Emit(); }
                if (run>400) { pitch=0; peak=0; marks=0; locked=false; pending.Clear(); }
            }
        }
    }
    private void EndMark()
    {
        if (run<4 || run>150) { letters.Clear(); return; }
        bool dash=run>dot*2;
        double estimate=dash ? run/3.0 : run;
        if (marks==0) dot=estimate;
        else if (estimate>dot*.45 && estimate<dot*1.8) dot=.78*dot+.22*estimate;
        dot=Math.Clamp(dot,4,45);
        marks++;
        if (letters.Length<8) letters.Append(dash ? '-' : '.');
    }
    private void EndLetter()
    {
        if (letters.Length==0) return;
        if (Codes.TryGetValue(letters.ToString(),out char c))
        {
            if (pending.Length>=32) pending.Clear();
            pending.Append(c);
            spaced=false;
            lastChange=marks;
            Emit();
        }
        else if (!locked) { pending.Clear(); marks=0; }
        letters.Clear();
    }
    private void Emit()
    {
        if (!locked && auto && (lastChange<5 || pending.Length<2)) return;
        locked=true;
        sink.Detect(Mode.CW,.8);
        sink.Text(Mode.CW,pending.ToString());
        pending.Clear();
    }
    public void Flush()
    {
        if (keyed) EndMark();
        EndLetter();
    }
}
