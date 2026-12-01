namespace WpfApp.Components.Lighting;

// Frame-by-frame simulator of the keyboard's lighting effects, ported from
// the A75 Ultra firmware's effect renderers (static analysis, see
// C:\Users\skdes\Documents\dd-re\renderers.md). The Ultra and the A75 Pro
// share the effect engine but number the effects differently, so A75 Pro wire
// codes are mapped to the Ultra renderer of the same name.
//
// From the firmware: the key grids, palettes, rainbow fade engine, per-effect
// motion rules and speed tables. Checked against a video of an A75 Pro
// (fw 0.23) running every effect at speed 5: that fixed the per-effect pace
// (Cal), the 256-step surf palette, Wave Spectrum's direction, Breath's
// colour cycling, and the A75 Pro-only effects (Stars, Wave Spectrum,
// Surfing down, Repeat Surfing), which are modelled on what the video shows.
// Random effects (Traffic, Snake, Random Fountain, Stars) use their own
// random numbers, so they behave the same way but don't match the keyboard
// key for key. Key presses are simulated; the reactive effects were not
// exercised in the video.
//
// Output is per 126-slot key index (the same index the custom-light packets use).
internal sealed class LightingEffectSim
{
    // ---- Firmware tables -------------------------------------------------

    // Logical grid (rows top to bottom, columns packed), as 126-slot indices.
    private static readonly int[][] L =
    {
        new[] { 0, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14 },
        new[] { 21, 22, 23, 24, 25, 26, 27, 28, 29, 30, 31, 32, 33, 34, 36 },
        new[] { 42, 43, 44, 45, 46, 47, 48, 49, 50, 51, 52, 53, 54, 55, 57 },
        new[] { 63, 64, 65, 66, 67, 68, 69, 70, 71, 72, 73, 74, 76, 78 },
        new[] { 84, 86, 87, 88, 89, 90, 91, 92, 93, 94, 95, 97, 98, 99 },
        new[] { 105, 106, 107, 111, 115, 116, 117, 119, 120, 121 },
    };

    public static readonly int[] AllSlots = L.SelectMany(x => x).ToArray();

    private static int Lg(int r, int c) => r >= 0 && r < 6 && c >= 0 && c < L[r].Length ? L[r][c] : -1;

    // Physical grid 6x16 (keys at approximate x, with gaps), as slots.
    private static readonly int[][] P = BuildPhysical();
    private static int[][] BuildPhysical()
    {
        int[] Row(params int[] v) => v;
        int l(int r, int c) => L[r][c];
        return new[]
        {
            Row(l(0,0),l(0,1),l(0,2),l(0,3),l(0,4),l(0,5),l(0,6),l(0,7),l(0,8),l(0,9),l(0,10),l(0,11),l(0,12),l(0,13),-1,-1),
            Row(l(1,0),l(1,1),l(1,2),l(1,3),l(1,4),l(1,5),l(1,6),l(1,7),l(1,8),l(1,9),l(1,10),l(1,11),l(1,12),l(1,13),-1,l(1,14)),
            Row(l(2,0),l(2,1),l(2,2),l(2,3),l(2,4),l(2,5),l(2,6),l(2,7),l(2,8),l(2,9),l(2,10),l(2,11),l(2,12),l(2,13),-1,l(2,14)),
            Row(l(3,0),-1,l(3,1),l(3,2),l(3,3),l(3,4),l(3,5),l(3,6),l(3,7),l(3,8),l(3,9),l(3,10),l(3,11),l(3,12),-1,l(3,13)),
            Row(l(4,0),-1,l(4,1),l(4,2),l(4,3),l(4,4),l(4,5),l(4,6),l(4,7),l(4,8),l(4,9),l(4,10),-1,l(4,11),l(4,12),l(4,13)),
            Row(l(5,0),l(5,1),l(5,2),-1,-1,-1,l(5,3),-1,-1,-1,l(5,4),l(5,5),l(5,6),l(5,7),l(5,8),l(5,9)),
        };
    }

    // A75 Pro preset colours in wire-index order (the official driver's
    // m_default_rgbs). The video shows index 0 as red and Breath stepping
    // red, green, blue, yellow.
    private static readonly byte[][] Preset =
    {
        new byte[] {255,0,0}, new byte[] {0,255,0}, new byte[] {0,0,255}, new byte[] {255,255,0},
        new byte[] {255,0,255}, new byte[] {0,255,255}, new byte[] {255,255,255},
    };

    private static readonly int[] PalA =
    {
        0xFF0000,0xFF0000,0xFF0000,0xFF0000,0xFF0000,0xFF0000,0xFF0500,0xFF0A00,0xFF0F00,0xFF1400,0xFF1900,0xFF1E00,0xFF2300,0xFF2800,0xFF2D00,0xFF3200,
        0xFF3700,0xFF3C00,0xFF4100,0xFF4600,0xFF4B00,0xFF5000,0xFF5500,0xFF5A00,0xFF5F00,0xFF6400,0xFF6900,0xFF6E00,0xFF7300,0xFF7800,0xFF7D00,0xFF8200,
        0xFF8500,0xFF8A00,0xFF8F00,0xFF9300,0xFF9700,0xFF9B00,0xFFAB00,0xFFB000,0xFFB400,0xFFB800,0xFFBC00,0xFFC000,0xFFC400,0xFFC800,0xFFCB00,0xFFD000,
        0xFFD300,0xFFD600,0xFFD900,0xFFDB00,0xFFDF00,0xFFEF00,0xFFFF00,0xFFFF00,0xEFFF00,0xDFFF00,0xC9FF00,0xB9FF00,0xA4FF00,0x93FF00,0x83FF00,0x72FF00,
        0x65FF00,0x55FF00,0x49FF00,0x39FF00,0x29FF00,0x12FF00,0x06FF00,0x00FF00,0x00FF00,0x00FF06,0x00FF12,0x00FF29,0x00FF49,0x00FF72,0x00FFA4,0x00FFDF,
        0x00FFFF,0x00FFFF,0x00EFFF,0x00DFFF,0x00CFFF,0x00BFFF,0x00A4FF,0x0094FF,0x0084FF,0x0072FF,0x005CFF,0x0049FF,0x0029FF,0x0012FF,0x0006FF,0x0000FF,
        0x0000FF,0x0600FF,0x1200FF,0x2900FF,0x3900FF,0x4900FF,0x5600FF,0x6600FF,0x7200FF,0x8300FF,0x9300FF,0xA400FF,0xBA00FF,0xCA00FF,0xDF00FF,0xEF00FF,
        0xFF00FF,0xFF00FF,0xFF00EF,0xFF00DF,0xFF00CF,0xFF00BF,0xFF00A4,0xFF0094,0xFF0084,0xFF0072,0xFF0067,0xFF0060,0xFF0055,0xFF0049,0xFF0042,0xFF003A,
        0xFF0035,0xFF0029,0xFF0022,0xFF001A,0xFF0012,0xFF000A,0xFF0006,0xFF0000,
    };

