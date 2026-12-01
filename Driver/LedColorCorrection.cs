namespace Driver;

// Screen colours vs keyboard LEDs. A colour picked on screen is sRGB: the
// monitor applies a ~2.2 gamma curve, so 0x80 shows as about 22% light. The
// keyboard firmware has no gamma table (checked: no 256-entry ramp anywhere
// in the A75 Ultra image, which shares the A75 Pro LED engine) and drives the
// LED PWM linearly, so the same 0x80 comes out at 50%. Mixed colours wash out
// toward white/pastel (pink turns lavender, orange turns yellow) and dark
// shades come out far too bright.
//
// ToLed decodes sRGB to linear light before the colour goes on the wire, so
// the LED's light output matches what the screen shows. Pure primaries,
// secondaries, white and black are unchanged.
public static class LedColorCorrection
{
    private static readonly byte[] Table = BuildTable();

    private static byte[] BuildTable()
    {
        var t = new byte[256];
        for (int i = 0; i < 256; i++)
        {
            double c = i / 255.0;
            double lin = c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
            int v = (int)Math.Round(lin * 255.0);
            // A channel the user set stays at least faintly on.
            if (i > 0 && v == 0) v = 1;
            t[i] = (byte)v;
        }
        return t;
    }

    public static byte ToLed(byte srgb) => Table[srgb];

    // Returns a corrected copy of a packed R,G,B,R,G,B... buffer.
    public static byte[] ToLed(byte[] srgbTriples)
    {
        var o = new byte[srgbTriples.Length];
        for (int i = 0; i < o.Length; i++) o[i] = Table[srgbTriples[i]];
        return o;
    }
}
