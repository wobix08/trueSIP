using System.Windows;
using System.Windows.Media;
using Forms = System.Windows.Forms;
using Draw = System.Drawing;

namespace LeitungApp;

public partial class App : Application
{
    Mutex? _mx; Forms.NotifyIcon? _tray; MainWindow? _win; public Phone Phone = null!; EventWaitHandle? _show;
    bool? _last; bool _quitting;

    static App() => Deps.Init();   // vor allem anderen: eingebettete DLLs bereitstellen

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        string key = Store.Name + "-" + Compat.Hex(System.Security.Cryptography.SHA256.Create().ComputeHash(System.Text.Encoding.UTF8.GetBytes(Store.Dir)))[..12];
        _mx = new Mutex(true, key, out bool first); _show = new EventWaitHandle(false, EventResetMode.AutoReset, key + "-show");
        if (!first) { _show.Set(); Shutdown(); return; }
        Store.Migrate();   // Einstellungen aus der Zeit als „Leitung“ übernehmen
        new Thread(() => { while (_show.WaitOne()) Dispatcher.BeginInvoke(() => _win?.ShowUp()); }) { IsBackground = true }.Start();
        AppDomain.CurrentDomain.UnhandledException += (_, a) => Log.App("ABSTURZ: " + a.ExceptionObject);
        DispatcherUnhandledException += (_, a) => { Log.App("FEHLER: " + a.Exception); a.Handled = true; };
        TaskScheduler.UnobservedTaskException += (_, a) => Log.App("TASK: " + a.Exception);
        Log.Cleanup(); Log.App("Start");
        Phone = new Phone(Dispatcher);
        Theme(Phone.S.Dark);
        _win = new MainWindow(Phone);
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("Öffnen", null, (_, _) => _win.ShowUp());
        menu.Items.Add("Beenden", null, async (_, _) => await Quit());
        _tray = new Forms.NotifyIcon { Text = Store.Name, ContextMenuStrip = menu };
        _tray.MouseClick += (_, a) => { if (a.Button == Forms.MouseButtons.Left) _win.ShowUp(); };
        _tray.BalloonTipClicked += (_, _) => _win.ShowUp();
        Phone.Changed += TrayUpdate; TrayUpdate(); _tray.Visible = true;
        Phone.CallEnded += c => { if (c.Entry.Result == CallResult.Verpasst && c.Incoming) _tray.ShowBalloonTip(5000, "Verpasster Anruf", c.Name.IfEmpty(Numbers.Pretty(c.Number)).IfEmpty("Unbekannt"), Forms.ToolTipIcon.None); };
        if (!e.Args.Contains("--tray")) _win.ShowUp();
        _ = Phone.Start();
    }
    void TrayUpdate()
    {
        if (_tray == null) return;
        var t = Store.Name + ": " + (Phone.Registered ? "angemeldet " : "") + Phone.Status; _tray.Text = t.Length > 63 ? t[..63] : t;
        if (_last == Phone.Registered) return;
        bool wasOnline = _last == true; _last = Phone.Registered;
        using var bmp = new Draw.Bitmap(32, 32);
        using (var g = Draw.Graphics.FromImage(bmp))
        {
            g.SmoothingMode = Draw.Drawing2D.SmoothingMode.AntiAlias;
            g.TextRenderingHint = Draw.Text.TextRenderingHint.AntiAlias;
            using var b = new Draw.SolidBrush(Phone.Registered ? Draw.Color.FromArgb(200, 241, 105) : Draw.Color.FromArgb(240, 82, 75)); g.FillEllipse(b, 1, 1, 30, 30);
            using var f = new Draw.Font("Segoe MDL2 Assets", 12); using var fb = new Draw.SolidBrush(Phone.Registered ? Draw.Color.FromArgb(18, 22, 10) : Draw.Color.White);
            var sz = g.MeasureString("", f); g.DrawString("", f, fb, 16 - sz.Width / 2, 17 - sz.Height / 2);
        }
        _tray.Icon = Draw.Icon.FromHandle(bmp.GetHicon());
        if (wasOnline && !Phone.Registered && !_quitting) _tray.ShowBalloonTip(5000, "Nicht mehr erreichbar", Phone.Status, Forms.ToolTipIcon.Warning);
    }
    public async Task Quit()
    {
        if (_quitting) return; _quitting = true;
        _win?.Hide(); if (_tray != null) _tray.Visible = false;
        await Phone.Shutdown(); Log.App("Ende"); Shutdown();
    }
    public void Theme(bool dark)
    {
        void C(string k, string d, string l) => Resources[k] = new SolidColorBrush((Color)ColorConverter.ConvertFromString(dark ? d : l));
        C("Bg", "#111315", "#F4F5F2"); C("Card", "#1B1E21", "#FFFFFF"); C("Hover", "#272B2F", "#E6E8E3"); C("Line", "#2C3135", "#D9DCD6");
        C("Fg", "#F2F3F0", "#16191B"); C("Dim", "#9AA1A6", "#5F676C"); C("Acc", "#C8F169", "#B9EA4E"); C("AccFg", "#12160A", "#12160A");
        C("AccText", "#C8F169", "#456B00"); C("Red", "#F0524B", "#D93A33"); C("Wave", "#4A5157", "#C3C8C2");
    }
}