    private static readonly int[] PalB =
    {
        0xFA0000,0xFA0200,0xFA0600,0xFA0A00,0xFA1400,0xFA1E00,0xFA3C00,0xFA6400,0xFA9600,0xC8A000,0x96B400,0x64D200,0x00FA00,0x00FA32,0x00FA64,0x00FA96,
        0x00FAC8,0x00FAFA,0x00BEFA,0x0082FA,0x0046FA,0x0000FA,0x3200FA,0x6400FA,0x9600FA,0xC800FA,0xFA00FA,0xFA00BE,0xFA0082,0xFA0046,0,0,0,0,
    };

    private static readonly int[] PalC =
    {
        0xFA0000,0xFA0200,0xFA0600,0xFA0A00,0xFA1400,0xFA1E00,0xFA3C00,0xFA6400,0xFA9600,0xC8A000,0x96B400,0x64D200,0x00FA00,0x00FA7D,0x00FAFA,0x00BEFA,
        0x0082FA,0x0046FA,0x0000FA,0x7D00FA,0xFA00FA,0xFA00BE,0xFA0082,0xFA0046,0,0,0,0,
    };

    private static readonly byte[] BreathCurve =
    {
        0,1,2,3,4,5,6,7,8,10,12,14,16,18,20,22,24,26,29,32,35,38,41,44,47,50,53,57,61,65,69,73,
        77,81,85,89,94,99,104,109,114,119,124,129,134,140,146,152,158,164,170,176,182,188,195,202,209,216,223,230,237,244,251,255,
    };

    // Colorful fountain rings 2..7 around H(3,6), logical (row,col).
    private static readonly (int R, int C)[][] Rings =
    {
        new[] { (3,6) },
        new[] { (4,6),(4,5),(3,5),(2,5),(2,6),(2,7),(3,7) },
        new[] { (5,3),(4,4),(3,4),(2,4),(1,4),(1,5),(1,6),(1,7),(1,8),(2,8),(3,8),(4,7) },
        new[] { (4,3),(3,3),(2,3),(1,3),(0,3),(0,4),(0,5),(0,6),(0,7),(0,8),(1,9),(2,9),(3,9),(4,8) },
        new[] { (4,2),(3,2),(2,2),(1,2),(0,2),(0,9),(0,10),(1,10),(1,11),(2,10),(2,11),(3,10),(3,11),(4,9),(4,10),(5,4),(5,5),(5,6) },
        new[] { (5,2),(4,1),(3,1),(2,1),(1,1),(0,1),(0,11),(0,12),(1,12),(1,13),(2,12),(2,13),(3,12),(4,11),(5,7) },
        new[] { (5,1),(5,0),(4,0),(3,0),(2,0),(1,0),(0,0),(0,13),(1,14),(2,14),(3,13),(4,13),(4,12),(5,8),(5,9) },
    };

    // Rotate Marquee: 14 sectors clockwise from the left, logical (row,col).
    private static readonly (int R, int C)[][] Sectors =
    {
        new[] { (3,4),(3,3),(3,2),(3,1),(3,0),(4,1),(4,0) },
        new[] { (2,6),(2,5),(2,4),(2,3),(2,2),(2,1),(2,0),(1,2),(1,1),(1,0) },
        new[] { (1,5),(1,4),(1,3),(0,3),(0,2),(0,1),(0,0) },
        new[] { (2,7),(1,6),(0,5),(0,4) },
        new[] { (1,7),(0,6) },
        new[] { (1,8),(0,7) },
        new[] { (2,8),(1,9),(0,8),(0,9) },
        new[] { (1,10),(1,11),(1,12),(1,13),(0,10),(0,11),(0,12),(0,13) },
        new[] { (2,9),(2,10),(2,11),(2,12),(2,13),(1,14),(2,14),(3,13) },
        new[] { (3,9),(3,10),(3,11),(3,12),(4,12),(4,13) },
        new[] { (4,9),(4,10),(4,11),(5,5),(5,6),(5,7),(5,8),(5,9) },
        new[] { (3,8),(4,8),(4,7),(5,4) },
        new[] { (3,7),(4,6),(4,5),(5,3) },
        new[] { (3,6),(3,5),(4,4),(4,3),(4,2),(5,2),(5,1),(5,0) },
    };

    // ---- Effect model ----------------------------------------------------

    private enum Fx
    {
        Off, Always, Spectrum, Surf, Breath, LightByPress, Marquee, CenterSurf, Fountain, Laser,
        Cross, Traffic, Fish, Ripple, Snake, RandomFountain, Stars, SurfDown, RepeatSurf,
        // A75 Ultra (OEM gen-2) only:
        SurfRight, Serpentine, Heart, Demons, Raindrops,
        // Seen on a tester's A75 Ultra (gen-2), see UltraTable:
        SurfLeft, SurfUp, CenterOut, SpectrumRev, StillRainbow, Splash,
    }

