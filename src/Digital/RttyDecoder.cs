using System.Runtime.CompilerServices;
using System.Text;
using static SuperDecoder.DigitalDsp;

namespace SuperDecoder;

// ITA2 asynchronous framing. Sliding quadrature sums span 8 ms, under one bit at 75 Bd.
// Each candidate re-synchronizes on the mark-to-space edge of every character.
// Streaming energy-normalized FFT histograms propose mark/space pairs at RTTY shifts;
// framing is validated on a bounded replay of recent audio before anything is emitted.
internal sealed class RttyDecoder : IDecoder
{
    private const int Window=96;
    private const int FftSize=512, FftHop=256;
    private const int HistoryCapacity=16384;
    private const double BinHz=SampleRate/FftSize;
    private const int MinBin=12, MaxBin=170;
    private const double HistDecay=.90, HistAlpha=.10;
    private const double OccThreshold=.022;
    private const double PeakMin=.020;
    private const double OccMin=.12;
    private const double PairBalance=.18;
    private const double TrackPeakMin=.015;
    private const double TrackOccMin=.06;
    private const int WarmupFrames=5;
    private const int ProposalStride=2;
    private const double AutoThreshold=4.6, ManualThreshold=1.7;
    private const int ProbeLength=6144;
    private const int ReplayAfterCommit=4096;
    private const int MaxReceivers=4;
    private const int MaxPeaks=6;
    private const int MatchHz=25;

    private readonly ISink sink;
    private readonly bool auto;
    private readonly (Mode id,int period)[] specs;
    private readonly Receiver[] receivers;
    private Candidate? winner;
    private Receiver? winnerRx;
    private bool committed;

    // Bounded raw audio history for pre-acquisition replay.
    private readonly float[] history=new float[HistoryCapacity];
    private int historyPos, historyCount;
    private long samplesSeen;

    // Streaming spectrum and normalized histograms.
    private readonly double[] fftRe=new double[FftSize], fftIm=new double[FftSize], fftWindow=new double[FftSize];
    private readonly double[] fftPow=new double[FftSize/2];
    private readonly double[] hist=new double[FftSize/2], occ=new double[FftSize/2];
    private readonly double[] smooth=new double[FftSize/2], peakWork=new double[FftSize/2];
    private int spectralFrames;

    private readonly int[] peakBins=new int[MaxPeaks];
    private readonly double[] peakFreq=new double[MaxPeaks], peakVal=new double[MaxPeaks], peakOcc=new double[MaxPeaks];
    private readonly int[] pairA=new int[16], pairB=new int[16];
    private readonly double[] pairScore=new double[16];

    // Scratch analyzer for short-window FSK transition statistics.
    private readonly double[] probeI1=new double[Window], probeQ1=new double[Window];
    private readonly double[] probeI2=new double[Window], probeQ2=new double[Window];
    private readonly double[] probeEnergy=new double[Window];
    private readonly double[] probeResidual=new double[3];
    private readonly int[] probeCount=new int[3], probeAligned=new int[3];

    public RttyDecoder(Mode mode, Quality quality, ISink sink)
    {
        this.sink=sink;
        auto=mode==Mode.Auto;
        if (auto)
            specs=[(Mode.Rtty45,264),(Mode.Rtty50,240),(Mode.Rtty75,160)];
        else if (mode is Mode.Rtty45 or Mode.Rtty50 or Mode.Rtty75)
            specs=[(mode,mode==Mode.Rtty75 ? 160 : mode==Mode.Rtty50 ? 240 : 264)];
        else
            specs=[];

        for (int i=0;i<FftSize;i++)
            fftWindow[i]=.5-.5*Math.Cos(TwoPi*i/(FftSize-1));

        receivers=new Receiver[MaxReceivers];
        for (int i=0;i<MaxReceivers;i++) receivers[i]=new Receiver(this,specs);
        receivers[0].Reset(2125,2295);
    }

