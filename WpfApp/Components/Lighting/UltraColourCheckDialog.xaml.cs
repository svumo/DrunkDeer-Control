using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Driver;
using WpfApp.Profile;
using Button = System.Windows.Controls.Button;
using Clipboard = System.Windows.Clipboard;
using Color = System.Windows.Media.Color;
using Orientation = System.Windows.Controls.Orientation;

namespace WpfApp.Components.Lighting;

// Remote diagnostic for the OEM A75 Ultra's colours. The SDK map we built
// the lighting card from may have the colour bytes or the single-colour
// flag the wrong way round, and nobody on the team has an Ultra. So this
// sets Always light with one test colour at a time, asks the user what the
// keys show, works out which byte drives which colour, and puts the user's
// lighting back. The answers become a report to paste back to us, and a
// fix the user can save on the spot.
public partial class UltraColourCheckDialog : Window
{
    private const byte AlwaysLight = 8, TestBrightness = 9, Full = 0xFF;

    private readonly KeyboardWithSpecs? kb; // null only in the --lighting-preview dev window
    private readonly Settings settings;
    private readonly byte tourSpeedRaw; // the card's speed, so the tour can be filmed at the speed the user runs
    private byte[]? original;            // 0x08..0x10 before we started
    private bool restored = true;        // nothing to put back yet
    private bool busy;

    private enum Phase { Intro, Testing, Done }
    private Phase phase = Phase.Intro;

    private sealed record Step(string Label, Dictionary<int, byte> Bytes);
    private readonly List<(Step Step, string Readback, string Answer)> log = new();
    private Step? current;
    private int stepNo;
    private const int StepCount = 5;
    private byte flagForSingle;          // the 0x0C value that gave one colour

    private static readonly (string Name, Color Swatch)[] Answers =
    {
        ("Red", Color.FromRgb(230, 40, 40)), ("Green", Color.FromRgb(40, 200, 70)), ("Blue", Color.FromRgb(50, 90, 240)),
        ("White", Color.FromRgb(245, 245, 245)), ("Yellow", Color.FromRgb(240, 220, 40)), ("Cyan", Color.FromRgb(40, 210, 220)),
        ("Magenta", Color.FromRgb(220, 50, 210)),
    };
    private const string Several = "Several colours", Dark = "Off / dark", Other = "Something else";

    private int[]? detectedBytes;
    private bool? detectedInverted;

    public UltraColourCheckDialog(KeyboardWithSpecs? kb, Settings settings, byte tourSpeedRaw = 2)
    {
        InitializeComponent();
        this.kb = kb;
        this.settings = settings;
        this.tourSpeedRaw = tourSpeedRaw;
        StepText.Text = "Have the keyboard where you can see it, then press Start.";
        Closing += OnClosing;
        StepText.Text = "Two ways to help:\n• Colour check: about a minute, you say what colour the keys show.\n• Effect tour: runs every effect for a few seconds with its code on screen. Film the keyboard and this window together and send us the video.";
    }

    // ---- Effect tour -----------------------------------------------------------

    private const int TourSeconds = 6;
    private CancellationTokenSource? tourCts;
    private bool closeAfterTour;
    private readonly List<string> tourLog = new();