    // A75 Ultra (OEM gen-2, 19F5:FB3E): what each effect code really does,
    // from a tester's effect-tour video (2026-12-01; Q/A/Z rows visible, tour
    // speed = card speed 3). Renderer = closest sim effect; FrameAt3 =
    // seconds per sim frame at card speed 3, measured from hue change rates
    // (NaN = not measured, use the firmware model); Colour = what single-colour
    // mode did: Solid (still single colour), Follows (the motion, in the
    // single colour) or Ignores (own colours regardless).
    private enum UltraColour { Solid, Follows, Ignores }
    private static readonly Dictionary<byte, (Fx Fx, double FrameAt3, UltraColour Colour)> UltraTable = new()
    {
        [0] = (Fx.Off, double.NaN, UltraColour.Solid),          // per-key, colours live on the keyboard
        [1] = (Fx.SpectrumRev, 0.706 / 22, UltraColour.Ignores),// whole board, hue running backwards
        [2] = (Fx.SurfLeft, 1.406 / 5, UltraColour.Solid),      // slow rainbow drifting left
        [3] = (Fx.StillRainbow, 1.406 / 0.7, UltraColour.Solid),// rainbow across the board, barely moving
        [4] = (Fx.Breath, double.NaN, UltraColour.Follows),
        [5] = (Fx.Stars, double.NaN, UltraColour.Ignores),      // every key a random colour, changing
        [6] = (Fx.Surf, 1.406 / 85, UltraColour.Solid),         // fast rainbow to the right
        [7] = (Fx.SurfUp, 1.406 / 103, UltraColour.Solid),      // rows offset, flowing upwards
        [8] = (Fx.CenterOut, 1.406 / 34, UltraColour.Solid),    // centre leads, edges follow
        [9] = (Fx.SurfLeft, 1.406 / 8.3, UltraColour.Solid),
        [10] = (Fx.Cross, double.NaN, UltraColour.Solid),       // rows disagree; looks like Surfing Cross
        [11] = (Fx.RepeatSurf, double.NaN, UltraColour.Follows),// sweep, dark gap, sweep
        [12] = (Fx.Fish, double.NaN, UltraColour.Follows),      // bands swimming along the rows
        [13] = (Fx.Serpentine, double.NaN, UltraColour.Follows),// dark in the middle rows for a long while
        [14] = (Fx.Always, double.NaN, UltraColour.Solid),      // unclear; solid in single colour
        [15] = (Fx.LightByPress, double.NaN, UltraColour.Follows),
        [16] = (Fx.Splash, double.NaN, UltraColour.Follows),     // pressed key + the keys around it, no spreading (tester)
        [17] = (Fx.Laser, double.NaN, UltraColour.Follows),     // beam from the pressed key (vertical on the Ultra)
        [18] = (Fx.Laser, double.NaN, UltraColour.Follows),     // beam along the pressed key's row
        [19] = (Fx.Stars, double.NaN, UltraColour.Follows),     // twinkles
        [20] = (Fx.Raindrops, double.NaN, UltraColour.Follows), // sparse random keys
        [21] = (Fx.RandomFountain, double.NaN, UltraColour.Follows),
        [22] = (Fx.Spectrum, 0.706 / 60, UltraColour.Solid),    // whole board, hue running forwards
    };

    private static Fx FromUltraGen2(byte code) => UltraTable.TryGetValue(code, out var u) ? u.Fx : Fx.Off;

    private static int UltraSpeed(int ui) => Math.Clamp(ui, 1, 5) * 2 - 1;

    private static Fx FromA75Pro(byte code) => code switch
    {
        1 => Fx.Marquee, 2 => Fx.Always, 3 => Fx.Spectrum, 4 => Fx.Breath, 5 => Fx.LightByPress,
        6 => Fx.Stars, 7 => Fx.Surf, 8 => Fx.CenterSurf, 9 => Fx.SurfDown, 10 => Fx.Ripple,
        11 => Fx.Fish, 12 => Fx.Fountain, 13 => Fx.Traffic, 14 => Fx.Snake, 15 => Fx.RepeatSurf,
        16 => Fx.Cross, 17 => Fx.Laser, 18 => Fx.RandomFountain, _ => Fx.Off,
    };

    private static readonly int[] SurfT = { 20, 18, 16, 14, 12, 10, 8, 6, 4, 2 };

    // (renderer calls per animation frame, speed->period). From the firmware.
    private static (int Calls, int[] Period) Timing(Fx fx) => fx switch
    {
        Fx.Spectrum => (21, new[] { 12, 10, 9, 8, 7, 6, 5, 4, 3, 2 }),
        Fx.Surf or Fx.SurfDown or Fx.RepeatSurf => (15, SurfT),
        Fx.Breath => (21, SurfT),
        Fx.LightByPress => (21, new[] { 5, 5, 5, 5, 5, 5, 5, 5, 5, 5 }),
        Fx.Marquee => (21, new[] { 20, 17, 14, 12, 10, 8, 6, 4, 3, 2 }),
        Fx.CenterSurf => (21, new[] { 11, 10, 9, 8, 7, 6, 5, 4, 3, 2 }),
        Fx.Fountain => (21, new[] { 26, 23, 20, 17, 15, 12, 9, 6, 4, 2 }),
        Fx.Laser => (21, new[] { 13, 12, 11, 10, 9, 8, 7, 5, 3, 2 }),
        Fx.Cross => (1, new[] { 600, 500, 400, 300, 200, 100, 80, 60, 40, 20 }),
        Fx.Traffic => (1, new[] { 200, 170, 140, 120, 100, 70, 40, 30, 20, 10 }),
        Fx.Fish => (21, new[] { 50, 45, 40, 35, 30, 25, 20, 15, 10, 5 }),
        Fx.Ripple => (1, new[] { 350, 300, 250, 200, 150, 100, 60, 40, 20, 10 }),
        Fx.Snake => (1, new[] { 100, 75, 65, 50, 40, 30, 20, 15, 10, 5 }),
        Fx.RandomFountain => (1, new[] { 500, 400, 300, 200, 25, 150, 100, 75, 50, 25 }),
        Fx.Stars or Fx.SurfRight or Fx.Raindrops => (15, SurfT),
        Fx.Serpentine => (21, new[] { 18, 15, 12, 10, 8, 6, 5, 4, 3, 2 }),
        Fx.Heart => (1, new[] { 320, 220, 160, 100, 90, 80, 70, 45, 30, 15 }),
        Fx.Demons => (1, new[] { 50, 45, 40, 35, 30, 25, 20, 15, 10, 5 }),
        _ => (21, SurfT),
    };

