using SuperDecoder;
using System.Text;

// Fixed seed for reproducible comparisons. Scores include extra and missing letters.
internal sealed class MorseSweep : ISink
{
    private readonly StringBuilder received = new();
    public void Detect(Mode mode,double confidence) { }
    public void Line(Mode mode,int y,int height,ReadOnlySpan<int> pixels) { }
    public void Text(Mode mode,string text) => received.Append(text);
    private const string Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789";
    private static readonly string[] Morse = (".- -... -.-. -.. . ..-. --. .... .. .--- -.- .-.. -- -. --- .--. --.- .-. ... - ..- ...- .-- -..- -.-- --.. " +
        "----- .---- ..--- ...-- ....- ..... -.... --... ---.. ----.").Split(' ');
    private const string Test = "CQ CQ DE TEST 73";
    private static float[] Key(int wpm,int pitch,double noise)
    {
        var s=new Signals(noise:noise);
        var rng=new Random(389);
        double dot=1200.0/wpm;
        double Duration(int n) => n*dot*(.94+.12*rng.NextDouble());
        s.Tone(0,500);
        foreach (char c in Test)
        {
            if (c==' ') { s.Tone(0,Duration(4)); continue; }
            foreach (char symbol in Morse[Alphabet.IndexOf(c)])
            {
                s.Tone(pitch,Duration(symbol=='.'?1:3));
                s.Tone(0,Duration(1));
            }
            s.Tone(0,Duration(2));
        }
        s.Tone(0,600);
        return s.Samples();
    }
    private static int Distance(string a,string b)
    {
        int[] scores=Enumerable.Range(0,b.Length+1).ToArray();
        foreach(char c in a)
        {
            int prev=scores[0]++;
            for(int j=1;j<=b.Length;j++)
            {
                int old=scores[j];
                scores[j]=Math.Min(prev+(c==b[j-1]?0:1),1+Math.Min(scores[j],scores[j-1]));
                prev=old;
            }
        }
        return scores[^1];
    }
    internal static int Run()
    {
        int exact=0,errors=0,count=0;
        foreach(int speed in new[]{8,12,18,25,30,35})
        foreach(int pitch in new[]{430,700,1060})
        foreach(double noise in new[]{.03,.16})
        {
            var sink=new MorseSweep();
            var cw=new CwDecoder(Mode.CW,Quality.Balanced,sink);
            foreach(var chunk in Key(speed,pitch,noise).Chunk(487)) cw.Push(chunk);
            cw.Flush();
            string msg=sink.received.ToString().Trim();
            if(msg==Test) exact++;
            else Console.WriteLine($"CW sweep {speed}wpm {pitch}Hz {noise} noise => [{msg}]");
            errors+=Distance(Test,msg);
            count++;
        }
        Console.WriteLine($"CW sweep: exact {exact}/{count}, edits {errors}/{count*Test.Length}");
        return exact;
    }
}
