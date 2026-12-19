using System.Text;

internal sealed class Signals(double stretch = 1, double noise = .01, int rate = 12000)
{
    private readonly List<float> data = [];
    private readonly Random random = new(42);
    private double phase, clock;
    private int polarity = 1;
    public void Tone(double hz, double ms)
    {
        clock += ms * rate / 1000 * stretch;
        int end = (int)Math.Round(clock);
        for (; data.Count < end; )
        {
            phase += 2 * Math.PI * hz / rate;
            data.Add((float)((hz == 0 ? 0 : .55 * polarity * Math.Sin(phase)) + (random.NextDouble() * 2 - 1) * noise));
        }
    }
    public float[] Samples() => data.ToArray();
    public void Vis(int id, bool badParity = false)
    {
        Tone(1900,300); Tone(1200,10); Tone(1900,300); Tone(1200,30);
        int parity = badParity ? 1 : 0;
        for (int i=0; i<7; i++)
        {
            int bit = (id >> i) & 1;
            parity ^= bit;
            Tone(bit == 1 ? 1100 : 1300,30);
        }
        Tone(parity == 1 ? 1100 : 1300,30); Tone(1200,30);
    }
    public void Martin(int lines, bool skip = false, bool second = false)
    {
        double scan = second ? 73.216 : 146.432;
        for (int y=0; y<lines; y++)
        {
            Tone(skip && y == 6 ? 1500 : 1200,4.862);
            Tone(1500,.572); Tone(1500,scan); Tone(1500,.572); Tone(1500,scan); Tone(1500,.572);
            Tone(1500,scan/2); Tone(2300,scan/2); Tone(1500,.572);
        }
    }
    public void Bars()
    {
        Vis(44);
        int[] colors=[0xffffff,0xffff00,0x00ffff,0x00ff00,0xff00ff,0xff0000,0x0000ff,0x000000];
        int[] shifts=[8,0,16];
        for(int row=0;row<256;row++)
        {
            Tone(1200,4.862); Tone(1500,.572);
            foreach (int shift in shifts)
            {
                for(int col=0;col<8;col++)
                {
                    int value=row<184 ? (colors[col]>>shift)&255 : row<208 ? (colors[7-col]>>shift)&255 : col*36;
                    Tone(1500+800*value/255.0,146.432/8);
                }
                Tone(1500,.572);
            }
        }
    }
    public void Robot(int lines)
    {
        for (int y=0; y<lines; y++)
        {
            Tone(1200,9); Tone(1500,3); Tone(2000,88);
            Tone(y%2 == 0 ? 1500 : 2300,4.5); Tone(1900,1.5); Tone(1900,44);
        }
    }
    public void Robot72()
    {
        for (int y=0; y<12; y++)
        {
            Tone(1200,9); Tone(1500,3); Tone(2000,138);
            Tone(1500,4.5); Tone(1900,1.5); Tone(1900,69);
            Tone(2300,4.5); Tone(1900,1.5); Tone(1900,69);
        }
    }
    public void Scottie(double scan)
    {
        Tone(1200,9);
        for (int y=0; y<12; y++)
        {
            Tone(1500,1.5); Tone(1900,scan); Tone(1500,1.5); Tone(1650,scan);
            Tone(1200,9); Tone(1500,1.5); Tone(2300,scan);
        }
    }
    public void Pd(int width,double pixelMs)
    {
        double scan=width*pixelMs;
        for (int y=0; y<12; y++)
        {
            Tone(1200,20); Tone(1500,2.08); Tone(1750,scan);
            Tone(1900,scan); Tone(1900,scan); Tone(2150,scan);
        }
    }
    public void Fax(int lpm, bool phaseBars)
    {
        double line = 60000.0 / lpm;
        if (phaseBars)
        {
            for (int i=0; i<12; i++) { Tone(2300,.05*line); Tone(1500,.95*line); }
        }
        for (int i=0; i<32; i++)
        {
            Tone(1500,.045*line); Tone(2300,.2*line); Tone(1750,.12*line);
            Tone(2250,.15*line); Tone(2010+i*4,.24*line); Tone(2300,.245*line);
        }
    }
    public void Navtex(string text, int phasingPairs = 8, double offsetHz = 0, int damageSlot = -1, int damageBit = 0)
    {
        const string phasing1 = "0000111";
        const string phasing2 = "1001100";
        var letters = new Dictionary<char, string>
        {
            ['A'] = "0001110", ['B'] = "1011000", ['C'] = "0100011", ['D'] = "0011010",
            ['E'] = "1001010", ['F'] = "0010011", ['G'] = "0101001", ['H'] = "0110100",
            ['I'] = "0100110", ['J'] = "0001011", ['K'] = "1000011", ['L'] = "0101100",
            ['M'] = "0110001", ['N'] = "0110010", ['O'] = "0111000", ['P'] = "0100101",
            ['Q'] = "1000101", ['R'] = "0101010", ['S'] = "0010110", ['T'] = "1101000",
            ['U'] = "1000110", ['V'] = "1100001", ['W'] = "0001101", ['X'] = "1010001",
            ['Y'] = "0010101", ['Z'] = "0011100"
        };
        var figures = new Dictionary<char, string>
        {
            ['-'] = "0001110", ['?'] = "1011000", [':'] = "0100011", ['3'] = "1001010",
            ['8'] = "0100110", ['('] = "1000011", [')'] = "0101100", ['.'] = "0110001",
            [','] = "0110010", ['9'] = "0111000", ['0'] = "0100101", ['1'] = "1000101",
            ['4'] = "0101010", ['\''] = "0010110", ['5'] = "1101000", ['7'] = "1000110",
            ['='] = "1100001", ['2'] = "0001101", ['/'] = "1010001", ['6'] = "0010101",
            ['+'] = "0011100"
        };
        const string ltrs = "1010010", figs = "1001001", space = "1100010";
        const string cr = "1110000", lf = "1100100";
        var traffic = new List<string>();
        bool figMode = false;
        traffic.Add(ltrs);
        foreach (char raw in text.ToUpperInvariant())
        {
            if (raw == '\n') { traffic.Add(cr); traffic.Add(lf); continue; }
            if (raw == ' ') { traffic.Add(space); continue; }
            if (letters.TryGetValue(raw, out string? lc))
            {
                if (figMode) { traffic.Add(ltrs); figMode = false; }
                traffic.Add(lc);
            }
            else if (figures.TryGetValue(raw, out string? fc))
            {
                if (!figMode) { traffic.Add(figs); figMode = true; }
                traffic.Add(fc);
            }
        }

        var dx = new List<string>();
        for (int i = 0; i < phasingPairs; i++) dx.Add(phasing2);
        dx.AddRange(traffic);
        dx.Add(phasing1); dx.Add(phasing1); dx.Add(phasing1);

        var slots = new List<string>();
        for (int k = 0; k < dx.Count; k++)
        {
            slots.Add(dx[k]);
            string rx = k >= 2 ? dx[k - 2] : phasing1;
            if (rx == phasing2) rx = phasing1;
            slots.Add(rx);
        }

        if (damageSlot >= 0 && damageSlot < slots.Count)
        {
            var chars = slots[damageSlot].ToCharArray();
            int bitIndex = Math.Clamp(damageBit, 0, 6);
            chars[bitIndex] = chars[bitIndex] == '1' ? '0' : '1';
            slots[damageSlot] = new string(chars);
        }

        foreach (string word in slots)
        foreach (char bit in word)
            Tone((bit == '1' ? 1615.0 : 1785.0) + offsetHz, 10.0);
    }
    public void FaxRaster(int lpm, int lines, bool phaseBars = true, double bandSwing = 260)
    {
        double line = 60000.0 / lpm;
        if (phaseBars)
        {
            for (int i = 0; i < 8; i++) { Tone(2300, .05 * line); Tone(1500, .95 * line); }
        }
        for (int y = 0; y < lines; y++)
        {
            // Stationary black margin + fixed vertical bars, with a gently varying
            // mid-line tonal band so rows are not merely identical copies.
            Tone(1500, .045 * line);
            Tone(2300, .135 * line);
            Tone(1500, .045 * line);
            Tone(2300, .255 * line);
            Tone(1900 + bandSwing * Math.Sin(y * 0.37), .12 * line);
            Tone(2300, .08 * line);
            Tone(1500, .03 * line);
            Tone(2300, .26 * line);
            Tone(1500, .03 * line);
        }
    }
    public void Rtty(double baud, bool inverted = false, string? message = null, int markHz=2125, int spaceHz=2295)
    {
        double symbol = 1000 / baud;
        void Bit(bool mark, double duration=1) => Tone(mark ^ inverted ? markHz : spaceHz, symbol*duration);
        Bit(true,20);
        const string alphabet="\0E\nA SIU\rDRJNFCKTZLWHYPQOBG\0MXV\0";
        int[] codes = message == null ? [31,20,1,18,18,24,4] : [31,..message.Select(c=>alphabet.IndexOf(c))];
        for (int i=0; i<(message==null ? 5 : 1); i++)
        foreach (int c in codes)
        {
            Bit(false);
            for (int j=0; j<5; j++) Bit((c & (1<<j)) != 0);
            Bit(true,1.5);
        }
        Bit(true,10);
    }
    public void Morse(int pitch, int wpm)
    {
        double dot = 1200.0 / wpm;
        Tone(0,500);
        for (int i=0; i<4; i++)
        {
            foreach (string letter in new[] {"...", "---", "..."})
            {
                foreach (char c in letter) { Tone(pitch,c=='.' ? dot : dot*3); Tone(0,dot); }
                Tone(0,2*dot);
            }
            Tone(0,4*dot);
        }
    }
    public void Psk(double baud, int offset=0)
    {
        string bits = new string('0',50) + string.Concat(Enumerable.Repeat("101001100101110010100100",8)) + new string('0',20);
        foreach (char bit in bits)
        {
            if (bit == '0') polarity = -polarity;
            Tone(1000+offset,1000/baud);
        }
    }
    public void Packet(bool corrupt)
    {
        List<byte> bytes = [];
        foreach (string address in new[] {"APRS  ", "N0CALL"})
        {
            foreach (char c in address) bytes.Add((byte)(c<<1));
            bytes.Add((byte)(address.StartsWith('A') ? 0x60 : 0x61));
        }
        bytes.AddRange(new byte[] {3,240});
        bytes.AddRange(Encoding.ASCII.GetBytes("HELLO ~ 123"));
        int crc=65535;
        foreach (byte b in bytes)
        {
            crc ^= b;
            for (int i=0;i<8;i++) crc=(crc>>1)^((crc&1)==1 ? 0x8408 : 0);
        }
        bytes.Add((byte)~crc); bytes.Add((byte)(~crc>>8));
        if (corrupt) bytes[16] ^= 1;
        bool mark = true;
        int run=0;
        void Symbol(bool bit)
        {
            if (!bit) mark = !mark;
            Tone(mark ? 1200 : 2200,1000.0/1200);
        }
        void Byte(byte b,bool stuff)
        {
            for (int i=0;i<8;i++)
            {
                bool bit = (b & (1<<i)) != 0;
                Symbol(bit);
                run = bit ? run+1 : 0;
                if (stuff && run == 5) { Symbol(false); run=0; }
            }
        }
        for (int i=0;i<32;i++) Byte(126,false);
        foreach (byte b in bytes) Byte(b,true);
        for (int i=0;i<6;i++) Byte(126,false);
    }
}