    // Per-effect pace correction, measured from the hardware video at speed 5
    // (observed seconds per frame / firmware-model seconds per frame). The
    // firmware's speed tables still set the ratio between speeds.
    private static double Cal(Fx fx) => fx switch
    {
        Fx.Breath or Fx.Surf or Fx.SurfDown or Fx.RepeatSurf or Fx.CenterSurf or Fx.Stars or Fx.SurfRight or Fx.Raindrops => 0.9,
        Fx.Spectrum => 6.5,
        Fx.Marquee => 1.2,
        Fx.Fountain => 1.4,
        Fx.Cross => 7.2,
        Fx.RandomFountain => 2.7,
        Fx.Traffic => 13,
        Fx.Snake => 6.7,
        // Not seen on any hardware. The single-call effects measured on the
        // A75 Pro ran 3-13x slower than the firmware model; use ~7.
        Fx.Heart or Fx.Demons => 7,
        _ => 1,
    };

    // Seconds per firmware tick. Not in the firmware image; calibrated so
    // Breath at speed 5 takes ~2.5 s (checked on hardware), which also puts
    // Surf at ~1.7 s per board width, matching what was seen on the keyboard.
    public const double TickSeconds = 8.6e-5;

    public static double FrameSeconds(byte code, int speed) => FrameSeconds(FromA75Pro(code), speed);

    // speedUi is the Ultra card's 1..5 slider.
    public static double UltraFrameSeconds(byte code, int speedUi)
    {
        var fx = FromUltraGen2(code);
        if (!UltraTable.TryGetValue(code, out var u) || double.IsNaN(u.FrameAt3))
            return FrameSeconds(fx, UltraSpeed(speedUi));
        // Measured at card speed 3; the firmware table sets the ratio between speeds.
        var period = Timing(fx).Period;
        return u.FrameAt3 * (period[UltraSpeed(speedUi)] + 1) / (period[UltraSpeed(3)] + 1);
    }

    private static double FrameSeconds(Fx fx, int speed)
    {
        var (calls, period) = Timing(fx);
        return (period[Math.Clamp(speed, 0, 9)] + 1) * calls * TickSeconds * Cal(fx);
    }

    public static bool IsReactive(byte code) => IsReactive(FromA75Pro(code));
    public static bool UltraIsReactive(byte code) => IsReactive(FromUltraGen2(code));
    private static bool IsReactive(Fx fx) => fx is Fx.LightByPress or Fx.Ripple or Fx.Laser or Fx.Splash;

    // Off, static and unpreviewable effects don't need a redraw timer.
    public static bool UltraIsAnimated(byte code, bool single) =>
        !(single && UltraSolidInSingle(code)) && FromUltraGen2(code) is not (Fx.Off or Fx.Always or Fx.StillRainbow);

    // ---- State -----------------------------------------------------------

    private readonly Fx fx;
    private byte[] pick;
    // Index 0 behaves as "colourful" on the A75 Pro: Breath steps through the
    // presets once per breath (seen on hardware). Reactive effects step per
    // press (firmware colourful flag; not seen on hardware).
    private readonly bool colourful;
    // Ultra single colour: engine effects show their brightness in pick.
    private bool mono;
    private int pickIdx;
    private readonly Random rng = new(12345);
    private long f; // frames rendered
    public readonly byte[] Rgb = new byte[126 * 3];

    // Rainbow fade engine, per slot.
    private readonly int[] er = new int[126], eg = new int[126], eb = new int[126], stage = new int[126], upd = new int[126];
    private readonly bool[] act = new bool[126];

    public LightingEffectSim(byte a75ProCode, int colourIndex)
    {
        fx = FromA75Pro(a75ProCode);
        pickIdx = Math.Clamp(colourIndex, 0, Preset.Length - 1);
        colourful = pickIdx == 0;
        pick = Preset[pickIdx];
        Reset();
    }

    // A75 Ultra (OEM gen-2): one user colour when single is set, otherwise
    // the colourful cycle through the presets.
    private LightingEffectSim(Fx fx, (byte R, byte G, byte B)? single)
    {
        this.fx = fx;
        colourful = single is null;
        pick = single is { } c ? new[] { c.R, c.G, c.B } : Preset[0];
        Reset();
    }

    public static bool UltraUsesOwnColours(byte code) => UltraTable.TryGetValue(code, out var u) && u.Colour == UltraColour.Ignores;
    public static bool UltraSolidInSingle(byte code) => UltraTable.TryGetValue(code, out var u) && u.Colour == UltraColour.Solid;

    public static LightingEffectSim ForUltra(byte code, (byte R, byte G, byte B)? single)
    {
        if (single is not null && UltraSolidInSingle(code)) return new(Fx.Always, single);
        bool ignores = UltraUsesOwnColours(code);
        var sim = new LightingEffectSim(FromUltraGen2(code), ignores ? null : single);
        // Single colour on an effect that follows it: the motion, in that colour.
        sim.mono = single is not null && !ignores;
        return sim;
    }

    private void NextPick() { pickIdx = (pickIdx + 1) % Preset.Length; pick = Preset[pickIdx]; }

    private void Reset()
    {
        for (int r = 0; r < 6; r++) { laserT[r] = -1; fishPhase[r] = r is 2 or 3 ? FishPass : 0; fishA[r] = 1; fishB[r] = 0; }
        for (int i = 0; i < 12; i++) carCol[i] = int.MinValue;
        snakeRow = -1;
    }

    private void Set(int slot, int rgb) => Set(slot, (rgb >> 16) & 255, (rgb >> 8) & 255, rgb & 255);
    private void Set(int slot, int r, int g, int b)
    {
        if (slot < 0) return;
        Rgb[slot * 3] = (byte)Math.Clamp(r, 0, 255); Rgb[slot * 3 + 1] = (byte)Math.Clamp(g, 0, 255); Rgb[slot * 3 + 2] = (byte)Math.Clamp(b, 0, 255);
    }
    private void SetPick(int slot) => Set(slot, pick[0], pick[1], pick[2]);
    private void Clear() => Array.Clear(Rgb);

