namespace WpfApp.Components.Lighting;

// On-screen preview of the keyboard's preset effects. Drives
// LightingEffectSim (a port of the firmware's effect renderers) at the
// firmware's frame rate for the chosen speed, and fakes a key press every
// couple of seconds so press-triggered effects show something.
public static class LightingEffectPreview
{
    private const double PressEvery = 1.6, HoldFor = 0.35;

    private static LightingEffectSim? sim;
    private static (bool Ultra, byte Code, int Speed, int Colour) simKey;
    private static double simStart, lastSeconds = double.NaN;
    private static long framesDone;
    private static int pressesDone;
    private static readonly Random pressRng = new(7);
    private static int heldSlot = -1;
    private static double heldUntil;

    // Off (0) is black; Always light (2) is static. Everything else animates.
    public static bool IsAnimated(byte code) => code is not (0 or 2);

    public static (byte R, byte G, byte B) Color(
        byte code, double x, double y, int row, string keyCode, int keyIndex, int order, int count,
        double seconds, int speed, int brightness, int colourIndex)
    {
        if (code == 0 || brightness <= 0) return (0, 0, 0);
        if (seconds != lastSeconds)
            Advance((false, code, Math.Clamp(speed, 0, 9), colourIndex), seconds,
                () => new LightingEffectSim(code, colourIndex),
                LightingEffectSim.FrameSeconds(code, Math.Clamp(speed, 0, 9)), LightingEffectSim.IsReactive(code));
        return Scaled(keyCode, keyIndex, brightness);
    }

    // A75 Ultra (OEM gen-2): speedUi is the card's 1..5 slider; single is
    // the user colour, or null for colourful.
    public static (byte R, byte G, byte B) ColorUltra(
        byte code, string keyCode, int keyIndex, double seconds, int speedUi, int brightness, (byte R, byte G, byte B)? single)
    {
        if (code == 0 || brightness <= 0) return (0, 0, 0);
        int colour = single is { } c ? c.R << 16 | c.G << 8 | c.B : -1;
        if (seconds != lastSeconds)
            Advance((true, code, speedUi, colour), seconds,
                () => LightingEffectSim.ForUltra(code, single),
                LightingEffectSim.UltraFrameSeconds(code, speedUi), LightingEffectSim.UltraIsReactive(code));
        return Scaled(keyCode, keyIndex, brightness);
    }

    private static (byte R, byte G, byte B) Scaled(string keyCode, int keyIndex, int brightness)
    {
        if (sim is null || keyIndex < 0 || keyIndex >= 126) return (0, 0, 0);
        // The sim's grid has Home 36, PgUp 57, End 99 and the arrows at
        // 119..121. Layouts number these differently (the A75 Ultra's are one
        // lower, the A75 Pro's End is 100), so match the key, not just the slot.
        keyIndex = (keyCode, keyIndex) switch
        {
            ("home", 35) => 36,
            ("pgup", 56) => 57,
            ("left", 118) => 119,
            ("down", 119) => 120,
            ("right", 120) => 121,
            (_, 100) => 99,
            _ => keyIndex,
        };

        // Firmware brightness: level n shows at (n+1)/10 for n >= 1.
        double scale = Math.Clamp(brightness, 1, 9) / 10.0 + 0.1;
        var b = sim.Rgb;
        return ((byte)(b[keyIndex * 3] * scale), (byte)(b[keyIndex * 3 + 1] * scale), (byte)(b[keyIndex * 3 + 2] * scale));
    }

    private static void Advance((bool, byte, int, int) key, double seconds, Func<LightingEffectSim> make, double frameSec, bool reactive)
    {
        if (sim is null || key != simKey || seconds < lastSeconds)
        {
            sim = make();
            simKey = key;
            simStart = seconds;
            framesDone = 0;
            pressesDone = 0;
            heldSlot = -1;
            // Draw the first frame now: effects that don't move have no redraw
            // timer, so without this they'd stay dark.
            sim.Step();
        }
        lastSeconds = seconds;

        long target = (long)((seconds - simStart) / frameSec);
        // Never spend more than a few thousand steps on one redraw; if we fall
        // that far behind (window hidden), skip ahead instead of catching up.
        if (target - framesDone > 4000) framesDone = target - 4000;
        while (framesDone < target)
        {
            double t = simStart + framesDone * frameSec - simStart;
            if (reactive)
            {
                int due = (int)(t / PressEvery);
                if (due > pressesDone)
                {
                    pressesDone = due;
                    var slots = LightingEffectSim.AllSlots;
                    heldSlot = slots[pressRng.Next(slots.Length)];
                    heldUntil = t + HoldFor;
                    sim.Press(heldSlot);
                }
                sim.SetHeld(heldSlot >= 0 && t < heldUntil ? new[] { heldSlot } : Array.Empty<int>());
            }
            sim.Step();
            framesDone++;
        }
    }
}