    public void Push(ReadOnlySpan<float> samples)
    {
        foreach (float v in samples)
        {
            history[historyPos]=v;
            if (++historyPos==HistoryCapacity) historyPos=0;
            if (historyCount<HistoryCapacity) historyCount++;
            samplesSeen++;

            for (int i=0;i<MaxReceivers;i++)
            {
                Receiver r=receivers[i];
                if (r.Active) r.Push(v);
            }

            if (samplesSeen>=FftSize && ((samplesSeen-FftSize)&(FftHop-1))==0)
                SpectralFrame();
        }
    }

    private void SpectralFrame()
    {
        int start=historyPos-FftSize;
        if (start<0) start+=HistoryCapacity;
        double rawPower=0;
        for (int i=0;i<FftSize;i++)
        {
            int idx=start+i;
            if (idx>=HistoryCapacity) idx-=HistoryCapacity;
            double s=history[idx];
            rawPower+=s*s;
            fftRe[i]=s*fftWindow[i];
            fftIm[i]=0;
        }

        spectralFrames++;
        if (rawPower<=1e-12)
        {
            DecayHistogram();
            return;
        }

        Fft(fftRe,fftIm);
        double total=0;
        for (int k=MinBin;k<=MaxBin;k++)
        {
            double re=fftRe[k], im=fftIm[k];
            double p=re*re+im*im;
            fftPow[k]=p;
            total+=p;
        }
        if (total<=1e-18)
        {
            DecayHistogram();
            return;
        }

        for (int k=MinBin;k<=MaxBin;k++)
        {
            double p=fftPow[k]/total;
            hist[k]=hist[k]*HistDecay+p*HistAlpha;
            occ[k]=occ[k]*HistDecay+(p>OccThreshold ? HistAlpha : 0);
        }

        if (spectralFrames>=WarmupFrames && spectralFrames%ProposalStride==0)
            Evaluate();
    }

    private void DecayHistogram()
    {
        for (int k=MinBin;k<=MaxBin;k++)
        {
            hist[k]*=HistDecay;
            occ[k]*=HistDecay;
        }
    }

    private void Evaluate()
    {
        for (int k=MinBin;k<=MaxBin;k++)
            smooth[k]=.25*hist[k-1]+.5*hist[k]+.25*hist[k+1];

        UpdateTracking();
        if (winner!=null) return;
        FindProposals();
    }

    private void UpdateTracking()
    {
        for (int s=0;s<MaxReceivers;s++)
        {
            Receiver r=receivers[s];
            if (!r.Active) continue;
            bool track=r==winnerRx;
            if (!track)
            {
                for (int c=0;c<r.Candidates.Length;c++)
                {
                    if (r.Candidates[c].Score>.8)
                    {
                        track=true;
                        break;
                    }
                }
            }
            if (!track) continue;
            if (!FindNear(r.MarkHz,out double mf) || !FindNear(r.SpaceHz,out double sf)) continue;
            if (mf>=sf || Math.Abs((sf-mf)-(r.SpaceHz-r.MarkHz))>30) continue;

            double dm=Math.Clamp((mf-r.MarkHz)*.5,-8,8);
            double ds=Math.Clamp((sf-r.SpaceHz)*.5,-8,8);
            if (Math.Abs(dm)>1.0 || Math.Abs(ds)>1.0)
                r.SetFrequencies(r.MarkHz+dm,r.SpaceHz+ds);
        }
    }

    private bool FindNear(double expected,out double freq)
    {
        int center=(int)Math.Round(expected/BinHz);
        int lo=Math.Max(MinBin,center-4), hi=Math.Min(MaxBin,center+4);
        int best=-1;
        double bv=0;
        for (int k=lo;k<=hi;k++)
        {
            if (smooth[k]>bv)
            {
                bv=smooth[k];
                best=k;
            }
        }
        freq=expected;
        if (best<0 || bv<TrackPeakMin) return false;

        double o=0;
        for (int k=best-2;k<=best+2;k++)
            if (occ[k]>o) o=occ[k];
        if (o<TrackOccMin) return false;

        freq=RefineFrequency(best);
        return true;
    }

