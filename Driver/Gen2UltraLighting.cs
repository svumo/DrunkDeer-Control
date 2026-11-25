using HidSharp;

namespace Driver;

// OEM A75 Ultra (VID 0x19F5 / PID 0xFB3E) preset lighting. It lives in the
// same 64-byte FuncBlock as Gen2UltraSettings, bytes 0x08..0x10. Layout from
// the deerios DrunkDeerSDK KeyboardFuncBlock map (profile_blocks.yaml), whose
// bytes 0x04 / 0x06 / 0x07 match what we mapped on the tester's Ultra:
//   0x08 effect          0 = per-key colours, 1.. = presets (SDK order, inferred, unverified)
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

    // Effect codes in the SDK's order. Names match our gen-1 catalog wording.
    public static readonly IReadOnlyList<(byte Code, string Name)> Effects =
    [
        (0, "Per-key colours (set on the official site)"),
        (1, "Rotate Marquee"),
        (2, "Wave Spectrum"),
        (3, "Surf to the right"),
        (4, "Breath"),
        (5, "Center Surfing"),
        (6, "Spectrum"),
        (7, "Ripple"),
        (8, "Always light"),
        (9, "Light by press"),
        (10, "Serpentine to the center"),
        (11, "Laser Key"),
        (12, "Glowing Fish"),
        (13, "Surfing Cross"),
        (14, "Heart"),
        (15, "Traffic"),
        (16, "Gluttonous Snake"),
        (17, "Raindrops"),
        (18, "Stars"),
        (19, "Surfing down"),
        (20, "Repeat Surfing"),
        (21, "Random Fountain"),
        (22, "Dance of Demons"),
    ];

    public static bool IsKnownEffect(byte code) => Effects.Any(e => e.Code == code);

    public static Values Decode(ReadOnlySpan<byte> block) => new(
        block[EffectByte], block[BrightnessByte], block[SpeedByte], block[SingleColorByte] == 0,
        block[RByte], block[GByte], block[BByte]);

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
        // Turning single colour off keeps whatever non-zero value was there.
        o[SingleColorByte] = v.SingleColor ? (byte)0 : (block[SingleColorByte] != 0 ? block[SingleColorByte] : (byte)1);
        o[RByte] = v.R; o[GByte] = v.G; o[BByte] = v.B;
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
