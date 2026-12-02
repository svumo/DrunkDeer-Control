using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using Driver;
using HidSharp;
using WpfApp.Components.KeyboardView;
using WpfApp.Profile;
using WpfApp.ViewModels;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using Key = System.Windows.Input.Key;
using KeyboardKey = System.Windows.Input.Keyboard;
using ModifierKeys = System.Windows.Input.ModifierKeys;
using Color = System.Windows.Media.Color;
using Brush = System.Windows.Media.Brush;
using SolidColorBrush = System.Windows.Media.SolidColorBrush;

namespace WpfApp.Components.Lighting;

// Phase 2 RGB lighting editor. Hosts both the preset-mode controls (Off /
// Always On / Breath, brightness + speed) and the per-key custom painter
// (LightingCanvas + colour picker + quick presets + undo/redo).
//
// Dispatch on Sync:
//   * Mode in {Off, AlwaysOn, Breath, Marquee, Neon}  →  BuildLedModePacket
//   * Mode == ModeCustom                              →  BuildPerKeyRgbPackets
//
// Custom mode is gated by FirmwareCapabilities.SupportsCustomRgb (set via
// ApplyCapability). Even with the capability flag true the FIRST sync of
// a custom packet shows a brick-confirmation Window — once the user
// confirms, Settings.RgbCustomBrickAcknowledged sticks and the modal
// never reappears.
public partial class LightingView : System.Windows.Controls.UserControl
{
    private readonly KeyboardManager keyboardManager;
    private readonly Settings settings;
    private ProfileManager? profileManager;
    private ProfileItem? activeProfile;
    // Starts true to swallow ValueChanged events fired during InitializeComponent
    // — when WPF coerces Slider.Value from the XAML default to the (non-zero)
    // Minimum, ValueChanged fires before the rest of the named elements exist.
    private bool suppressSliderWriteback = true;
    private FirmwareCapabilities? currentCaps;

    // Selection model shared with the LightingCanvas. Kept here so paint
    // actions can read SelectedKeys without going through the canvas's
    // public surface every time.
    private readonly KeyboardCanvasViewModel canvasVm = new();

    // Current paint colour. Sliders, hex input, swatches, eyedropper, and
    // RGB sliders all converge on these three bytes; the current-colour
    // swatch and hex textbox reflect them on every change.
    private byte activeR = 0x95, activeG = 0x75, activeB = 0xCD;

    // Recent colours MRU. Persisted to Settings.RecentLightingColorsJson on
    // every change. Capped at MaxRecent — older entries fall off the tail.
    private const int MaxRecent = 12;
    private readonly List<(byte R, byte G, byte B)> recent = new();

    // Undo / redo. Each entry is a full 378-byte snapshot of LightingProfile
    // .KeyColors (cheap to copy; rebuilding from a diff would be more code
    // for no real win at this size). Bounded so a runaway interaction
    // doesn't grow the stack indefinitely.
    private const int MaxHistory = 64;
    private readonly Stack<byte[]> undoStack = new();
    private readonly Stack<byte[]> redoStack = new();

    public LightingViewModel ViewModel { get; } = new();

    // "Custom (per-key colours)" sits in the effect list itself so the box
    // always names what the profile uses (it used to go blank in Custom).
    private static readonly RgbEffectCatalog.Entry CustomEntry =
        new(LightingProfile.ModeCustom, "Custom (per-key colours)", true, false, false);
    private bool customAvailable;

    // Live editing. Colour changes paint the selected keys straight away;
    // one undo step covers everything done to one selection, and the colour
    // goes into Recent when the selection changes.
    private bool liveUndoPushed;
    private (byte R, byte G, byte B)? pendingRecent;

    // Live preview on the keyboard: each change is sent ~200 ms after the
    // last edit, one write at a time, latest state wins.
    private readonly System.Windows.Threading.DispatcherTimer liveTimer = new() { Interval = TimeSpan.FromMilliseconds(200) };
    private bool livePushInFlight, livePushPending, liveAckHintShown;

    // On-screen effect preview: ~30 fps, and only while the tab is on screen,
    // the window isn't minimised and the effect actually animates.
    private readonly System.Windows.Threading.DispatcherTimer previewTimer = new() { Interval = TimeSpan.FromMilliseconds(33) };
    private readonly System.Diagnostics.Stopwatch previewClock = System.Diagnostics.Stopwatch.StartNew();
    private System.Windows.Window? hostWindow;

    // OEM A75 Ultra (19F5:FB3E): its own card, see Gen2UltraLighting.
    private bool isUltra;
    private bool previewUltra;
    private string? ultraReadFor;
    private byte ultraR = 0x95, ultraG = 0x75, ultraB = 0xCD;

    public LightingView(KeyboardManager keyboardManager, Settings settings)
    {
        this.keyboardManager = keyboardManager;
        this.settings = settings;
        // A75 Ultra colour wiring saved by the colour check (empty = default).
        Gen2UltraLighting.Configure(settings.UltraColourBytes, settings.UltraSingleFlagInverted);
        InitializeComponent();
        DataContext = ViewModel;
        if (Environment.GetCommandLineArgs().Contains("--lighting-demo"))
            EffectDemoButton.Visibility = Visibility.Visible;
        ViewModel.PropertyChanged += OnViewModelChanged;
        keyboardManager.ConnectedKeyboardChanged += _ => Dispatcher.Invoke(RefreshConnectivity);

        // Hook the canvas up to the shared selection VM + colour-pick event.
        PaintCanvas.AttachSelectionViewModel(canvasVm);
        PaintCanvas.KeyColorPicked += OnCanvasColorPicked;
        canvasVm.SelectedKeys.CollectionChanged += (_, _) =>
        {
            EndLiveEdit();
            RefreshSelectionStatus();
            SyncPickerFromSingleSelection();
        };
        // Resolve & install the active model's layout. Hot-plug to a
        // different keyboard model updates this via ApplyCapability.
        ApplyCanvasLayoutForCurrentKeyboard();

        // Seed palette swatches, recent colours strip, custom brightness.
        BuildPaletteGrid();
        LoadRecentFromSettings();
        RefreshRecentGrid();
        SyncPickerVisualsFromActive();
        LiveToggle.IsChecked = settings.LightingLivePreview;
        liveTimer.Tick += OnLiveTimerTick;
        previewTimer.Tick += (_, _) => PaintCanvas.RefreshAllTints();
        IsVisibleChanged += (_, _) => RefreshPreview();
        Loaded += (_, _) =>
        {
            if (hostWindow is not null) return;
            hostWindow = System.Windows.Window.GetWindow(this);
            if (hostWindow is not null) hostWindow.StateChanged += (_, _) => RefreshPreview();
            RefreshPreview();
        };
        BuildUltraControls();

        // Populate the effect dropdown from the catalog. One-shot per view.
        EnsureEffectDropdownPopulated();
        BuildColourIndexSwatches();

        // Keyboard shortcuts for undo / redo / select-all / paint when the
        // Lighting view has focus.
        PreviewKeyDown += OnPreviewKeyDown;

        RefreshConnectivity();
        RefreshDirtyDot();
        RefreshControlEnables();
        RefreshSelectionStatus();
        suppressSliderWriteback = false;
    }

    // Called by MainWindow whenever the connected keyboard's
    // FirmwareCapabilities change (initial connect, hot-plug, disconnect).
    //
    // Off / Always On / Breath are NOT gated here: they're the universal
    // baseline across every RGB-capable DrunkDeer firmware and must remain
    // editable offline. Custom is a separate gate (SupportsCustomRgb) —
    // disabled when null caps / unsupported model. Marquee / Neon stay
    // locked behind VerifiedRgbModes until JS extraction pins their codes.
    public void ApplyCapability(FirmwareCapabilities? caps)
    {
        currentCaps = caps;
        if (EffectDropdown is null) return;

        // Custom (per-key colours) is its own gate.
        customAvailable = caps?.SupportsCustomRgb ?? false;
        RefreshEffectHint();
        RefreshConnectivity();

        // The connected model might have changed too — refresh the canvas
        // layout so paint applies to the right keyboard.
        ApplyCanvasLayoutForCurrentKeyboard();
    }

    public void Attach(ProfileManager pm)
    {
        profileManager = pm;
        pm.CurrentProfileChanged += (_, item) => Dispatcher.Invoke(() => Rehydrate(item));
        if (pm.CurrentIndex >= 0 && pm.CurrentIndex < pm.Profiles.Count)
        {
            Rehydrate(pm.Profiles[pm.CurrentIndex]);
        }
    }

    private void Rehydrate(ProfileItem item)
    {
        activeProfile = item;
        suppressSliderWriteback = true;
        try
        {
            ViewModel.Hydrate(item.LightingProfile);
            // Custom used to take its brightness from a separate app-wide
            // "Output brightness" slider; it now uses the profile's own
            // Brightness. Profiles saved before that carry 0 there.
            if (ViewModel.Mode == LightingProfile.ModeCustom && ViewModel.Brightness == 0)
                ViewModel.Brightness = settings.CustomRgbBrightnessScale;
            BrightnessSlider.Value = ViewModel.Brightness;
            SpeedSlider.Value = ViewModel.Speed;
            UpdatePresetRadioFromMode();

            // Per-key colours: rebuild from the profile's stored KeyColors,
            // or fall back to an empty buffer. Hand the reference to the
            // canvas so paint actions mutate the same array we serialise.
            var lp = item.LightingProfile;
            var colors = lp?.KeyColors ?? Array.Empty<byte>();
            // Re-allocate to 378 bytes so PaintKeys has room to write without
            // each call having to grow the buffer.
            if (colors.Length < 126 * 3)
            {
                var grown = new byte[126 * 3];
                Array.Copy(colors, grown, Math.Min(colors.Length, grown.Length));
                colors = grown;
            }
            PaintCanvas.SetKeyColors(colors);

            // Clear undo / redo on profile switch — the new profile's
            // history is its own concern; sharing across profiles would
            // produce nonsense diffs. Same reasoning clears the selection:
            // a code like "w" might be painted very differently on the
            // new profile, so carrying selection over is more confusing
            // than helpful.
            undoStack.Clear();
            redoStack.Clear();
            canvasVm.ClearSelection();
            RefreshUndoRedoButtons();
        }
        finally { suppressSliderWriteback = false; }
        RefreshCustomCardVisibility();
        RefreshDirtyDot();
        RefreshControlEnables();
        RefreshValueLabels();
        RefreshSelectionStatus();
        RefreshPreview();
        ViewModel.StatusMessage = string.Empty;
    }

    private void UpdatePresetRadioFromMode()
    {
        // Custom toggle reflects ModeCustom selection. Dropdown selection
        // tracks any catalog entry. When in Custom mode, dropdown shows
        // no selection (the user is in per-key paint mode, not a preset).
        suppressSliderWriteback = true;
        try
        {
            if (ViewModel.Mode == LightingProfile.ModeCustom)
            {
                EffectDropdown.SelectedItem = CustomEntry;
            }
            else
            {
                // Select the dropdown item whose Code matches Mode.
                foreach (var item in EffectDropdown.Items)
                {
                    if (item is RgbEffectCatalog.Entry entry && entry.Code == ViewModel.Mode)
                    {
                        EffectDropdown.SelectedItem = item;
                        return;
                    }
                }
                // Mode is outside the catalog (shouldn't happen — IsAllowedMode
                // rejects). Leave dropdown unselected so the user notices.
                EffectDropdown.SelectedItem = null;
            }
        }
        finally
        {
            suppressSliderWriteback = false;
        }
    }

    // Populate the dropdown once on first load. Called from constructor /
    // first ApplyCapability. Items are RgbEffectCatalog.Entry records —
    // ComboBox uses DisplayName as the visible text via overriding the
    // item template would be cleaner, but ToString returns the record's
    // synthesised string which is noisy, so we set DisplayMemberPath.
    private bool effectDropdownInitialized;
    private void EnsureEffectDropdownPopulated()
    {
        if (effectDropdownInitialized || EffectDropdown is null) return;
        // DisplayName rendering is handled by the ItemTemplate + selection-box
        // TextBlock in DdComboBoxStyle. Do NOT set DisplayMemberPath here — it
        // conflicts with the style's ItemTemplate and made the collapsed box
        // fall back to the record's ToString() ("Entry {…}", clipped to "E").
        foreach (var entry in RgbEffectCatalog.All)
        {
            EffectDropdown.Items.Add(entry);
            if (entry.Code == LightingProfile.ModeOff) EffectDropdown.Items.Add(CustomEntry);
        }
        effectDropdownInitialized = true;
    }

