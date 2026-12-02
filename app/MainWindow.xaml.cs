using System.Diagnostics;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using NAudio.CoreAudioApi;

namespace LeitungApp;

public partial class MainWindow : Window
{
    readonly Phone P; bool _loading = true; Call? _cur; readonly MicTest _mic = new(); readonly List<IncomingWindow> _pops = [];
    readonly DispatcherTimer _t = new() { Interval = TimeSpan.FromMilliseconds(50) }, _toast = new() { Interval = TimeSpan.FromSeconds(5) }, _gainSave = new() { Interval = TimeSpan.FromSeconds(1) };
    readonly Button _bMute, _bHold, _bKeys, _bFlt; int _worst;
    const string Def = "Windows-Standard", Dots = "••••••••";

    public MainWindow(Phone p)
    {
        P = p; InitializeComponent();
        BuildKeys(Keys, k => { DialBox.Text += k; DialBox.CaretIndex = DialBox.Text.Length; });
        BuildKeys(CallKeys, k => { if (_cur is { Live: true }) Core.Dtmf(_cur.Id, k); });
        _bMute = Tool("", "Stumm", () => P.SetMute(!P.Muted));
        _bHold = Tool("", "Halten", () => { if (_cur != null) P.ToggleHold(_cur); });
        _bKeys = Tool("", "Tasten", () => { CallKeys.Visibility = CallKeys.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible; Refresh(); });
        _bFlt = Tool("", "Filter", () => { P.S.Noise = P.S.Noise switch { 3 => 2, 2 => 1, 1 => 0, _ => 3 }; ApplyNoise(); Refresh(); });
        double vl = SystemParameters.VirtualScreenLeft, vt = SystemParameters.VirtualScreenTop;
        if (p.S.Left > vl - 50 && p.S.Left < vl + SystemParameters.VirtualScreenWidth - 100 && p.S.Top > vt - 10 && p.S.Top < vt + SystemParameters.VirtualScreenHeight - 100) { Left = p.S.Left; Top = p.S.Top; }
        else WindowStartupLocation = WindowStartupLocation.CenterScreen;
        P.Changed += Refresh; P.JournalChanged += RefreshLog; P.Message += Say;
        P.IncomingCall += c => { var w = new IncomingWindow(P, c); _pops.Add(w); w.Closed += (_, _) => _pops.Remove(w); w.Show(); };
        _gainSave.Tick += (_, _) => { _gainSave.Stop(); P.SaveSettings(); };
        _t.Tick += Tick; _t.Start(); _toast.Tick += (_, _) => { _toast.Stop(); Toast.Visibility = Visibility.Collapsed; };
        Closing += (_, e) => { e.Cancel = true; Close_Click(this, new()); };
        PreviewKeyDown += Keys_Global;
        LoadSettings(); RefreshLog(); RefreshContacts(); Refresh();
        if (!P.S.Main.Complete) NavSet.IsChecked = true;
    }
    public static string Span(int s) => s >= 3600 ? $"{s / 3600}:{s / 60 % 60:00}:{s % 60:00}" : $"{s / 60}:{s % 60:00}";
    public void ShowUp() { Show(); if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal; Activate(); }
    void Min_Click(object s, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    void Close_Click(object s, RoutedEventArgs e) { if (WindowState == WindowState.Normal) { P.S.Left = Left; P.S.Top = Top; P.SaveSettings(); } Hide(); }
    void Say(string m) { ToastT.Text = m; Toast.Visibility = Visibility.Visible; _toast.Stop(); _toast.Start(); }

    // ------------------------------------------------------------ Tastenfeld
    void BuildKeys(Panel g, Action<string> hit)
    {
        string[] k = ["1", "2", "3", "4", "5", "6", "7", "8", "9", "*", "0", "#"], l = ["", "ABC", "DEF", "GHI", "JKL", "MNO", "PQRS", "TUV", "WXYZ", "", "+", ""];
        for (int i = 0; i < 12; i++)
        {
            var key = k[i]; var sp = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            var b = new Button { Style = (Style)FindResource("Key"), Content = sp, Focusable = false };
            TextBlock Tb(string t, double sz, string res) { var x = new TextBlock { Text = t, FontSize = sz, HorizontalAlignment = HorizontalAlignment.Center, FontFamily = (FontFamily)FindResource("Big") }; x.SetResourceReference(TextBlock.ForegroundProperty, res); return x; }
            sp.Children.Add(Tb(key, 25, "Fg")); if (l[i] != "") sp.Children.Add(Tb(l[i], 9.5, "Dim"));
            AutomationProperties.SetName(b, "Taste " + key);
            b.Click += (_, _) => hit(key);
            if (key == "0") b.MouseRightButtonUp += (_, _) => hit("+");
            g.Children.Add(b);
        }
    }
    Button Tool(string ico, string txt, Action a)
    {
        var b = new Button { Style = (Style)FindResource("Round"), Width = 58, Height = 58, Content = new TextBlock { Text = ico, Style = (Style)FindResource("Icon"), FontSize = 20 } };
        b.SetResourceReference(BackgroundProperty, "Card"); b.Click += (_, _) => a();
        AutomationProperties.SetName(b, txt); AutomationProperties.SetAutomationId(b, "Tool" + txt);
        var t = new TextBlock { Text = txt, FontSize = 12, HorizontalAlignment = HorizontalAlignment.Center, Margin = new(0, 6, 0, 0) }; t.SetResourceReference(TextBlock.ForegroundProperty, "Dim");
        var sp = new StackPanel(); sp.Children.Add(b); sp.Children.Add(t); b.Tag = t; CTools.Children.Add(sp); return b;
    }
    static void ToolState(Button b, bool on) { b.SetResourceReference(BackgroundProperty, on ? "Acc" : "Card"); b.SetResourceReference(ForegroundProperty, on ? "AccFg" : "Fg"); }
    void Keys_Global(object s, KeyEventArgs e)
    {
        if (CallView.Visibility != Visibility.Visible || _cur == null) return;
        if (e.Key == Key.Escape) { P.Hangup(_cur); e.Handled = true; }
        else if (e.Key == Key.Enter && _cur.Ringing) { P.Answer(_cur); e.Handled = true; }
    }
    void Dial_Key(object s, KeyEventArgs e) { if (e.Key == Key.Enter) Call_Click(s, e); else if (e.Key == Key.Escape) DialBox.Clear(); }
    void Dial_Changed(object s, TextChangedEventArgs e)
    {
        if (DialHint == null) return;
        var t = DialBox.Text.Trim(); var d = Numbers.Clean(t);
        DialBox.FontSize = t.Length > 18 ? 22 : t.Length > 13 ? 27 : 34;
        var m = t.Length < 2 ? [] : P.Contacts.Where(c => c.Name.Contains(t, StringComparison.CurrentCultureIgnoreCase) || (d.Length > 2 && (Numbers.Clean(c.Number).Contains(d) || Numbers.Clean(c.Number2).Contains(d)))).Take(3).ToList();
        DialMatches.ItemsSource = m; DialMatches.Visibility = m.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        DialHint.Text = t == "" ? "Nummer oder Name eingeben" : P.Find(d)?.Name ?? " ";
    }
    void DialMatch_Click(object s, MouseButtonEventArgs e) { if (DialMatches.SelectedItem is Contact c) { DialBox.Text = c.Number; DialBox.Focus(); DialBox.CaretIndex = DialBox.Text.Length; } }
    void Back_Click(object s, RoutedEventArgs e) { if (DialBox.Text.Length > 0) DialBox.Text = DialBox.Text[..^1]; DialBox.CaretIndex = DialBox.Text.Length; }
    void Call_Click(object s, RoutedEventArgs e)
    {
        var t = DialBox.Text.Trim();
        if (t == "") { if (P.Journal.FirstOrDefault(j => !j.Incoming) is { } l) { DialBox.Text = l.Number; DialBox.CaretIndex = DialBox.Text.Length; } return; }
        if (t.Any(char.IsLetter))
        {
            if (DialMatches.Items.Count == 1) t = ((Contact)DialMatches.Items[0]!).Number;
            else { Say("Wähl einen Kontakt aus der Liste oder gib eine Nummer ein."); return; }
        }
        P.Dial(t); DialBox.Clear();
    }

    // ------------------------------------------------------------ Anzeige
    void Nav_Changed(object s, RoutedEventArgs e)
    {
        if (PageSettings == null || NavSet == null || CallView == null) return;
        static Visibility V(RadioButton r) => r.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PageDial.Visibility = V(NavDial); PageLog.Visibility = V(NavLog); PageContacts.Visibility = V(NavCon); PageSettings.Visibility = V(NavSet);
        if (NavLog.IsChecked == true) P.MarkSeen();
        if (NavSet.IsChecked == true) LoadSettings();
        if (NavDial.IsChecked == true) DialBox.Focus();
    }
    void Refresh()
    {
        Status.Text = P.Status; Dot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, P.Registered ? "Acc" : P.Status.StartsWith("Melde") ? "Dim" : "Red");
        foreach (var w in _pops.ToList()) if (!P.Calls.Contains(w.Call) || !w.Call.Ringing) w.Close();
        var live = P.Calls.Where(c => c.State != CS.Ende).ToList();
        _cur = live.FirstOrDefault(c => c.State is CS.Aktiv or CS.Wählt or CS.Läutet) ?? live.FirstOrDefault(c => c.State == CS.Gehalten) ?? live.FirstOrDefault();
        UpdateBadge();
        if (_cur == null)
        {
            if (CallView.Visibility == Visibility.Visible) { CallView.Visibility = Visibility.Collapsed; CallKeys.Visibility = Visibility.Collapsed; CWave.Clear(); _worst = 0; }
            return;
        }
        CallView.Visibility = Visibility.Visible;
        var other = live.FirstOrDefault(c => c != _cur);
        OtherCard.Visibility = other != null ? Visibility.Visible : Visibility.Collapsed;
        if (other != null)
        {
            OtherName.Text = other.Name.IfEmpty(Numbers.Pretty(other.Number)).IfEmpty("Unbekannt");
            OtherState.Text = other.Ringing ? "klopft an" : "wird gehalten"; OtherBtn.Content = other.Ringing ? "Annehmen" : "Wechseln";
            OtherDecline.Visibility = other.Ringing ? Visibility.Visible : Visibility.Collapsed;
        }
        CName.Text = _cur.Name.IfEmpty(Numbers.Pretty(_cur.Number)).IfEmpty("Unbekannt"); CNum.Text = _cur.Name != "" ? Numbers.Pretty(_cur.Number) : "";
        CDiv.Text = _cur.Diverted != "" ? "umgeleitet von " + Numbers.Pretty(_cur.Diverted) : "";
        CAnswer.Visibility = _cur.Ringing ? Visibility.Visible : Visibility.Collapsed;
        CTools.IsEnabled = _cur.Live; CVol.Visibility = _cur.Live ? Visibility.Visible : Visibility.Hidden;
        CInfo.Visibility = CallKeys.Visibility == Visibility.Visible ? Visibility.Hidden : Visibility.Visible;
        ToolState(_bMute, P.Muted); ToolState(_bHold, _cur.State == CS.Gehalten); ToolState(_bKeys, CallKeys.Visibility == Visibility.Visible); ToolState(_bFlt, P.S.Noise != 0);
        ((TextBlock)_bHold.Tag).Text = _cur.State == CS.Gehalten ? "Fortsetzen" : "Halten"; ((TextBlock)_bFlt.Tag).Text = P.S.Noise switch { 3 => "Kombi", 2 => "DeepFilter", 1 => "RNNoise", _ => "Filter aus" };
        StateText();
    }
    void StateText()
    {
        if (_cur == null) return;
        var time = _cur.Connected is { } t ? Span((int)(DateTime.Now - t).TotalSeconds) : "";
        CState.Text = _cur.State switch { CS.Klingelt => "ruft dich an", CS.Wählt => "wird gewählt", CS.Läutet => "es klingelt", CS.Gehalten => "gehalten  " + time, _ => (_cur.RemoteHold ? "Gegenseite hält  " : "") + time + (_cur.Codec == "G722" ? "  HD" : "") };
        CFilter.Text = !_cur.Live ? "" : P.Muted ? "Mikrofon ist stumm" : P.S.Noise == 0 ? "Geräuschfilter aus" : _worst > 18000 ? "Filter zu langsam für diesen PC, nimm RNNoise" : Core.GainInfo().outDb switch { < -90 => "sprich kurz, dann siehst du, wie laut du ankommst", < -33 => "du kommst leise an", > -12 => "du kommst sehr laut an", _ => "deine Lautstärke ist gut" };
    }
    void Gain_Changed(object s, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_loading) return;
        P.S.MicVolume = (int)VMic.Value; P.S.SpkVolume = (int)VSpk.Value; Core.SetGain(P.S); GainText(); _gainSave.Stop(); _gainSave.Start();
    }
    void Gain_Wheel(object s, MouseWheelEventArgs e) { if (s is Slider { IsEnabled: true } sl) { sl.Value += e.Delta > 0 ? 5 : -5; e.Handled = true; } }
    void Gain_Reset(object s, MouseButtonEventArgs e) => ((Slider)s).Value = 100;
    void Auto_Gain(object s, RoutedEventArgs e) { if (_loading) return; P.S.AutoGain = VAuto.IsChecked == true; Core.SetGain(P.S); P.SaveSettings(); GainText(); }
    void GainText()
    {
        bool a = P.S.AutoGain; VMic.IsEnabled = !a; VMic.Opacity = a ? .35 : 1;
        VMicT.Text = a ? $"{Core.GainInfo().gain:+0;-0;0} dB" : P.S.MicVolume + " %"; VSpkT.Text = P.S.SpkVolume + " %";
    }
    void Tick(object? s, EventArgs e)
    {
        if (_cur == null) return;
        if (_cur.Live && IsVisible && P.S.AutoGain) GainText();
        if (_cur.Live && IsVisible) { var (m, f, us) = Core.Levels(); _worst = Math.Max((int)(_worst * .97), us); CWave.Push(m / 32768.0, P.Muted ? 0 : f / 32768.0); }
        StateText();
    }
    void UpdateBadge() { int n = P.Missed; Badge.Visibility = n > 0 ? Visibility.Visible : Visibility.Collapsed; BadgeT.Text = n > 99 ? "99+" : n.ToString(); }
    void Hang_Click(object s, RoutedEventArgs e) { if (_cur != null) P.Hangup(_cur); }
    void Answer_Click(object s, RoutedEventArgs e) { if (_cur is { Ringing: true }) P.Answer(_cur); }
    Call? Other => P.Calls.FirstOrDefault(c => c != _cur && c.State != CS.Ende);
    void Other_Click(object s, RoutedEventArgs e) { if (Other is { } o) { if (o.Ringing) P.Answer(o); else if (o.State == CS.Gehalten) P.ToggleHold(o); } }
    void OtherDecline_Click(object s, RoutedEventArgs e) { if (Other is { Ringing: true } o) P.Hangup(o); }

    // ------------------------------------------------------------ Journal
    void Filter_Changed(object s, RoutedEventArgs e) { if (!_loading) RefreshLog(); }
    void RefreshLog()
    {
        var rows = P.Journal.Where(j => FltMissed.IsChecked == true ? j.Result == CallResult.Verpasst : FltOut.IsChecked == true ? !j.Incoming : FltIn.IsChecked != true || j.Result == CallResult.Angenommen)
            .Select(j => new LogRow(j, P)).ToList();
        LogList.ItemsSource = rows; LogEmpty.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateBadge();
    }
    static T? Under<T>(object src) where T : class
    {
        var d = src as DependencyObject;
        while (d != null) { if (d is FrameworkElement { DataContext: T t }) return t; d = d is Visual ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d); }
        return null;
    }
    void Log_Double(object s, MouseButtonEventArgs e) { if (Under<LogRow>(e.OriginalSource) is { } r && r.E.Number != "") P.Dial(r.E.Number); }
    void Log_Key(object s, KeyEventArgs e) { if (e.Key == Key.Enter && LogList.SelectedItem is LogRow r && r.E.Number != "") P.Dial(r.E.Number); }
    static MenuItem Mi(string h, Action a) { var m = new MenuItem { Header = h }; m.Click += (_, _) => a(); return m; }
    void Log_Menu(object s, ContextMenuEventArgs e)
    {
        if ((Under<LogRow>(e.OriginalSource) ?? LogList.SelectedItem as LogRow) is not { } r) { e.Handled = true; return; }
        var m = LogList.ContextMenu!; m.Items.Clear(); var j = r.E;
        if (j.Number != "")
        {
            m.Items.Add(Mi("Anrufen", () => P.Dial(j.Number)));
            if (P.Find(j.Number) is { } c) m.Items.Add(Mi("Kontakt bearbeiten", () => Edit(c, false)));
            else m.Items.Add(Mi("Kontakt erstellen", () => Edit(new Contact { Number = j.Number, Name = j.RemoteName }, true)));
            m.Items.Add(Mi("Nummer kopieren", () => { try { Clipboard.SetText(Numbers.Pretty(j.Number)); } catch { } }));
        }
        if (j.Headers.Count > 0) m.Items.Add(Mi("Technische Details", () => Details(j)));
        m.Items.Add(Mi("Eintrag löschen", () => { P.Journal.Remove(j); P.SaveJournal(); }));
    }
    void Details(JournalEntry j)
    {
        var tb = new TextBox { Text = string.Join("\n\n", j.Headers.Select(h => h.n + ":\n" + h.v)), IsReadOnly = true, TextWrapping = TextWrapping.Wrap, AcceptsReturn = true, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Margin = new(14), FontFamily = new("Consolas"), FontSize = 12.5 };
        var w = new Window { Title = "Anruf " + j.When.ToString("dd.MM. HH:mm"), Width = 520, Height = 420, Owner = this, Content = tb, WindowStartupLocation = WindowStartupLocation.CenterOwner }; w.SetResourceReference(BackgroundProperty, "Bg"); w.Show();
    }

    // ------------------------------------------------------------ Kontakte
    void RefreshContacts()
    {
        var q = Search.Text.Trim();
        var l = P.Contacts.Where(c => q == "" || c.Name.Contains(q, StringComparison.CurrentCultureIgnoreCase) || c.Number.Contains(q) || c.Number2.Contains(q) || c.Note.Contains(q, StringComparison.CurrentCultureIgnoreCase)).ToList();
        ConList.ItemsSource = l; ConEmpty.Visibility = l.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ConEmpty.Text = q == "" ? "Keine Kontakte. Leg einen an oder erstell ihn per Rechtsklick im Journal." : "Nichts gefunden.";
    }
    void Edit(Contact c, bool isNew)
    {
        if (new ContactWindow(c, isNew) { Owner = this }.ShowDialog() != true) return;
        if (isNew) P.Contacts.Add(c);
        P.SaveContacts(); RefreshContacts();
    }
    void Search_Changed(object s, TextChangedEventArgs e) { if (!_loading) RefreshContacts(); }
    void NewContact_Click(object s, RoutedEventArgs e) => Edit(new Contact(), true);
    void Con_Double(object s, MouseButtonEventArgs e) { if (Under<Contact>(e.OriginalSource) is { } c) P.Dial(c.Number); }
    void Con_Key(object s, KeyEventArgs e) { if (e.Key == Key.Enter && ConList.SelectedItem is Contact c) P.Dial(c.Number); }
    void ConCall_Click(object s, RoutedEventArgs e) { if (Under<Contact>(s) is { } c) P.Dial(c.Number); e.Handled = true; }
    void Con_Menu(object s, ContextMenuEventArgs e)
    {
        if ((Under<Contact>(e.OriginalSource) ?? ConList.SelectedItem as Contact) is not { } c) { e.Handled = true; return; }
        var m = ConList.ContextMenu!; m.Items.Clear();
        m.Items.Add(Mi("Anrufen: " + c.Number, () => P.Dial(c.Number))); if (c.Number2 != "") m.Items.Add(Mi("Anrufen: " + c.Number2, () => P.Dial(c.Number2)));
        m.Items.Add(Mi("Bearbeiten", () => Edit(c, false)));
        m.Items.Add(Mi("Löschen", () => { if (MessageBox.Show(this, $"{c.Name} löschen?", "Kontakt löschen", MessageBoxButton.YesNo) == MessageBoxResult.Yes) { P.Contacts.Remove(c); P.SaveContacts(); RefreshContacts(); } }));
    }

    // ------------------------------------------------------------ Einstellungen
    void LoadSettings()
    {
        _loading = true; var s = P.S; var a = s.Main;
        SNumber.Text = a.Number; SAuth.Text = a.AuthName; SPass.Password = a.PasswordEnc == "" ? "" : Dots; SDisplay.Text = a.Display;
        SDomain.Text = a.Domain; SReg.Text = a.Registrar; SProxy.Text = a.Proxy; SStun.Text = a.Stun; SInt.Text = a.RegInterval.ToString(); STrans.SelectedIndex = a.Transport; SSrtp.SelectedIndex = a.Srtp;
        static void Fill(ComboBox c, DataFlow f, string sel)
        {
            var l = new List<string> { Def }; try { l.AddRange(Dev.Names(f)); } catch { }
            if (sel != "" && !l.Contains(sel)) l.Add(sel);
            c.ItemsSource = l; c.SelectedItem = sel == "" ? Def : sel;
        }
        Fill(SRec, DataFlow.Capture, s.RecDevice); Fill(SPlay, DataFlow.Render, s.PlayDevice); Fill(SRing, DataFlow.Render, s.RingDevice);
        STone.ItemsSource = Ringer.Tones; STone.SelectedIndex = s.RingTone; SVol.Value = s.RingVolume; SEcho.IsChecked = s.Echo;
        (s.Noise switch { 3 => N3, 2 => N2, 1 => N1, _ => N0 }).IsChecked = true; (s.NoiseStrength switch { 0 => G0, 1 => G1, _ => G2 }).IsChecked = true;
        SHide.Text = s.HideNumbers; SArea.Text = s.AreaCode; SDark.IsChecked = s.Dark;
        SAuto.IsChecked = Microsoft.Win32.Registry.GetValue(@"HKEY_CURRENT_USER\" + RunKey, Store.Name, null) != null;
        VAuto.IsChecked = s.AutoGain; VMic.Value = s.MicVolume; VSpk.Value = s.SpkVolume; GainText();
        _loading = false;
    }
    const string RunKey = Store.RunKey;
    void Adv_Click(object s, RoutedEventArgs e) => Adv.Visibility = SAdv.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
    async void SaveAccount_Click(object s, RoutedEventArgs e)
    {
        if (P.Calls.Count > 0) { SMsg.Text = "Leg erst auf, dann kannst du das Konto ändern."; return; }
        var a = P.S.Main; a.Number = SNumber.Text.Trim(); a.AuthName = SAuth.Text.Trim(); if (SPass.Password != Dots) a.Password = SPass.Password;
        a.Display = SDisplay.Text.Trim(); a.Domain = SDomain.Text.Trim(); a.Registrar = SReg.Text.Trim(); a.Proxy = SProxy.Text.Trim(); a.Stun = SStun.Text.Trim(); a.Transport = STrans.SelectedIndex; a.Srtp = SSrtp.SelectedIndex;
        if (int.TryParse(SInt.Text, out var i)) a.RegInterval = Compat.Clamp(i, 60, 3600);
        P.SaveSettings();
        if (!a.Complete) { SMsg.Text = "Rufnummer, Login und Kennwort werden gebraucht."; return; }
        SSave.IsEnabled = false; SMsg.Text = "Melde an …"; await P.Start();
        for (int k = 0; k < 60 && !P.Registered && P.Status.StartsWith("Melde"); k++) await Task.Delay(250);
        SMsg.Text = P.Registered ? "Angemeldet. Du bist erreichbar." : P.Status; SSave.IsEnabled = true; LoadSettings();
    }
    static string Sel(ComboBox c) => c.SelectedItem as string is { } x && x != Def ? x : "";
    void Audio_Changed(object s, SelectionChangedEventArgs e) { if (!_loading) Audio_Click(s, e); }
    void Audio_Click(object s, RoutedEventArgs e) { if (_loading) return; P.S.RecDevice = Sel(SRec); P.S.PlayDevice = Sel(SPlay); P.S.Echo = SEcho.IsChecked == true; P.SaveSettings(); Core.SetAudio(P.S); }
    void Ring_Changed(object s, SelectionChangedEventArgs e) { if (_loading) return; P.S.RingDevice = Sel(SRing); P.S.RingTone = Math.Max(0, STone.SelectedIndex); P.SaveSettings(); }
    void Vol_Changed(object s, RoutedPropertyChangedEventArgs<double> e) { if (_loading) return; P.S.RingVolume = (int)SVol.Value; P.SaveSettings(); }
    void RingTest_Click(object s, RoutedEventArgs e) => P.RingTest();
    void Noise_Changed(object s, RoutedEventArgs e)
    {
        if (_loading) return;
        P.S.Noise = N3.IsChecked == true ? 3 : N2.IsChecked == true ? 2 : N1.IsChecked == true ? 1 : 0; P.S.NoiseStrength = G0.IsChecked == true ? 0 : G1.IsChecked == true ? 1 : 2; ApplyNoise();
    }
    void ApplyNoise() { P.SaveSettings(); Core.SetNoise(P.S); _worst = 0; }
    void Misc_Lost(object s, RoutedEventArgs e) { P.S.HideNumbers = SHide.Text.Trim(); P.S.AreaCode = SArea.Text.Trim(); P.SaveSettings(); }
    void Misc_Click(object s, RoutedEventArgs e) { if (_loading) return; P.S.Dark = SDark.IsChecked == true; P.SaveSettings(); ((App)Application.Current).Theme(P.S.Dark); RefreshLog(); }
    void Auto_Click(object s, RoutedEventArgs e)  
    {
        if (_loading) return;
        using var k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(RunKey);
        if (SAuto.IsChecked == true) k.SetValue(Store.Name, Store.AutoStartCmd); else k.DeleteValue(Store.Name, false);
    }
    void Logs_Click(object s, RoutedEventArgs e) { System.IO.Directory.CreateDirectory(Log.Dir); Process.Start(new ProcessStartInfo(Log.Dir) { UseShellExecute = true }); }
    async void MicRec_Click(object s, RoutedEventArgs e)
    {
        if (P.Calls.Count > 0) { MicMsg.Text = "Geht nur, wenn gerade kein Gespräch läuft."; return; }
        MicRec.IsEnabled = false; MicPlay.IsEnabled = false; MicWave.Clear(); MicMsg.Text = "Aufnahme läuft. Sprich und tipp jetzt.";
        try
        {
            await _mic.Record(P.S.RecDevice, 6, (p, v) => { MicWave.Push(v, 0); if (p > .97) MicMsg.Text = "Filter rechnen …"; }, P.S.NoiseLimit);
            MicMsg.Text = "Fertig. Hör dir die vier Versionen an."; MicPlay.IsEnabled = true;
        }
        catch (Exception x) { MicMsg.Text = x.Message; Log.App("Mikrofontest: " + x); }
        MicRec.IsEnabled = true;
    }
    void PlayMic(short[]? d)
    {
        if (d == null) { MicMsg.Text = "Dieser Filter steht nicht zur Verfügung."; return; }
        try { _mic.Play(d, P.S.PlayDevice); } catch (Exception x) { MicMsg.Text = x.Message; }
    }
    void MicRaw_Click(object s, RoutedEventArgs e) => PlayMic(_mic.Raw);
    void MicRn_Click(object s, RoutedEventArgs e) => PlayMic(_mic.Rn);
    void MicDf_Click(object s, RoutedEventArgs e) => PlayMic(_mic.Df);
    void MicMix_Click(object s, RoutedEventArgs e) => PlayMic(_mic.Mix);
}
