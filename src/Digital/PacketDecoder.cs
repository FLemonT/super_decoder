using System.Text;

namespace SuperDecoder;

// Bell 202. A matched pair of single-symbol filters runs once per input sample.
// Ten timing hypotheses share the discriminant. Only valid HDLC frames reach the UI.
internal sealed class PacketDecoder : IDecoder
{
    private readonly ISink sink;
    private readonly Framer[] phases;
    private readonly double[] delay = new double[10];
    private readonly double[] lo = Kernel(1200), hi = Kernel(2200);
    private int pos;
    private long clock, lastFrame = -100;

    public PacketDecoder(Mode mode, Quality quality, ISink sink)
    {
        this.sink = sink;
        phases = Enumerable.Range(0,10).Select(_ => new Framer(this)).ToArray();
    }

    private static double[] Kernel(int frequency)
    {
        var taps = new double[20];
        for (int j=0;j<10;j++)
            (taps[j+10],taps[j]) = Math.SinCos(2*Math.PI*frequency*j/12000);
        return taps;
    }

    public void Push(ReadOnlySpan<float> samples)
    {
        foreach (float sample in samples)
        {
            delay[pos] = sample;
            if (++pos == 10) pos = 0;
            double a=0,b=0,c=0,d=0;
            int p=pos;
            for (int k=0;k<10;k++)
            {
                double v=delay[p];
                if (++p == 10) p=0;
                a+=v*lo[k]; b+=v*lo[k+10]; c+=v*hi[k]; d+=v*hi[k+10];
            }
            clock++;
            phases[pos].Symbol(a*a+b*b > c*c+d*d);
        }
    }
    public void Flush() { }

    private sealed class Framer(PacketDecoder owner)
    {
        private readonly byte[] data = new byte[2048];
        private int length, ones, history;
        private bool previous, collecting;
        public void Symbol(bool mark)
        {
            bool bit=previous==mark;
            previous=mark;
            history=((history<<1)|(bit?1:0)) & 255;
            if (history==126)
            {
                // Opening zero and six ones of the closing flag have already been stored.
                if (collecting && length>=7 && (length-7)%8==0)
                    owner.Accept(data.AsSpan(0,(length-7)/8));
                collecting=true;
                ones=length=0;
                return;
            }
            if (!collecting) return;
            bool stuffed=!bit && ones==5;
            ones=bit ? ones+1 : 0;
            if (ones>=7 || length==data.Length*8) { collecting=false; return; }
            if (stuffed) return;
            if ((length&7)==0) data[length>>3]=0;
            if (bit) data[length>>3]|=(byte)(1<<(length&7));
            length++;
        }
    }

    private void Accept(ReadOnlySpan<byte> data)
    {
        if (data.Length<17 || clock-lastFrame<40) return;
        int fcs=0xffff;
        foreach (byte value in data)
        {
            fcs^=value;
            for (int k=0;k<8;k++) fcs=(fcs>>1)^((fcs&1)!=0 ? 0x8408 : 0);
        }
        if (fcs!=0xf0b8) return;
        data=data[..^2];
        List<string> route=[];
        do
        {
            if (data.Length<8 || route.Count>=10) return;
            var call=new StringBuilder(9);
            foreach (byte ch in data[..6]) if (ch!=64) call.Append((char)(ch>>1));
            int ssid=(data[6]>>1)&15;
            if (ssid!=0) call.Append('-').Append(ssid);
            route.Add(call.ToString());
            bool end=(data[6]&1)!=0;
            data=data[7..];
            if (end) break;
        } while (true);
        if (route.Count<2 || data.Length<1) return;
        lastFrame=clock;
        string path=route[1]+">"+route[0];
        for (int i=2;i<route.Count;i++) path+=","+route[i];
        string payload=data.Length>=2 && (data[0]&0xef)==3 && data[1]==0xf0
            ? Encoding.UTF8.GetString(data[2..]) : Convert.ToHexString(data);
        sink.Detect(Mode.Ax25,1);
        sink.Text(Mode.Ax25,path+":"+payload+"\r\n");
    }
}
