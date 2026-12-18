namespace SuperDecoder;

// Hann-windowed 20 ms Goertzel bank. Reject weak groups, excessive twist,
// competing row/column tones, and signals without a release interval.
internal sealed class DtmfDecoder : IDecoder
{
    private const int N=240;
    private static readonly double[] Coeff=new[]{697,770,852,941,1209,1336,1477,1633}
        .Select(hz=>2*Math.Cos(2*Math.PI*hz/12000)).ToArray();
    private static readonly double[] Window=Enumerable.Range(0,N).Select(i=>.5-.5*Math.Cos(2*Math.PI*i/N)).ToArray();
    private readonly float[] samples=new float[N];
    private readonly double[] energy=new double[8];
    private int pos,valid,idle=4;
    private char key, pending;
    private bool held,locked;
    private readonly ISink sink;
    public DtmfDecoder(Mode mode, Quality quality,ISink sink)
    {
        this.sink=sink;
        locked=mode!=Mode.Auto;
    }

    public void Push(ReadOnlySpan<float> input)
    {
        foreach (float sample in input)
        {
            samples[pos++]=sample;
            if (pos!=N) continue;
            char current=Classify();
            samples.AsSpan(N/2).CopyTo(samples);
            pos=N/2;
            if (current==0)
            {
                valid=0;
                if (++idle>=3) held=false;
                if (idle>150) pending='\0';
                continue;
            }
            idle=0;
            if (current!=key) { valid=0; key=current; }
            if (held || ++valid<3) continue;
            held=true;
            if (!locked && pending==0) { pending=key; continue; }
            sink.Detect(Mode.Dtmf,.96);
            sink.Text(Mode.Dtmf,locked ? key.ToString() : string.Concat(pending,key));
            locked=true;
        }
    }
    private char Classify()
    {
        double power=0;
        Span<double> windowed=stackalloc double[N];
        for(int j=0;j<N;j++)
        {
            windowed[j]=samples[j]*Window[j];
            power+=samples[j]*windowed[j];
        }
        if (power<1e-10) return default;
        for(int k=0;k<8;k++)
        {
            double a=0,b=0,coef=Coeff[k];
            foreach (double v in windowed) { double next=v+coef*a-b; b=a; a=next; }
            energy[k]=a*a+b*b-coef*a*b;
        }
        int row=Peak(0),col=Peak(4);
        if (row<0 || col<0) return default;
        double ratio=energy[row]/energy[col];
        if (ratio is <.38 or >6.4 || energy[row]+energy[col]<.83*power*N/4) return default;
        return "123A456B789C*0#D"[row*4+col-4];
    }
    private int Peak(int start)
    {
        int best=start;
        for(int k=start+1;k<start+4;k++) if (energy[k]>energy[best]) best=k;
        for(int k=start;k<start+4;k++) if (k!=best && energy[k]*4>energy[best]) return -1;
        return best;
    }
    public void Flush() { }
}