    private async void TourButton_Click(object sender, RoutedEventArgs e)
    {
        if (busy || phase != Phase.Intro) return;
        if (kb is null) { StatusText.Text = "Plug in the keyboard first."; return; }
        SetBusy(true, "Reading the keyboard's lighting…");
        original = await UltraSync.OnKeyboard(kb!.Value, s => Gen2UltraLighting.ReadRaw(s), null);
        if (original is null)
        {
            SetBusy(false, "Couldn't read the keyboard. Make sure it's plugged in and nothing else (like the official site) is using it, then try again.");
            return;
        }
        SetBusy(false, "");
        Gen2KeyTriggerSync.Learn($"LIGHTCHECK TOUR: start, original 0x08..0x10 = {Hex(original)}");
        phase = Phase.Testing;
        PrimaryButton.Visibility = Visibility.Collapsed;
        TourButton.Visibility = Visibility.Collapsed;
        TourCode.Visibility = Visibility.Visible;
        HeaderTitle.Text = "Effect tour";
        var steps = Gen2UltraLighting.Effects.SelectMany(fx => new[] { (fx.Code, fx.Name, Single: true), (fx.Code, fx.Name, Single: false) }).ToArray();
        HeaderSubtitle.Text = $"Film the keyboard and this window together. Each effect runs twice: first in one colour (white), then in its own colours. About {steps.Length * TourSeconds / 60 + 1} minutes. Cancel stops early; your lighting is put back either way.";
        tourCts = new CancellationTokenSource();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        restored = false;
        try
        {
            for (int i = 0; i < steps.Length && !tourCts.IsCancellationRequested; i++)
            {
                var (code, name, single) = steps[i];
                // White (all colour bytes FF) looks the same whatever order the
                // colour bytes are in. Flag set for the polarity the app uses now.
                byte flag = single == Gen2UltraLighting.SingleFlagInverted ? (byte)1 : (byte)0;
                var bytes = new Dictionary<int, byte>
                {
                    [Gen2UltraLighting.EffectByte] = code, [Gen2UltraLighting.BrightnessByte] = TestBrightness,
                    [Gen2UltraLighting.SpeedByte] = tourSpeedRaw, [Gen2UltraLighting.SingleColorByte] = flag,
                    [0x0E] = Full, [0x0F] = Full, [0x10] = Full,
                };
                TourCode.Text = $"Code {code}";
                StepText.Text = $"{name}: {(single ? "one colour (white)" : "its own colours")}";
                StatusText.Text = $"{i + 1} of {steps.Length}";
                var r = await UltraSync.OnKeyboard(kb!.Value, s => Gen2UltraLighting.WriteRaw(s, bytes, $"tour code {code} single={single}"),
                    new Gen2UltraLighting.Result(false, null, "busy"));
                string line = $"t={clock.Elapsed.TotalSeconds:F1}s speedRaw={tourSpeedRaw} code={code} {name} single={single} {(r.Ok ? "ok" : "FAILED " + r.Message)}";
                tourLog.Add(line);
                Gen2KeyTriggerSync.Learn("LIGHTCHECK TOUR: " + line);
                try { await Task.Delay(TourSeconds * 1000, tourCts.Token); } catch (TaskCanceledException) { }
            }
        }
        finally
        {
            bool stopped = tourCts.IsCancellationRequested;
            tourCts = null;
            TourCode.Visibility = Visibility.Collapsed;
            await RestoreAsync();
            phase = Phase.Done;
            HeaderTitle.Text = stopped ? "Tour stopped" : "Tour finished";
            StepText.Text = (restored ? "Your lighting has been put back. " : "Your lighting couldn't be put back automatically; set it again on the card. ")
                + "Send us the video, and press Copy report so we can line the video up with the codes.";
            StatusText.Text = "";
            NotesPanel.Visibility = Visibility.Visible;
            CopyButton.Visibility = Visibility.Visible;
            CancelButton.Content = "Close";
            if (closeAfterTour) Close();
        }
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e)
    {
        if (tourCts is not null) { tourCts.Cancel(); return; }
        Close();
    }

    // ---- Flow ---------------------------------------------------------------

    private async void PrimaryButton_Click(object sender, RoutedEventArgs e)
    {
        if (busy) return;
        switch (phase)
        {
            case Phase.Intro: await StartAsync(); break;
            case Phase.Done: SaveFix(); break;
        }
    }

    private async Task StartAsync()
    {
        if (kb is null) { StatusText.Text = "Plug in the keyboard first."; return; }
        SetBusy(true, "Reading the keyboard's lighting…");
        original = await UltraSync.OnKeyboard(kb!.Value, s => Gen2UltraLighting.ReadRaw(s), null);
        if (original is null)
        {
            SetBusy(false, "Couldn't read the keyboard. Make sure it's plugged in and nothing else (like the official site) is using it, then try again.");
            return;
        }
        Gen2KeyTriggerSync.Learn($"LIGHTCHECK: start, original 0x08..0x10 = {Hex(original)}");
        phase = Phase.Testing;
        PrimaryButton.Visibility = Visibility.Collapsed;
        TourButton.Visibility = Visibility.Collapsed;
        await RunStepAsync(new Step("0x0C=00, 0x0E=FF", Colour(flag: 0x00, b0E: Full)));
    }

    private Dictionary<int, byte> Colour(byte flag, byte b0E = 0, byte b0F = 0, byte b10 = 0, byte? b0D = null)
    {
        var d = new Dictionary<int, byte>
        {
            [Gen2UltraLighting.EffectByte] = AlwaysLight,
            [Gen2UltraLighting.BrightnessByte] = TestBrightness,
            [Gen2UltraLighting.SingleColorByte] = flag,
            [0x0E] = b0E, [0x0F] = b0F, [0x10] = b10,
        };
        if (b0D is { } v) d[0x0D] = v;
        return d;
    }

