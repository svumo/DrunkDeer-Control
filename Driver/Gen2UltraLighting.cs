using HidSharp;

namespace Driver;

// OEM A75 Ultra (VID 0x19F5 / PID 0xFB3E) preset lighting. It lives in the
// same 64-byte FuncBlock as Gen2UltraSettings, bytes 0x08..0x10. Layout from
// the deerios DrunkDeerSDK KeyboardFuncBlock map (profile_blocks.yaml), whose
// bytes 0x04 / 0x06 / 0x07 match what we mapped on the tester's Ultra:
//   0x08 effect          0 = per-key colours, 1..22 = presets (identified from video, see Effects)
//   0x09 brightness      0..9
//   0x0A speed           0..4, inverted: 0 = fastest
//   0x0B direction       left alone
//   0x0C single colour   inverted: 0 = single colour on, non-zero = multi-colour
//   0x0E..0x10 colour    R, G, B for single-colour effects
//
// Test feature: every write goes through Gen2UltraSettings.WriteChecked, so
// it's read back and the original bytes are put back if it doesn't stick.
// Every read is logged to ultra-learn.log so the effect codes can be checked
// against what the keyboard actually shows.
public static class Gen2UltraLighting
{
    public const int First = 0x08;
    public const int Length = 9; // 0x08..0x10
    public const int EffectByte = 0x08, BrightnessByte = 0x09, SpeedByte = 0x0A,
        SingleColorByte = 0x0C, RByte = 0x0E, GByte = 0x0F, BByte = 0x10;
    public const int MaxBrightness = 9;
    public const int MaxSpeedRaw = 4;

    public sealed record Values(byte Effect, byte Brightness, byte SpeedRaw, bool SingleColor, byte R, byte G, byte B);

    public sealed record Result(bool Ok, Values? Now, string Message);

    // Effect codes and what each one does on a real A75 Ultra, from a tester's
    // effect-tour video (2026-12-01). The SDK's names didn't match the codes;
    // "(unconfirmed)" marks the best guesses.
    public static readonly IReadOnlyList<(byte Code, string Name)> Effects =
    [
        (0, "Per-key colours (set on the official site)"),
        (1, "Colour cycle (its own colours)"),
        (2, "Rainbow, drifting left slowly"),
        (3, "Rainbow, almost still"),
        (4, "Breath"),
        (5, "Colour sparkle (its own colours)"),
        (6, "Rainbow wave to the right"),
        (7, "Rainbow wave downwards"),
        (8, "Rainbow from the centre out"),
        (9, "Twinkling rainbow"),
        (10, "Pinwheel"),
        (11, "Rainbow filling up from the bottom"),
        (12, "Bar bouncing side to side"),
        (13, "Red sweep (unconfirmed)"),
        (14, "Colours spreading from the key pressed (unconfirmed)"),
        (15, "Light by press"),
        (16, "Lights the keys around the one you press"),
        (17, "Beam up and down from the key pressed"),
        (18, "Laser Key"),
        (19, "Stars"),
        (20, "Raindrops"),
        (21, "Bursts on random keys"),
        (22, "New colour from the centre out"),
    ];

    public static bool IsKnownEffect(byte code) => Effects.Any(e => e.Code == code);

    // Which bytes hold R, G and B, and which way round the single-colour
    // flag reads. Defaults follow the SDK map; the in-app colour check
    // (UltraColourCheckDialog) measures them on the user's keyboard and can
    // override them. Kept inside the 0x08..0x10 range this class writes.
    public static int[] ColourBytes { get; private set; } = { RByte, GByte, BByte };
    public static bool SingleFlagInverted { get; private set; }

    // bytes: "0e,0f,10" style (R, G, B), or empty for the default.
    public static void Configure(string? bytes, bool singleFlagInverted)
    {
        SingleFlagInverted = singleFlagInverted;
        ColourBytes = ParseColourBytes(bytes) ?? new[] { RByte, GByte, BByte };
    }

    public static int[]? ParseColourBytes(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        var parts = s.Split(',', StringSplitOptions.TrimEntries);
        if (parts.Length != 3) return null;
        var o = new int[3];
        for (int i = 0; i < 3; i++)
        {
            if (!int.TryParse(parts[i], System.Globalization.NumberStyles.HexNumber, null, out o[i])) return null;
            if (o[i] < 0x0D || o[i] > 0x10) return null;
        }
        return o.Distinct().Count() == 3 ? o : null;
    }

    public static string FormatColourBytes(int[] b) => string.Join(',', b.Select(x => x.ToString("x2")));

    private static bool SingleOn(byte flag) => SingleFlagInverted ? flag != 0 : flag == 0;

