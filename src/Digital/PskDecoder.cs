using System.Numerics;
using System.Text;
using static SuperDecoder.DigitalDsp;

namespace SuperDecoder;

// BPSK31 / BPSK63 / BPSK125 / BPSK250, centered at 1 kHz. Integrate one carrier
// cycle, then form a sliding symbol sum. Its strongest eye opening supplies timing.
// Phase differences recover bits.
internal sealed class PskDecoder : IDecoder
{
    private readonly Channel[] channels;
    private Phasor osc=Phasor.Create(1000,12000);
    private double i,q,power;
    private int count;

    public PskDecoder(Mode mode,Quality quality,ISink sink)
    {
        channels=mode==Mode.Auto
            ? [new(32,Mode.Bpsk31,sink,true),new(16,Mode.Bpsk63,sink,true),
               new(8,Mode.Bpsk125,sink,true),new(4,Mode.Bpsk250,sink,true)]
            : [new(CyclesPerSymbol(mode),mode,sink,false)];
    }
    private static int CyclesPerSymbol(Mode mode) => mode switch
    {
        Mode.Bpsk31 => 32,
        Mode.Bpsk63 => 16,
        Mode.Bpsk125 => 8,
        Mode.Bpsk250 => 4,
        _ => throw new ArgumentOutOfRangeException(nameof(mode))
    };
    public void Push(ReadOnlySpan<float> samples)
    {
        foreach(float s in samples)
        {
            osc.Next(out double x,out double y);
            i+=s*x; q-=s*y; power+=s*s;
            if (++count!=12) continue;
            foreach (var channel in channels) channel.Tick(new(i,q),power);
            i=q=power=count=0;
        }
    }
    public void Flush() { }

    private static readonly char[] Alphabet=Build();
    private static char[] Build()
    {
        // Printable ASCII in PSK31 Varicode order. Two zero bits delimit characters.
        string[] codes=("1 111111111 101011111 111110101 111011011 1011010101 1010111011 101111111 "+
            "11111011 11110111 101101111 111011111 1110101 110101 1010111 110101111 "+
            "10110111 10111101 11101101 11111111 101110111 101011011 101101011 110101101 110101011 110110111 "+
            "11110101 110111101 111101101 1010101 111010111 1010101111 1010111101 "+
            "1111101 11101011 10101101 10110101 1110111 11011011 11111101 101010101 1111111 111111101 101111101 11010111 10111011 "+
            "11011101 10101011 11010101 111011101 10101111 1101111 1101101 101010111 110110101 101011101 101110101 101111011 1010101101 "+
            "111110111 111101111 111111011 1010111111 101101101 1011011111 "+
            "1011 1011111 101111 101101 11 111101 1011011 101011 1101 111101011 10111111 11011 111011 "+
            "1111 111 111111 110111111 10101 10111 101 110111 1111011 1101011 11011111 1011101 111010101 "+
            "1010110111 110111011 1010110101 1011010111").Split(' ');
        char[] chars=new char[1024];
        for(int i=0;i<codes.Length;i++) chars[Convert.ToInt32(codes[i],2)]=(char)(32+i);
        chars[29]='\n'; chars[31]='\r'; chars[239]='\t';
        return chars;
    }

    private sealed class Channel(int n,Mode mode,ISink sink,bool auto)
    {
        private readonly Complex[] window=new Complex[n], sums=new Complex[n];
        private readonly double[] energy=new double[n], eye=new double[n], strength=new double[n];
        private readonly StringBuilder pending=new();
        private Complex sum, previous;
        private double total, drift;
        private int pos, cursor, bits, zeros, good, changes;
        private bool published;

        public void Tick(Complex z,double power)
        {
            sum+=z-window[pos]; window[pos]=z;
            total+=power-energy[pos]; energy[pos]=power;
            sums[pos]=sum;
            double amp=sum.Real*sum.Real+sum.Imaginary*sum.Imaginary;
            strength[pos]=total>1e-9 ? amp/(6*n*total) : 0;
            eye[pos]=.9*eye[pos]+.1*strength[pos];
            if (++pos<n) return;
            pos=0;
            int peak=0;
            for(int j=1;j<n;j++) if (eye[j]>eye[peak]) peak=j;
            // Track the nearest symbol boundary, including phase wrap.
            if (eye[peak]>eye[cursor]+.008) cursor=peak;
            Complex current=sums[cursor];
            Complex delta=current*Complex.Conjugate(previous);
            previous=current;
            if (strength[cursor]<.45 || delta==Complex.Zero)
            {
                good=changes=zeros=bits=0; drift=0; pending.Clear(); published=false;
                return;
            }
            double angle=Math.Atan2(delta.Imaginary,delta.Real);
            double residual=Math.IEEERemainder(angle-drift,Math.PI);
            drift=Math.Clamp(drift+.15*residual,-1.2,1.2);
            if (Math.Abs(residual)<.52) good=Math.Min(64,good+1);
            else good=Math.Max(0,good-3);
            bool same=Math.Cos(angle-drift)>0;
            if (same)
            {
                if (zeros==1) bits<<=1;
                bits=Math.Min(1024,(bits<<1)|1); zeros=0;
                return;
            }
            changes=Math.Min(64,changes+1);
            if (++zeros!=2) { zeros=Math.Min(zeros,3); return; }
            if (bits==0) return;
            char c=bits<1024 ? Alphabet[bits] : '\0';
            bits=0;
            if (c=='\0') { pending.Clear(); good=Math.Max(0,good-8); return; }
            if (pending.Length>=64) pending.Clear();
            pending.Append(c);
            if (auto && (!published && (pending.Length<3 || changes<6) || good<12)) return;
            published=true;
            sink.Detect(mode,.92);
            sink.Text(mode,pending.ToString());
            pending.Clear();
        }
    }
}
