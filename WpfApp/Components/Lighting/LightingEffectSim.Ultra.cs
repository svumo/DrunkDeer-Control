namespace WpfApp.Components.Lighting;

// A75 Ultra (OEM gen-2) effects as measured from a tester's effect-tour video
// (2026-12-01, card speed 3): the 33 uncapped keys (Q..], A..', Z../) tracked
// frame by frame in white and in the effect's own colours. Periods and per-key
// delays below are those fits. The other rows were capped in the video and
// follow the same formula; where each key has its own offset (codes 5 and 9)
// they get made-up ones. 13, 14, 17, 18, 19 and 22 were also corrected from the
// tester's description of them. Time here is seconds at card speed 3.
internal sealed partial class LightingEffectSim
{
    private const double FilmFrame = 1 / 30.0;
    private byte film;

    // Per-key offsets in seconds (later = negative) for rows Q, A, Z from column 1.
    private static readonly double[][] SparkleLag =
    {
        new[] { .14, -1.24, -.33, -2.14, -2.28, -2.31, -1.91, -2.2, -3.87, -5.07, -6.82, -7.49 },
        new[] { 1.71, 3.14, 4.08, 4.35, 4.88, 4.72, 5.5, 5.36, 4.21, 3.31, 3.0 },
        new[] { -2.16, -3.59, -2.12, -2.0, -2.9, -1.04, -.08, .16, -1.64, -3.52 },
    };
    private static readonly double[][] TwinkleLag =
    {
        new[] { -.08, -.14, -.15, -.71, .04, .37, -.12, .27, -.08, -.87, -.93, -.07 },
        new[] { -.53, -1.08, -.77, -.25, .53, 1.03, .93, .88, .78, .16, -.7 },
        new[] { .27, .72, .1, .82, 1.48, 1.86, 2.45, 3.23, 2.94, 2.26 },
    };
    private static double KeyLag(double[][] measured, double period, int r, int c)
    {
        if (r is >= 2 and <= 4 && c >= 1 && c <= measured[r - 2].Length) return measured[r - 2][c - 1];
        uint h = (uint)(r * 31 + c * 17 + 7) * 2654435761u;
        return (h >> 8) % 1000 / 1000.0 * period;
    }

    private static (int R, int G, int B) Hue(double deg)
    {
        double h = ((deg % 360) + 360) % 360 / 60;
        int x = (int)(255 * (1 - Math.Abs(h % 2 - 1)));
        return (int)h switch
        {
            0 => (255, x, 0), 1 => (x, 255, 0), 2 => (0, 255, x),
            3 => (0, x, 255), 4 => (x, 0, 255), _ => (255, 0, x),
        };
    }

    // Own colour (hue) or the user's single colour, at a level of 0..1.
    private void Lit(int slot, double hue, double level)
    {
        level = Math.Clamp(level, 0, 1);
        (int r, int g, int b) = mono ? (pick[0], pick[1], pick[2]) : Hue(hue);
        Set(slot, (int)(r * level), (int)(g * level), (int)(b * level));
    }

    // Dark bands. The square root stands in for screen gamma: the LEDs' dips
    // look narrower on the keyboard than the same numbers do on a monitor.
    private static double Dip(double cycles) => Math.Sqrt(Math.Abs(Math.Sin(Math.PI * cycles)));

    // Level for something lit at t0 that stays for `hold` seconds then fades.
    private static double Pulse(double t, double t0, double hold, double fade) =>
        t < t0 ? 0 : t < t0 + hold ? 1 : Math.Max(0, 1 - (t - t0 - hold) / fade);

    private readonly record struct Spark(int R, int C, double T, double Hue);
    private readonly List<Spark> sparks = new();
    private readonly double[] barLit = new double[21], barHue = new double[21];
    private int barStep = -1;

    private void Film()
    {
        double t = f * FilmFrame;
        foreach (var p in pressQueue) sparks.Add(new(p.Row, p.Col, t, rng.Next(12) * 30));
        // Code 14 keeps the colours the last press left behind.
        if (film == 14) { while (sparks.Count > 2) sparks.RemoveAt(0); }
        else sparks.RemoveAll(s => t - s.T > 8);
        FilmSpawn(t);
        for (int r = 0; r < 6; r++)
            for (int c = 0; c < L[r].Length; c++)
                FilmKey(L[r][c], r, c, t);
    }