    public static Values Decode(ReadOnlySpan<byte> block) => new(
        block[EffectByte], block[BrightnessByte], block[SpeedByte], SingleOn(block[SingleColorByte]),
        block[ColourBytes[0]], block[ColourBytes[1]], block[ColourBytes[2]]);

    // A copy of the block with only the lighting bytes this app edits changed.
    public static byte[] Patch(ReadOnlySpan<byte> block, Values v)
    {
        // An effect code we don't know is only allowed if it's already on the
        // keyboard (the user is changing something else and leaving it alone).
        if (!IsKnownEffect(v.Effect) && v.Effect != block[EffectByte])
            throw new ArgumentOutOfRangeException(nameof(v), $"unknown effect {v.Effect}");
        if (v.Brightness > MaxBrightness) throw new ArgumentOutOfRangeException(nameof(v), $"brightness {v.Brightness} > {MaxBrightness}");
        if (v.SpeedRaw > MaxSpeedRaw) throw new ArgumentOutOfRangeException(nameof(v), $"speed {v.SpeedRaw} > {MaxSpeedRaw}");
        var o = block.ToArray();
        o[EffectByte] = v.Effect;
        o[BrightnessByte] = v.Brightness;
        o[SpeedByte] = v.SpeedRaw;
        // Turning the flag's non-zero state on keeps whatever non-zero value
        // was there.
        bool wantNonZero = v.SingleColor == SingleFlagInverted;
        o[SingleColorByte] = wantNonZero ? (block[SingleColorByte] != 0 ? block[SingleColorByte] : (byte)1) : (byte)0;
        o[ColourBytes[0]] = v.R; o[ColourBytes[1]] = v.G; o[ColourBytes[2]] = v.B;
        return o;
    }

    public static string Describe(ReadOnlySpan<byte> block)
        => string.Join(' ', block.Slice(First, Length).ToArray().Select(b => b.ToString("x2")));

    public static Result Read(HidStream stream)
    {
        var block = Gen2UltraSettings.Read(stream);
        if (block is null)
        {
            Gen2KeyTriggerSync.Learn("LIGHT: read failed");
            return new(false, null, "Couldn't read the lighting from the keyboard.");
        }
        Gen2KeyTriggerSync.Learn($"LIGHT: read 0x08..0x10 = {Describe(block)}");
        return new(true, Decode(block), "");
    }

    // Diagnostic (colour check): the raw lighting bytes, 0x08..0x10.
    public static byte[]? ReadRaw(HidStream stream)
    {
        var block = Gen2UltraSettings.Read(stream);
        if (block is null) { Gen2KeyTriggerSync.Learn("LIGHTCHECK: read failed"); return null; }
        return block.AsSpan(First, Length).ToArray();
    }

    // Diagnostic (colour check): sets the given bytes (all inside 0x08..0x10),
    // with the same readback and restore-on-failure as Set.
    public static Result WriteRaw(HidStream stream, IReadOnlyDictionary<int, byte> bytes, string what)
    {
        foreach (var k in bytes.Keys)
            if (k < First || k >= First + Length) throw new ArgumentOutOfRangeException(nameof(bytes), $"byte 0x{k:x2} is outside the lighting range");
        var before = Gen2UltraSettings.Read(stream);
        if (before is null) return new(false, null, "Couldn't read the keyboard's lighting. Nothing was changed.");
        var after = before.ToArray();
        foreach (var (k, v) in bytes) after[k] = v;
        Gen2KeyTriggerSync.Learn($"LIGHTCHECK {what}: {Describe(before)} -> {Describe(after)}");
        if (after.AsSpan().SequenceEqual(before)) return new(true, Decode(before), "Already set.");
        var r = Gen2UltraSettings.WriteChecked(stream, before, after, First, Length, "LIGHTCHECK");
        return r.Ok
            ? new(true, Decode(r.Now!), "ok")
            : new(false, r.Now is null ? null : Decode(r.Now), Gen2UltraSettings.FailMessage(r.Restored));
    }

    public static Result Set(HidStream stream, Values v)
    {
        var before = Gen2UltraSettings.Read(stream);
        if (before is null) return new(false, null, "Couldn't read the keyboard's lighting. Nothing was changed.");
        var after = Patch(before, v);
        Gen2KeyTriggerSync.Learn($"LIGHT: {Describe(before)} -> {Describe(after)}");
        if (after.AsSpan().SequenceEqual(before)) return new(true, Decode(before), "Already set.");
        var r = Gen2UltraSettings.WriteChecked(stream, before, after, First, Length, "LIGHT");
        return r.Ok
            ? new(true, Decode(r.Now!), "Saved to the keyboard.")
            : new(false, r.Now is null ? null : Decode(r.Now), Gen2UltraSettings.FailMessage(r.Restored));
    }
}
