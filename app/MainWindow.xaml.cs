using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;

namespace RaceEngineer;

public sealed partial class MainWindow : Window
{
    private readonly Backend _b = new();
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly List<string> _log = new();
    private Probe? _probe;
    private KeyCheck? _key;
    private string _waiting = "";       // "install" / "login": we opened a console and wait for Claude to appear
    private bool _loading;              // filling controls from the config: not a user change
    private bool _busy, _probing;
    private long _logOffset = -1;
    private int _tick;

    private static readonly Dictionary<string, string> LanguageNames = new()
    {
        ["en"] = "English", ["uk"] = "Українська", ["de"] = "Deutsch", ["fr"] = "Français", ["es"] = "Español",
        ["it"] = "Italiano", ["pt"] = "Português", ["pl"] = "Polski", ["nl"] = "Nederlands",
    };

    private static readonly string[] Phrases =
    {
        "Where am I losing time?", "Quiet in turn one", "Focus on turn seven", "Shorter",
        "Quiet for ten minutes", "First time here, talk me round", "Forty litres and four tyres", "What was that?",
    };

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    public MainWindow()
    {
        InitializeComponent();
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "icon.ico"));
        var scale = GetDpiForWindow(WinRT.Interop.WindowNative.GetWindowHandle(this)) / 96.0;
        AppWindow.Resize(new SizeInt32((int)(1180 * scale), (int)(800 * scale)));

        for (var i = 0; i < Phrases.Length; i++)
        {
            if (i % 2 == 0) PhraseGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var t = new TextBlock { Text = "“" + Phrases[i] + "”", TextWrapping = TextWrapping.Wrap, Foreground = Brush("TextFillColorSecondaryBrush") };
            Grid.SetRow(t, i / 2);
            Grid.SetColumn(t, i % 2);
            PhraseGrid.Children.Add(t);
        }
        var v = Assembly.GetExecutingAssembly().GetName().Version;
        VersionText.Text = v is null ? "" : $"Version {v.Major}.{v.Minor}.{v.Build}";
        _timer.Tick += (_, _) => Tick();
    }

    private static Brush Brush(string key) => (Brush)Application.Current.Resources[key];

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        Render();
        _timer.Start();
        await Task.WhenAll(CheckClaude(), CheckKey());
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
        if (!_key.Ok) KeyCard.IsExpanded = true;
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
            KeyCard.IsExpanded = false;
        }
        KeySave.IsEnabled = true;
        Render();
    }

    private void OnKeyBoxKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Enter) OnKeySave(sender, e);
    }

    private void OnGetKey(Hyperlink sender, HyperlinkClickEventArgs e) => Backend.Open(Backend.KeysUrl);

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
            ClaudeCard.Description = "Checking…";
        }
        else if (claudeOk)
        {
            ClaudeCard.Description = $"Installed, version {c.Version}. Signed in.";
            Mark(ClaudeMark, ClaudeBusy, true);
        }
        else if (!c.Found)
        {
            ClaudeCard.Description = _waiting == "install"
                ? "Installing… Follow the console window that opened."
                : "Not installed on this PC. Race Engineer can install it for you.";
            Mark(ClaudeMark, ClaudeBusy, _waiting == "install" ? null : false);
            (ClaudeAction.Content, ClaudeAction.IsEnabled, ClaudeAction.Visibility) =
                ("Install", _waiting != "install", Visibility.Visible);
        }
        else if (c.Error != "")
        {
            ClaudeCard.Description = "Found, but it does not start: " + c.Error;
            Mark(ClaudeMark, ClaudeBusy, false);
        }
        else
        {
            ClaudeCard.Description = _waiting == "login"
                ? "Finish signing in in your browser…"
                : $"Installed, version {c.Version}. Not signed in yet.";
            Mark(ClaudeMark, ClaudeBusy, _waiting == "login" ? null : false);
            (ClaudeAction.Content, ClaudeAction.IsEnabled, ClaudeAction.Visibility) =
                ("Sign in", _waiting != "login", Visibility.Visible);
        }

        // ElevenLabs key
        var keyOk = _key is { Ok: true };
        if (_key is null)
        {
            KeyCard.Description = "Checking…";
            Mark(KeyMark, KeyBusy, null);
        }
        else
        {
            var mask = Backend.Mask(_b.ReadKey());
            KeyCard.Description = keyOk && mask != "" ? $"{_key.Note} · {mask}" : _key.Note;
            Mark(KeyMark, KeyBusy, keyOk);
        }

        // iRacing
        var sim = Backend.IracingRunning();
        SimText.Text = sim ? "iRacing is running" : "iRacing is not running";
        SimIcon.Foreground = SimText.Foreground =
            Brush(sim ? "SystemFillColorSuccessBrush" : "TextFillColorTertiaryBrush");

        // status and the main button
        var running = _b.CoachRunning;
        var broken = _probe is { EngineError: not "" };            // a damaged install: the coach cannot load
        var ready = claudeOk && keyOk && !broken;
        GoButton.IsEnabled = !_busy && (running || ready);
        GoButton.Content = running ? "Stop coach" : "Start coach";
        GoButton.Style = (Style)Application.Current.Resources[running ? "DefaultButtonStyle" : "AccentButtonStyle"];
        LiveDot.Visibility = running ? Visibility.Visible : Visibility.Collapsed;
        (StateTitle.Text, StateText.Text) =
            running ? ("On the radio", sim ? "Listening. Just talk."
                                           : "Waiting for iRacing. It greets you once you are in the car.")
            : ready ? ("Ready to race", "Both checks passed. Start the coach, then go drive.")
            : broken ? ("The coach cannot start", "This copy of the app is damaged: " + _probe!.EngineError)
            : c is null || _key is null ? ("Checking…", "Looking for Claude Code and your ElevenLabs key.")
            : ("Finish setup", !claudeOk && !keyOk ? "Claude Code and an ElevenLabs key are both needed."
                : !claudeOk ? "Claude Code needs attention below." : "Add your ElevenLabs key below.");
        ApplyHint.Visibility = running ? Visibility.Visible : Visibility.Collapsed;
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

        Select(ModeBox, (string?)cfg["talk_mode"] == "ptt" ? "ptt" : "open");
        ModeCard.IsExpanded = (string?)cfg["talk_mode"] == "ptt";
        ShowPttButton(cfg);
        FillDevices(InBox, _probe.Inputs, cfg["input_device"]);
        FillDevices(OutBox, _probe.Outputs, cfg["output_device"]);
        PitSwitch.IsOn = !((bool?)cfg["pit_dry_run"] ?? true);
        _loading = false;
    }

    private static void Select(ComboBox box, string tag) =>
        box.SelectedItem = box.Items.Cast<ComboBoxItem>().FirstOrDefault(i => (string)i.Tag == tag) ?? box.Items.FirstOrDefault();

    private static void FillDevices(ComboBox box, List<Device> devices, JsonNode? saved)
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
            ModeCard.IsExpanded = tag == "ptt";
        }
        else if (box == InBox) _b.Save(("input_device", tag == "" ? null : tag));
        else if (box == OutBox) _b.Save(("output_device", tag == "" ? null : tag));
        else if (box == TalkBox)
        {
            if (tag == "quiet") _b.Save(("proactive", false));
            else if (tag == "balanced") _b.Save(("proactive", true), ("after_corner", false), ("max_cues_per_lap", 2));
            else _b.Save(("proactive", true), ("after_corner", true), ("max_cues_per_lap", 3));
        }
    }

    private void ShowPttButton(JsonObject cfg)
    {
        PttCard.Description = cfg["ptt_button"] is JsonValue b && b.TryGetValue<int>(out var n)
            ? $"{(string?)cfg["ptt_device"] ?? "Controller"}, button {n + 1}"
            : "No button assigned yet. Until one is, it keeps listening all the time.";
    }

    private async void OnPttAssign(object sender, RoutedEventArgs e)
    {
        (PttAssign.Content, PttAssign.IsEnabled) = ("Press a button on your wheel…", false);
        var hit = await _b.CaptureButtonAsync();
        if (hit is var (device, guid, button))
            _b.Save(("ptt_device", device), ("ptt_guid", guid), ("ptt_button", button));
        else
            PttCard.Description = "No button press seen. Check that the wheel is connected and try again.";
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
        _b.RadioCheck((LangBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "en");
        await Task.Delay(4000);
        RadioCheckButton.IsEnabled = true;
    }

    private void OnOpenData(object sender, RoutedEventArgs e) => Backend.Open(_b.DataDir);

    // ---- radio log

    private static readonly Regex LogLine = new(@"^(\d\d:\d\d:\d\d) (\w) (.*)$");
    // "say" is every sentence the engineer speaks (answers and cues); "DRIVER" is what it heard from you.
    private static readonly Regex Speech = new(@"^(say) \+[\d.]+s: (.*)$|^(DRIVER)\[\w+\]: (.*)$");

    private void OnDetails(object sender, RoutedEventArgs e)
    {
        LogPanel.Children.Clear();
        AddLogRows(_log);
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
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(52) });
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