    private void Start(int slot) { if (slot < 0) return; act[slot] = true; er[slot] = eg[slot] = eb[slot] = 0; stage[slot] = 0; upd[slot] = 0; }

    // One update of the per-key rainbow fade (FUN_0002b940). Returns true when done.
    private bool Fade(int k, int s, int exitB)
    {
        upd[k]++;
        switch (stage[k])
        {
            case 0: er[k] += s; if (er[k] >= 250) { er[k] = 250; stage[k] = 1; } break;
            case 1: eg[k] += s; if (eg[k] >= 250) { eg[k] = 250; stage[k] = 2; } break;
            case 2: er[k] -= s; if (er[k] <= 0) { er[k] = 0; stage[k] = 3; } break;
            case 3: eb[k] += s; if (eb[k] >= 250) { eb[k] = 250; stage[k] = 4; } break;
            case 4: eg[k] -= s; if (eg[k] <= 0) { eg[k] = 0; stage[k] = 5; } break;
            case 5: er[k] += s; if (er[k] >= 250) { er[k] = 250; eb[k] = exitB; stage[k] = 6; } break;
            default:
                er[k] -= s; eb[k] -= s;
                if (er[k] <= 0 && eb[k] <= 0) { er[k] = eb[k] = eg[k] = 0; act[k] = false; Set(k, 0, 0, 0); return true; }
                break;
        }
        if (mono) { int lvl = Math.Max(er[k], Math.Max(eg[k], eb[k])); Set(k, pick[0] * lvl / 250, pick[1] * lvl / 250, pick[2] * lvl / 250); }
        else Set(k, er[k], eg[k], eb[k]);
        return false;
    }

    private void FadeAll(int s, int exitB) { for (int k = 0; k < 126; k++) if (act[k]) Fade(k, s, exitB); }
    private bool AnyActive() { foreach (var a in act) if (a) return true; return false; }

    // ---- Simulated presses ----------------------------------------------

    private const int PressEveryFrames = -1; // computed from time instead
    private readonly List<(int Slot, int Row, int Col)> pressQueue = new();
    public void Press(int slot)
    {
        for (int r = 0; r < 6; r++) for (int c = 0; c < L[r].Length; c++)
            if (L[r][c] == slot) { if (colourful && pressQueue.Count == 0 && f > 0) NextPick(); pressQueue.Add((slot, r, c)); return; }
    }
    private readonly HashSet<int> held = new();
    public void SetHeld(IEnumerable<int> slots) { held.Clear(); foreach (var s in slots) held.Add(s); }

    // ---- Step ------------------------------------------------------------

    public void Step()
    {
        switch (fx)
        {
            case Fx.Off: Clear(); break;
            case Fx.Always: for (int r = 0; r < 6; r++) foreach (var k in L[r]) SetPick(k); break;
            case Fx.Spectrum: Spectrum(); break;
            case Fx.Surf: WaveSpectrum(); break;
            case Fx.RepeatSurf: RepeatSurf(); break;
            case Fx.SurfDown: SurfDown(); break;
            case Fx.Breath: Breath(); break;
            case Fx.LightByPress: Clear(); foreach (var k in held) SetPick(k); break;
            case Fx.Marquee: Marquee(); break;
            case Fx.CenterSurf: CenterSurf(); break;
            case Fx.Fountain: Fountain(); break;
            case Fx.Laser: Laser(); break;
            case Fx.Cross: Cross(); break;
            case Fx.Traffic: Traffic(); break;
            case Fx.Fish: Fish(); break;
            case Fx.Ripple: Ripple(); break;
            case Fx.Snake: Snake(); break;
            case Fx.RandomFountain: RandomFountain(); break;
            case Fx.Stars: Stars(); break;
            case Fx.SurfRight: SurfRight(); break;
            case Fx.Serpentine: Serpentine(); break;
            case Fx.Heart: Heart(); break;
            case Fx.Demons: Demons(); break;
            case Fx.Raindrops: Raindrops(); break;
            case Fx.SurfLeft: SurfLeft(); break;
            case Fx.SurfUp: SurfUp(); break;
            case Fx.CenterOut: CenterOut(); break;
            case Fx.SpectrumRev: SpectrumRev(); break;
            case Fx.StillRainbow: SurfLeft(); break;
            case Fx.Splash: Splash(); break;
        }
        pressQueue.Clear();
        f++;
    }

    // Starts at white and fades to red (85 frames), then walks the hue cycle.
    private void Spectrum()
    {
        if (f < 85)
        {
            int w = 255 - 3 * (int)f;
            for (int row = 0; row < 6; row++) foreach (var s in L[row]) Set(s, 255, w, w);
            return;
        }
        int t = (int)((f - 85) % 510), seg = t / 85, k = (t % 85) * 3;
        var (r, g, b) = seg switch
        {
            0 => (255, k, 0), 1 => (255 - k, 255, 0), 2 => (0, 255, k),
            3 => (0, 255 - k, 255), 4 => (k, 0, 255), _ => (255, 0, 255 - k),
        };
        for (int row = 0; row < 6; row++) foreach (var s in L[row]) Set(s, r, g, b);
    }

    // The A75 Pro's surf effects take 256 frames per hue cycle (video), so
    // palette A is stretched over 256 steps.
    private static int Pal256(long ph, bool reverse = false)
    {
        int i = (int)(ph % 256 * 136 / 256);
        return PalA[reverse ? 135 - i : i];
    }

    // Wave Spectrum: columns run 8 frames apart and the hue flows left to
    // right running red, magenta, blue, cyan, green, yellow (the reverse of
    // Surf). On hardware the whole board is lit within a few frames when you
    // switch to it (second video); it only cascades in from the left when it
    // starts from Off. The preview always starts warm, every column lit.
    private void WaveSpectrum()
    {
        for (int c = 0; c < 15; c++)
        {
            long ph = f + 8L * 14 - 8L * c;
            for (int r = 0; r < 6; r++) Set(Lg(r, c), ph < 0 ? 0 : Pal256(ph, reverse: true));
        }
    }

    // Surfing down: the same, by rows, flowing top to bottom.
    private void SurfDown()
    {
        for (int r = 0; r < 6; r++)
        {
            long ph = f - 8L * r;
            foreach (var s in L[r]) Set(s, ph < 0 ? 0 : Pal256(ph));
        }
    }

