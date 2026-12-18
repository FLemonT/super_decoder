namespace SuperDecoder;

// SDR# RAW exposes tuned, decimated IQ as L/R. A stable envelope with frequency
// swinging either side of DC suggests narrow FM. For a single sideband its real
// projection already recovers audio without needing to assume the polarity.
internal sealed class RawDemodulator(int rate)
{
    private double i0,q0,dc,sum,squares,level,levelSquares,blend;
    private int count;
    private bool fm;
    private readonly int window=rate/40;

    public void Demodulate(ReadOnlySpan<float> stereo, Span<float> mono)
    {
        for(int j=0;j<mono.Length;j++)
        {
            double i=DigitalDsp.Sanitize(stereo[2*j]),q=DigitalDsp.Sanitize(stereo[2*j+1]);
            double angle=Math.Atan2(q*i0-i*q0,i*i0+q*q0);
            double power=i*i+q*q;
            i0=i; q0=q;
            sum+=angle;
            squares+=angle*angle;
            level+=power;
            levelSquares+=power*power;
            dc+=(angle-dc)*(130.0/rate);
            if (++count==window)
            {
                double mean=sum/count;
                double variance=Math.Max(0,squares/count-mean*mean);
                double variation=levelSquares*count/(level*level+1e-30)-1;
                fm=variation<(fm?.28:.14) && variance>1e-8 && mean*mean<variance*(fm?2:.7);
                count=0;
                sum=squares=level=levelSquares=0;
            }
            blend+=((fm?1:0)-blend)*(500.0/rate);
            mono[j]=(float)((1-blend)*i+blend*(angle-dc));
        }
    }
}