    private async Task RunStepAsync(Step step)
    {
        current = step;
        stepNo++;
        restored = false;
        AnswerHost.Children.Clear();
        SetBusy(true, "Changing the lighting…");
        var r = await UltraSync.OnKeyboard(kb!.Value, s => Gen2UltraLighting.WriteRaw(s, step.Bytes, step.Label),
            new Gen2UltraLighting.Result(false, null, "The keyboard is busy."));
        if (!r.Ok)
        {
            log.Add((step, "write failed: " + r.Message, "-"));
            await FinishAsync($"The keyboard didn't take test {stepNo}: {r.Message}");
            return;
        }
        SetBusy(false, "");
        StepText.Text = $"Test {stepNo} of {StepCount}: what colour are the keys now? (Give it a second to change.)";
        foreach (var (name, swatch) in Answers) AnswerHost.Children.Add(AnswerButton(name, swatch));
        foreach (var name in new[] { Several, Dark, Other }) AnswerHost.Children.Add(AnswerButton(name, null));
    }

    private async void OnAnswer(string answer)
    {
        if (busy || current is null) return;
        log.Add((current, "ok", answer));
        Gen2KeyTriggerSync.Learn($"LIGHTCHECK: {current.Label} -> user saw {answer}");
        await NextAsync();
    }

    private static bool IsSingle(string a) => Answers.Any(x => x.Name == a);

    private async Task NextAsync()
    {
        switch (log.Count)
        {
            case 1:
                // Same colour with the flag the other way round.
                await RunStepAsync(new Step("0x0C=01, 0x0E=FF", Colour(flag: 0x01, b0E: Full)));
                return;
            case 2:
            {
                bool a = IsSingle(log[0].Answer), b = IsSingle(log[1].Answer);
                if (!a && !b)
                {
                    await FinishAsync("Neither test showed a single colour, so the colour bytes couldn't be checked. The report still helps: please send it.");
                    return;
                }
                // SDK: 0 = single colour on. Only call it inverted when 1 gave
                // the single colour and 0 didn't.
                detectedInverted = b && !a;
                flagForSingle = detectedInverted == true ? (byte)0x01 : (byte)0x00;
                await RunStepAsync(new Step($"0x0C={flagForSingle:x2}, 0x0F=FF", Colour(flagForSingle, b0F: Full)));
                return;
            }
            case 3:
                await RunStepAsync(new Step($"0x0C={flagForSingle:x2}, 0x10=FF", Colour(flagForSingle, b10: Full)));
                return;
            case 4:
                await RunStepAsync(new Step($"0x0C={flagForSingle:x2}, 0x0D=FF only", Colour(flagForSingle, b0D: Full)));
                return;
            default:
                await FinishAsync(null);
                return;
        }
    }

    private async Task FinishAsync(string? problem)
    {
        AnswerHost.Children.Clear();
        await RestoreAsync();
        phase = Phase.Done;
        Analyse();

        var sb = new StringBuilder();
        if (problem is not null) sb.AppendLine(problem);
        else if (detectedBytes is null) sb.AppendLine("The answers didn't pin down red, green and blue, so there's no fix to save. Please send the report.");
        else
        {
            bool sameAsNow = detectedBytes.SequenceEqual(Gen2UltraLighting.ColourBytes)
                && detectedInverted == Gen2UltraLighting.SingleFlagInverted;
            sb.AppendLine(sameAsNow
                ? "Your keyboard's colours are wired the way the app already expects. Please send the report so we can look elsewhere."
                : "Found it: your keyboard stores its colours differently from what the app assumed. Press Save fix, then pick your colour and Apply again.");
            PrimaryButton.Content = "Save fix";
            PrimaryButton.Visibility = sameAsNow ? Visibility.Collapsed : Visibility.Visible;
        }
        sb.Append(restored ? "Your lighting has been put back." : "Your lighting couldn't be put back automatically; set it again on the card.");
        HeaderTitle.Text = "Done";
        StepText.Text = sb.ToString();
        StatusText.Text = "Press Copy report and paste it to us (Discord or GitHub).";
        NotesPanel.Visibility = Visibility.Visible;
        CopyButton.Visibility = Visibility.Visible;
        CancelButton.Content = "Close";
    }

    // Which byte made red, green and blue.
    private void Analyse()
    {
        if (log.Count < 5 || log.Any(l => l.Readback != "ok")) return;
        string first = detectedInverted == true ? log[1].Answer : log[0].Answer;
        var seen = new (int Byte, string Answer)[] { (0x0E, first), (0x0F, log[2].Answer), (0x10, log[3].Answer), (0x0D, log[4].Answer) };
        int? Find(string c) { var m = seen.Where(x => x.Answer == c).ToArray(); return m.Length == 1 ? m[0].Byte : null; }
        if (Find("Red") is int r && Find("Green") is int g && Find("Blue") is int b)
            detectedBytes = new[] { r, g, b };
    }

