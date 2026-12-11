using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using RaceEngineer.Engine.Voice;
using Windows.Graphics;

namespace RaceEngineer;

public sealed partial class MainWindow : Window
{
    private readonly Backend _b = new();
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly List<string> _log = new();
    private Probe? _probe;
    private KeyCheck? _key;
    private KeyCheck? _g61;
    private bool _g61Checking;
    private string _waiting = "";       // "install" / "login": we opened a console and wait for Claude to appear
    private bool _loading;              // filling controls from the config: not a user change
    private bool _busy, _probing;
    private bool _setupPinned;          // user explicitly opened the setup drawer via a status pill
    private long _logOffset = -1;
    private int _tick;

    private static readonly Dictionary<string, string> LanguageNames = new()
    {
        ["en"] = "English", ["uk"] = "Українська", ["de"] = "Deutsch", ["fr"] = "Français", ["es"] = "Español",
        ["it"] = "Italiano", ["pt"] = "Português", ["pl"] = "Polski", ["nl"] = "Nederlands",
    };

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    public MainWindow()
    {
        InitializeComponent();
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "icon.ico"));
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        Controllers.Window = hwnd;          // DirectInput reads wheel buttons through this window
        var scale = GetDpiForWindow(hwnd) / 96.0;
        AppWindow.Resize(new SizeInt32((int)(1100 * scale), (int)(700 * scale)));

        var v = Assembly.GetExecutingAssembly().GetName().Version;
        VersionText.Text = v is null ? "" : $"Version {v.Major}.{v.Minor}.{v.Build}";
        _timer.Tick += (_, _) => Tick();
        Closed += (_, _) => { if (_b.CoachRunning) _b.StopCoach(); };
    }

    private static Brush Brush(string key) => (Brush)Application.Current.Resources[key];

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        Render();
        _timer.Start();
        await Task.WhenAll(CheckClaude(), CheckKey(), CheckGarage61());
    }

    // ---- the two checks

    private async Task CheckClaude()
    {
        if (_probing) return;
        _probing = true;
        var first = _probe is null;
        if (_waiting == "") { ClaudeBusy.Visibility = Visibility.Visible; ClaudeMark.Visibility = Visibility.Collapsed; }
        _probe = await _b.ProbeAsync() ?? _probe;
        _probing = false;
        if (_probe is { Claude.Ok: true }) _waiting = "";
        if (first) LoadSettings();
        Render();
    }

    private async Task CheckKey()
    {
        _key = await Backend.CheckKeyAsync(_b.ReadKey());
        Render();
    }

    private async Task CheckGarage61()
    {
        var token = _b.ReadGarage61Key();
        if (token == "")
        {
            _g61 = null;
            Render();
            return;
        }
        _g61Checking = true;
        Render();
        _g61 = await Backend.CheckGarage61KeyAsync(token);
        _g61Checking = false;
        Render();
    }

    private void OnToggleSetup(object sender, RoutedEventArgs e)
    {
        _setupPinned = SetupPanel.Visibility != Visibility.Visible;
        Render();
    }

    private void OnCloseSetup(object sender, RoutedEventArgs e)
    {
        _setupPinned = false;
        Render();
    }

    private void OnClaudeRecheck(object sender, RoutedEventArgs e)
    {
        _waiting = "";
        _ = CheckClaude();
    }

    private void OnClaudeAction(object sender, RoutedEventArgs e)
    {
        if (_probe is null) return;
        if (!_probe.Claude.Found) { _waiting = "install"; _b.InstallClaude(); }
        else { _waiting = "login"; _b.LoginClaude(_probe.Claude.Path); }
        Render();
    }

    private async void OnKeySave(object sender, RoutedEventArgs e)
    {
        var key = KeyBox.Password.Trim();
        if (key == "") return;
        KeySave.IsEnabled = false;
        _key = null;
        Render();
        _key = await Backend.CheckKeyAsync(key);
        if (_key.Ok)
        {
            _b.WriteKey(key);
            KeyBox.Password = "";
            _setupPinned = false;
        }
        KeySave.IsEnabled = true;
        Render();
    }

    private void OnKeyBoxKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Enter) OnKeySave(sender, e);
    }

    private void OnGetKey(Hyperlink sender, HyperlinkClickEventArgs e) => Backend.Open(Backend.KeysUrl);

    private async void OnG61Save(object sender, RoutedEventArgs e)
    {
        var token = G61Box.Password.Trim();
        if (token == "") return;
        G61Save.IsEnabled = false;
        _g61Checking = true;
        Render();
        _g61 = await Backend.CheckGarage61KeyAsync(token);
        _g61Checking = false;
        if (_g61.Ok)
        {
            _b.WriteGarage61Key(token);
            G61Box.Password = "";
        }
        G61Save.IsEnabled = true;
        Render();
    }

    private void OnG61Clear(object sender, RoutedEventArgs e)
    {
        _b.WriteGarage61Key("");
        G61Box.Password = "";
        _g61 = null;
        Render();
    }

    private void OnG61BoxKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Enter) OnG61Save(sender, e);
    }

    private void OnGetG61(Hyperlink sender, HyperlinkClickEventArgs e) => Backend.Open(Backend.Garage61Url);

    // ---- start / stop

    private async void OnGo(object sender, RoutedEventArgs e)
    {
        _busy = true;
        Render();
        var stop = _b.CoachRunning;
        await Task.Run(() => { if (stop) _b.StopCoach(); else _b.StartCoach(); });
        await Task.Delay(600);
        _busy = false;
        Render();
    }

    private void Tick()
    {
        _tick++;
        if (_waiting != "" && _tick % 4 == 0) _ = CheckClaude();
        var lines = _b.LogTail(ref _logOffset);
        if (lines.Count > 0)
        {
            _log.AddRange(lines);
            if (_log.Count > 1500) _log.RemoveRange(0, 500);
            AddLogRows(lines);
        }
        Render();
    }

    // ---- what is on screen

    private static void Mark(FontIcon icon, ProgressRing ring, bool? ok)
    {
        ring.Visibility = ok is null ? Visibility.Visible : Visibility.Collapsed;
        icon.Visibility = ok is null ? Visibility.Collapsed : Visibility.Visible;
        if (ok is null) return;
        icon.Glyph = ok.Value ? "\uEC61" : "\uEB90";                       // CompletedSolid / StatusErrorFull
        icon.Foreground = Brush(ok.Value ? "SystemFillColorSuccessBrush" : "SystemFillColorCriticalBrush");
    }

    private void Render()
    {
        // Claude Code
        var c = _probe?.Claude;
        var claudeOk = c is { Ok: true };
        ClaudeAction.Visibility = Visibility.Collapsed;
        if (c is null)
        {
            ClaudeDesc.Text = "Checking…";
            ClaudePillText.Text = "Claude Code";
        }
        else if (claudeOk)
        {
            ClaudeDesc.Text = $"Installed, version {c.Version}. Signed in.";
            ClaudePillText.Text = $"Claude {c.Version}";
            Mark(ClaudeMark, ClaudeBusy, true);
        }
        else if (!c.Found)
        {
            ClaudeDesc.Text = _waiting == "install"
                ? "Installing… Follow the console window that opened."
                : "Not installed on this PC. LapVox can install it for you.";
            ClaudePillText.Text = _waiting == "install" ? "Installing Claude…" : "Install Claude";
            Mark(ClaudeMark, ClaudeBusy, _waiting == "install" ? null : false);
            (ClaudeAction.Content, ClaudeAction.IsEnabled, ClaudeAction.Visibility) =
                ("Install", _waiting != "install", Visibility.Visible);
        }
        else if (c.Error != "")
        {
            ClaudeDesc.Text = "Found, but it does not start: " + c.Error;
            ClaudePillText.Text = "Claude error";
            Mark(ClaudeMark, ClaudeBusy, false);
        }
        else
        {
            ClaudeDesc.Text = _waiting == "login"
                ? "Finish signing in in your browser…"
                : $"Installed, version {c.Version}. Not signed in yet.";
            ClaudePillText.Text = _waiting == "login" ? "Signing in…" : "Sign in to Claude";
            Mark(ClaudeMark, ClaudeBusy, _waiting == "login" ? null : false);
            (ClaudeAction.Content, ClaudeAction.IsEnabled, ClaudeAction.Visibility) =
                ("Sign in", _waiting != "login", Visibility.Visible);
        }

        // ElevenLabs key
        var keyOk = _key is { Ok: true };
        if (_key is null)
        {
            KeyDesc.Text = "Checking…";
            KeyPillText.Text = "ElevenLabs";
            Mark(KeyMark, KeyBusy, null);
        }
        else
        {
            var mask = Backend.Mask(_b.ReadKey());
            KeyDesc.Text = keyOk && mask != "" ? $"{_key.Note} · {mask}" : _key.Note;
            KeyPillText.Text = keyOk ? "ElevenLabs ready" : "Add ElevenLabs key";
            Mark(KeyMark, KeyBusy, keyOk);
        }

        // Optional Garage 61 token: stays completely neutral/quiet when unset and never blocks start
        var g61Mask = Backend.Mask(_b.ReadGarage61Key());
        var g61Has = g61Mask != "";
        G61Clear.Visibility = g61Has ? Visibility.Visible : Visibility.Collapsed;
        if (_g61Checking)
        {
            G61Desc.Text = "Checking…";
            G61PillText.Text = "Garage 61";
            G61PillText.Foreground = Brush("TextFillColorSecondaryBrush");
            Mark(G61Mark, G61Busy, null);
        }
        else if (g61Has && _g61 is { Ok: true })
        {
            G61Desc.Text = $"{_g61.Note} · {g61Mask}";
            G61PillText.Text = "Garage 61";
            G61PillText.Foreground = Brush("TextFillColorPrimaryBrush");
            Mark(G61Mark, G61Busy, true);
        }
        else if (_g61 is { Ok: false })
        {
            G61Desc.Text = _g61.Note;
            G61PillText.Text = "Garage 61";
            G61PillText.Foreground = Brush("TextFillColorSecondaryBrush");
            Mark(G61Mark, G61Busy, false);
        }
        else
        {
            G61Desc.Text = "Optional — online reference laps";
            G61PillText.Text = "Garage 61";
            G61PillText.Foreground = Brush("TextFillColorSecondaryBrush");
            G61Busy.Visibility = Visibility.Collapsed;
            G61Mark.Visibility = Visibility.Visible;
            G61Mark.Glyph = "\uE774";
            G61Mark.Foreground = Brush("TextFillColorTertiaryBrush");
        }

        // Show setup drawer only when something needs attention or user clicked a status pill
        var checksLoaded = c is not null && _key is not null;
        var needsSetup = (c is not null && !claudeOk) || (_key is not null && !keyOk) || _waiting != "";
        SetupPanel.Visibility = needsSetup || _setupPinned ? Visibility.Visible : Visibility.Collapsed;
        SetupClose.Visibility = checksLoaded && !needsSetup ? Visibility.Visible : Visibility.Collapsed;

        // iRacing
        var sim = Backend.IracingRunning();
        SimText.Text = sim ? "iRacing running" : "iRacing offline";
        SimIcon.Foreground = SimText.Foreground =
            Brush(sim ? "SystemFillColorSuccessBrush" : "TextFillColorTertiaryBrush");

        // status and the main button
        var running = _b.CoachRunning;
        var ready = claudeOk && keyOk;
        GoButton.IsEnabled = !_busy && (running || ready);
        GoIcon.Glyph = running ? "\uE71A" : "\uE768";                      // Stop / Play
        GoText.Text = running ? "Stop coach" : "Start coach";
        GoButton.Style = (Style)Application.Current.Resources[running ? "DefaultButtonStyle" : "AccentButtonStyle"];
        LiveDot.Visibility = running ? Visibility.Visible : Visibility.Collapsed;
        (StateTitle.Text, StateText.Text) =
            running ? ("On the radio", sim ? "Listening. Just talk."
                                           : "Waiting for iRacing. It greets you once you are in the car.")
            : ready ? ("Ready to race", "Start the coach, then go drive.")
            : c is null || _key is null ? ("Checking…", "Looking for Claude Code and your ElevenLabs key.")
            : ("Finish setup", !claudeOk && !keyOk ? "Claude Code and an ElevenLabs key are both needed."
                : !claudeOk ? "Claude Code needs attention below." : "Add your ElevenLabs key below.");
        ApplyHint.Visibility = running ? Visibility.Visible : Visibility.Collapsed;

        // Radio text input & live session strip
        CommandBox.IsEnabled = CommandSend.IsEnabled = running;
        CommandBox.PlaceholderText = running ? "Type a command or question to the engineer…" : "Start the coach to type commands…";
        var summary = running ? _b.SessionSummary() : "";
        SessionBanner.Visibility = summary != "" ? Visibility.Visible : Visibility.Collapsed;
        if (summary != "") SessionBannerText.Text = summary;
    }

    // ---- settings

    private void LoadSettings()
    {
        if (_probe is null) return;
        _loading = true;
        var cfg = _b.Config();

        LangBox.Items.Clear();
        foreach (var l in _probe.Languages)
            LangBox.Items.Add(new ComboBoxItem { Content = LanguageNames.GetValueOrDefault(l, l), Tag = l });
        Select(LangBox, (string?)cfg["language"] ?? "en");

        var proactive = (bool?)cfg["proactive"] ?? true;
        var after = (bool?)cfg["after_corner"] ?? true;
        Select(TalkBox, !proactive ? "quiet" : after ? "full" : "balanced");

        var isPtt = (string?)cfg["talk_mode"] == "ptt";
        Select(ModeBox, isPtt ? "ptt" : "open");
        SetPttEnabled(isPtt);
        ShowPttButton(cfg);

        Select(ModelBox, (string?)cfg["radio_model"] ?? "sonnet");
        BargeInSwitch.IsOn = (bool?)cfg["barge_in"] ?? false;

        FillDevices(InBox, _probe.Inputs, cfg["input_device"]);
        FillDevices(OutBox, _probe.Outputs, cfg["output_device"]);

        var gainPct = Math.Clamp((int)Math.Round(((double?)cfg["output_gain"] ?? 1.0) * 100), 50, 200);
        VolumeSlider.Value = gainPct;
        VolumeText.Text = $"{gainPct}%";

        PitSwitch.IsOn = !((bool?)cfg["pit_dry_run"] ?? true);
        _loading = false;
    }

    private void SetPttEnabled(bool enabled)
    {
        PttAssign.IsEnabled = enabled;
        PttArea.Opacity = enabled ? 1.0 : 0.45;
    }

    private static void Select(ComboBox box, string tag) =>
        box.SelectedItem = box.Items.Cast<ComboBoxItem>().FirstOrDefault(i => (string)i.Tag == tag) ?? box.Items.FirstOrDefault();

    private static void FillDevices(ComboBox box, List<AudioDevice> devices, JsonNode? saved)
    {
        box.Items.Clear();
        box.Items.Add(new ComboBoxItem { Content = "Windows default", Tag = "" });
        foreach (var d in devices) box.Items.Add(new ComboBoxItem { Content = d.Name, Tag = d.Id });
        var want = saved is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";
        box.SelectedItem = want == "" ? box.Items[0]
            : box.Items.Cast<ComboBoxItem>().FirstOrDefault(i => ((string)i.Tag).Contains(want, StringComparison.OrdinalIgnoreCase)
                                                                 || ((string)i.Content).Contains(want, StringComparison.OrdinalIgnoreCase))
              ?? box.Items[0];
    }

    private void OnSetting(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || sender is not ComboBox { SelectedItem: ComboBoxItem item } box) return;
        var tag = (string)item.Tag;
        if (box == LangBox) _b.Save(("language", tag));
        else if (box == ModeBox)
        {
            _b.Save(("talk_mode", tag));
            SetPttEnabled(tag == "ptt");
        }
        else if (box == ModelBox) _b.Save(("radio_model", tag));
        else if (box == InBox) _b.Save(("input_device", tag == "" ? null : tag));
        else if (box == OutBox) _b.Save(("output_device", tag == "" ? null : tag));
        else if (box == TalkBox)
        {
            if (tag == "quiet") _b.Save(("proactive", false));
            else if (tag == "balanced") _b.Save(("proactive", true), ("after_corner", false), ("max_cues_per_lap", 2));
            else _b.Save(("proactive", true), ("after_corner", true), ("max_cues_per_lap", 3));
        }
    }

    private void OnVolumeChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        var pct = (int)Math.Round(e.NewValue);
        if (VolumeText is not null) VolumeText.Text = $"{pct}%";
        if (!_loading) _b.Save(("output_gain", Math.Round(pct / 100.0, 2)));
    }

    private void OnBargeInToggled(object sender, RoutedEventArgs e)
    {
        if (!_loading) _b.Save(("barge_in", BargeInSwitch.IsOn));
    }

    private async void OnRefreshAudio(object sender, RoutedEventArgs e)
    {
        RefreshAudioButton.IsEnabled = false;
        var (inputs, outputs) = await Task.Run(() => (_b.ListInputs(), _b.ListOutputs()));
        var cfg = _b.Config();
        _loading = true;
        FillDevices(InBox, inputs, cfg["input_device"]);
        FillDevices(OutBox, outputs, cfg["output_device"]);
        _loading = false;
        RefreshAudioButton.IsEnabled = true;
    }

    private void ShowPttButton(JsonObject cfg)
    {
        PttSummary.Text = cfg["ptt_button"] is JsonValue b && b.TryGetValue<int>(out var n)
            ? $"{(string?)cfg["ptt_device"] ?? "Controller"}, btn {n + 1}"
            : "Not assigned";
        ToolTipService.SetToolTip(PttSummary, PttSummary.Text);
    }

    private async void OnPttAssign(object sender, RoutedEventArgs e)
    {
        (PttAssign.Content, PttAssign.IsEnabled) = ("Press…", false);
        PttSummary.Text = "Press a button on your wheel…";
        var hit = await _b.CaptureButtonAsync();
        if (hit is var (device, guid, button))
            _b.Save(("ptt_device", device), ("ptt_guid", guid), ("ptt_button", button));
        else
            PttSummary.Text = "No button press seen";
        if (hit is not null) ShowPttButton(_b.Config());
        (PttAssign.Content, PttAssign.IsEnabled) = ("Assign", true);
    }

    private void OnPitToggled(object sender, RoutedEventArgs e)
    {
        if (!_loading) _b.Save(("pit_dry_run", !PitSwitch.IsOn));
    }

    private async void OnRadioCheck(object sender, RoutedEventArgs e)
    {
        RadioCheckButton.IsEnabled = false;
        RadioCheckText.Text = "Testing…";
        var lang = (LangBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "en";
        await _b.RadioCheckAsync(lang);
        RadioCheckText.Text = "Radio check";
        RadioCheckButton.IsEnabled = true;
    }

    private void OnOpenData(object sender, RoutedEventArgs e) => Backend.Open(_b.DataDir);

    // ---- direct text command to engineer

    private void OnCommandKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Enter) SendCommand();
    }

    private void OnCommandSend(object sender, RoutedEventArgs e) => SendCommand();

    private void SendCommand()
    {
        var text = CommandBox.Text.Trim();
        if (text == "" || !_b.CoachRunning) return;
        CommandBox.Text = "";
        var lang = Regex.IsMatch(text, "[а-яіїєґ]", RegexOptions.IgnoreCase) ? "uk"
            : (LangBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "en";
        _ = _b.SendTextAsync(text, lang);
    }

    // ---- radio log

    private static readonly Regex LogLine = new(@"^(\d\d:\d\d:\d\d) (\w) (.*)$");
    // "say" and "cue play" are sentences the engineer actually spoke; "DRIVER" is what it heard from you.
    private static readonly Regex Speech = new(@"^(say \+[\d.]+s|cue play \S+): (.*)$|^(DRIVER)\[\w+\]: (.*)$");

    private void OnDetails(object sender, RoutedEventArgs e)
    {
        LogPanel.Children.Clear();
        AddLogRows(_log);
    }

    private void OnClearLog(object sender, RoutedEventArgs e)
    {
        _log.Clear();
        LogPanel.Children.Clear();
        LogEmpty.Visibility = Visibility.Visible;
    }

    private void AddLogRows(IEnumerable<string> lines)
    {
        var all = DetailsToggle.IsChecked == true;
        var atEnd = LogScroll.VerticalOffset >= LogScroll.ScrollableHeight - 40;
        foreach (var line in lines)
        {
            var m = LogLine.Match(line);
            if (!m.Success) continue;
            var (time, level, text) = (m.Groups[1].Value, m.Groups[2].Value, m.Groups[3].Value);
            var s = Speech.Match(text);
            var you = s.Groups[3].Success;
            var said = you ? s.Groups[4].Value : s.Groups[2].Value;
            if (!all && !s.Success && level != "E") continue;        // plain view: the conversation and errors

            var row = new Grid { ColumnSpacing = 10 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(46) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.Children.Add(new TextBlock
            {
                Text = time[..5], Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
                Foreground = Brush("TextFillColorTertiaryBrush"), Margin = new Thickness(0, 2, 0, 0),
            });
            var body = new TextBlock { TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
            if (s.Success)
            {
                body.Inlines.Add(new Run
                {
                    Text = you ? "You  " : "Engineer  ", FontWeight = FontWeights.SemiBold,
                    Foreground = Brush(you ? "TextFillColorSecondaryBrush" : "AccentTextFillColorPrimaryBrush"),
                });
                body.Inlines.Add(new Run { Text = said });
            }
            else
            {
                body.Text = text;
                body.Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"];
                body.Foreground = Brush(level == "E" ? "SystemFillColorCriticalBrush"
                    : level == "W" ? "SystemFillColorCautionBrush" : "TextFillColorSecondaryBrush");
            }
            Grid.SetColumn(body, 1);
            row.Children.Add(body);
            LogPanel.Children.Add(row);
        }
        while (LogPanel.Children.Count > 400) LogPanel.Children.RemoveAt(0);
        LogEmpty.Visibility = LogPanel.Children.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (atEnd)
        {
            LogScroll.UpdateLayout();
            LogScroll.ChangeView(null, LogScroll.ScrollableHeight, null, true);
        }
    }
}
