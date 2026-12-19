using SuperDecoder;

internal static class DigitalModeChecks
{
    public static void Run(Action<bool, string> check)
    {
        NavtexChecks(check);
        PskRateChecks(check);
    }

    private static Snapshot Decode(Mode mode, float[] audio)
    {
        var results = new Results(mode);
        var bank = new Bank(mode, Quality.Balanced, results);
        int pos = 0;
        var rand = new Random(23);
        while (pos < audio.Length)
        {
            int block = Math.Min(rand.Next(64, 1700), audio.Length - pos);
            bank.Push(audio.AsSpan(pos, block));
            pos += block;
        }

        bank.Flush();
        return results.Read(14230000, "USB", "Test", 0, 0, 1, null, false, false, []);
    }

    private static void NavtexChecks(Action<bool, string> check)
    {
        const string message = "ZCZC QA01 TEST NAVTEX MESSAGE 12345 NNNN";
        var direct = new Signals(noise: .012);
        direct.Navtex(message);
        var nav = Decode(Mode.Navtex, direct.Samples());
        check(nav.Mode == Mode.Navtex && nav.Text.Contains("ZCZC") && nav.Text.Contains("QA01") &&
              nav.Text.Contains("NAVTEX MESSAGE 12345") && nav.Text.Contains("NNNN") &&
              nav.CanSave,
            $"NAVTEX direct decode ({nav.Mode}): {nav.Text.Replace("\n", " | ")}");

        var auto = new Signals(noise: .02);
        auto.Navtex(message, phasingPairs: 10);
        var autoSnap = Decode(Mode.Auto, auto.Samples());
        check(autoSnap.Mode == Mode.Navtex && autoSnap.Text.Contains("TEST NAVTEX MESSAGE 12345"),
            $"NAVTEX global Auto lock ({autoSnap.Mode}): {autoSnap.Text.Replace("\n", " | ")}");

        var offset = new Signals(noise: .015);
        offset.Navtex(message, offsetHz: 90);
        var offsetSnap = Decode(Mode.Navtex, offset.Samples());
        check(offsetSnap.Mode == Mode.Navtex && offsetSnap.Text.Contains("TEST NAVTEX MESSAGE 12345"),
            $"NAVTEX +90 Hz tuning offset ({offsetSnap.Mode}): {offsetSnap.Text.Replace("\n", " | ")}");

        var negativeOffset = new Signals(noise: .015);
        negativeOffset.Navtex(message, offsetHz: -110);
        var negativeSnap = Decode(Mode.Navtex, negativeOffset.Samples());
        check(negativeSnap.Mode == Mode.Navtex && negativeSnap.Text.Contains("TEST NAVTEX MESSAGE 12345"),
            $"NAVTEX -110 Hz tuning offset ({negativeSnap.Mode}): {negativeSnap.Text.Replace("\n", " | ")}");

        var afterNoise = new Signals(noise: .02);
        afterNoise.Tone(0, 1500);
        afterNoise.Navtex(message, phasingPairs: 10);
        var afterNoiseSnap = Decode(Mode.Navtex, afterNoise.Samples());
        check(afterNoiseSnap.Mode == Mode.Navtex && afterNoiseSnap.Text.Contains("TEST NAVTEX MESSAGE 12345"),
            $"NAVTEX acquisition after leading noise ({afterNoiseSnap.Mode}): {afterNoiseSnap.Text.Replace("\n", " | ")}");

        // Corrupt a single bit of the DX copy (pair 9 = first 'Z'); RX copy two pairs later recovers it.
        var damagedDx = new Signals(noise: .01);
        damagedDx.Navtex(message, damageSlot: 2 * (8 + 1), damageBit: 2);
        var damagedDxSnap = Decode(Mode.Navtex, damagedDx.Samples());
        check(damagedDxSnap.Mode == Mode.Navtex &&
              damagedDxSnap.Text.Contains("ZCZC QA01 TEST NAVTEX MESSAGE 12345 NNNN"),
            $"NAVTEX DX-bit corruption recovered by RX copy: {damagedDxSnap.Text.Replace("\n", " | ")}");

        // Corrupt the RX copy of the first 'Z' (pair 11 RX slot = 2*11+1); the intact DX copy is used.
        var damagedRx = new Signals(noise: .01);
        damagedRx.Navtex(message, damageSlot: 2 * (8 + 3) + 1, damageBit: 4);
        var damagedRxSnap = Decode(Mode.Navtex, damagedRx.Samples());
        check(damagedRxSnap.Mode == Mode.Navtex &&
              damagedRxSnap.Text.Contains("ZCZC QA01 TEST NAVTEX MESSAGE 12345 NNNN"),
            $"NAVTEX RX-bit corruption keeps intact DX copy: {damagedRxSnap.Text.Replace("\n", " | ")}");
    }

    private static void PskRateChecks(Action<bool, string> check)
    {
        foreach ((Mode mode, double baud) in new[] { (Mode.Bpsk125, 125.0), (Mode.Bpsk250, 250.0) })
        {
            var direct = new Signals(noise: .012);
            direct.Psk(baud);
            var snap = Decode(mode, direct.Samples());
            check(snap.Mode == mode && snap.Text.Contains("test", StringComparison.OrdinalIgnoreCase),
                $"{mode} direct decode ({snap.Mode}): {snap.Text.Trim()}");
        }

        var auto125 = new Signals(noise: .012);
        auto125.Psk(125.0);
        var autoSnap = Decode(Mode.BpskAuto, auto125.Samples());
        check(autoSnap.Mode == Mode.Bpsk125 && autoSnap.Text.Contains("test", StringComparison.OrdinalIgnoreCase),
            $"BpskAuto locks Bpsk125 ({autoSnap.Mode}): {autoSnap.Text.Trim()}");

        var auto250 = new Signals(noise: .012);
        auto250.Psk(250.0);
        var autoSnap250 = Decode(Mode.BpskAuto, auto250.Samples());
        check(autoSnap250.Mode == Mode.Bpsk250 && autoSnap250.Text.Contains("test", StringComparison.OrdinalIgnoreCase),
            $"BpskAuto locks Bpsk250 ({autoSnap250.Mode}): {autoSnap250.Text.Trim()}");
    }
}