    private async Task RestoreAsync()
    {
        if (restored || original is null) { restored = true; return; }
        SetBusy(true, "Putting your lighting back…");
        var bytes = new Dictionary<int, byte>();
        for (int i = 0; i < original.Length; i++) bytes[Gen2UltraLighting.First + i] = original[i];
        var r = await UltraSync.OnKeyboard(kb!.Value, s => Gen2UltraLighting.WriteRaw(s, bytes, "restore"),
            new Gen2UltraLighting.Result(false, null, "busy"));
        restored = r.Ok;
        Gen2KeyTriggerSync.Learn($"LIGHTCHECK: restore {(r.Ok ? "ok" : "FAILED: " + r.Message)}");
        SetBusy(false, "");
    }

    private void SaveFix()
    {
        if (detectedBytes is null) return;
        settings.UltraColourBytes = Gen2UltraLighting.FormatColourBytes(detectedBytes);
        settings.UltraSingleFlagInverted = detectedInverted == true;
        Gen2UltraLighting.Configure(settings.UltraColourBytes, settings.UltraSingleFlagInverted);
        Gen2KeyTriggerSync.Learn($"LIGHTCHECK: saved fix bytes={settings.UltraColourBytes} inverted={settings.UltraSingleFlagInverted}");
        PrimaryButton.Visibility = Visibility.Collapsed;
        StatusText.Text = "Saved. Pick your colour on the card and press Apply to keyboard. Please still send the report.";
        SavedFix = true;
    }

    public bool SavedFix { get; private set; }

    // ---- Report ---------------------------------------------------------------

    private string Report()
    {
        var sb = new StringBuilder();
        sb.AppendLine($"A75 Ultra colour check, DrunkDeer Control {UpdateChecker.CurrentLabel}");
        sb.AppendLine($"original 0x08..0x10: {(original is null ? "?" : Hex(original))}");
        sb.AppendLine($"app before: bytes={Gen2UltraLighting.FormatColourBytes(Gen2UltraLighting.ColourBytes)} inverted={Gen2UltraLighting.SingleFlagInverted}");
        foreach (var (step, rb, ans) in log) sb.AppendLine($"{step.Label}: {(rb == "ok" ? ans : rb)}");
        sb.AppendLine($"result: bytes(R,G,B)={(detectedBytes is null ? "?" : Gen2UltraLighting.FormatColourBytes(detectedBytes))} singleFlagInverted={(detectedInverted?.ToString() ?? "?")} restored={restored} saved={SavedFix}");
        foreach (var line in tourLog) sb.AppendLine("tour " + line);
        if (!string.IsNullOrWhiteSpace(NotesBox.Text)) sb.AppendLine("notes: " + NotesBox.Text.Trim());
        return sb.ToString();
    }

    private void CopyButton_Click(object sender, RoutedEventArgs e)
    {
        var text = Report();
        Gen2KeyTriggerSync.Learn("LIGHTCHECK report:\n" + text);
        try { Clipboard.SetText(text); StatusText.Text = "Copied. Paste it to us (Discord or GitHub)."; }
        catch (System.Runtime.InteropServices.ExternalException) { StatusText.Text = "Couldn't reach the clipboard. The report is also in ultra-learn.log."; }
    }

    // ---- Plumbing ---------------------------------------------------------------

    private Button AnswerButton(string name, Color? swatch)
    {
        var content = new StackPanel { Orientation = Orientation.Horizontal };
        if (swatch is { } c)
            content.Children.Add(new Border
            {
                Width = 14, Height = 14, Margin = new Thickness(0, 0, 6, 0),
                CornerRadius = (CornerRadius)FindResource("DdRadiusSm"),
                Background = new SolidColorBrush(c),
                VerticalAlignment = VerticalAlignment.Center,
            });
        content.Children.Add(new TextBlock { Text = name, VerticalAlignment = VerticalAlignment.Center });
        var btn = new Button
        {
            Content = content,
            Style = (Style)FindResource("GlassSubtleBtn"),
            Margin = new Thickness(0, 0, 8, 8),
        };
        System.Windows.Automation.AutomationProperties.SetName(btn, name);
        btn.Click += (_, _) => OnAnswer(name);
        return btn;
    }

    private void SetBusy(bool on, string status)
    {
        busy = on;
        StatusText.Text = status;
        foreach (var b in AnswerHost.Children.OfType<Button>()) b.IsEnabled = !on;
        PrimaryButton.IsEnabled = !on;
    }

    private static string Hex(byte[] b) => string.Join(' ', b.Select(x => x.ToString("x2")));

    private async void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (tourCts is not null) { e.Cancel = true; closeAfterTour = true; tourCts.Cancel(); return; }
        if (restored) return;
        e.Cancel = true;
        if (busy) return;
        await RestoreAsync();
        Close();
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();

    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed) DragMove();
    }
}
