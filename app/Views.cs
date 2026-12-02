using System.Windows;
using System.Windows.Media;
using System.Windows.Input;

namespace LeitungApp;

/// Laufende Pegelanzeige: grau = Mikrofon roh, farbig = was nach dem Filter rausgeht.
public class WaveView : FrameworkElement
{
    readonly Queue<(double raw, double flt)> _d = new(); const int N = 56;
    public void Push(double raw, double flt) { _d.Enqueue((Scale(raw), Scale(flt))); while (_d.Count > N) _d.Dequeue(); InvalidateVisual(); }
    public void Clear() { _d.Clear(); InvalidateVisual(); }
    static double Scale(double v) { if (v < 1e-5) return 0; var db = 20 * Math.Log10(v); return Compat.Clamp((db + 55) / 55, 0, 1); }
    protected override void OnRender(DrawingContext g)
    {
        double w = ActualWidth / N, h = ActualHeight; var a = (Brush)FindResource("Acc"); var b = (Brush)FindResource("Wave");
        var arr = _d.ToArray(); int off = N - arr.Length;
        for (int i = 0; i < N; i++)
        {
            var (r, f) = i < off ? (0, 0) : arr[i - off]; double bw = Math.Max(2, w * .55), x = i * w + (w - bw) / 2;
            void Bar(double v, Brush br) { double bh = Math.Max(bw, v * h); g.DrawRoundedRectangle(br, null, new Rect(x, (h - bh) / 2, bw, bh), bw / 2, bw / 2); }
            Bar(r, b); if (f > .02) Bar(f, a);
        }
    }
}

public class LogRow(JournalEntry e, Phone p)
{
    public JournalEntry E => e;
    public string Title => p.NameFor(e.Number, e.RemoteName).IfEmpty(Numbers.Pretty(e.Number)).IfEmpty("Unbekannt");
    string Kind => p.Calls.Any(c => c.Entry == e && c.Connected == null) ? (e.Incoming ? "Klingelt" : "Wird gewählt") : e.Result switch { CallResult.Anderswo => "Anderswo angenommen", CallResult.NichtErreicht => e.Detail.IfEmpty("Nicht erreicht"), _ => e.Result.ToString() };
    public string Sub => (Title == Numbers.Pretty(e.Number) || e.Number == "" ? "" : Numbers.Pretty(e.Number) + "  ·  ") + Kind + (e.Incoming && e.Detail != "" ? ", " + e.Detail : "");
    public string Icon => e.Result == CallResult.Abgelehnt ? "" : e.Incoming ? "" : "";
    static Brush R(string k) => (Brush)Application.Current.FindResource(k);
    public Brush Tint => e.Result == CallResult.Verpasst ? R("Red") : e.Result is CallResult.Angenommen or CallResult.Gewählt ? R("AccText") : R("Dim");
    public Brush TitleTint => e.Result == CallResult.Verpasst ? R("Red") : R("Fg");
    public string Time => e.When.Date == DateTime.Today ? e.When.ToString("HH:mm") : e.When.Date == DateTime.Today.AddDays(-1) ? "Gestern " + e.When.ToString("HH:mm") : e.When.ToString("dd.MM. HH:mm");
    public string Dur => e.Seconds > 0 ? MainWindow.Span(e.Seconds) : "";
    public override string ToString() => Title + ", " + Sub;
}

public partial class IncomingWindow : Window
{
    readonly Phone _p; public readonly Call Call;
    public IncomingWindow(Phone p, Call c)
    {
        InitializeComponent(); _p = p; Call = c;
        Who.Text = c.Name.IfEmpty(Numbers.Pretty(c.Number)).IfEmpty("Unbekannt");
        Num.Text = string.Join("  ·  ", new[] { c.Name != "" && c.Number != "" ? Numbers.Pretty(c.Number) : "", c.Diverted != "" ? "umgeleitet von " + Numbers.Pretty(c.Diverted) : "" }.Where(x => x != ""));
        Num.Visibility = Num.Text == "" ? Visibility.Collapsed : Visibility.Visible;
        if (p.Calls.Any(x => x.Live)) { Kind.Text = "Zweiter Anruf klopft an"; Yes.Content = "Halten und annehmen"; }
        Loaded += (_, _) => { var a = SystemParameters.WorkArea; Left = a.Right - ActualWidth - 16; Top = a.Bottom - ActualHeight - 16; };
    }
    void Drag(object s, MouseButtonEventArgs e) { try { DragMove(); } catch { } }
    void Yes_Click(object s, RoutedEventArgs e) { _p.Answer(Call); Close(); }
    void No_Click(object s, RoutedEventArgs e) { _p.Hangup(Call); Close(); }
}

public partial class ContactWindow : Window
{
    readonly Contact _c;
    public ContactWindow(Contact c, bool isNew)
    {
        InitializeComponent(); _c = c; Head.Text = isNew ? "Kontakt erstellen" : "Kontakt bearbeiten";
        TName.Text = c.Name; TNum.Text = c.Number; TNum2.Text = c.Number2; TNote.Text = c.Note;
        Loaded += (_, _) => { TName.Focus(); TName.SelectAll(); };
    }
    void Drag(object s, MouseButtonEventArgs e) { try { DragMove(); } catch { } }
    void Save_Click(object s, RoutedEventArgs e)
    {
        if (TName.Text.Trim() == "" || Numbers.Clean(TNum.Text) == "") { Err.Text = "Name und Nummer werden gebraucht."; Err.Visibility = Visibility.Visible; return; }
        _c.Name = TName.Text.Trim(); _c.Number = TNum.Text.Trim(); _c.Number2 = TNum2.Text.Trim(); _c.Note = TNote.Text.Trim(); DialogResult = true;
    }
}