    // Effects that light random keys, or move a head along.
    private void FilmSpawn(double t)
    {
        // Filmed rate: about 0.04 starts per key per second.
        if (film == 20)
            for (int r = 0; r < 6; r++)
                for (int c = 0; c < L[r].Length; c++)
                    if (rng.NextDouble() < .04 * FilmFrame && !sparks.Any(s => s.R == r && s.C == c && t - s.T < 1.9))
                        sparks.Add(new(r, c, t, rng.Next(12) * 30));
        // Drops start at the top of a column; about 40% of the keys are lit at a time.
        if (film == 19)
            for (int c = 0; c < 15; c++)
                if (rng.NextDouble() < .5 * FilmFrame && !sparks.Any(s => s.C == c && t - s.T < 1.5))
                    sparks.Add(new(0, c, t, rng.Next(12) * 30));
        if (film == 21 && (sparks.Count == 0 || t - sparks[^1].T > 2.4))
        {
            int r = rng.Next(6);
            sparks.Add(new(r, rng.Next(L[r].Length), t, rng.Next(12) * 30));
        }
        if (film == 12)
        {
            if (barStep < 0) Array.Fill(barLit, -9);
            // The head bounces over the firmware's 21 columns, 0.15 s each.
            for (int step = (int)(t / .15); barStep < step;)
            {
                barStep++;
                int k = barStep % 40, col = k <= 20 ? k : 40 - k;
                barLit[col] = t;
                barHue[col] = barStep * 30;
            }
        }
    }

