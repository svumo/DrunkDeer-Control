namespace WpfApp.Components.Lighting;

// Approximate on-screen previews of the firmware's preset effects, so the
// Lighting tab keyboard shows roughly what the real one is doing. These are
// drawn from the effect names; the firmware's exact patterns, timings and
// colours differ.
public static class LightingEffectPreview
{
    // Effects that are rainbow by nature and ignore the colour pick.
    private static bool IsRainbow(byte code) => code is 1 or 2 or 3 or 6 or 11;

    // Static effects need one frame, not an animation.
    public static bool IsAnimated(byte code) => code is not (0 or 8);

    // Firmware speed->period tables (ticks per animation step), indexed by the
    // 0..9 speed byte. Extracted from the A75 Ultra firmware effect initialisers
    // (Breath = FUN_00028974, Surf = FUN_00028464); higher speed = smaller
    // period = faster.
    private static readonly int[] BreathPeriod = { 18, 15, 12, 10, 8, 6, 5, 4, 3, 2 };
    private static readonly int[] SurfPeriod   = { 20, 18, 16, 14, 12, 10, 8, 6, 4, 2 };

    public static (byte R, byte G, byte B) Color(
        byte code, double x, double y, int row, int keyIndex, int order, int count,
        double seconds, int speed, int brightness, (byte R, byte G, byte B) pick)
    {
        if (code == 0 || brightness <= 0) return (0, 0, 0);
        // Speed -> period, read out of the A75 Ultra firmware (same effect
        // engine as the A75 Pro). Each effect writes a "ticks per step" period
        // from a speed table; higher speed = smaller period = faster. The
        // mapping is inverse and non-linear (~9:1 across the slider), which the
        // old linear guess got wrong. Breath (effect 4) and Surf (effect 3)
        // tables are the firmware's exact values; other scrolls reuse Surf's.
        // Absolute seconds-per-unit is calibrated (the firmware's LED tick rate
        // isn't in the image), but the per-speed ratios are the real ones.
        int sp = Math.Clamp(speed, 0, 9);
        double period = (code == 4 ? BreathPeriod : SurfPeriod)[sp];
        // cycles per second = 1 / (period * seconds-per-tick-unit)
        double secPerUnit = code == 4 ? 0.42 : 0.16;
        double rate = 1.0 / (period * secPerUnit);
        double p = seconds * rate;
        double cx = x - 0.5, cy = (y - 0.5) * 0.45; // board is ~2.2x wider than tall
        double d = Math.Sqrt(cx * cx + cy * cy) / 0.55; // 0 centre .. ~1 corners
        double hue = 0, v = 1;
        bool rainbow = IsRainbow(code);
        (double R, double G, double B) fixedColor = (pick.R / 255.0, pick.G / 255.0, pick.B / 255.0);

        switch (code)
        {
            case 1: // Rotate Marquee
                hue = Frac(Math.Atan2(cy, cx) / (2 * Math.PI) + p);
                break;
            case 2: // Wave Spectrum: a diagonal rainbow wave
                hue = Frac((x + y * 0.5) * 0.8 - p);
                break;
            case 3: // Surf to the right: the rainbow scrolls left to right
                hue = Frac(x - p);
                break;
            case 4: // Breath: fades fully out and back, easing at both ends
            {
                double s = Math.Sin(Math.PI * Frac(p));
                v = s * s;
                break;
            }
            case 5: // Center Surfing
                v = Band(Math.Abs(cx) * 2, Frac(p) * 1.3 - 0.15, 0.2);
                break;
            case 6: // Spectrum
                hue = Frac(p * 0.5);
                break;
            case 7: // Ripple
                v = Band(d, Frac(p) * 1.3 - 0.15, 0.16);
                break;
            case 8: // Always light
                break;
            case 9: // Light by press: a few keys flash and fade
            {
                double slot = Math.Floor(p * 2);
                v = Hash(keyIndex, (int)slot) < 0.1 ? 1 - Frac(p * 2) : 0;
                break;
            }
            case 10: // Serpentine to the center
                v = Band(Math.Abs(cx) * 2, 1.15 - Frac(p) * 1.3, 0.2);
                break;
            case 11: // Colorful fountain
                hue = Frac(d - p);
                break;
            case 12: // Laser Key: a streak per row
                v = Band(x, Frac(p + Hash(row, 7)) * 1.4 - 0.2, 0.08);
                break;
            case 13: // Glowing Fish
            {
                double fx = Frac(p * 0.6) * 1.4 - 0.2, fy = 0.5 + 0.35 * Math.Sin(2 * Math.PI * p);
                double dx = x - fx, dy = (y - fy) * 0.45;
                v = Math.Max(0, 1 - Math.Sqrt(dx * dx + dy * dy) / 0.16);
                break;
            }
            case 14: // Surfing Cross
            {
                double kx = 0.5 + 0.4 * Math.Sin(2 * Math.PI * p * 0.7), ky = 0.5 + 0.45 * Math.Cos(2 * Math.PI * p);
                v = Math.Max(Band(x, kx, 0.05), Band(y, ky, 0.12));
                break;
            }
            case 15: // Heart: a pulse from the centre
                v = Math.Max(0, 1 - d * 1.4) * (0.35 + 0.65 * (0.5 - 0.5 * Math.Cos(2 * Math.PI * p)));
                break;
            case 16: // Traffic
            {
                int phase = (int)(Frac(p * 0.5) * 3);
                fixedColor = phase switch { 0 => (1, 0, 0), 1 => (1, 0.75, 0), _ => (0, 1, 0) };
                break;
            }
            case 17: // Gluttonous Snake: head runs along the rows
            {
                double head = Frac(p * 0.25) * count;
                double behind = head - order;
                if (behind < 0) behind += count;
                v = behind < 8 ? 1 - behind / 8 : 0;
                break;
            }
            case 18: // Raindrops
                v = Math.Max(0, 1 - Frac(p * 0.8 + Hash(keyIndex, 3)) * 4);
                break;
        }

        var (r, g, b) = rainbow ? Hsv(hue) : fixedColor;
        double scale = v * (0.25 + 0.75 * Math.Clamp(brightness, 0, 9) / 9.0);
        return ((byte)(r * scale * 255), (byte)(g * scale * 255), (byte)(b * scale * 255));
    }

    private static double Frac(double v) => v - Math.Floor(v);

    private static double Band(double at, double centre, double width)
        => Math.Max(0, 1 - Math.Abs(at - centre) / width);

    private static double Hash(int a, int b)
    {
        unchecked
        {
            uint h = (uint)(a * 374761393 + b * 668265263);
            h = (h ^ (h >> 13)) * 1274126177;
            return (h ^ (h >> 16)) / (double)uint.MaxValue;
        }
    }

    private static (double R, double G, double B) Hsv(double h)
    {
        double i = Math.Floor(h * 6), f = h * 6 - i, q = 1 - f;
        return ((int)i % 6) switch
        {
            0 => (1, f, 0),
            1 => (q, 1, 0),
            2 => (0, 1, f),
            3 => (0, q, 1),
            4 => (f, 0, 1),
            _ => (1, 0, q),
        };
    }
}
