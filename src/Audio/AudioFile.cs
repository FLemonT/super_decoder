using System.Buffers.Binary;

namespace SuperDecoder;

internal static class AudioFile
{
    private readonly record struct Format(int Rate,int Channels,int Bits,bool Float,long Bytes)
    {
        internal int Align => Channels*(Bits/8);
    }

    private static InvalidDataException Invalid() => new("Invalid or unsupported audio file / 音频格式无效或不支持");

    // Explicit chunk bounds, including RIFF padding. No allocations based on file-provided lengths.
    private static Format ParseWave(BinaryReader reader, CancellationToken token)
    {
        var stream=reader.BaseStream;
        if (reader.ReadUInt32()!=0x46464952) throw Invalid();
        long end=8L+reader.ReadUInt32();
        if (end>stream.Length || reader.ReadUInt32()!=0x45564157) throw Invalid();
        Format format=default;
        long start=-1, bytes=0;
        while (stream.Position+8<=end)
        {
            token.ThrowIfCancellationRequested();
            uint tag=reader.ReadUInt32(), length=reader.ReadUInt32();
            long next=stream.Position+length;
            if (next>end) throw Invalid();
            if (tag==0x20746d66)
            {
                if (length<16) throw Invalid();
                int encoding=reader.ReadUInt16(), channels=reader.ReadUInt16(), rate=reader.ReadInt32();
                reader.ReadUInt32();
                int align=reader.ReadUInt16(), bits=reader.ReadUInt16();
                if (encoding==65534)
                {
                    if (length<40 || reader.ReadUInt16()<22) throw Invalid();
                    reader.ReadUInt16();
                    reader.ReadUInt32();
                    Guid subtype=new(reader.ReadBytes(16));
                    encoding=subtype==new Guid("00000001-0000-0010-8000-00aa00389b71") ? 1 :
                        subtype==new Guid("00000003-0000-0010-8000-00aa00389b71") ? 3 : 0;
                }
                if (channels is not (1 or 2) || bits is not (8 or 16 or 24 or 32) ||
                    encoding is not (1 or 3) || encoding==3 && bits!=32) throw Invalid();
                format=new(rate,channels,bits,encoding==3,0);
                if (format.Align!=align) throw Invalid();
            }
            else if (tag==0x61746164 && start<0)
            {
                start=stream.Position;
                bytes=length;
            }
            if (start>=0 && format.Rate>0) break;
            stream.Position=next+(length&1);
        }
        if (start<0 || format.Rate==0) throw Invalid();
        stream.Position=start;
        return format with { Bytes=bytes };
    }

    private static float Sample(ReadOnlySpan<byte> src,Format f)
    {
        if (f.Float)
        {
            float value=BinaryPrimitives.ReadSingleLittleEndian(src);
            return float.IsFinite(value) ? Math.Clamp(value,-16f,16f) : 0;
        }
        return f.Bits switch
        {
            8 => (src[0]-128)*(1f/128),
            16 => BinaryPrimitives.ReadInt16LittleEndian(src)*(1f/32768),
            24 => (src[0]+(src[1]<<8)+((sbyte)src[2]<<16))*(1f/8388608),
            _ => BinaryPrimitives.ReadInt32LittleEndian(src)*(1f/2147483648)
        };
    }

    public static void Decode(string path,InputKind kind,int sampleRate,IDecoder target,Action<double> progress,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var stream=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read,65536,FileOptions.SequentialScan);
        using var reader=new BinaryReader(stream);
        bool iq=kind is >=InputKind.IQ16Fm and <=InputKind.IQ16Lsb;
        bool fp=kind is InputKind.Float32 or InputKind.IQFloatFm;
        Format f=kind==InputKind.Wav ? ParseWave(reader,token) :
            new(sampleRate,iq ? 2 : 1,fp ? 32 : kind==InputKind.IQ8Fm ? 8 : 16,fp,stream.Length);
        if (f.Bytes==0 || f.Bytes%f.Align!=0 || f.Rate<8000 || f.Rate>(iq?2400000:384000)) throw Invalid();