    private void FilmKey(int slot, int r, int c, double t)
    {
        double rainbow = 22 * c - 15; // the still rainbow across the columns
        switch (film)
        {
            case 2: // drifting left slowly
                Lit(slot, rainbow + 5 * t, 1);
                break;
            case 3:
                Lit(slot, rainbow, 1);
                break;
            case 4: // one slow breath
                if (r == 0 && c == 0 && colourful && f > 0 && (int)(t / 5.4) != (int)((t - FilmFrame) / 5.4)) NextPick();
                double breath = Math.Sqrt(Math.Sin(Math.PI * (t / 5.4 % 1)));
                Set(slot, (int)(pick[0] * breath), (int)(pick[1] * breath), (int)(pick[2] * breath));
                break;
            case 5: // every key walks the hues, each from its own start
                var own = Hue(-360 * (t + KeyLag(SparkleLag, 4.48, r, c)) / 4.48);
                Set(slot, own.R, own.G, own.B);
                break;
            case 6: // to the right; in single colour dark bands move instead
                Lit(slot, -360 * (t - .26 * c) / 4.54, mono ? Dip((t - .2 * c) / 2.24) : 1);
                break;
            case 7: // downwards, each row a little after the one above
                Lit(slot, -360 * (t - .18 * r) / 3.71, mono ? Dip((t - .19 * r) / 2.92) : 1);
                break;
            case 8: // from the centre columns out to both sides
                double side = Math.Abs(c - 6.5);
                Lit(slot, -360 * (t - .7 * side) / 9.0, mono ? Dip((t - .7 * side) / 4.6) : 1);
                break;
            case 9: // still rainbow, every key dimming in and out on its own
                Lit(slot, rainbow, Dip((t + KeyLag(TwinkleLag, 1.86, r, c)) / 1.86));
                break;
            case 10: // pinwheel, turning anticlockwise (clockwise keys are ahead)
                double turn = (Math.Atan2(3 - r, 6.5 - c) / (2 * Math.PI) + 1) % 1;
                Lit(slot, -360 * (t / 2.98 + turn), mono ? Dip(t / 2.22 + 2 * turn) : 1);
                break;
            case 11: // still rainbow filling up from the bottom row and draining again
                double fill = .5 - .5 * Math.Cos(2 * Math.PI * t / 4.95);
                double at = r switch { 5 => .05, 4 => .25, 3 => .4, 2 => .5, 1 => .62, _ => .75 };
                Lit(slot, rainbow, (fill - at) * 4);
                break;
            case 12:
                Lit(slot, barHue[c], Pulse(t, barLit[c], 1.2, .3));
                break;
            case 13: // a ring of light out from the pressed key
                FromSparks(slot, t, s => Pulse(t, s.T + .055 * Math.Sqrt((r - s.R) * (r - s.R) + (c - s.C) * (c - s.C)), .3, .25));
                break;
            case 14: // a press sends a dark ring out, leaving new colours behind it
                double hue = 30, lvl = 1;
                foreach (var s in sparks)
                {
                    double d = Math.Abs(c - s.C) + Math.Abs(r - s.R), front = t - s.T - .045 * d;
                    if (front >= 0) { hue = s.Hue + 30 * d; lvl = front < .1 ? 0 : 1; }
                }
                Lit(slot, hue, lvl);
                break;
            case 15: // lit while held, then a fade
                FromSparks(slot, t, s => s.R == r && s.C == c ? Pulse(t, s.T, .6, .8) : 0);
                break;
            case 16: // the pressed key and the keys around it, about a second
                FromSparks(slot, t, s => Math.Abs(s.R - r) <= 1 && Math.Abs(s.C - c) <= 1 ? Pulse(t, s.T, .9, .15) : 0);
                break;
            case 17: // a patch that grows while the key is held, then shrinks
                FromSparks(slot, t, s =>
                {
                    double since = t - s.T, radius = since < .6 ? Math.Min(3, since / .12) : 3 - (since - .6) / .1;
                    return Math.Abs(s.R - r) + Math.Abs(s.C - c) <= radius ? 1 : 0;
                }, s => rainbow - s.Hue);
                break;
            case 18: // slanted bands crossing from the top left, about every 3 s
                double along = t - .16 * c - .58 * r;
                int band = (int)Math.Floor(along / 3.1);
                Lit(slot, 25 * c + 30 * r + 200 * band, band < 0 ? 0 : Pulse(along - band * 3.1, 0, 1.0, .2));
                break;
            case 19: // heavy rain: long drops running down the columns
                FromSparks(slot, t, s => s.C == c ? Pulse(t, s.T + .15 * r, 1.1, .2) : 0);
                break;
            case 20: // a few random keys, lit a good while each
                FromSparks(slot, t, s => s.R == r && s.C == c ? Pulse(t, s.T, 1.75, .1) : 0);
                break;
            case 21: // small bursts: a key, then two rings round it
                FromSparks(slot, t, s =>
                {
                    int dr = Math.Abs(s.R - r), d = Math.Max(dr, (dr + 2 * Math.Abs(s.C - c) + 1) / 2);
                    return d <= 2 ? Pulse(t, s.T + .4 * d, 1.8, .1) : 0;
                });
                break;
            case 22: // new colours come in turn from the top centre and the bottom centre
                double reach = .1 * Math.Abs(c - 6.5), latest = double.MinValue;
                int arrived = 0;
                for (int k = 0; k <= 2 * (int)(t / 1.5) + 1; k++)
                {
                    double front = k / 2 * 1.5 + (k % 2 == 0 ? .1 * r : .9 + .1 * (5 - r)) + reach;
                    if (front <= t) { arrived++; latest = Math.Max(latest, front); }
                }
                int[] hues = { 0, 30, 105, 150, 190, 225, 270, 315 };
                // In single colour only the dark edge of each front shows.
                Lit(slot, hues[Math.Max(0, arrived - 1) % 8], arrived == 0 ? 0 : mono && arrived > 1 && t - latest < .15 ? .35 : 1);
                break;
        }
    }

    private void FromSparks(int slot, double t, Func<Spark, double> level, Func<Spark, double>? hueShift = null)
    {
        double best = 0, hue = 0;
        foreach (var s in sparks)
        {
            double l = level(s);
            if (l > best) { best = l; hue = s.Hue + (hueShift?.Invoke(s) ?? 0); }
        }
        Lit(slot, hue, best);
    }
}