    // Repeat Surfing: a front sweeps across the columns (one every 7 frames);
    // each column it reaches runs a quick rainbow fade. When the board has
    // gone dark the next sweep starts from the other side.
    private int rsCol = -1, rsWait, rsDir = 1;
    private void RepeatSurf()
    {
        if (rsCol < 0 && !AnyActive()) { rsCol = rsDir > 0 ? 0 : 14; rsWait = 0; }
        if (rsCol >= 0 && rsWait-- <= 0)
        {
            for (int r = 0; r < 6; r++) Start(Lg(r, rsCol));
            if (rsDir > 0 && rsCol == 14 || rsDir < 0 && rsCol == 0) { rsCol = -1; rsDir = -rsDir; }
            else { rsCol += rsDir; rsWait = 6; }
        }
        FadeAll(25, 225);
    }

    private void Breath()
    {
        int t = (int)(f % 126), lvl = t < 63 ? t : 125 - t;
        if (t == 0 && f > 0 && colourful) NextPick();
        int m = BreathCurve[Math.Clamp(lvl, 0, 63)];
        for (int r = 0; r < 6; r++) foreach (var s in L[r]) Set(s, pick[0] * m >> 8, pick[1] * m >> 8, pick[2] * m >> 8);
    }

    private void Marquee()
    {
        for (int k = 0; k < 14; k++)
        {
            int col = PalA[(int)((104 - 8 * k + f) % 136)];
            foreach (var (r, c) in Sectors[k]) Set(Lg(r, c), col);
        }
    }

    private void CenterSurf()
    {
        long Ph(int i) => f - 8L * i;
        int Col(long ph) => ph < 0 ? 0 : Pal256(ph);
        for (int r = 0; r < 5; r++)
            for (int c = 0; c < L[r].Length; c++)
            {
                int i = c <= 7 ? c : 15 - c;
                Set(L[r][c], Col(Ph(i)));
            }        // Bottom row: cols 0-2 own phase, Space uses column 6, cols 4-9 use p+4.
        for (int c = 0; c < L[5].Length; c++)
        {
            int p = c <= 2 ? c : c == 3 ? 6 : c + 4;
            int i = p <= 7 ? p : 15 - p;
            Set(L[5][c], Col(Ph(i)));
        }
    }

    private void Fountain()
    {
        for (int k = 0; k < Rings.Length; k++)
        {
            long ph = f - k;
            int col = ph < 0 ? 0 : PalB[ph % 34];
            foreach (var (r, c) in Rings[k]) Set(Lg(r, c), col);
        }
    }

    // Laser Key: one laser per logical row; beams run out both ways one key
    // per frame, then an eraser follows outward.
    private readonly int[] laserT = new int[6], laserO = new int[6];
    private void Laser()
    {
        foreach (var p in pressQueue) { laserT[p.Row] = 0; laserO[p.Row] = p.Col; }
        for (int r = 0; r < 6; r++)
        {
            int n = L[r].Length;
            if (laserT[r] < 0) { foreach (var s in L[r]) Set(s, 0, 0, 0); continue; }
            int o = laserO[r], t = laserT[r], reach = Math.Max(o, n - 1 - o), erase = t - reach;
            for (int c = 0; c < n; c++)
            {
                int d = Math.Abs(c - o);
                if (d <= t && d > erase) SetPick(L[r][c]); else Set(L[r][c], 0, 0, 0);
            }
            laserT[r]++;
            if (erase > reach) laserT[r] = -1;
        }
    }

    private void Cross()
    {
        for (int r = 0; r < 3; r++)
            for (int c = 0; c < L[r].Length; c++) { long ph = f - c; Set(L[r][c], ph < 0 ? 0 : PalC[ph % 28]); }
        for (int r = 3; r < 6; r++)
            for (int c = 0; c < L[r].Length; c++) { long ph = f - (15 - c); Set(L[r][c], ph < 0 ? 0 : PalC[ph % 28]); }
    }

    // Traffic: 12 cars (6 rightward from col 0, 6 leftward from the row end),
    // one spawn attempt per frame, 1 key per 5 updates, each key fades.
    private static readonly int[] CarEndCol = { 13, 16, 16, 13, 13, 10 };
    private readonly int[] carCol = new int[12], carSince = new int[12];
    private void Traffic()
    {
        int slot = rng.Next(12);
        // Cars appear a few at a time on hardware, not all at once.
        if (carCol[slot] == int.MinValue && rng.NextDouble() < 0.15) { carCol[slot] = slot < 6 ? 0 : CarEndCol[slot - 6]; carSince[slot] = 0; Start(Lg(slot % 6, carCol[slot])); }
        FadeAll(50, 200);
        for (int i = 0; i < 12; i++)
        {
            if (carCol[i] == int.MinValue) continue;
            int row = i % 6, dir = i < 6 ? 1 : -1;
            if (++carSince[i] < 5) continue;
            carSince[i] = 0;
            int next = carCol[i] + dir, skip = 0;
            while (Lg(row, next) < 0 && skip < 5 && next >= 0 && next <= 16) { next += dir; skip++; }
            if (Lg(row, next) < 0) { carCol[i] = int.MinValue; continue; }
            carCol[i] = next;
            Start(Lg(row, next));
        }
        for (int i = 0; i < 6; i++)
            if (carCol[i] != int.MinValue && carCol[i] == carCol[i + 6]) { carCol[i] = carCol[i + 6] = int.MinValue; }
    }