        // IQ rates can be much higher than the channel bandwidth. Filter before every 2:1 reduction.
        int rate=f.Rate;
        List<(HalfBandDecimator I,HalfBandDecimator Q)> stages=[];
        while (iq && rate>64000 && rate%2==0)
        {
            stages.Add((new(rate>=160000),new(rate>=160000)));
            rate/=2;
        }
        var converter=new AudioConverter(rate,target);
        var demod=new ChannelDetector(kind,rate);
        const int block=4096;
        byte[] raw=new byte[block*f.Align];
        float[] i=new float[block],q=new float[block];
        long left=f.Bytes;
        while (left>0)
        {
            token.ThrowIfCancellationRequested();
            int count=(int)Math.Min(left,raw.Length);
            stream.ReadExactly(raw.AsSpan(0,count));
            int frames=count/f.Align;
            for (int j=0;j<frames;j++)
            {
                var src=raw.AsSpan(j*f.Align);
                i[j]=Sample(src,f);
                if (f.Channels==1) continue;
                float right=Sample(src[(f.Bits/8)..],f);
                if (iq) q[j]=right;
                else i[j]=(i[j]+right)*.5f;
            }
            for (int k=0;k<stages.Count;k++)
            {
                var stage=stages[k];
                int n=stage.I.Process(i.AsSpan(0,frames),i);
                stage.Q.Process(q.AsSpan(0,frames),q);
                frames=n;
            }
            if (iq) demod.Apply(i,q,frames);
            converter.Push(i.AsSpan(0,frames));
            left-=count;
            progress(1-left/(double)f.Bytes);
        }
        for(int k=0;k<stages.Count;k++)
        {
            int frames=stages[k].I.Flush(i);
            stages[k].Q.Flush(q);
            for(int j=k+1;j<stages.Count;j++)
            {
                stages[j].Q.Process(q.AsSpan(0,frames),q);
                frames=stages[j].I.Process(i.AsSpan(0,frames),i);
            }
            demod.Apply(i,q,frames);
            converter.Push(i.AsSpan(0,frames));
        }
        converter.Flush();
    }

    private sealed class ChannelDetector(InputKind kind,int rate)
    {
        private double prevI,prevQ,dc;
        private readonly double alpha=1-Math.Exp(-2*Math.PI*30/rate);
        private const int Mid=95;
        private readonly float[] historyI=new float[256], historyQ=new float[256];
        private static readonly float[] Taps=Enumerable.Range(0,Mid+1)
            .Select(k=>k%2==0 ? 0 : (float)((1+Math.Cos(Math.PI*k/(Mid+1)))/(Math.PI*k))).ToArray();
        private int pos;
        public void Apply(float[] i,float[] q,int frames)
        {
            for(int j=0;j<frames;j++)
            {
                float x=i[j], y=q[j];
                if (kind is InputKind.IQ16Usb or InputKind.IQ16Lsb)
                {
                    // Positive-frequency complex tones use Q = sin(wt). H{sin} = -cos.
                    historyI[pos]=x; historyQ[pos]=y;
                    int center=pos-Mid;
                    float h=0;
                    for(int k=1;k<=Mid;k+=2)
                        h+=Taps[k]*(historyQ[(center-k)&255]-historyQ[(center+k)&255]);
                    i[j]=.5f*(historyI[center&255]+(kind==InputKind.IQ16Usb ? -h : h));
                    pos=(pos+1)&255;
                }
                else
                {
                    double angle=Math.Atan2(y*prevI-x*prevQ,x*prevI+y*prevQ);
                    prevI=x; prevQ=y;
                    dc+=alpha*(angle-dc);
                    i[j]=(float)(angle-dc);
                }
            }
        }
    }
}