    private double RefineFrequency(int bin)
    {
        int p=bin;
        if (hist[p-1]>hist[p]) p--;
        if (hist[p+1]>hist[p]) p++;
        double sum=0, weighted=0;
        for (int k=p-2;k<=p+2;k++)
        {
            double w=hist[k];
            sum+=w;
            weighted+=w*k;
        }
        return sum>1e-15 ? weighted/sum*BinHz : bin*BinHz;
    }

    private void FindProposals()
    {
        for (int k=MinBin;k<=MaxBin;k++) peakWork[k]=smooth[k];

        int peakCount=0;
        for (int n=0;n<MaxPeaks;n++)
        {
            int best=-1;
            double bestVal=0;
            for (int k=MinBin;k<=MaxBin;k++)
            {
                if (peakWork[k]>bestVal)
                {
                    bestVal=peakWork[k];
                    best=k;
                }
            }
            if (best<0 || bestVal<PeakMin) break;
            peakBins[peakCount]=best;
            peakVal[peakCount]=bestVal;
            double o=0;
            for (int k=best-2;k<=best+2;k++)
                if (occ[k]>o) o=occ[k];
            peakOcc[peakCount]=o;
            peakFreq[peakCount]=RefineFrequency(best);
            peakCount++;

            int lo=Math.Max(MinBin,best-3), hi=Math.Min(MaxBin,best+3);
            for (int k=lo;k<=hi;k++) peakWork[k]=0;
        }
        if (peakCount<2) return;

        int pairCount=0;
        for (int i=0;i<peakCount;i++)
        for (int j=i+1;j<peakCount;j++)
        {
            double weak=Math.Min(peakVal[i],peakVal[j]);
            double strong=Math.Max(peakVal[i],peakVal[j]);
            if (weak<PeakMin || weak/strong<PairBalance) continue;
            if (Math.Min(peakOcc[i],peakOcc[j])<OccMin) continue;
            if (!ShiftMatches(Math.Abs(peakFreq[i]-peakFreq[j]))) continue;

            int loBin=Math.Min(peakBins[i],peakBins[j]), hiBin=Math.Max(peakBins[i],peakBins[j]);
            if (hiBin-loBin>4)
            {
                double valley=0;
                int count=0;
                for (int k=loBin+2;k<=hiBin-2;k++)
                {
                    valley+=smooth[k];
                    count++;
                }
                if (count>0 && valley/count>weak*.7) continue;
            }

            double score=weak*Math.Min(peakOcc[i],peakOcc[j]);
            int pos=pairCount;
            while (pos>0 && pairScore[pos-1]<score)
            {
                pairScore[pos]=pairScore[pos-1];
                pairA[pos]=pairA[pos-1];
                pairB[pos]=pairB[pos-1];
                pos--;
            }
            pairScore[pos]=score;
            pairA[pos]=i;
            pairB[pos]=j;
            pairCount++;
        }
        if (pairCount==0) return;

        int probes=0;
        for (int p=0;p<pairCount && probes<3;p++)
        {
            int i=pairA[p], j=pairB[p];
            double lo=Math.Min(peakFreq[i],peakFreq[j]);
            double hi=Math.Max(peakFreq[i],peakFreq[j]);
            if (MatchExisting(lo,hi)) continue;

            probes++;
            if (!CheckTransitions(lo,hi)) continue;

            int slot=-1;
            for (int s=1;s<MaxReceivers;s++)
            {
                if (!receivers[s].Active)
                {
                    slot=s;
                    break;
                }
            }
            if (slot<0)
            {
                long oldest=long.MaxValue;
                for (int s=1;s<MaxReceivers;s++)
                {
                    if (receivers[s]==winnerRx) continue;
                    if (receivers[s].LastUsed<oldest)
                    {
                        oldest=receivers[s].LastUsed;
                        slot=s;
                    }
                }
            }
            if (slot<0) break;

            Receiver r=receivers[slot];
            r.Reset(lo,hi);
            r.LastUsed=samplesSeen;
            Replay(r);
            break;
        }
    }