    private void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(LightingViewModel.IsDirty):
                RefreshDirtyDot();
                break;
            case nameof(LightingViewModel.IsBrightnessEnabled):
            case nameof(LightingViewModel.IsSpeedEnabled):
                RefreshControlEnables();
                break;
            case nameof(LightingViewModel.IsColourIndexEnabled):
            case nameof(LightingViewModel.ColourIndex):
                RefreshColourPaletteVisuals();
                RefreshPreview();
                break;
            case nameof(LightingViewModel.Brightness):
            case nameof(LightingViewModel.Speed):
                RefreshPreview();
                break;
            case nameof(LightingViewModel.StatusMessage):
            case nameof(LightingViewModel.HasStatusMessage):
                RefreshStatusBanner();
                break;
            case nameof(LightingViewModel.Mode):
                RefreshCustomCardVisibility();
                RefreshControlEnables();
                RefreshPreview();
                break;
        }
    }

    private void RefreshDirtyDot()
    {
        if (UnsyncedChip is null) return;
        // With Live on, edits reach the keyboard within ~200 ms, so the hint
        // would only flash. Show it when Live is off.
        bool live = LiveToggle?.IsChecked == true;
        UnsyncedChip.Visibility = ViewModel.IsDirty && !isUltra && !live ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RefreshControlEnables()
    {
        if (BrightnessSlider is null || SpeedSlider is null || SpeedLabel is null) return;
        BrightnessSlider.IsEnabled = ViewModel.IsBrightnessEnabled;
        SpeedSlider.IsEnabled = ViewModel.IsSpeedEnabled;
        SpeedLabel.Opacity = ViewModel.IsSpeedEnabled ? 1.0 : 0.5;
        // Per-key colours have no animation, so Speed would only be noise.
        SpeedRow.Visibility = ViewModel.Mode == LightingProfile.ModeCustom ? Visibility.Collapsed : Visibility.Visible;
        RefreshColourPaletteVisuals();
    }

    // ---- Preset colour palette (ColourIndex) -----------------------------

    // The official driver's m_default_rgbs palette, in wire-index order 0..6.
    private static readonly (string Name, byte R, byte G, byte B)[] ColourIndexPalette =
    [
        ("Red",     0xFF, 0x00, 0x00),
        ("Green",   0x00, 0xFF, 0x00),
        ("Blue",    0x00, 0x00, 0xFF),
        ("Yellow",  0xFF, 0xFF, 0x00),
        ("Magenta", 0xFF, 0x00, 0xFF),
        ("Cyan",    0x00, 0xFF, 0xFF),
        ("White",   0xFF, 0xFF, 0xFF),
    ];

    private readonly List<System.Windows.Controls.Button> colourIndexSwatches = new(ColourIndexPalette.Length);

    private void BuildColourIndexSwatches()
    {
        if (ColourSwatchHost is null) return;
        ColourSwatchHost.Children.Clear();
        colourIndexSwatches.Clear();
        for (byte i = 0; i < ColourIndexPalette.Length; i++)
        {
            var (name, r, g, b) = ColourIndexPalette[i];
            byte captured = i;
            // Same shape as the per-key painter's swatches (MakeSwatchButton)
            // but without its click handler, which would also change the
            // painter's active colour.
            var btn = new System.Windows.Controls.Button
            {
                Background = new SolidColorBrush(Color.FromRgb(r, g, b)),
                BorderBrush = (Brush)FindResource("DdBorderThin"),
                BorderThickness = new Thickness(1),
                Margin = new Thickness(0, 0, 6, 0),
                Height = 22,
                Width = 22,
                Cursor = System.Windows.Input.Cursors.Hand,
                ToolTip = name,
            };
            System.Windows.Automation.AutomationProperties.SetName(btn, $"Effect colour {name}");
            btn.Click += (_, _) => OnColourSwatchClicked(captured);
            ColourSwatchHost.Children.Add(btn);
            colourIndexSwatches.Add(btn);
        }
        RefreshColourPaletteVisuals();
    }

    private void OnColourSwatchClicked(byte index)
    {
        if (suppressSliderWriteback || index == ViewModel.ColourIndex) return;
        ViewModel.ColourIndex = index;
        PersistToProfile();
    }

    private void RefreshColourPaletteVisuals()
    {
        if (ColourPaletteRow is null) return;
        ColourPaletteRow.Visibility = ViewModel.IsColourIndexEnabled ? Visibility.Visible : Visibility.Collapsed;
        var accent = (Brush)FindResource("DdAccent");
        var idle = (Brush)FindResource("DdBorderThin");
        for (int i = 0; i < colourIndexSwatches.Count; i++)
        {
            colourIndexSwatches[i].BorderBrush = i == ViewModel.ColourIndex ? accent : idle;
            colourIndexSwatches[i].BorderThickness = new Thickness(i == ViewModel.ColourIndex ? 2 : 1);
        }
    }

    private void RefreshConnectivity()
    {
        if (SyncButton is null) return;
        bool connected = keyboardManager.IsConnected();
        SyncButton.IsEnabled = connected;
        SyncButton.ToolTip = connected
            ? "Send this profile's lighting to the keyboard."
            : "Connect a keyboard to sync.";

        var kb = keyboardManager.KeyboardWithSpecs;
        bool ultra = previewUltra || (connected && kb is { } k && k.Specs.IsReadOnly && k.Specs.IsOemGen2);
        if (ultra != isUltra)
        {
            isUltra = ultra;
            RefreshCustomCardVisibility();
        }
        if (!ultra) ultraReadFor = null;
        else if (kb is { } u && ultraReadFor != u.Keyboard.DevicePath)
        {
            ultraReadFor = u.Keyboard.DevicePath;
            _ = ReadUltraAsync();
        }
    }

    private void RefreshStatusBanner()
    {
        if (StatusBannerText is null || StatusBanner is null) return;
        StatusBannerText.Text = ViewModel.StatusMessage;
        StatusBanner.Visibility = ViewModel.HasStatusMessage ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RefreshValueLabels()
    {
        if (BrightnessValueText is null || SpeedValueText is null) return;
        BrightnessValueText.Text = $"{ViewModel.Brightness} / 9";
        SpeedValueText.Text = $"{ViewModel.Speed} / 9";
    }

    private void RefreshCustomCardVisibility()
    {
        if (CustomCard is null || PresetCard is null || UltraCard is null) return;
        bool custom = ViewModel.Mode == LightingProfile.ModeCustom;
        // The A75 Ultra keeps its lighting on the keyboard, so it gets its
        // own card and none of the profile-based controls.
        UltraCard.Visibility = isUltra ? Visibility.Visible : Visibility.Collapsed;
        if (!isUltra) UltraColorPopup.IsOpen = false;
        PresetCard.Visibility = isUltra ? Visibility.Collapsed : Visibility.Visible;
        // The on-screen keyboard shows for Custom (per-key colours) and for
        // preset effects (an animated preview). On the A75 Ultra it is a
        // preview only: per-key colours are painted on the official site, so
        // the editing tools are hidden and clicks do nothing.
        CustomCard.Visibility = Visibility.Visible;
        var paintTools = isUltra ? Visibility.Collapsed : Visibility.Visible;
        if (CustomToolbar is not null) CustomToolbar.Visibility = paintTools;
        if (SelectionStatusBorder is not null) SelectionStatusBorder.Visibility = paintTools;
        if (PaintToolsGrid is not null) PaintToolsGrid.Visibility = paintTools;
        if (PaintCanvas is not null) PaintCanvas.IsHitTestVisible = !isUltra;
        if (isUltra) canvasVm.ClearSelection();
        if (CustomCardTitle is not null)
            CustomCardTitle.Text = custom && !isUltra ? "Per-key colours" : "Live preview";
        if (CustomCardHint is not null)
            CustomCardHint.Text = isUltra
                ? "Approximate preview of the effect picked above, before you apply it, based on filming a real Ultra. Press-triggered effects show a pretend key press every couple of seconds."
                : custom
                ? "Select keys, then pick a colour: they change as you edit."
                : "Approximate preview of the effect. Press-triggered effects show a pretend key press every couple of seconds. Painting a key switches to Custom.";
        RefreshPreview();
        var headerButtons = isUltra ? Visibility.Collapsed : Visibility.Visible;
        SyncButton.Visibility = headerButtons;
        LightsOffButton.Visibility = headerButtons;
        LiveToggle.Visibility = headerButtons;
        RefreshDirtyDot();
        if (HeaderTitle is not null)
        {
            HeaderTitle.Text = isUltra ? "A75 Ultra lighting"
                : custom ? "Per-key colours"
                : "Preset effects";
        }
        RefreshEffectHint();
    }

    private void RefreshSelectionStatus()
    {
        if (SelectionStatus is null) return;
        int n = canvasVm.SelectedKeys.Count;
        if (n == 0)
        {
            SelectionStatus.Text = "Click a key to select. Shift-click for range. Ctrl-click toggles. Drag the background to marquee. Ctrl+A selects all. Esc clears.";
            return;
        }
        if (n == 1)
        {
            var code = canvasVm.SelectedKeys.First();
            var layout = ResolveLayoutFlat();
            var lk = layout.FirstOrDefault(k => k.Code == code);
            var hex = GetKeyHex(lk);
            SelectionStatus.Text = lk is not null
                ? $"1 key selected · {lk.Label} (slot {lk.KeyIndex}){(hex is null ? "" : $" · {hex}")}"
                : $"1 key selected · {code}";
            return;
        }
        // Multi-key: summarise the painted-count vs total
        int painted = 0;
        var buf = PaintCanvas.KeyColors;
        var layoutFlat = ResolveLayoutFlat();
        var codeToKey = new Dictionary<string, LayoutKey>(layoutFlat.Count);
        foreach (var lk in layoutFlat) codeToKey[lk.Code] = lk;
        foreach (var code in canvasVm.SelectedKeys)
        {
            if (!codeToKey.TryGetValue(code, out var lk)) continue;
            if (lk.KeyIndex < 0 || lk.KeyIndex >= 126 || buf is null) continue;
            int off = lk.KeyIndex * 3;
            if (off + 3 > buf.Length) continue;
            if (buf[off] != 0 || buf[off + 1] != 0 || buf[off + 2] != 0) painted++;
        }
        SelectionStatus.Text = $"{n} keys selected · {painted} already painted";
    }

    // When exactly one painted key is selected, populate the colour picker
    // with that key's current paint so the user can immediately tweak +
    // repaint without re-typing the hex. Unpainted single-selects and
    // multi-selects leave the picker alone — overwriting the user's in-
    // progress colour every time the selection changes would be hostile.
    private void SyncPickerFromSingleSelection()
    {
        if (canvasVm.SelectedKeys.Count != 1) return;
        var code = canvasVm.SelectedKeys.First();
        var lk = ResolveLayoutFlat().FirstOrDefault(k => k.Code == code);
        if (lk is null || lk.KeyIndex < 0 || lk.KeyIndex >= 126) return;
        var buf = PaintCanvas.KeyColors;
        if (buf is null) return;
        int off = lk.KeyIndex * 3;
        if (off + 3 > buf.Length) return;
        byte r = buf[off], g = buf[off + 1], b = buf[off + 2];
        if (r == 0 && g == 0 && b == 0) return;
        if (r == activeR && g == activeG && b == activeB) return;
        activeR = r; activeG = g; activeB = b;
        SyncPickerVisualsFromActive();
    }

    private string? GetKeyHex(LayoutKey? lk)
    {
        if (lk is null) return null;
        if (lk.KeyIndex < 0 || lk.KeyIndex >= 126) return null;
        var buf = PaintCanvas.KeyColors;
        if (buf is null) return null;
        int off = lk.KeyIndex * 3;
        if (off + 3 > buf.Length) return null;
        byte r = buf[off], g = buf[off + 1], b = buf[off + 2];
        if (r == 0 && g == 0 && b == 0) return "unpainted";
        return $"#{r:X2}{g:X2}{b:X2}";
    }

    // ---- Effect dropdown + Custom toggle --------------------------------

    private void OnEffectDropdownChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (!IsLoaded || suppressSliderWriteback) return;
        if (EffectDropdown.SelectedItem is not RgbEffectCatalog.Entry entry) return;
        if (entry.Code == ViewModel.Mode) return;
        if (entry.Code == LightingProfile.ModeCustom && !customAvailable)
        {
            UpdatePresetRadioFromMode();
            ViewModel.StatusMessage = keyboardManager.IsConnected()
                ? "Per-key colours aren't available on this keyboard yet."
                : "Connect your keyboard to use per-key colours.";
            return;
        }
        bool enteringCustom = entry.Code == LightingProfile.ModeCustom;
        ViewModel.Mode = entry.Code;
        if (enteringCustom && ViewModel.Brightness == 0)
        {
            ViewModel.Brightness = settings.CustomRgbBrightnessScale;
            suppressSliderWriteback = true;
            try { BrightnessSlider.Value = ViewModel.Brightness; } finally { suppressSliderWriteback = false; }
            RefreshValueLabels();
        }
        RefreshEffectHint();
        PersistToProfile();
    }

    // Preset effects (and every effect on the A75 Ultra card) animate on the
    // key canvas; Custom clears the preview so the painted colours show.
    private void RefreshPreview()
    {
        if (PaintCanvas is null) return;
        if (isUltra && !demoMode.HasValue) { RefreshUltraPreview(); return; }
        bool preset = demoMode.HasValue || ViewModel.Mode != LightingProfile.ModeCustom;
        if (!preset)
        {
            previewTimer.Stop();
            if (PaintCanvas.IsPreviewing) PaintCanvas.SetPreview(null);
            return;
        }
        byte mode = demoMode ?? ViewModel.Mode;
        int speed = demoMode.HasValue ? DemoSpeed : ViewModel.Speed;
        int brightness = demoMode.HasValue ? DemoBrightness : ViewModel.Brightness;
        int colourIndex = demoMode.HasValue ? 0 : Math.Min((int)ViewModel.ColourIndex, ColourIndexPalette.Length - 1);
        int count = Math.Max(1, ResolveLayoutFlat().Count);
        PaintCanvas.SetPreview((lk, x, y, row, order) => LightingEffectPreview.Color(
            mode, x, y, row, lk.Code, lk.KeyIndex, order, count,
            previewClock.Elapsed.TotalSeconds, speed, brightness, colourIndex));
        bool onScreen = IsVisible && hostWindow?.WindowState != WindowState.Minimized;
        if (onScreen && LightingEffectPreview.IsAnimated(mode)) previewTimer.Start();
        else previewTimer.Stop();
    }

    private void RefreshEffectHint()
    {
        if (EffectHint is null) return;
        EffectHint.Text = ViewModel.Mode == LightingProfile.ModeCustom
            ? "Paint keys below. Brightness applies to all of them."
            : customAvailable ? "Paint any key below to switch to Custom." : "";
    }

    // ---- Top sliders ----------------------------------------------------

    private void BrightnessSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (suppressSliderWriteback) return;
        ViewModel.Brightness = (byte)e.NewValue;
        RefreshValueLabels();
        PersistToProfile();
    }

    private void SpeedSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (suppressSliderWriteback) return;
        ViewModel.Speed = (byte)e.NewValue;
        RefreshValueLabels();
        PersistToProfile();
    }

    // ---- Custom-mode picker ---------------------------------------------

    private void RgbSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (suppressSliderWriteback) return;
        activeR = (byte)RSlider.Value;
        activeG = (byte)GSlider.Value;
        activeB = (byte)BSlider.Value;
        SyncPickerVisualsFromActive();
        ApplyLiveColor();
    }

    private void HexInput_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            CommitHexInput();
            e.Handled = true;
        }
    }

    private void HexInput_LostFocus(object sender, RoutedEventArgs e) => CommitHexInput();

    private void CommitHexInput()
    {
        var text = HexInput.Text?.Trim() ?? string.Empty;
        if (TryParseHexColor(text, out byte r, out byte g, out byte b))
        {
            bool changed = r != activeR || g != activeG || b != activeB;
            activeR = r; activeG = g; activeB = b;
            SyncPickerVisualsFromActive();
            if (changed) ApplyLiveColor();
        }
        else
        {
            // Restore the displayed value so the textbox doesn't show
            // garbage after an invalid entry.
            HexInput.Text = $"#{activeR:X2}{activeG:X2}{activeB:X2}";
        }
    }

    // Accepts "#rgb", "#rrggbb", "rrggbb", with case-insensitive hex. Returns
    // true on success; out params are valid only when result is true. Short-
    // form (#rgb) doubles each nibble like CSS does (#abc → #aabbcc).
    private static bool TryParseHexColor(string raw, out byte r, out byte g, out byte b)
    {
        r = g = b = 0;
        if (string.IsNullOrEmpty(raw)) return false;
        var s = raw.StartsWith("#") ? raw.Substring(1) : raw;
        if (s.Length == 3)
        {
            if (!byte.TryParse(new string(new[] { s[0], s[0] }), System.Globalization.NumberStyles.HexNumber, null, out r)) return false;
            if (!byte.TryParse(new string(new[] { s[1], s[1] }), System.Globalization.NumberStyles.HexNumber, null, out g)) return false;
            if (!byte.TryParse(new string(new[] { s[2], s[2] }), System.Globalization.NumberStyles.HexNumber, null, out b)) return false;
            return true;
        }
        if (s.Length == 6)
        {
            if (!byte.TryParse(s.Substring(0, 2), System.Globalization.NumberStyles.HexNumber, null, out r)) return false;
            if (!byte.TryParse(s.Substring(2, 2), System.Globalization.NumberStyles.HexNumber, null, out g)) return false;
            if (!byte.TryParse(s.Substring(4, 2), System.Globalization.NumberStyles.HexNumber, null, out b)) return false;
            return true;
        }
        return false;
    }

    private void SyncPickerVisualsFromActive()
    {
        suppressSliderWriteback = true;
        try
        {
            RSlider.Value = activeR;
            GSlider.Value = activeG;
            BSlider.Value = activeB;
            RText.Text = activeR.ToString();
            GText.Text = activeG.ToString();
            BText.Text = activeB.ToString();
            HexInput.Text = $"#{activeR:X2}{activeG:X2}{activeB:X2}";
            CurrentColorSwatch.Background = new SolidColorBrush(Color.FromRgb(activeR, activeG, activeB));

            // Also push the HSL representation. Skip if those sliders
            // haven't been materialized yet (XAML load order).
            if (HSlider is not null && SSlider is not null && LSlider is not null)
            {
                var (h, s, l) = RgbToHsl(activeR, activeG, activeB);
                HSlider.Value = h;
                SSlider.Value = s * 100;
                LSlider.Value = l * 100;
                HText.Text = ((int)h).ToString();
                SText.Text = ((int)(s * 100)).ToString();
                LText.Text = ((int)(l * 100)).ToString();
            }
        }
        finally { suppressSliderWriteback = false; }
    }

    private void HslSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (suppressSliderWriteback) return;
        if (HSlider is null || SSlider is null || LSlider is null) return;
        double h = HSlider.Value;
        double s = SSlider.Value / 100.0;
        double l = LSlider.Value / 100.0;
        var (r, g, b) = HslToRgb(h, s, l);
        activeR = r; activeG = g; activeB = b;
        // Update the RGB sliders + hex + swatch without recursing.
        SyncPickerVisualsFromActive();
        ApplyLiveColor();
    }

    // sRGB byte tuple → HSL. Hue in degrees (0..360), saturation + lightness
    // in [0..1]. Standard formula — see e.g. en.wikipedia.org/wiki/HSL_and_HSV.
    // Used to populate the HSL sliders whenever the RGB representation changes.
    private static (double H, double S, double L) RgbToHsl(byte rByte, byte gByte, byte bByte)
    {
        double r = rByte / 255.0;
        double g = gByte / 255.0;
        double b = bByte / 255.0;
        double max = Math.Max(r, Math.Max(g, b));
        double min = Math.Min(r, Math.Min(g, b));
        double l = (max + min) / 2.0;
        double h = 0.0, s = 0.0;
        if (max != min)
        {
            double d = max - min;
            s = l > 0.5 ? d / (2.0 - max - min) : d / (max + min);
            if (max == r)      h = (g - b) / d + (g < b ? 6.0 : 0.0);
            else if (max == g) h = (b - r) / d + 2.0;
            else               h = (r - g) / d + 4.0;
            h *= 60.0;
        }
        return (h, s, l);
    }

    private static (byte R, byte G, byte B) HslToRgb(double h, double s, double l)
    {
        // Clamp inputs defensively — slider Value coercion plus rounding can
        // sometimes push S/L outside [0,1].
        if (h < 0) h += 360;
        if (h >= 360) h -= 360;
        s = Math.Max(0, Math.Min(1, s));
        l = Math.Max(0, Math.Min(1, l));

        if (s == 0)
        {
            byte gray = (byte)Math.Round(l * 255.0);
            return (gray, gray, gray);
        }
        double q = l < 0.5 ? l * (1.0 + s) : l + s - l * s;
        double p = 2.0 * l - q;
        double hk = h / 360.0;
        double r = HueToRgb(p, q, hk + 1.0 / 3.0);
        double g = HueToRgb(p, q, hk);
        double b = HueToRgb(p, q, hk - 1.0 / 3.0);
        return (
            (byte)Math.Round(r * 255.0),
            (byte)Math.Round(g * 255.0),
            (byte)Math.Round(b * 255.0));
    }

    private static double HueToRgb(double p, double q, double t)
    {
        if (t < 0) t += 1;
        if (t > 1) t -= 1;
        if (t < 1.0 / 6.0) return p + (q - p) * 6.0 * t;
        if (t < 1.0 / 2.0) return q;
        if (t < 2.0 / 3.0) return p + (q - p) * (2.0 / 3.0 - t) * 6.0;
        return p;
    }

    // 12-swatch curated palette. Picked to span common gaming use cases
    // (red/green/blue/yellow accents) and a few muted accents the design
    // system uses elsewhere. Hot-swappable by editing this array — no
    // schema migration needed.
    private static readonly (byte R, byte G, byte B, string Name)[] Palette =
    [
        (0xFF, 0xFF, 0xFF, "White"),
        (0xCC, 0xCC, 0xCC, "Light grey"),
        (0xFF, 0x00, 0x00, "Red"),
        (0xFF, 0x6E, 0x40, "Coral"),
        (0xFF, 0xAB, 0x40, "Amber"),
        (0xFF, 0xEB, 0x3B, "Yellow"),
        (0x00, 0xC8, 0x53, "Green"),
        (0x00, 0xBC, 0xD4, "Cyan"),
        (0x21, 0x96, 0xF3, "Blue"),
        (0x95, 0x75, 0xCD, "DrunkDeer purple"),
        (0xE9, 0x1E, 0x63, "Pink"),
        (0x10, 0x10, 0x10, "Off"),
    ];

    private void BuildPaletteGrid()
    {
        PaletteGrid.Children.Clear();
        foreach (var entry in Palette)
            PaletteGrid.Children.Add(MakeSwatchButton(entry.R, entry.G, entry.B, entry.Name, isRecent: false));
    }

    private void RefreshRecentGrid()
    {
        RecentGrid.Children.Clear();
        // Pad to 12 slots so the strip's height stays stable as colours
        // accumulate.
        int painted = 0;
        foreach (var (r, g, b) in recent)
        {
            RecentGrid.Children.Add(MakeSwatchButton(r, g, b, $"#{r:X2}{g:X2}{b:X2}", isRecent: true));
            painted++;
            if (painted >= MaxRecent) break;
        }
        for (int i = painted; i < MaxRecent; i++)
            RecentGrid.Children.Add(MakePlaceholderSwatch());
    }

    private System.Windows.Controls.Button MakeSwatchButton(byte r, byte g, byte b, string tooltip, bool isRecent)
    {
        var btn = new System.Windows.Controls.Button
        {
            Background = new SolidColorBrush(Color.FromRgb(r, g, b)),
            BorderBrush = (Brush)FindResource("DdBorderThin"),
            BorderThickness = new Thickness(1),
            Margin = new Thickness(0, 0, 6, 6),
            Height = 26,
            Width = 26,
            Cursor = System.Windows.Input.Cursors.Hand,
            ToolTip = tooltip,
            Tag = (r, g, b),
            Template = SwatchTemplate(),
        };
        btn.Click += (_, _) =>
        {
            activeR = r; activeG = g; activeB = b;
            SyncPickerVisualsFromActive();
            // A swatch is an explicit pick: apply it even when the colour
            // didn't change, so it also fills a fresh selection.
            ApplyLiveColor(force: true);
        };
        return btn;
    }

    private System.Windows.Controls.Border MakePlaceholderSwatch() => new()
    {
        Background = (Brush)FindResource("DdSurface1"),
        BorderBrush = (Brush)FindResource("DdBorderThin"),
        BorderThickness = new Thickness(1),
        CornerRadius = (CornerRadius)FindResource("DdRadiusXs"),
        Margin = new Thickness(0, 0, 6, 6),
        Height = 26,
        Width = 26,
    };

    // Rounded swatch with a visible edge and an accent ring on hover.
    private static ControlTemplate? swatchTemplate;
    private static ControlTemplate SwatchTemplate()
    {
        if (swatchTemplate is not null) return swatchTemplate;
        var bd = new FrameworkElementFactory(typeof(Border), "Bd");
        bd.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(BackgroundProperty));
        bd.SetValue(Border.BorderBrushProperty, new TemplateBindingExtension(BorderBrushProperty));
        bd.SetValue(Border.BorderThicknessProperty, new TemplateBindingExtension(BorderThicknessProperty));
        bd.SetResourceReference(Border.CornerRadiusProperty, "DdRadiusXs");
        var t = new ControlTemplate(typeof(System.Windows.Controls.Button)) { VisualTree = bd };
        var hover = new Trigger { Property = IsMouseOverProperty, Value = true };
        hover.Setters.Add(new Setter(Border.BorderBrushProperty, new DynamicResourceExtension("DdAccentHi"), "Bd"));
        hover.Setters.Add(new Setter(Border.BorderThicknessProperty, new Thickness(2), "Bd"));
        t.Triggers.Add(hover);
        t.Seal();
        return swatchTemplate = t;
    }

    private void PushRecent(byte r, byte g, byte b)
    {
        // Don't push pure black as a "recent" — it's the clear colour, not
        // a paint intent.
        if (r == 0 && g == 0 && b == 0) return;
        var entry = (r, g, b);
        recent.RemoveAll(c => c.R == r && c.G == g && c.B == b);
        recent.Insert(0, entry);
        if (recent.Count > MaxRecent) recent.RemoveRange(MaxRecent, recent.Count - MaxRecent);
        SaveRecentToSettings();
        RefreshRecentGrid();
    }

    private void LoadRecentFromSettings()
    {
        recent.Clear();
        try
        {
            var parsed = JsonSerializer.Deserialize<string[]>(settings.RecentLightingColorsJson);
            if (parsed is null) return;
            foreach (var hex in parsed)
            {
                if (TryParseHexColor(hex, out byte r, out byte g, out byte b))
                    recent.Add((r, g, b));
                if (recent.Count >= MaxRecent) break;
            }
        }
        catch { /* malformed settings — start with an empty recent strip */ }
    }

    private void SaveRecentToSettings()
    {
        var hexes = recent.Select(c => $"#{c.R:X2}{c.G:X2}{c.B:X2}").ToArray();
        settings.RecentLightingColorsJson = JsonSerializer.Serialize(hexes);
        settings.Save();
    }

    // ---- Eyedropper -----------------------------------------------------

    // Eyedropper is a plain Button rather than a ToggleButton because the
    // GlassSubtleBtn style targets Button (not ToggleButton), and applying
    // it to a ToggleButton throws at XAML parse time. We track the on/off
    // state in code instead, and reflect it on the canvas + status banner.
    // Toggling adjusts the button's visual hint via opacity + tooltip text.
    private void OnEyedropperClicked(object sender, RoutedEventArgs e)
    {
        if (EyedropperToggle is null) return;
        PaintCanvas.EyedropperMode = !PaintCanvas.EyedropperMode;
        EyedropperToggle.Opacity = PaintCanvas.EyedropperMode ? 1.0 : 0.75;
        EyedropperToggle.ToolTip = PaintCanvas.EyedropperMode
            ? "Eyedropper active — click a painted key to pick its colour. Click again or press Esc to cancel."
            : "Eyedropper: click a painted key to pick its colour.";
        SelectionStatus.Text = PaintCanvas.EyedropperMode
            ? "Eyedropper: click a painted key to pick its colour. Esc cancels."
            : ResolveSelectionStatusText();
    }

    private string ResolveSelectionStatusText()
    {
        int n = canvasVm.SelectedKeys.Count;
        return n switch
        {
            0 => "Click a key to select. Shift-click for range. Ctrl-click toggles. Drag the background to marquee. Ctrl+A selects all. Esc clears.",
            1 => $"1 key selected · {canvasVm.SelectedKeys.First()}",
            _ => $"{n} keys selected",
        };
    }

    private void OnCanvasColorPicked(object? sender, KeyColorPickedEventArgs e)
    {
        activeR = e.R; activeG = e.G; activeB = e.B;
        SyncPickerVisualsFromActive();
        // Exit eyedropper mode after a successful pick — restore the
        // button's normal visual + tooltip.
        PaintCanvas.EyedropperMode = false;
        if (EyedropperToggle is not null)
        {
            EyedropperToggle.Opacity = 0.75;
            EyedropperToggle.ToolTip = "Eyedropper: click a painted key to pick its colour.";
        }
        SelectionStatus.Text = $"Picked colour from {e.Code}: #{e.R:X2}{e.G:X2}{e.B:X2}";
    }

    // ---- Paint actions --------------------------------------------------

    private void OnFillSelectionClicked(object sender, RoutedEventArgs e)
    {
        if (canvasVm.SelectedKeys.Count == 0)
        {
            ViewModel.StatusMessage = "Select keys first (click, shift-click, ctrl-click, or drag a box).";
            return;
        }
        ApplyLiveColor(force: true);
    }

    // Paints the selected keys with the picker colour as the user edits it.
    // Picker updates that come from selecting a key (SyncPickerFromSingle-
    // Selection) don't call this, so selecting never repaints anything.
    private void ApplyLiveColor(bool force = false)
    {
        if (isUltra) return;
        if (PaintCanvas.EyedropperMode || canvasVm.SelectedKeys.Count == 0) return;
        if (!EnsureCustomForPaint()) return;
        if (!liveUndoPushed)
        {
            PushUndoSnapshot();
            liveUndoPushed = true;
        }
        bool changed = PaintCanvas.PaintSelected(activeR, activeG, activeB);
        if (!changed && !force) return;
        pendingRecent = (activeR, activeG, activeB);
        PersistKeyColorsToProfile();
        RefreshSelectionStatus();
    }

    // The key editor is always on screen. Painting while a preset effect is
    // selected switches the effect to Custom, since per-key colours only
    // show in Custom. Returns false (with a message) where Custom isn't
    // available.
    private bool EnsureCustomForPaint()
    {
        if (ViewModel.Mode == LightingProfile.ModeCustom) return true;
        if (!customAvailable)
        {
            ViewModel.StatusMessage = keyboardManager.IsConnected()
                ? "Per-key colours aren't available on this keyboard yet."
                : "Connect your keyboard to paint keys.";
            return false;
        }
        ViewModel.Mode = LightingProfile.ModeCustom;
        if (ViewModel.Brightness == 0) ViewModel.Brightness = settings.CustomRgbBrightnessScale;
        suppressSliderWriteback = true;
        try { BrightnessSlider.Value = ViewModel.Brightness; } finally { suppressSliderWriteback = false; }
        UpdatePresetRadioFromMode();
        RefreshValueLabels();
        RefreshEffectHint();
        PersistToProfile();
        ViewModel.StatusMessage = "Switched the effect to Custom so your key colours show.";
        return true;
    }

    // A new selection starts a new undo step; the colour used on the old one
    // goes into Recent.
    private void EndLiveEdit()
    {
        liveUndoPushed = false;
        if (pendingRecent is { } c)
        {
            pendingRecent = null;
            PushRecent(c.R, c.G, c.B);
        }
    }

    private void OnClearSelectedClicked(object sender, RoutedEventArgs e)
    {
        if (canvasVm.SelectedKeys.Count == 0)
        {
            ViewModel.StatusMessage = "Nothing selected to clear.";
            return;
        }
        if (!EnsureCustomForPaint()) return;
        PushUndoSnapshot();
        PaintCanvas.ClearKeys(canvasVm.SelectedKeys.ToArray());
        PersistKeyColorsToProfile();
        ViewModel.StatusMessage = $"Cleared {canvasVm.SelectedKeys.Count} key(s) to black.";
    }

    private void OnClearAllClicked(object sender, RoutedEventArgs e)
    {
        if (!EnsureCustomForPaint()) return;
        PushUndoSnapshot();
        PaintCanvas.ClearAll();
        PersistKeyColorsToProfile();
        ViewModel.StatusMessage = "Cleared all keys.";
    }

    private void OnResetToFactoryClicked(object sender, RoutedEventArgs e)
    {
        PushUndoSnapshot();
        PaintCanvas.ClearAll();
        ViewModel.Mode = LightingProfile.ModeOff;
        UpdatePresetRadioFromMode();
        PersistKeyColorsToProfile();
        PersistToProfile();
        ViewModel.StatusMessage = "Reset to factory: all colours cleared, mode set to Off.";
    }

    private void OnQuickPresetClicked(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button b || b.Tag is not string tag) return;
        if (!EnsureCustomForPaint()) return;
        PushUndoSnapshot();
        ApplyQuickPreset(tag);
        PersistKeyColorsToProfile();
        ViewModel.StatusMessage = $"Applied preset: {tag}";
    }

    // Resolve the active layout from the connected keyboard and apply a
    // named preset by writing into the canvas's KeyColors buffer.
    //
    // Currently supported (all paint over whatever's currently there — undo
    // is captured before calling):
    //   - rainbow_rows: each row a different hue, full saturation
    //   - gaming_wasd:  WASD + arrows red, everything else dim white
    //   - fps:          WASD + Shift + Ctrl + Space + 1..5 green, rest dim
    //   - mono:         every visible key set to the current paint colour
    //   - modifiers:    paint Type=="mod" keys with current colour
    //   - letters:      paint A..Z with current colour
    //   - gradient:     smooth gradient across the current selection
    private void ApplyQuickPreset(string preset)
    {
        var layout = ResolveLayoutFlat();
        switch (preset)
        {
            case "rainbow_rows":
                ApplyRainbowRows();
                return;
            case "gaming_wasd":
                ApplyGamingWasd();
                return;
            case "fps":
                ApplyFps();
                return;
            case "mono":
                PaintCanvas.PaintKeys(layout.Select(k => k.Code), activeR, activeG, activeB);
                PushRecent(activeR, activeG, activeB);
                return;
            case "modifiers":
                PaintCanvas.PaintKeys(
                    layout.Where(k => k.Type == "mod").Select(k => k.Code),
                    activeR, activeG, activeB);
                PushRecent(activeR, activeG, activeB);
                return;
            case "letters":
                PaintCanvas.PaintKeys(
                    layout.Where(k => k.Code.Length == 1 && char.IsLetter(k.Code[0])).Select(k => k.Code),
                    activeR, activeG, activeB);
                PushRecent(activeR, activeG, activeB);
                return;
            case "gradient":
                ApplyGradientAcrossSelection();
                return;
            case "cyberpunk":
                ApplyCyberpunk();
                return;
            case "sunset":
                ApplySunset();
                return;
            case "ocean":
                ApplyOcean();
                return;
            case "inferno":
                ApplyInferno();
                return;
            case "code_editor":
                ApplyCodeEditor();
                return;
            case "mono_dim":
                PaintCanvas.PaintKeys(layout.Select(k => k.Code), 0x18, 0x18, 0x18);
                return;
        }
    }

    private void ApplyCyberpunk()
    {
        var layout = ResolveLayoutFlat();
        // Base: dark purple
        PaintCanvas.PaintKeys(layout.Select(k => k.Code), 0x28, 0x12, 0x40);
        // WASD + arrows: hot pink
        var wasdArrows = new[] { "w", "a", "s", "d", "up", "down", "left", "right" };
        PaintCanvas.PaintKeys(wasdArrows, 0xFF, 0x10, 0x80);
        // Modifiers: cyan
        PaintCanvas.PaintKeys(
            layout.Where(k => k.Type == "mod").Select(k => k.Code),
            0x00, 0xE5, 0xFF);
    }

    private void ApplySunset()
    {
        var rows = ResolveLayoutRows();
        if (rows is null) return;
        var stops = new (byte R, byte G, byte B)[]
        {
            (0x4A, 0x14, 0x8C),  // deep violet (top row)
            (0xC2, 0x18, 0x5B),  // magenta
            (0xEF, 0x37, 0x3E),  // red
            (0xFF, 0x6E, 0x40),  // coral
            (0xFF, 0xA5, 0x00),  // orange
            (0xFF, 0xEB, 0x3B),  // yellow (bottom)
        };
        for (int i = 0; i < rows.Count; i++)
        {
            var s = stops[i % stops.Length];
            PaintCanvas.PaintKeys(rows[i].Select(k => k.Code), s.R, s.G, s.B);
        }
    }

    private void ApplyOcean()
    {
        var rows = ResolveLayoutRows();
        if (rows is null) return;
        // Top → bottom: deep blue → cyan
        var stops = new (byte R, byte G, byte B)[]
        {
            (0x0D, 0x47, 0xA1),
            (0x19, 0x76, 0xD2),
            (0x21, 0x96, 0xF3),
            (0x4F, 0xC3, 0xF7),
            (0x80, 0xDE, 0xEA),
            (0xB2, 0xEB, 0xF2),
        };
        for (int i = 0; i < rows.Count; i++)
        {
            var s = stops[i % stops.Length];
            PaintCanvas.PaintKeys(rows[i].Select(k => k.Code), s.R, s.G, s.B);
        }
        // White modifiers for contrast
        PaintCanvas.PaintKeys(
            ResolveLayoutFlat().Where(k => k.Type == "mod").Select(k => k.Code),
            0xFA, 0xFA, 0xFA);
    }

    private void ApplyInferno()
    {
        var rows = ResolveLayoutRows();
        if (rows is null) return;
        // Top → bottom: dark red → orange → yellow → white (heatmap-style)
        var stops = new (byte R, byte G, byte B)[]
        {
            (0x4A, 0x00, 0x00),
            (0x8B, 0x00, 0x00),
            (0xD9, 0x00, 0x00),
            (0xFF, 0x6E, 0x40),
            (0xFF, 0xC1, 0x07),
            (0xFF, 0xEB, 0x3B),
        };
        for (int i = 0; i < rows.Count; i++)
        {
            var s = stops[i % stops.Length];
            PaintCanvas.PaintKeys(rows[i].Select(k => k.Code), s.R, s.G, s.B);
        }
    }

    private void ApplyCodeEditor()
    {
        var layout = ResolveLayoutFlat();
        // Base: very dim grey
        PaintCanvas.PaintKeys(layout.Select(k => k.Code), 0x18, 0x18, 0x20);
        // Letters: soft cyan (the "identifiers" colour in many editor themes)
        PaintCanvas.PaintKeys(
            layout.Where(k => k.Code.Length == 1 && char.IsLetter(k.Code[0])).Select(k => k.Code),
            0x80, 0xCB, 0xC4);
        // Digits: warm amber ("literals" / numbers)
        PaintCanvas.PaintKeys(
            layout.Where(k => k.Code.Length == 1 && char.IsDigit(k.Code[0])).Select(k => k.Code),
            0xFF, 0xC1, 0x07);
        // Modifiers: muted blue ("keywords")
        PaintCanvas.PaintKeys(
            layout.Where(k => k.Type == "mod").Select(k => k.Code),
            0x42, 0xA5, 0xF5);
        // Symbols (everything not letter/digit/mod): subtle violet
        PaintCanvas.PaintKeys(
            layout.Where(k => k.Type != "mod"
                              && !(k.Code.Length == 1 && (char.IsLetter(k.Code[0]) || char.IsDigit(k.Code[0]))))
                  .Where(k => k.Code is "minus" or "plus" or "slash_k29" or "brkts_l" or "brkts_r"
                                          or "comma" or "period" or "virgue" or "colon" or "qotatn"
                                          or "swung" or "back" or "tab" or "return"
                                          or "esc" or "caps" or "space")
                  .Select(k => k.Code),
            0x9C, 0x27, 0xB0);
    }

    // ---- Import / Export ------------------------------------------------

    private void OnExportLightingClicked(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Filter = "DrunkDeer Lighting (*.lighting.json)|*.lighting.json|JSON files (*.json)|*.json",
            FileName = (activeProfile?.Name ?? "profile") + ".lighting.json",
            Title = "Export lighting",
        };
        if (dlg.ShowDialog(System.Windows.Window.GetWindow(this)) != true) return;

        var snap = ViewModel.Snapshot();
        snap.KeyColors = PaintCanvas.KeyColors ?? Array.Empty<byte>();
        // Compact representation — strip trailing-zero KeyColors when serialising
        // so the file isn't 378 bytes of zeros for "Off" profiles.
        var exportable = new ExportableLighting
        {
            Mode = snap.Mode,
            Brightness = snap.Brightness,
            Speed = snap.Speed,
            // Use sparse dict-of-hex for human-readable diffability.
            KeyColors = SparseKeyColors(snap.KeyColors),
            OutputBrightnessScale = snap.Brightness,
            ExportedAt = DateTime.UtcNow.ToString("o"),
            ExportedFrom = activeProfile?.Name ?? string.Empty,
        };
        try
        {
            var json = JsonSerializer.Serialize(exportable, new JsonSerializerOptions { WriteIndented = true });
            System.IO.File.WriteAllText(dlg.FileName, json);
            ViewModel.StatusMessage = $"Exported lighting to {System.IO.Path.GetFileName(dlg.FileName)}";
        }
        catch (Exception ex)
        {
            DebugLogger.Log($"LightingView OnExportLightingClicked: EXCEPTION {ex.GetType().Name}: {ex.Message}");
            ViewModel.StatusMessage = "Export failed — see debug log.";
        }
    }

    private void OnImportLightingClicked(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Filter = "DrunkDeer Lighting (*.lighting.json)|*.lighting.json|JSON files (*.json)|*.json|All files|*.*",
            Title = "Import lighting",
        };
        if (dlg.ShowDialog(System.Windows.Window.GetWindow(this)) != true) return;

        try
        {
            var text = System.IO.File.ReadAllText(dlg.FileName);
            var imported = JsonSerializer.Deserialize<ExportableLighting>(text);
            if (imported is null)
            {
                ViewModel.StatusMessage = "Import failed — empty or invalid file.";
                return;
            }

            PushUndoSnapshot();

            // Apply onto the current profile. Mode + brightness + speed go
            // through the VM (which updates the radios and sliders). Key
            // colours go directly to the canvas.
            suppressSliderWriteback = true;
            try
            {
                ViewModel.Mode = imported.Mode.Clamp((byte)0, (byte)127);
                ViewModel.Brightness = imported.Brightness.Clamp((byte)0, (byte)9);
                ViewModel.Speed = imported.Speed.Clamp((byte)1, (byte)9);
                BrightnessSlider.Value = ViewModel.Brightness;
                SpeedSlider.Value = ViewModel.Speed;
                UpdatePresetRadioFromMode();
                RefreshValueLabels();

                var buffer = new byte[126 * 3];
                if (imported.KeyColors is not null)
                {
                    foreach (var kv in imported.KeyColors)
                    {
                        if (!int.TryParse(kv.Key, out int slot)) continue;
                        if (slot < 0 || slot >= 126) continue;
                        if (!TryParseHexColor(kv.Value, out byte r, out byte g, out byte b)) continue;
                        int off = slot * 3;
                        buffer[off] = r; buffer[off + 1] = g; buffer[off + 2] = b;
                    }
                }
                PaintCanvas.SetKeyColors(buffer);

                if (imported.OutputBrightnessScale.HasValue && ViewModel.Mode == LightingProfile.ModeCustom)
                {
                    ViewModel.Brightness = imported.OutputBrightnessScale.Value.Clamp((byte)0, (byte)9);
                    BrightnessSlider.Value = ViewModel.Brightness;
                    RefreshValueLabels();
                }
            }
            finally { suppressSliderWriteback = false; }

            PersistKeyColorsToProfile();
            ViewModel.StatusMessage = $"Imported lighting from {System.IO.Path.GetFileName(dlg.FileName)}";
        }
        catch (Exception ex)
        {
            DebugLogger.Log($"LightingView OnImportLightingClicked: EXCEPTION {ex.GetType().Name}: {ex.Message}");
            ViewModel.StatusMessage = "Import failed — see debug log.";
        }
    }

    // Sparse {slot: "#rrggbb"} map of non-black slots. Easier to diff in
    // version control than a 378-byte flat array, and decode is symmetric
    // (parse hex back into the flat array on import).
    private static Dictionary<string, string> SparseKeyColors(byte[] buf)
    {
        var dict = new Dictionary<string, string>();
        if (buf is null) return dict;
        for (int slot = 0; slot * 3 + 2 < buf.Length; slot++)
        {
            byte r = buf[slot * 3], g = buf[slot * 3 + 1], b = buf[slot * 3 + 2];
            if (r == 0 && g == 0 && b == 0) continue;
            dict[slot.ToString()] = $"#{r:X2}{g:X2}{b:X2}";
        }
        return dict;
    }

    // Wire-format-stable lighting export shape. Versionless on purpose —
    // any new fields can be added with default values and old files still
    // deserialise. KeyColors is a sparse {slotIndex: "#RRGGBB"} dict so
    // a "WASD-only red" lighting file is four lines, not 378 bytes.
    private sealed class ExportableLighting
    {
        public byte Mode { get; set; }
        public byte Brightness { get; set; }
        public byte Speed { get; set; }
        public Dictionary<string, string>? KeyColors { get; set; }
        public byte? OutputBrightnessScale { get; set; }
        public string ExportedAt { get; set; } = string.Empty;
        public string ExportedFrom { get; set; } = string.Empty;
    }

    private IReadOnlyList<LayoutKey> ResolveLayoutFlat()
    {
        var model = KeyboardLayoutResolver.Resolve(keyboardManager.KeyboardWithSpecs);
        return KeyboardLayout.VisualFlatFor(model) ?? (previewUltra ? KeyboardLayout.A75UltraFlat : KeyboardLayout.A75ProFlat);
    }

    private IReadOnlyList<IReadOnlyList<LayoutKey>>? ResolveLayoutRows()
    {
        var model = KeyboardLayoutResolver.Resolve(keyboardManager.KeyboardWithSpecs);
        return KeyboardLayout.VisualFor(model) ?? (previewUltra ? KeyboardLayout.A75Ultra : KeyboardLayout.A75Pro);
    }

    private void ApplyCanvasLayoutForCurrentKeyboard()
    {
        PaintCanvas.SetLayout(ResolveLayoutRows());
    }

    // 6-stop rainbow: red, orange, yellow, green, blue, violet. Each row in
    // the layout gets the next colour in the cycle.
    private static readonly (byte R, byte G, byte B)[] RainbowStops =
    [
        (0xFF, 0x00, 0x00),
        (0xFF, 0xA5, 0x00),
        (0xFF, 0xEB, 0x3B),
        (0x00, 0xC8, 0x53),
        (0x21, 0x96, 0xF3),
        (0x9C, 0x27, 0xB0),
    ];

    private void ApplyRainbowRows()
    {
        var rows = ResolveLayoutRows();
        if (rows is null) return;
        for (int i = 0; i < rows.Count; i++)
        {
            var stop = RainbowStops[i % RainbowStops.Length];
            PaintCanvas.PaintKeys(rows[i].Select(k => k.Code), stop.R, stop.G, stop.B);
        }
    }

    private void ApplyGamingWasd()
    {
        var layout = ResolveLayoutFlat();
        // Base dim white
        PaintCanvas.PaintKeys(layout.Select(k => k.Code), 0x40, 0x40, 0x40);
        // Accent reds for movement
        var accent = new[] { "w", "a", "s", "d", "up", "down", "left", "right", "lshift", "lctrl", "space" };
        PaintCanvas.PaintKeys(accent, 0xFF, 0x00, 0x00);
    }

    private void ApplyFps()
    {
        var layout = ResolveLayoutFlat();
        PaintCanvas.PaintKeys(layout.Select(k => k.Code), 0x20, 0x20, 0x20);
        var accent = new[]
        {
            "w", "a", "s", "d",
            "lshift", "lctrl", "space",
            "1", "2", "3", "4", "5",
            "r", "f", "e", "q",
        };
        PaintCanvas.PaintKeys(accent, 0x00, 0xC8, 0x53);
    }

    private void ApplyGradientAcrossSelection()
    {
        if (canvasVm.SelectedKeys.Count < 2)
        {
            ViewModel.StatusMessage = "Select at least 2 keys to apply a gradient.";
            return;
        }
        var codes = canvasVm.SelectedKeys.ToList();
        // Stable order so the gradient is deterministic regardless of selection
        // history — sort by row-major flat index in the active layout.
        var layout = ResolveLayoutFlat();
        var orderByIndex = new Dictionary<string, int>(layout.Count);
        for (int i = 0; i < layout.Count; i++) orderByIndex[layout[i].Code] = i;
        codes.Sort((a, b) =>
        {
            orderByIndex.TryGetValue(a, out int ai);
            orderByIndex.TryGetValue(b, out int bi);
            return ai.CompareTo(bi);
        });

        // Start: the current paint colour. End: hue-rotated 180° (a rough
        // "complement"). Lerp in RGB — not perceptually uniform but cheap
        // and good enough for a quick-paint preset.
        byte sr = activeR, sg = activeG, sb = activeB;
        byte er = (byte)(255 - sr), eg = (byte)(255 - sg), eb = (byte)(255 - sb);
        int n = codes.Count;
        for (int i = 0; i < n; i++)
        {
            double t = n == 1 ? 0 : (double)i / (n - 1);
            byte r = (byte)Math.Round(sr * (1 - t) + er * t);
            byte g = (byte)Math.Round(sg * (1 - t) + eg * t);
            byte b = (byte)Math.Round(sb * (1 - t) + eb * t);
            PaintCanvas.PaintKeys(new[] { codes[i] }, r, g, b);
        }
    }

    // ---- Undo / Redo ----------------------------------------------------

    private void PushUndoSnapshot()
    {
        var current = PaintCanvas.KeyColors;
        if (current is null || current.Length == 0)
        {
            undoStack.Push(Array.Empty<byte>());
        }
        else
        {
            var copy = new byte[current.Length];
            Array.Copy(current, copy, current.Length);
            undoStack.Push(copy);
        }
        if (undoStack.Count > MaxHistory)
        {
            // Drain the bottom — System.Collections.Generic.Stack doesn't
            // have a built-in "trim from bottom" so reverse + take MaxHistory.
            var keep = undoStack.ToArray().Take(MaxHistory).ToArray();
            undoStack.Clear();
            for (int i = keep.Length - 1; i >= 0; i--) undoStack.Push(keep[i]);
        }
        redoStack.Clear();
        RefreshUndoRedoButtons();
    }

    private void OnUndoClicked(object sender, RoutedEventArgs e)
    {
        if (undoStack.Count == 0) return;
        // Save current to redo before popping undo, so redo can restore it.
        var current = PaintCanvas.KeyColors;
        var snapshot = current is null ? Array.Empty<byte>() : (byte[])current.Clone();
        redoStack.Push(snapshot);

        var prev = undoStack.Pop();
        ApplyKeyColorsSnapshot(prev);
        PersistKeyColorsToProfile();
        RefreshUndoRedoButtons();
        ViewModel.StatusMessage = "Undo.";
    }

    private void OnRedoClicked(object sender, RoutedEventArgs e)
    {
        if (redoStack.Count == 0) return;
        var current = PaintCanvas.KeyColors;
        var snapshot = current is null ? Array.Empty<byte>() : (byte[])current.Clone();
        undoStack.Push(snapshot);

        var next = redoStack.Pop();
        ApplyKeyColorsSnapshot(next);
        PersistKeyColorsToProfile();
        RefreshUndoRedoButtons();
        ViewModel.StatusMessage = "Redo.";
    }

    private void ApplyKeyColorsSnapshot(byte[] snapshot)
    {
        // Replace the canvas's underlying buffer with the snapshot and force
        // a tint refresh. Snapshot length may be 0 (no per-key colours yet)
        // or 378 (full) — SetKeyColors handles both.
        var copy = new byte[Math.Max(snapshot.Length, 126 * 3)];
        if (snapshot.Length > 0) Array.Copy(snapshot, copy, Math.Min(snapshot.Length, copy.Length));
        PaintCanvas.SetKeyColors(copy);
    }

    private void RefreshUndoRedoButtons()
    {
        if (UndoBtn is null || RedoBtn is null) return;
        UndoBtn.IsEnabled = undoStack.Count > 0;
        RedoBtn.IsEnabled = redoStack.Count > 0;
    }

    // ---- Keyboard shortcuts --------------------------------------------

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        bool ctrl = (KeyboardKey.Modifiers & ModifierKeys.Control) != 0;
        if (ctrl && e.Key == Key.Z)
        {
            OnUndoClicked(this, new RoutedEventArgs());
            e.Handled = true;
        }
        else if (ctrl && (e.Key == Key.Y || (e.Key == Key.Z && (KeyboardKey.Modifiers & ModifierKeys.Shift) != 0)))
        {
            OnRedoClicked(this, new RoutedEventArgs());
            e.Handled = true;
        }
        else if (ctrl && e.Key == Key.Enter)
        {
            // Ctrl+Enter fills the selection with the current colour.
            OnFillSelectionClicked(this, new RoutedEventArgs());
            e.Handled = true;
        }
    }

    // ---- Persistence ----------------------------------------------------

    private void PersistToProfile()
    {
        if (activeProfile is null || profileManager is null) return;
        var snap = ViewModel.Snapshot();
        // Preserve the existing KeyColors when persisting from preset
        // sliders (they don't touch per-key data).
        if (activeProfile.LightingProfile is { } prior)
            snap.KeyColors = prior.KeyColors;
        activeProfile.LightingProfile = snap;
        profileManager.ScheduleSave(activeProfile);
        ScheduleLivePush();
    }

    // Persist the current canvas KeyColors buffer onto the active profile.
    // Allocates a fresh LightingProfile if one doesn't exist yet so first-
    // paint doesn't silently lose the bytes. Also bumps the VM's paint-
    // revision so the Unsynced chip lights up — IsDirty is purely
    // mode/brightness/speed-driven, otherwise it'd miss colour-only edits.
    private void PersistKeyColorsToProfile()
    {
        if (activeProfile is null || profileManager is null) return;
        var snap = ViewModel.Snapshot();
        snap.KeyColors = PaintCanvas.KeyColors ?? Array.Empty<byte>();
        activeProfile.LightingProfile = snap;
        profileManager.ScheduleSave(activeProfile);
        ViewModel.MarkPaintDirty();
        ScheduleLivePush();
    }

    // ---- Sync + Lights off ---------------------------------------------

    private async void OnSyncClicked(object sender, RoutedEventArgs e)
    {
        if (!ConfirmWarningsInteractive()) return;
        // Sync = save what's on screen now, then send it, whether Live is
        // on or off. Drop any queued live push: this one sends everything.
        liveTimer.Stop();
        livePushPending = false;
        SaveNow();
        ViewModel.StatusMessage = string.Empty;
        SyncButton.IsEnabled = false;
        bool wrote;
        try { wrote = await PushCurrentAsync(); }
        finally { RefreshConnectivity(); }

        if (wrote)
        {
            ViewModel.StatusMessage = ViewModel.Mode == LightingProfile.ModeCustom
                ? $"Saved and on the keyboard: {CountPaintedKeys()} coloured key(s) at brightness {ViewModel.Brightness}/9."
                : $"Saved and on the keyboard: {RgbEffectCatalog.FindByCode(ViewModel.Mode)?.DisplayName ?? "effect " + ViewModel.Mode}, brightness {ViewModel.Brightness}/9.";
        }
        else
        {
            ViewModel.StatusMessage = keyboardManager.IsConnected()
                ? "Saved, but the keyboard didn't take the write. Try again, or unplug and replug it."
                : "Saved. No keyboard connected, so nothing was sent.";
        }
    }

    // The one-time warnings before RGB writes (first sync, first per-key
    // sync, first unverified effect). Returns false if the user backs out.
    private bool ConfirmWarningsInteractive()
    {
        var owner = System.Windows.Window.GetWindow(this);
        if (!settings.RgbFirstSyncAcknowledged)
        {
            if (!BrickWarningDialog.ShowFirstSyncWarning(owner)) return false;
            settings.RgbFirstSyncAcknowledged = true;
            settings.Save();
        }
        if (ViewModel.Mode == LightingProfile.ModeCustom && !settings.RgbCustomBrickAcknowledged)
        {
            if (!BrickWarningDialog.ShowCustomModeWarning(owner)) return false;
            settings.RgbCustomBrickAcknowledged = true;
            settings.Save();
        }
        if (ViewModel.Mode != LightingProfile.ModeCustom
            && !RgbEffectCatalog.IsVerifiedSafe(ViewModel.Mode)
            && !settings.RgbUnverifiedModeAcknowledged)
        {
            if (!BrickWarningDialog.ShowUnverifiedModeWarning(owner)) return false;
            settings.RgbUnverifiedModeAcknowledged = true;
            settings.Save();
        }
        return true;
    }

    // Live preview never shows a dialog: it only runs once the warnings that
    // apply to the current effect have been accepted through Sync.
    private bool WarningsAlreadyAccepted() =>
        settings.RgbFirstSyncAcknowledged
        && (ViewModel.Mode != LightingProfile.ModeCustom || settings.RgbCustomBrickAcknowledged)
        && (ViewModel.Mode == LightingProfile.ModeCustom
            || RgbEffectCatalog.IsVerifiedSafe(ViewModel.Mode)
            || settings.RgbUnverifiedModeAcknowledged);

    // Sends the current page state (effect or per-key colours) and marks it
    // synced on success. Shared by Sync and the live preview.
    // One write at a time: Sync and a live push must never interleave their
    // packets on the HID stream.
    private readonly SemaphoreSlim pushLock = new(1, 1);

    private async Task<bool> PushCurrentAsync()
    {
        await pushLock.WaitAsync();
        try
        {
            bool wrote = ViewModel.Mode == LightingProfile.ModeCustom
                ? await SyncCustomAsync()
                : await WriteRgbPacketAsync(Packets.BuildLedModePacket(ViewModel.Snapshot()));
            if (wrote) ViewModel.MarkSynced();
            return wrote;
        }
        finally { pushLock.Release(); }
    }

    // Writes the page state (effect settings + per-key colours) to the
    // active profile file immediately instead of waiting for the debounce.
    private void SaveNow()
    {
        if (activeProfile is null || profileManager is null) return;
        var snap = ViewModel.Snapshot();
        snap.KeyColors = ViewModel.Mode == LightingProfile.ModeCustom && PaintCanvas.KeyColors is { } painted
            ? painted
            : activeProfile.LightingProfile?.KeyColors ?? Array.Empty<byte>();
        activeProfile.LightingProfile = snap;
        profileManager.ScheduleSave(activeProfile);
        profileManager.FlushPendingSaves();
    }

    // ---- Live preview ---------------------------------------------------

    private void OnLiveToggleChanged(object sender, RoutedEventArgs e)
    {
        if (suppressSliderWriteback) return;
        settings.LightingLivePreview = LiveToggle.IsChecked == true;
        settings.Save();
        RefreshDirtyDot();
        if (!settings.LightingLivePreview)
        {
            // Turning Live off cancels anything still queued.
            liveTimer.Stop();
            livePushPending = false;
            return;
        }
        if (ViewModel.IsDirty) ScheduleLivePush();
    }

    // Called after every user edit (see PersistToProfile / PersistKeyColors-
    // ToProfile). Never from profile loads, so opening the app or switching
    // profile writes nothing.
    private void ScheduleLivePush()
    {
        if (LiveToggle?.IsChecked != true || isUltra || !keyboardManager.IsConnected()) return;
        if (ViewModel.Mode == LightingProfile.ModeCustom && !customAvailable) return;
        if (!WarningsAlreadyAccepted())
        {
            if (!liveAckHintShown)
            {
                liveAckHintShown = true;
                ViewModel.StatusMessage = "Press Sync to keyboard once to confirm. After that, changes show on the keyboard as you make them.";
            }
            return;
        }
        liveTimer.Stop();
        liveTimer.Start();
    }

    private async void OnLiveTimerTick(object? sender, EventArgs e)
    {
        liveTimer.Stop();
        if (LiveToggle?.IsChecked != true) return;
        if (livePushInFlight) { livePushPending = true; return; }
        livePushInFlight = true;
        try
        {
            do
            {
                livePushPending = false;
                if (LiveToggle?.IsChecked != true || !ViewModel.IsDirty) break;
                if (!await PushCurrentAsync())
                {
                    ViewModel.StatusMessage = "Live preview couldn't reach the keyboard. Your changes are saved; press Sync to keyboard to try again.";
                    break;
                }
            } while (livePushPending);
        }
        finally { livePushInFlight = false; }
    }

    // Build the per-key packet batch and fire each frame at the firmware.
    // Uses Settings.CustomRgbBrightnessScale as the emitted brightness
    // (independent of LightingProfile.Brightness which would have been
    // 0..9 for preset modes only — here the user has a dedicated slider
    // that doesn't perturb the saved profile colours).
    private async Task<bool> SyncCustomAsync()
    {
        if (keyboardManager.KeyboardWithSpecs is not { } keyboard) return false;

        // Build a transient LightingProfile so we can keep the wire builder
        // signature stable. KeyColors comes from the canvas; brightness
        // comes from the per-user output slider (Settings).
        var send = new LightingProfile
        {
            Mode       = LightingProfile.ModeCustom,
            Brightness = ViewModel.Brightness,
            Speed      = ViewModel.Speed,
            // Screen sRGB -> linear LED drive so the keys match the canvas.
            KeyColors  = LedColorCorrection.ToLed(PaintCanvas.KeyColors ?? Array.Empty<byte>()),
        };
        var layout = ResolveLayoutFlat();
        int packetCount = ResolveRgbPacketCount();

        return await Task.Run(() =>
        {
            try
            {
                // Shared with ProfileManager's push: no interleaving.
                using var gate = DeviceWriteGate.TryAcquire(keyboard.Keyboard.DevicePath, TimeSpan.FromSeconds(10));
                if (gate is null)
                {
                    DebugLogger.Log("LightingView SyncCustomAsync: device busy (profile sync in progress), not sent");
                    return false;
                }
                using HidStream stream = keyboard.Keyboard.Open();
                var packets = Packets.BuildPerKeyRgbPackets(send, layout, packetCount);
                bool allOk = true;
                for (int i = 0; i < packets.Length; i++)
                {
                    // WritePacketNoAck mirrors the JS sendTurboLedModeData
                    // path — fire each packet, don't wait for ack (RGB
                    // writes don't ack on hardware).
                    if (!stream.WritePacketNoAck(packets[i]))
                    {
                        DebugLogger.Log($"LightingView SyncCustomAsync: packet {i + 1}/{packets.Length} write failed");
                        allOk = false;
                    }
                    // Inter-packet delay. The official JS scheduler emits
                    // these with setTimeout(…, 0) between each send (per
                    // docs/rgb-protocol.md, JS 32326), which gives ~1-4 ms
                    // of event-loop spacing per packet. A tight synchronous
                    // loop here fires all 7 within microseconds — the
                    // firmware's input buffer can't drain that fast and
                    // silently drops some, manifesting as "spam Sync to
                    // make all keys light up" and "some keys never light".
                    // 15 ms is a conservative replacement (~105 ms total
                    // sync wall time — imperceptible to user). Skip the
                    // delay after the last packet to keep sync responsive.
                    if (i < packets.Length - 1)
                    {
                        System.Threading.Thread.Sleep(15);
                    }
                }
                return allOk;
            }
            catch (Exception ex)
            {
                DebugLogger.Log($"LightingView SyncCustomAsync: EXCEPTION {ex.GetType().Name}: {ex.Message}");
                return false;
            }
        }).ConfigureAwait(true);
    }

    // 6 packets for G60* / G65* / G65lite, 7 everywhere else.  Sourced from
    // the official JS `transmit_color_report_packet` model-family hardcode
    // (docs/rgb-protocol.md §85-94). Centralised here so future models can
    // override based on the resolved KeyboardModel.
    private int ResolveRgbPacketCount()
    {
        var model = KeyboardLayoutResolver.Resolve(keyboardManager.KeyboardWithSpecs);
        if (model is null) return 7;
        return model.DisplayName.StartsWith("G60") || model.DisplayName.StartsWith("G65") ? 6 : 7;
    }

    private int CountPaintedKeys()
    {
        var buf = PaintCanvas.KeyColors;
        if (buf is null || buf.Length == 0) return 0;
        int n = 0;
        for (int i = 0; i + 3 <= buf.Length; i += 3)
        {
            if (buf[i] != 0 || buf[i + 1] != 0 || buf[i + 2] != 0) n++;
        }
        return n;
    }

    // ---- Effect demo (--lighting-demo) ------------------------------------
    // Steps the keyboard through every preset so one phone video can be
    // checked against the on-screen preview. Each effect is preceded by a
    // short black gap so the video splits cleanly, and the times are written
    // to %LocalAppData%\DrunkDeer Control\lighting-demo.txt. The saved
    // profile is never changed; the previous lighting is sent back at the end.
    private const int DemoSpeed = 5, DemoBrightness = 9;
    private const double DemoGapSec = 1.5, DemoEffectSec = 8, DemoReactiveSec = 12;
    private byte? demoMode;
    private bool demoRunning;
    private System.Threading.CancellationTokenSource? demoCts;

    private static bool IsReactiveDemo(byte code) => code is 5 or 10 or 17;

    private async void OnEffectDemoClicked(object sender, RoutedEventArgs e)
    {
        if (demoRunning) { demoCts?.Cancel(); return; }
        if (!keyboardManager.IsConnected()) { ViewModel.StatusMessage = "Connect your keyboard to run the demo."; return; }

        var owner = System.Windows.Window.GetWindow(this);
        var effects = RgbEffectCatalog.All.Where(x => x.Code != LightingProfile.ModeOff).ToArray();
        double total = 3 + effects.Sum(x => DemoGapSec + (IsReactiveDemo(x.Code) ? DemoReactiveSec : DemoEffectSec));
        var go = System.Windows.MessageBox.Show(owner,
            $"This plays all {effects.Length} effects on the keyboard, one after another (about {Math.Ceiling(total / 60)} minutes).\n\n" +
            "Film the keyboard AND this window in the same shot, from the start (keys go dark first) to the end.\n" +
            "When the title says \"press some keys\", tap a few keys around the board.\n\n" +
            "Your saved lighting isn't changed and is sent back at the end. Start?",
            "Effect demo", MessageBoxButton.OKCancel, MessageBoxImage.Information);
        if (go != MessageBoxResult.OK) return;
        if (!settings.RgbFirstSyncAcknowledged)
        {
            if (!BrickWarningDialog.ShowFirstSyncWarning(owner)) return;
            settings.RgbFirstSyncAcknowledged = true; settings.Save();
        }
        if (!settings.RgbUnverifiedModeAcknowledged)
        {
            if (!BrickWarningDialog.ShowUnverifiedModeWarning(owner)) return;
            settings.RgbUnverifiedModeAcknowledged = true; settings.Save();
        }

        demoRunning = true;
        demoCts = new System.Threading.CancellationTokenSource();
        var ct = demoCts.Token;
        string oldTitle = HeaderTitle.Text;
        EffectDemoText.Text = "Stop demo";
        var log = new System.Text.StringBuilder();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        void Mark(string what) => log.AppendLine($"{clock.Elapsed.TotalSeconds,7:F2}s  {what}");

        async Task<bool> Send(byte code) => await WriteRgbPacketAsync(Packets.BuildLedModePacket(
            new LightingProfile { Mode = code, Brightness = DemoBrightness, Speed = DemoSpeed, ColourIndex = 0 }));

        await pushLock.WaitAsync();
        try
        {
            log.AppendLine($"DrunkDeer Control effect demo, {DateTime.Now:yyyy-MM-dd HH:mm:ss}, speed {DemoSpeed}, brightness {DemoBrightness}, colour index 0");
            demoMode = LightingProfile.ModeOff; RefreshPreview();
            HeaderTitle.Text = "Demo starting: keys go dark";
            await Send(LightingProfile.ModeOff); Mark("start (off)");
            await Task.Delay(3000, ct);
            for (int i = 0; i < effects.Length; i++)
            {
                var fx = effects[i];
                demoMode = LightingProfile.ModeOff; RefreshPreview();
                await Send(LightingProfile.ModeOff); Mark("gap");
                await Task.Delay(TimeSpan.FromSeconds(DemoGapSec), ct);
                bool reactive = IsReactiveDemo(fx.Code);
                HeaderTitle.Text = $"Demo {i + 1}/{effects.Length} · {fx.DisplayName}" + (reactive ? " · press some keys" : "");
                demoMode = fx.Code; previewClock.Restart(); RefreshPreview();
                bool ok = await Send(fx.Code);
                Mark($"code {fx.Code,2}  {fx.DisplayName}{(ok ? "" : "  (SEND FAILED)")}");
                await Task.Delay(TimeSpan.FromSeconds(reactive ? DemoReactiveSec : DemoEffectSec), ct);
            }
            Mark("end");
            ViewModel.StatusMessage = "Demo finished. Send me the video and lighting-demo.txt.";
        }
        catch (OperationCanceledException) { Mark("stopped by user"); ViewModel.StatusMessage = "Demo stopped."; }
        finally
        {
            pushLock.Release();
            demoMode = null;
            demoRunning = false;
            HeaderTitle.Text = oldTitle;
            EffectDemoText.Text = "Effect demo";
            try
            {
                string dir = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DrunkDeer Control");
                System.IO.Directory.CreateDirectory(dir);
                System.IO.File.WriteAllText(System.IO.Path.Combine(dir, "lighting-demo.txt"), log.ToString());
            }
            catch (System.IO.IOException ex) { DebugLogger.Log($"Effect demo: could not write timeline: {ex.Message}"); }
            RefreshPreview();
            await PushCurrentAsync(); // put the user's own lighting back
        }
    }

    private async void OnLightsOffClicked(object sender, RoutedEventArgs e)
    {
        // Decision rule: panic-off does NOT mutate the saved profile.
        var probe = new LightingProfile { Mode = LightingProfile.ModeOff, Brightness = 0, Speed = 0 };
        var packet = Packets.BuildLedModePacket(probe);
        ViewModel.StatusMessage = string.Empty;
        bool ok = await WriteRgbPacketAsync(packet);
        if (ok)
        {
            ViewModel.MarkExternalPush(probe);
            ViewModel.StatusMessage = "Lights off sent.";
        }
        else
        {
            ViewModel.StatusMessage = keyboardManager.IsConnected()
                ? "Lights off failed — packet write did not complete."
                : "No keyboard connected.";
        }
    }

    private async Task<bool> WriteRgbPacketAsync(byte[] packet)
    {
        if (keyboardManager.KeyboardWithSpecs is not { } keyboard) return false;
        return await Task.Run(() =>
        {
            try
            {
                using var gate = DeviceWriteGate.TryAcquire(keyboard.Keyboard.DevicePath, TimeSpan.FromSeconds(10));
                if (gate is null)
                {
                    DebugLogger.Log("LightingView WriteRgbPacketAsync: device busy (profile sync in progress), not sent");
                    return false;
                }
                using HidStream stream = keyboard.Keyboard.Open();
                return stream.WritePacketNoAck(packet);
            }
            catch (Exception ex)
            {
                DebugLogger.Log($"LightingView WriteRgbPacketAsync: EXCEPTION {ex.GetType().Name}: {ex.Message}");
                return false;
            }
        }).ConfigureAwait(true);
    }
    // ---- A75 Ultra (OEM 19F5:FB3E) lighting -----------------------------

    private sealed record UltraSwatch(byte R, byte G, byte B, string Name);

    private void BuildUltraControls()
    {
        UltraEffectDropdown.Items.Clear();
        foreach (var (code, name) in Gen2UltraLighting.Effects)
            UltraEffectDropdown.Items.Add(new RgbEffectCatalog.Entry(code, name, false, true, true));
        UltraSwatchHost.Children.Clear();
        foreach (var p in Palette)
        {
            if (p.R == 0x10 && p.G == 0x10 && p.B == 0x10) continue; // "Off" swatch: brightness does that here
            var btn = new System.Windows.Controls.Button
            {
                Background = new SolidColorBrush(Color.FromRgb(p.R, p.G, p.B)),
                BorderBrush = (Brush)FindResource("DdBorderThin"),
                BorderThickness = new Thickness(1),
                Margin = new Thickness(0, 0, 6, 0),
                Width = 24, Height = 24,
                Cursor = System.Windows.Input.Cursors.Hand,
                ToolTip = p.Name,
                Template = SwatchTemplate(),
            };
            System.Windows.Automation.AutomationProperties.SetName(btn, p.Name);
            var (r, g, b) = (p.R, p.G, p.B);
            btn.Click += (_, _) =>
            {
                ultraR = r; ultraG = g; ultraB = b;
                UltraSingleColorToggle.IsChecked = true;
                RefreshUltraColor();
            };
            UltraSwatchHost.Children.Add(btn);
        }
        RefreshUltraColor();
        RefreshUltraTexts();
    }

    private void RefreshUltraColor()
    {
        UltraColorSwatch.Background = new SolidColorBrush(Color.FromRgb(ultraR, ultraG, ultraB));
        UltraHexInput.Text = $"#{ultraR:X2}{ultraG:X2}{ultraB:X2}";
        RefreshPreview();
    }

    private bool loadingUltraPicker;

    private void OnUltraColorPickClicked(object sender, RoutedEventArgs e)
    {
        // Opening only shows the current colour; it isn't a pick.
        loadingUltraPicker = true;
        try { UltraColorPicker.Color = Color.FromRgb(ultraR, ultraG, ultraB); }
        finally { loadingUltraPicker = false; }
        UltraColorPopup.IsOpen = true;
    }

    // Off while open, so the click that dismisses the popup doesn't reopen it.
    private void OnUltraColorPopupToggled(object? sender, EventArgs e) =>
        UltraColorPickButton.IsHitTestVisible = !UltraColorPopup.IsOpen;

    private void OnUltraColorPopupKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        UltraColorPopup.IsOpen = false;
        UltraColorPickButton.Focus();
        e.Handled = true;
    }

    private void OnUltraColorPicked(object sender, RoutedPropertyChangedEventArgs<Color> e)
    {
        if (loadingUltraPicker) return;
        (ultraR, ultraG, ultraB) = (e.NewValue.R, e.NewValue.G, e.NewValue.B);
        UltraSingleColorToggle.IsChecked = true;
        RefreshUltraColor();
    }

    private void RefreshUltraTexts()
    {
        UltraBrightnessText.Text = $"{(int)UltraBrightnessSlider.Value} / 9";
        UltraSpeedText.Text = $"{(int)UltraSpeedSlider.Value} / 5";
    }

    private void UltraSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (UltraBrightnessText is null || UltraSpeedText is null) return;
        RefreshUltraTexts();
        RefreshPreview();
    }

    private void OnUltraPreviewInputChanged(object sender, RoutedEventArgs e) => RefreshPreview();

    // Animates the effect currently picked on the Ultra card (not yet
    // necessarily applied) with the card's brightness, speed and colour.
    private void RefreshUltraPreview()
    {
        if (UltraEffectDropdown?.SelectedItem is not RgbEffectCatalog.Entry effect)
        {
            if (UltraEffectHint is not null) UltraEffectHint.Visibility = Visibility.Collapsed;
            previewTimer.Stop();
            PaintCanvas.SetPreview((_, _, _, _, _) => (0, 0, 0));
            return;
        }
        byte code = effect.Code;
        int speed = (int)UltraSpeedSlider.Value, brightness = (int)UltraBrightnessSlider.Value;
        (byte, byte, byte)? single = UltraSingleColorToggle.IsChecked == true ? (ultraR, ultraG, ultraB) : null;
        // What a tester's Ultra did with this effect (effect-tour video).
        string hint = LightingEffectSim.UltraUsesOwnColours(code)
            ? "This effect uses its own colours on the Ultra: your colour is ignored."
            : single is not null && LightingEffectSim.UltraSolidInSingle(code)
            ? "With Single colour on, the Ultra shows this effect as a solid colour, not moving. Turn Single colour off to see it move."
            : "";
        // Below speed 5 the Ultra updates its lights only a few times a second.
        if (speed < 5 && LightingEffectSim.UltraIsAnimated(code, single is not null))
            hint = (hint.Length > 0 ? hint + " " : "") + "Below speed 5 the Ultra's lights look choppy: the keyboard updates them less often.";
        UltraEffectHint.Text = hint;
        UltraEffectHint.Visibility = hint.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        PaintCanvas.SetPreview((lk, _, _, _, _) => LightingEffectPreview.ColorUltra(
            code, lk.Code, lk.KeyIndex, previewClock.Elapsed.TotalSeconds, speed, brightness, single));
        bool onScreen = IsVisible && hostWindow?.WindowState != WindowState.Minimized;
        if (onScreen && LightingEffectSim.UltraIsAnimated(code, single is not null)) previewTimer.Start();
        else previewTimer.Stop();
    }

    private void UltraHexInput_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        CommitUltraHex();
        e.Handled = true;
    }

    private void UltraHexInput_LostFocus(object sender, RoutedEventArgs e) => CommitUltraHex();

    private void CommitUltraHex()
    {
        if (TryParseHexColor(UltraHexInput.Text?.Trim() ?? "", out byte r, out byte g, out byte b))
        {
            if (r != ultraR || g != ultraG || b != ultraB) UltraSingleColorToggle.IsChecked = true;
            ultraR = r; ultraG = g; ultraB = b;
        }
        RefreshUltraColor();
    }

    private void ShowUltra(Gen2UltraLighting.Values v)
    {
        // An effect code outside the list gets its own entry so the box
        // still says what's on the keyboard.
        var match = UltraEffectDropdown.Items.OfType<RgbEffectCatalog.Entry>().FirstOrDefault(x => x.Code == v.Effect);
        if (match is null)
        {
            match = new RgbEffectCatalog.Entry(v.Effect, $"Unknown effect (code {v.Effect})", false, true, true);
            UltraEffectDropdown.Items.Add(match);
        }
        UltraEffectDropdown.SelectedItem = match;
        UltraBrightnessSlider.Value = Math.Min(v.Brightness, (byte)Gen2UltraLighting.MaxBrightness);
        UltraSpeedSlider.Value = Gen2UltraLighting.MaxSpeedRaw + 1 - Math.Min(v.SpeedRaw, (byte)Gen2UltraLighting.MaxSpeedRaw);
        UltraSingleColorToggle.IsChecked = v.SingleColor;
        ultraR = v.R; ultraG = v.G; ultraB = v.B;
        RefreshUltraColor();
        RefreshUltraTexts();
    }

    private void SetUltraBusy(bool busy)
    {
        UltraApplyButton.IsEnabled = !busy;
        UltraReadButton.IsEnabled = !busy;
    }

    private async Task ReadUltraAsync()
    {
        if (keyboardManager.KeyboardWithSpecs is not { } kb) return;
        SetUltraBusy(true);
        UltraStatus.Text = "Reading from the keyboard…";
        try
        {
            var r = await UltraSync.OnKeyboard(kb, s => Gen2UltraLighting.Read(s),
                new Gen2UltraLighting.Result(false, null, "The keyboard is busy. Try Read from keyboard again in a moment."));
            if (r.Now is { } v)
            {
                ShowUltra(v);
                UltraStatus.Text = "Showing what's on the keyboard now.";
            }
            else
            {
                UltraStatus.Text = r.Message;
                ultraReadFor = null;
            }
        }
        catch (Exception ex)
        {
            DebugLogger.Log($"LightingView ReadUltraAsync: {ex.GetType().Name}: {ex.Message}");
            UltraStatus.Text = "Couldn't read the lighting from the keyboard.";
            ultraReadFor = null;
        }
        finally { SetUltraBusy(false); }
    }

    private async void OnUltraReadClicked(object sender, RoutedEventArgs e) => await ReadUltraAsync();

    private async void OnUltraColourCheckClicked(object sender, RoutedEventArgs e)
    {
        // Only ever hand the dialog an OEM Ultra: its writes are Ultra
        // settings-block writes. The dev preview gets no keyboard at all.
        var kb = previewUltra ? null : keyboardManager.KeyboardWithSpecs;
        if (!previewUltra && (kb is not { } k || !k.Specs.IsOemGen2 || !k.Specs.IsReadOnly))
        {
            UltraStatus.Text = "Plug in the A75 Ultra first.";
            return;
        }
        try
        {
            byte speedRaw = (byte)(Gen2UltraLighting.MaxSpeedRaw + 1 - (int)UltraSpeedSlider.Value);
            var dlg = new UltraColourCheckDialog(kb, settings, speedRaw) { Owner = Window.GetWindow(this) };
            dlg.ShowDialog();
        }
        catch (Exception ex)
        {
            DebugLogger.Log($"LightingView colour check: {ex}");
            UltraStatus.Text = "The colour check couldn't open: " + ex.Message;
            return;
        }
        // The check puts the lighting back, and may have changed how colours
        // are read: show what's on the keyboard now.
        await ReadUltraAsync();
    }

    private async void OnUltraApplyClicked(object sender, RoutedEventArgs e)
    {
        if (keyboardManager.KeyboardWithSpecs is not { } kb) return;
        if (UltraEffectDropdown.SelectedItem is not RgbEffectCatalog.Entry effect)
        {
            UltraStatus.Text = "Pick an effect first.";
            return;
        }
        CommitUltraHex();
        var want = new Gen2UltraLighting.Values(
            effect.Code,
            (byte)UltraBrightnessSlider.Value,
            (byte)(Gen2UltraLighting.MaxSpeedRaw + 1 - (int)UltraSpeedSlider.Value),
            UltraSingleColorToggle.IsChecked == true,
            ultraR, ultraG, ultraB);
        SetUltraBusy(true);
        UltraStatus.Text = "Saving to the keyboard…";
        try
        {
            var r = await UltraSync.OnKeyboard(kb, s => Gen2UltraLighting.Set(s, want),
                new Gen2UltraLighting.Result(false, null, "The keyboard is busy. Nothing was changed."));
            if (r.Now is { } now) ShowUltra(now);
            // Start the preview over with the keyboard's new effect, so the two
            // begin together (they can still drift apart over time).
            if (r.Ok) { previewClock.Restart(); RefreshPreview(); }
            UltraStatus.Text = r.Ok ? $"{r.Message} If the keyboard doesn't show {effect.DisplayName}, tell us what it shows instead." : r.Message;
        }
        catch (Exception ex)
        {
            DebugLogger.Log($"LightingView OnUltraApplyClicked: {ex.GetType().Name}: {ex.Message}");
            UltraStatus.Text = "Something went wrong talking to the keyboard. Nothing should have changed; please send ultra-learn.log.";
        }
        finally { SetUltraBusy(false); }
    }

    // ---- Dev preview (--lighting-preview) ------------------------------

    // Shows the page with sample state and no keyboard: Custom with a quick
    // preset painted and WASD selected, or the A75 Ultra card.
    internal void LoadPreview(bool ultra)
    {
        customAvailable = true;
        suppressSliderWriteback = true;
        try
        {
            ViewModel.Hydrate(new LightingProfile { Mode = LightingProfile.ModeCustom, Brightness = 7, Speed = 5 });
            BrightnessSlider.Value = ViewModel.Brightness;
            SpeedSlider.Value = ViewModel.Speed;
            UpdatePresetRadioFromMode();
            PaintCanvas.SetKeyColors(new byte[126 * 3]);
        }
        finally { suppressSliderWriteback = false; }
        ApplyQuickPreset("cyberpunk");
        foreach (var code in ResolveLayoutFlat().Where(k => k.Label is "W" or "A" or "S" or "D").Select(k => k.Code))
            canvasVm.SelectedKeys.Add(code);
        RefreshCustomCardVisibility();
        RefreshValueLabels();
        RefreshEffectHint();
        // "effect=N": show preset N instead of Custom.
        var effArg = Environment.GetCommandLineArgs().FirstOrDefault(a => a.StartsWith("effect="));
        if (effArg is not null && byte.TryParse(effArg[7..], out byte eff))
        {
            canvasVm.ClearSelection();
            ViewModel.Mode = eff;
            ViewModel.Speed = 5;
            UpdatePresetRadioFromMode();
        }
        if (ultra)
        {
            previewUltra = true;
            ApplyCanvasLayoutForCurrentKeyboard();
            RefreshConnectivity();
            byte ue = effArg is not null && byte.TryParse(effArg[7..], out byte u) ? u : (byte)4;
            ShowUltra(new Gen2UltraLighting.Values(ue, 7, 2, true, 0x95, 0x75, 0xCD));
            UltraStatus.Text = "Preview: no keyboard attached, nothing is sent.";
            // "colourcheck": also open the colour-check dialog (layout review).
            if (Environment.GetCommandLineArgs().Contains("colourcheck"))
                Dispatcher.BeginInvoke(() => OnUltraColourCheckClicked(this, new RoutedEventArgs()),
                    System.Windows.Threading.DispatcherPriority.Background);
        }
    }
}