    // Glowing Fish: per row, ~5 keys of colour A leading 3 of colour B,
    // swimming right then left; both colours advance after each pass.
    private const int FishPass = 23;
    private readonly int[] fishPhase = new int[6], fishA = new int[6], fishB = new int[6];
    private void Fish()
    {
        for (int r = 0; r < 6; r++)
        {
            int ph = fishPhase[r] % (2 * FishPass);
            bool right = ph < FishPass;
            int t = right ? ph : ph - FishPass;
            int head = right ? t : 14 - t;
            for (int c = 0; c < L[r].Length; c++)
            {
                int behind = right ? head - c : c - head;
                byte[] col = behind >= 0 && behind <= 4 ? (mono ? pick : Preset[fishA[r] % 6])
                    : behind >= 5 && behind <= 7 ? (mono ? new[] { (byte)(pick[0] / 3), (byte)(pick[1] / 3), (byte)(pick[2] / 3) } : Preset[fishB[r] % 6]) : null!;
                if (col is null) Set(L[r][c], 0, 0, 0); else Set(L[r][c], col[0], col[1], col[2]);
            }
            fishPhase[r]++;
            if (fishPhase[r] % FishPass == 0) { fishA[r]++; fishB[r]++; }
        }
    }

    // Ripple: Manhattan diamond on the physical grid, one key per frame,
    // everything fades by 50 per frame.
    private readonly List<(int R, int C, int T)> ripples = new();
    private void Ripple()
    {
        for (int i = 0; i < Rgb.Length; i++) Rgb[i] = (byte)Math.Max(0, Rgb[i] - 50);
        foreach (var p in pressQueue)
            for (int r = 0; r < 6; r++) for (int c = 0; c < 16; c++) if (P[r][c] == p.Slot) ripples.Add((r, c, 0));
        for (int i = ripples.Count - 1; i >= 0; i--)
        {
            var (pr, pc, t) = ripples[i];
            for (int r = 0; r < 6; r++) for (int c = 0; c < 16; c++)
                if (Math.Abs(r - pr) + Math.Abs(c - pc) == t) SetPick(P[r][c]);
            if (t > 21) ripples.RemoveAt(i); else ripples[i] = (pr, pc, t + 1);
        }
    }

    // Gluttonous Snake: random walker on the logical grid; moves when its head
    // key has had 5 fade updates; each key it enters fades (s = 10).
    private int snakeRow, snakeCol, snakeHead = -1;
    private void Snake()
    {
        if (snakeRow < 0 || (!AnyActive() && snakeHead < 0))
        {
            do { snakeRow = rng.Next(6); snakeCol = rng.Next(L[snakeRow].Length); } while (Lg(snakeRow, snakeCol) < 0);
            snakeHead = Lg(snakeRow, snakeCol); Start(snakeHead);
        }
        FadeAll(10, 240);
        // Video: about 9 lit keys behind the head, so it moves every ~20 updates.
        if (snakeHead >= 0 && upd[snakeHead] >= 20)
        {
            int first = rng.Next(4);
            bool moved = false;
            for (int k = 0; k < 4 && !moved; k++)
            {
                var (dr, dc) = ((first + k) % 4) switch { 0 => (0, 1), 1 => (0, -1), 2 => (1, 0), _ => (-1, 0) };
                int s = Lg(snakeRow + dr, snakeCol + dc);
                if (s >= 0 && !act[s]) { snakeRow += dr; snakeCol += dc; snakeHead = s; Start(s); moved = true; }
            }
            if (!moved) snakeHead = -1; // stuck: let the body fade, then respawn
        }
        if (!AnyActive()) snakeHead = -1;
    }

    // Random Fountain: when the board is dark, a diamond spreads from a random
    // key on the logical grid; every key it touches runs a rainbow fade.
    // Video: about half a second of dark between bursts.
    private int rfR = -1, rfC, rfT, rfDark;
    private void RandomFountain()
    {
        if (rfR < 0 && !AnyActive() && ++rfDark > 14) { rfR = rng.Next(6); rfC = rng.Next(16); rfT = 0; rfDark = 0; }
        if (rfR >= 0)
        {
            for (int r = 0; r < 6; r++) for (int c = 0; c < L[r].Length; c++)
                if (Math.Abs(r - rfR) + Math.Abs(c - rfC) == rfT) Start(L[r][c]);
            if (++rfT > 22) rfR = -1;
        }
        FadeAll(50, 200);
    }

    // ---- A75 Ultra (gen-2) extras ------------------------------------------

    // Surf to the right (renderers.md sec. 4): columns 8 palette steps apart,
    // palette A (136), hue flowing left to right. Started warm like Wave
    // Spectrum, so the board is lit from the first frame.
    private void SurfRight()
    {
        for (int c = 0; c < 15; c++)
        {
            int col = PalA[(int)((f + 8L * 14 - 8L * c) % 136)];
            for (int r = 0; r < 6; r++) Set(Lg(r, c), col);
        }
    }

    // Serpentine to the center (sec. 6): an 82-key path that spirals in from
    // Esc to S. The head moves one key per 2 updates, every key runs a
    // rainbow fade (s = 25), and the snake restarts once the last key is dark.
    private static readonly (int R, int C)[] SerpentinePath =
    {
        (0,0),(0,1),(0,2),(0,3),(0,4),(0,5),(0,6),(0,7),(0,8),(0,9),(0,10),(0,11),(0,12),(0,13),(1,13),(1,14),(2,14),(3,13),(4,13),(4,12),
        (5,9),(5,8),(5,7),(5,6),(5,5),(5,4),(5,3),(5,2),(5,1),(5,0),(4,0),(3,0),(2,0),(1,0),(1,1),(1,2),(1,3),(1,4),(1,5),(1,6),
        (1,7),(1,8),(1,9),(1,10),(1,11),(1,12),(2,12),(2,13),(3,12),(4,11),(4,10),(4,9),(4,8),(4,7),(4,6),(4,5),(4,4),(4,3),(4,2),(4,1),
        (3,1),(2,1),(2,2),(2,3),(2,4),(2,5),(2,6),(2,7),(2,8),(2,9),(2,10),(2,11),(3,11),(3,10),(3,9),(3,8),(3,7),(3,6),(3,5),(3,4),
        (3,3),(3,2),
    };
    private int serpHead = -1;
    private void Serpentine()
    {
        if (serpHead < 0 && !AnyActive()) { serpHead = 0; Start(Lg(SerpentinePath[0].R, SerpentinePath[0].C)); }
        FadeAll(25, 225);
        if (serpHead >= 0)
        {
            int k = Lg(SerpentinePath[serpHead].R, SerpentinePath[serpHead].C);
            if (k < 0 || upd[k] >= 2)
            {
                if (++serpHead >= SerpentinePath.Length) serpHead = -1;
                else Start(Lg(SerpentinePath[serpHead].R, SerpentinePath[serpHead].C));
            }
        }
    }