    private static bool ShiftMatches(double sep) =>
        Math.Abs(sep-170)<=12 || Math.Abs(sep-425)<=18 || Math.Abs(sep-850)<=26;

    private bool MatchExisting(double lo,double hi)
    {
        for (int i=0;i<MaxReceivers;i++)
        {
            Receiver r=receivers[i];
            if (r.Active && Math.Abs(r.MarkHz-lo)<=MatchHz && Math.Abs(r.SpaceHz-hi)<=MatchHz)
                return true;
        }
        return false;
    }

    private bool CheckTransitions(double lo,double hi)
    {
        int scanLen=Math.Min(historyCount,ProbeLength);
        if (scanLen<Window*4) return false;

        int nSpecs=specs.Length;
        for (int s=0;s<nSpecs;s++)
        {
            probeResidual[s]=0;
            probeCount[s]=0;
            probeAligned[s]=0;
        }
        Array.Clear(probeI1);
        Array.Clear(probeQ1);
        Array.Clear(probeI2);
        Array.Clear(probeQ2);
        Array.Clear(probeEnergy);

        Phasor pm=Phasor.Create(lo,SampleRate), ps=Phasor.Create(hi,SampleRate);
        double a=0,b=0,c=0,d=0,power=0;
        int index=0;
        bool high=false, haveLast=false;
        int lastTrans=0, transitions=0;
        int idx=historyPos-scanLen;
        if (idx<0) idx+=HistoryCapacity;

        for (int s=0;s<scanLen;s++)
        {
            double v=history[idx];
            if (++idx==HistoryCapacity) idx=0;

            pm.Next(out double x,out double y);
            ps.Next(out double u,out double w);
            a-=probeI1[index]; a+=probeI1[index]=v*x;
            b-=probeQ1[index]; b+=probeQ1[index]=v*y;
            c-=probeI2[index]; c+=probeI2[index]=v*u;
            d-=probeQ2[index]; d+=probeQ2[index]=v*w;
            power-=probeEnergy[index]; power+=probeEnergy[index]=v*v;
            if (++index==Window) index=0;
            if ((index&3)!=0) continue;

            double disc=power>1e-10 ? 2*(a*a+b*b-c*c-d*d)/(Window*power) : 0;
            bool last=high;
            if (disc>.10) high=true;
            else if (disc<-.10) high=false;
            if (s<Window || high==last) continue;

            if (haveLast)
            {
                int dt=s-lastTrans;
                for (int si=0;si<nSpecs;si++)
                {
                    double ratio=dt/(double)specs[si].period;
                    double multiple=Math.Round(ratio);
                    double residual=multiple>=1.0 ? Math.Abs(ratio-multiple) : .5;
                    probeResidual[si]+=residual;
                    probeCount[si]++;
                    if (residual<=.22) probeAligned[si]++;
                }
            }
            lastTrans=s;
            haveLast=true;
            transitions++;
        }

        if (transitions<4) return false;
        for (int si=0;si<nSpecs;si++)
        {
            int count=probeCount[si];
            if (count>=3 && probeAligned[si]/(double)count>=.60 && probeResidual[si]/count<=.20)
                return true;
        }
        return false;
    }

    private void Replay(Receiver r)
    {
        int count=historyCount;
        int limit=committed ? ReplayAfterCommit : HistoryCapacity;
        if (count>limit) count=limit;
        if (count<=0) return;

        int idx=historyPos-count;
        if (idx<0) idx+=HistoryCapacity;
        for (int n=0;n<count;n++)
        {
            r.Push(history[idx]);
            if (++idx==HistoryCapacity) idx=0;
        }
        r.LastUsed=samplesSeen;
    }

    private void Tick(Receiver r,double disc)
    {
        Candidate[] list=r.Candidates;
        for (int i=0;i<list.Length;i++)
        {
            Candidate rx=list[i];
            if (winner!=null && rx!=winner) continue;
            if (!rx.Tick(disc)) continue;
            if (winner==null && rx.Score>=(auto ? AutoThreshold : ManualThreshold) && rx.Pending.Length>0)
            {
                winner=rx;
                LockReceiver(r);
            }
            if (winner==rx) Publish(rx);
        }
        if (winner!=null && winner.Score<=0)
        {
            winner=null;
            winnerRx=null;
            ReactivateDefault();
        }
    }

