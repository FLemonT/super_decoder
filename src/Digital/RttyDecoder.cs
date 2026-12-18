using System.Text;
using static SuperDecoder.DigitalDsp;

namespace SuperDecoder;

// ITA2 asynchronous framing. Sliding quadrature sums span 8 ms, under one bit at 75 Bd.
// Each candidate re-synchronizes on the mark-to-space edge of every character.
internal sealed class RttyDecoder : IDecoder
{
    private const int Window=96;
    private readonly double[] i1=new double[Window], q1=new double[Window], i2=new double[Window], q2=new double[Window], energy=new double[Window];
    private Phasor mark=Phasor.Create(2125,12000), space=Phasor.Create(2295,12000);
    private int index;
    private double a,b,c,d,power;
    private readonly Candidate[] candidates;
    private readonly ISink sink;
    private readonly bool auto;
    private Candidate? winner;

    public RttyDecoder(Mode mode, Quality quality, ISink sink)
    {
        this.sink=sink;
        auto=mode==Mode.Auto;
        List<Candidate> list=[];
        foreach (var (id,period) in new[]{(Mode.Rtty45,264),(Mode.Rtty50,240),(Mode.Rtty75,160)})
            if (auto || mode==id)
                foreach (int sign in new[]{1,-1}) list.Add(new(id,period,sign));
        candidates=list.ToArray();
    }

    public void Push(ReadOnlySpan<float> samples)
    {
        foreach (float v in samples)
        {
            mark.Next(out double x,out double y);
            space.Next(out double u,out double w);
            a-=i1[index]; a+=i1[index]=v*x;
            b-=q1[index]; b+=q1[index]=v*y;
            c-=i2[index]; c+=i2[index]=v*u;
            d-=q2[index]; d+=q2[index]=v*w;
            power-=energy[index]; power+=energy[index]=(double)v*v;
            if (++index==Window) index=0;
            if ((index&3)!=0) continue;
            double left=a*a+b*b, right=c*c+d*d;
            double disc=power>1e-10 ? 2*(left-right)/(Window*power) : 0;
            foreach (Candidate rx in candidates)
            {
                if (winner!=null && rx!=winner) continue;
                if (!rx.Tick(disc)) continue;
                if (winner==null && rx.Score >= (auto ? 4.6 : 1.7) && rx.Pending.Length>0) winner=rx;
                if (winner==rx) Publish(rx);
            }
            if (winner?.Score<=0) winner=null;
        }
    }

    private void Publish(Candidate rx)
    {
        if (rx.Pending.Length==0) return;
        sink.Detect(rx.Id,Math.Min(.98,.65+.05*rx.Score));
        sink.Text(rx.Id,rx.Pending.ToString());
        rx.Pending.Clear();
    }

    public void Flush()
    {
        if (winner==null && !auto)
        {
            var best=candidates.MaxBy(c=>c.Score);
            if (best?.Score>.5) Publish(best);
        }
    }

    private sealed class Candidate(Mode mode,int period,int sign)
    {
        private const string Letters="\0E\nA SIU\rDRJNFCKTZLWHYPQOBG\0MXV\0";
        private const string Figures="\03\n- '87\r\u0005$4\u0007,!:(5\")2#6019?&\0./;\0";
        public readonly Mode Id=mode;
        public readonly StringBuilder Pending=new();
        public double Score;
        private bool figures,high;
        private int t=-1, value, next, field, markLength, idle;
        private double strength, error;
        private int transitions;

        public bool Tick(double discriminator)
        {
            double z=discriminator*sign;
            if (++idle>16000)
            {
                Score=0; Pending.Clear(); figures=false; idle=0;
            }
            bool last=high;
            if (z>.10) high=true;
            else if (z<-.10) high=false;
            if (high) markLength=Math.Min(period,markLength+4);
            if (t<0)
            {
                if (last && !high && markLength>=period*.45)
                {
                    t=value=field=transitions=0;
                    next=period/2;
                    strength=error=0;
                }
                if (!high) markLength=0;
                return false;
            }
            if (!high) markLength=0;
            t+=4;
            if (last!=high)
            {
                error+=Math.Abs(t/(double)period-Math.Round(t/(double)period));
                transitions++;
            }
            if (t<next) return false;
            if ((field==0 && z>-.35) || (field==6 && z<.35) || Math.Abs(z)<.25)
            {
                Score=Math.Max(0,Score-1.3);
                if (Score==0) Pending.Clear();
                t=-1;
                return false;
            }
            strength+=Math.Abs(z);
            if (field is >0 and <6 && high) value|=1<<(field-1);
            field++;
            next+=period;
            if (field<7) return false;
            t=-1;
            double consistency=strength/7-2*error/Math.Max(transitions,1);
            if (consistency<.58)
            {
                Score=Math.Max(0,Score-1);
                if (Score==0) Pending.Clear();
                return false;
            }
            idle=0;
            Score=Math.Min(9,Score+consistency);
            if (value==27 || value==31) figures=value==27;
            else if (value!=0 && Pending.Length<80) Pending.Append((figures ? Figures : Letters)[value]);
            return true;
        }
    }
}