    // Heart (sec. 19): a rainbow chases round a 20-key outline while a 23-key
    // heart (4 5 8 9 / E-O / D-K / C-M / Space) cycles one colour.
    // Logical (row, col) from the firmware tables, as slots.
    private static readonly int[] HeartOutline = new (int R, int C)[]
    {
        (0,0),(0,1),(0,2),(0,10),(0,11),(0,12),(1,0),(1,13),(2,0),(2,13),(3,0),(3,12),(4,0),(4,11),(5,0),(5,1),(5,2),(5,4),(5,5),(5,6),
    }.Select(p => Lg(p.R, p.C)).ToArray();
    private static readonly int[] HeartFill = new (int R, int C)[]
    {
        (1,4),(1,5),(1,8),(1,9),(2,3),(2,4),(2,5),(2,6),(2,7),(2,8),(2,9),(3,3),(3,4),(3,5),(3,6),(3,7),(3,8),(4,3),(4,4),(4,5),(4,6),(4,7),(5,3),
    }.Select(p => Lg(p.R, p.C)).ToArray();
    private void Heart()
    {
        Clear();
        int t2 = (int)(f % 136);
        for (int i = 0; i < HeartOutline.Length; i++) Set(HeartOutline[i], PalA[((t2 - i) % 136 + 136) % 136]);
        int t = (int)(f % 151), u = Math.Min(t % 25 * 10, 250);
        var (r, g, b) = (t / 25) switch
        {
            0 => (250, u, 0), 1 => (250 - u, 250, 0), 2 => (0, 250, u),
            3 => (0, 250 - u, 250), 4 => (u, 0, 250), _ => (250, 0, 250 - u),
        };
        foreach (var s in HeartFill) Set(s, r, g, b);
    }

    // Dance of Demons (sec. 16): like the snake, but the walker tries to move
    // every frame and trails are long (s = 10). Respawns when the board is dark.
    private int demR = -1, demC;
    private void Demons()
    {
        if (demR < 0 && !AnyActive())
        {
            do { demR = rng.Next(6); demC = rng.Next(15); } while (Lg(demR, demC) < 0);
            Start(Lg(demR, demC));
        }
        FadeAll(10, 240);
        if (demR < 0) return;
        int first = rng.Next(4);
        for (int k = 0; k < 4; k++)
        {
            var (dr, dc) = ((first + k) % 4) switch { 0 => (0, 1), 1 => (0, -1), 2 => (1, 0), _ => (-1, 0) };
            int s = Lg(demR + dr, demC + dc);
            if (s >= 0 && !act[s]) { demR += dr; demC += dc; Start(s); return; }
        }
        demR = -1; // boxed in: let the trail fade, then respawn
    }

    // ---- A75 Ultra (gen-2), shapes from the tester's video ---------------------

    // Rainbow across the columns (12 palette steps apart), hue rising to the
    // right and running forwards, so the pattern drifts left.
    private void SurfLeft()
    {
        for (int c = 0; c < 15; c++)
        {
            int col = Pal256(f + 12L * c + 256);
            for (int r = 0; r < 6; r++) Set(Lg(r, c), col);
        }
    }

    // Rows offset (lower rows behind in a backwards hue run): flows upwards.
    private void SurfUp()
    {
        for (int r = 0; r < 6; r++)
        {
            int col = Pal256(f + 8L * r, reverse: true);
            foreach (var s in L[r]) Set(s, col);
        }
    }

    // Centre ahead of the edges, hue running backwards: waves spread outwards.
    private void CenterOut()
    {
        for (int r = 0; r < 6; r++)
            for (int c = 0; c < L[r].Length; c++)
            {
                int i = c <= 7 ? c : 15 - c;
                Set(L[r][c], Pal256(f + 8L * i, reverse: true));
            }
    }

    // Whole board, hue walking backwards (red, magenta, blue, cyan, green, yellow).
    private void SpectrumRev()
    {
        int t = (int)(f % 510), seg = t / 85, k = (t % 85) * 3;
        var (r, g, b) = seg switch
        {
            0 => (255, 0, k), 1 => (255 - k, 0, 255), 2 => (0, k, 255),
            3 => (0, 255, 255 - k), 4 => (k, 255, 0), _ => (255, 255 - k, 0),
        };
        for (int row = 0; row < 6; row++) foreach (var s in L[row]) Set(s, r, g, b);
    }

    // Ultra code 16: a press lights that key and the keys around it, which
    // then fade; nothing spreads further (tester report, 2026-12-01).
    private void Splash()
    {
        for (int i = 0; i < Rgb.Length; i++) Rgb[i] = (byte)Math.Max(0, Rgb[i] - 12);
        foreach (var p in pressQueue)
            for (int r = 0; r < 6; r++) for (int c = 0; c < 16; c++)
                if (P[r][c] == p.Slot)
                    for (int dr = -1; dr <= 1; dr++) for (int dc = -1; dc <= 1; dc++)
                    {
                        int rr = r + dr, cc = c + dc;
                        if (rr >= 0 && rr < 6 && cc >= 0 && cc < 16 && P[rr][cc] >= 0) SetPick(P[rr][cc]);
                    }
    }

    // Raindrops: no firmware source. Guess: a few random keys flash in the
    // effect colour and fade out over about 20 frames.
    private void Raindrops()
    {
        for (int i = 0; i < Rgb.Length; i++) Rgb[i] = (byte)Math.Max(0, Rgb[i] - 13);
        if (rng.NextDouble() < 0.35)
        {
            if (colourful) NextPick();
            int r = rng.Next(6);
            SetPick(L[r][rng.Next(L[r].Length)]);
        }
    }

    // Stars (A75 Pro only): random keys start a slow rainbow fade (~4.5 s);
    // within a couple of seconds most of the board is twinkling (video).
    private void Stars()
    {
        if (rng.NextDouble() < 0.5) { int r = rng.Next(6); int k = L[r][rng.Next(L[r].Length)]; if (!act[k]) Start(k); }
        FadeAll(5, 245);
    }
}