    private void LockReceiver(Receiver r)
    {
        winnerRx=r;
        committed=true;
        for (int i=0;i<MaxReceivers;i++)
            if (receivers[i]!=r) receivers[i].Deactivate();
    }

    private void ReactivateDefault()
    {
        Receiver d=receivers[0];
        if (!d.Active)
        {
            d.Reset(2125,2295);
            d.LastUsed=samplesSeen;
        }
    }

    private void Publish(Candidate rx)
    {
        if (rx.Pending.Length==0) return;
        committed=true;
        sink.Detect(rx.Id,Math.Min(.98,.65+.05*rx.Score));
        sink.Text(rx.Id,rx.Pending.ToString());
        rx.Pending.Clear();
    }

    public void Flush()
    {
        if (winner!=null || auto) return;
        Candidate? best=null;
        for (int r=0;r<MaxReceivers;r++)
        {
            Receiver rx=receivers[r];
            if (!rx.Active) continue;
            for (int i=0;i<rx.Candidates.Length;i++)
            {
                Candidate c=rx.Candidates[i];
                if (best==null || c.Score>best.Score) best=c;
            }
        }
        if (best?.Score>.5) Publish(best);
    }

    private sealed class Receiver
    {
        private readonly RttyDecoder owner;
        private readonly double[] i1=new double[Window], q1=new double[Window];
        private readonly double[] i2=new double[Window], q2=new double[Window];
        private readonly double[] energy=new double[Window];
        private Phasor mark, space;
        private int index;
        private double a,b,c,d,power;

        public readonly Candidate[] Candidates;
        public double MarkHz, SpaceHz;
        public bool Active;
        public long LastUsed;

        public Receiver(RttyDecoder owner,(Mode id,int period)[] specs)
        {
            this.owner=owner;
            Candidates=new Candidate[specs.Length*2];
            int n=0;
            for (int i=0;i<specs.Length;i++)
            {
                Candidates[n++]=new Candidate(specs[i].id,specs[i].period,1);
                Candidates[n++]=new Candidate(specs[i].id,specs[i].period,-1);
            }
        }

        public void Reset(double lo,double hi)
        {
            MarkHz=lo;
            SpaceHz=hi;
            mark=Phasor.Create(lo,SampleRate);
            space=Phasor.Create(hi,SampleRate);
            Array.Clear(i1);
            Array.Clear(q1);
            Array.Clear(i2);
            Array.Clear(q2);
            Array.Clear(energy);
            index=0;
            a=b=c=d=power=0;
            for (int i=0;i<Candidates.Length;i++) Candidates[i].Reset();
            Active=true;
        }

        public void Deactivate() => Active=false;

        public void SetFrequencies(double lo,double hi)
        {
            MarkHz=lo;
            SpaceHz=hi;
            mark.SetFrequency(lo,SampleRate);
            space.SetFrequency(hi,SampleRate);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Push(float v)
        {
            mark.Next(out double x,out double y);
            space.Next(out double u,out double w);
            a-=i1[index]; a+=i1[index]=v*x;
            b-=q1[index]; b+=q1[index]=v*y;
            c-=i2[index]; c+=i2[index]=v*u;
            d-=q2[index]; d+=q2[index]=v*w;
            power-=energy[index]; power+=energy[index]=(double)v*v;
            if (++index==Window) index=0;
            if ((index&3)!=0) return;
            double disc=power>1e-10 ? 2*(a*a+b*b-c*c-d*d)/(Window*power) : 0;
            owner.Tick(this,disc);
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

        public void Reset()
        {
            Pending.Clear();
            Score=0;
            figures=false;
            high=false;
            t=-1;
            value=next=field=markLength=idle=0;
            strength=error=0;
            transitions=0;
        }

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
