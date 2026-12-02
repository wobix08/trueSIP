using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using System.Windows.Threading;

namespace LeitungApp;

public enum CS { Klingelt, Wählt, Läutet, Aktiv, Gehalten, Ende }

public class Call
{
    public int Id; public bool Incoming; public string Number = "", Name = "", Diverted = "", SipId = "", Codec = "", EndText = "";
    public CS State; public DateTime? Connected; public bool Declined, RemoteHold, HeldByMe;
    public JournalEntry Entry = new();
    public bool Live => State is CS.Aktiv or CS.Gehalten;
    public bool Ringing => State == CS.Klingelt;
}

/// Zustand des Telefons: Anmeldung, Gespräche, Journal, Kontakte. Läuft komplett auf dem UI-Thread.
public sealed class Phone
{
    readonly Dispatcher _ui; readonly Ringer _ringer = new(); readonly DeviceWatch? _watch;
    readonly DispatcherTimer _tick = new() { Interval = TimeSpan.FromSeconds(4) };
    readonly DispatcherTimer _net = new() { Interval = TimeSpan.FromSeconds(2) }, _devT = new() { Interval = TimeSpan.FromMilliseconds(900) }, _retry = new() { Interval = TimeSpan.FromSeconds(15) }, _again403 = new() { Interval = TimeSpan.FromMinutes(10) };
    public Settings S { get; } = Store.Load<Settings>("settings.json");
    public List<Contact> Contacts { get; } = Store.Load<List<Contact>>("contacts.json");
    public List<JournalEntry> Journal { get; } = Store.Load<List<JournalEntry>>("journal.json");
    public List<Call> Calls { get; } = [];
    public bool Registered { get; private set; }
    public string Status { get; private set; } = "Nicht eingerichtet";
    public bool Muted { get; private set; }
    public event Action? Changed, JournalChanged;
    public event Action<Call>? IncomingCall, CallEnded; public event Action<string>? Message;
    int _acc = -1; string _ip = ""; bool _running, _starting, _again;

    public Phone(Dispatcher ui)
    {
        _ui = ui;
        if (S.Accounts.Count == 0) S.Accounts.Add(new());
        if (S.Rev < 2)   // Fassung 1 hatte STUN ab Werk aus; das führte bei der Telekom zu Gesprächen ohne Ton
        {
            foreach (var a in S.Accounts) if (a.Stun == "" && a.Domain == "tel.t-online.de") a.Stun = "stun.t-online.de";
            S.Rev = 2; if (S.Main.Complete) SaveSettings();
        }
        Core.SetGain(S);
        Core.Event += e => _ui.BeginInvoke(() => OnEvent(e));
        NetworkChange.NetworkAddressChanged += (_, _) => _ui.BeginInvoke(() => { _net.Stop(); _net.Start(); });
        _net.Tick += async (_, _) => { _net.Stop(); await NetChanged(); };
        // Bei Ablehnung (403 u. ä.) versucht der Kern es nicht selbst weiter; eine vorübergehende Störung soll dich nicht dauerhaft offline lassen.
        _again403.Tick += (_, _) => { if (_running && !Registered && _acc >= 0) Core.Register(_acc); else _again403.Stop(); };
        _retry.Tick += async (_, _) => { _retry.Stop(); if (!_running) await Start(); };
        _tick.Tick += (_, _) => { if (Calls.Any(c => c.Ringing) && Calls.Any(c => c.Live)) Core.WaitBeep(); else _tick.Stop(); };
        _devT.Tick += (_, _) => { _devT.Stop(); if (_running) Core.RefreshDevices(); };
        try { _watch = new DeviceWatch(() => _ui.BeginInvoke(() => { _devT.Stop(); _devT.Start(); })); } catch (Exception e) { Log.App("DeviceWatch: " + e.Message); }
        Microsoft.Win32.SystemEvents.PowerModeChanged += (_, a) =>
        {
            if (a.Mode == Microsoft.Win32.PowerModes.Resume)
                _ui.BeginInvoke(async () => { await Task.Delay(4000); await NetChanged(); if (_running && _acc >= 0) Core.Register(_acc); });
        };
    }

    string LocalIp()
    {
        try
        {
            var target = IPAddress.TryParse(S.Main.Registrar.Split(':')[0], out var ip) ? ip : IPAddress.Parse("217.0.146.134");
            using var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            s.Connect(target, 5060);      // sendet nichts, fragt nur die Routingtabelle
            return ((IPEndPoint)s.LocalEndPoint!).Address.ToString();
        }
        catch { return ""; }
    }
    static string NameServers(string ip)
    {
        foreach (var n in NetworkInterface.GetAllNetworkInterfaces())
        {
            var p = n.GetIPProperties();
            if (!p.UnicastAddresses.Any(a => a.Address.ToString() == ip)) continue;
            var l = p.DnsAddresses.Where(a => a.AddressFamily == AddressFamily.InterNetwork).Concat(p.GatewayAddresses.Select(g => g.Address).Where(a => a.AddressFamily == AddressFamily.InterNetwork));
            return string.Join(",", l.Select(a => a.ToString()).Distinct().Take(4));
        }
        return "";
    }
    public async Task Start()
    {
        if (_starting) { _again = true; return; }
        _starting = true; _retry.Stop();
        try
        {
            do
            {
                _again = false; Registered = false; _acc = -1; _running = false;
                if (!S.Main.Complete) { Set("Zugangsdaten fehlen noch"); continue; }
                _ip = LocalIp();
                if (_ip == "") { Set("Kein Netzwerk"); _retry.Start(); continue; }
                Set("Melde an …");
                var err = await Core.Start(S, _ip, IPAddress.TryParse(S.Main.Registrar.Split(':')[0], out _) ? "" : NameServers(_ip));
                if (err != "") { Log.App("Start: " + err); Set("Start fehlgeschlagen: " + err); _retry.Start(); continue; }
                _running = true;
                _acc = await Core.AddAccount(S.Main, _ip);
                if (_acc < 0) Set("Konto ungültig, prüf Nummer und Server");
            } while (_again);
        }
        catch (Exception e) { Log.App("Start: " + e); Set("Start fehlgeschlagen: " + e.Message); }
        finally { _starting = false; }
    }
    async Task NetChanged()
    {
        if (!S.Main.Complete) return;
        var ip = LocalIp();
        if (ip == _ip && _running) return;                 // z. B. VPN an/aus: Heimnetz unverändert
        if (Calls.Count > 0) { _net.Start(); return; }     // laufendes Gespräch nicht abreißen
        Log.App($"Netzwechsel {_ip} -> {ip}");
        if (ip == "") { Registered = false; _running = false; _ip = ""; Set("Kein Netzwerk"); _retry.Start(); return; }
        await Start();
    }
    public async Task Shutdown() { _ringer.Stop(); _watch?.Dispose(); await Task.WhenAny(Core.Stop(), Task.Delay(4000)); }
    void Set(string s) { Status = s; Changed?.Invoke(); }

    // ------------------------------------------------------------ Ereignisse aus dem Kern
    void OnEvent(JsonElement e)
    {
        int I(string n) => e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : 0;
        string T(string n) => e.TryGetProperty(n, out var v) ? v.ToString() : "";
        switch (T("ev"))
        {
            case "reg":
                if (I("acc") != _acc && _acc >= 0) break;
                int code = I("code"); Registered = code / 100 == 2 && I("expires") > 0;
                if (Registered) _again403.Stop(); else _again403.Start();
                Log.App($"Registrierung {code} {T("text")} gültig {I("expires")}s");
                Set(Registered ? Numbers.Pretty(Numbers.Norm(S.Main.Number)) : code switch
                {
                    401 or 403 or 407 => "Anmeldung abgelehnt, Login oder Kennwort prüfen",
                    404 => "Rufnummer beim Anbieter unbekannt",
                    408 or 503 => "Server nicht erreichbar, versuche es weiter", 502 => "Server nicht gefunden, versuche es weiter", 0 => "Nicht angemeldet",
                    _ => $"Anmeldung fehlgeschlagen ({code} {T("text")})"
                });
                break;
            case "incoming": OnIncoming(I("id"), T("sipid"), T("busy") == "True", e.GetProperty("headers").Deserialize<List<SipHeader>>() ?? []); break;
            case "call": OnState(I("id"), I("state"), I("code"), T("reason"), T("reasonHdr"), T("sipid"), T("uac") == "True"); break;
            case "media":
                if (Calls.FirstOrDefault(x => x.Id == I("id")) is { } c)
                {
                    int st = I("status"); c.Codec = T("codec"); c.RemoteHold = st == 3; c.HeldByMe = st == 2;
                    if (c.Live) c.State = st == 2 ? CS.Gehalten : CS.Aktiv;
                    Changed?.Invoke();
                }
                break;
            case "audio_error": Message?.Invoke("Mikrofon oder Kopfhörer lässt sich nicht öffnen: " + T("text")); Log.App("Audio: " + T("text")); break;
            case "error": Message?.Invoke(T("text")); Log.App("Fehler: " + T("text")); break;
        }
    }
    IEnumerable<string> Own => S.Accounts.Select(a => a.Number).Concat(S.HideNumbers.Split([',', ';']).Select(x => x.Trim()).Where(x => x != ""));

    void OnIncoming(int id, string sipid, bool busy, List<SipHeader> hs)
    {
        var who = Numbers.Pick(hs, Own, S.AreaCode);
        Log.App($"Anruf von {who.Number} (Feld {who.Source}), umgeleitet über {who.DivertedFrom}");
        var c = new Call { Id = id, Incoming = true, Number = who.Number, Name = NameFor(who.Number, who.Name), Diverted = who.DivertedFrom, SipId = sipid, State = CS.Klingelt };
        c.Entry = new JournalEntry { Incoming = true, Number = who.Number, RemoteName = who.Name, Headers = hs, Result = CallResult.Verpasst, Seen = false, Detail = busy ? "besetzt, zwei Gespräche liefen" : who.DivertedFrom != "" ? "umgeleitet" : "" };
        if (!busy) Calls.Add(c);
        AddJournal(c.Entry);
        if (busy) return;
        if (Calls.Any(x => x.Live)) { Core.WaitBeep(); _tick.Start(); } else _ringer.Play(S.RingDevice, S.RingVolume, S.RingTone);
        IncomingCall?.Invoke(c); Changed?.Invoke();
    }
    void OnState(int id, int st, int code, string reason, string reasonHdr, string sipid, bool uac)
    {
        var c = Calls.FirstOrDefault(x => x.Id == id && (x.SipId == "" || x.SipId == sipid));
        if (c == null && uac && Calls.FirstOrDefault(x => x.Id == -2) is { } pending) { c = pending; c.Id = id; }   // Ereignis war schneller als die Rückgabe der Kennung
        if (c == null) return;
        if (c.SipId == "") c.SipId = sipid;
        switch (st)
        {
            case 3 when !c.Incoming: c.State = CS.Läutet; break;
            case 5:
                if (c.Connected == null) WatchAudio(c);
                c.Connected ??= DateTime.Now; c.State = c.HeldByMe ? CS.Gehalten : CS.Aktiv;
                c.Entry.Result = c.Incoming ? CallResult.Angenommen : CallResult.Gewählt; c.Entry.Seen = true; break;
            case 6:
                c.State = CS.Ende; Calls.Remove(c);
                if (c.Connected is { } t) c.Entry.Seconds = (int)(DateTime.Now - t).TotalSeconds;
                else if (c.Incoming)
                {
                    bool elsewhere = reasonHdr.Contains("cause=200") || reasonHdr.Contains("elsewhere", StringComparison.OrdinalIgnoreCase);
                    c.Entry.Result = c.Declined ? CallResult.Abgelehnt : elsewhere ? CallResult.Anderswo : CallResult.Verpasst;
                    c.Entry.Seen = c.Entry.Result != CallResult.Verpasst;
                }
                else
                {
                    c.Entry.Result = CallResult.NichtErreicht;
                    c.EndText = c.Declined ? "Abgebrochen" : code switch { 486 or 600 => "Besetzt", 603 => "Abgelehnt", 404 or 484 => "Nummer nicht vergeben", 480 or 408 => "Nicht erreichbar", 487 => "Abgebrochen", 403 => "Vom Anbieter gesperrt", 503 => "Anbieter nicht erreichbar", _ => $"Fehlgeschlagen ({code} {reason})" };
                    c.Entry.Detail = c.EndText;
                    if (!c.Declined) Message?.Invoke($"{c.Name.IfEmpty(c.Number)}: {c.EndText}");
                }
                if (Calls.Count == 0) SetMute(false);
                if (c.Connected != null) Ringer.HangupTone(S.PlayDevice, S.SpkVolume);
                SaveJournal(); CallEnded?.Invoke(c); break;
        }
        if (!Calls.Any(x => x.Ringing)) _ringer.Stop();
        else if (!Calls.Any(x => x.Live) && st == 6) _ringer.Play(S.RingDevice, S.RingVolume, S.RingTone);
        Changed?.Invoke();
    }

    async void WatchAudio(Call c)
    {
        await Task.Delay(4000);
        if (!Calls.Contains(c) || c.HeldByMe || c.RemoteHold) return;
        var (rx, tx) = await Core.Rtp(c.Id);
        Log.App($"Ton nach 4 s: {rx} Pakete empfangen, {tx} gesendet, Codec {c.Codec}");
        if (rx == 0) Message?.Invoke("Von der Gegenseite kommt kein Ton an. Das Protokoll hilft bei der Suche (Einstellungen, Protokolle öffnen).");
    }

    // ------------------------------------------------------------ Bedienung
    public async void Dial(string input)
    {
        var num = Numbers.Clean(input);
        if (num == "") return;
        if (!Registered) { Message?.Invoke("Du bist gerade nicht angemeldet, der Anruf geht nicht raus."); return; }
        if (Calls.Count >= 2) { Message?.Invoke("Es laufen schon zwei Gespräche."); return; }
        if (Calls.Any(x => !x.Live)) { Message?.Invoke("Es wird gerade schon gewählt oder geklingelt."); return; }
        foreach (var a in Calls.Where(x => x.State == CS.Aktiv)) Core.Hold(a.Id, true);
        var c = new Call { Id = -2, Number = num, Name = NameFor(num, ""), State = CS.Wählt };
        c.Entry = new JournalEntry { Number = num, Result = CallResult.NichtErreicht };
        Calls.Add(c); AddJournal(c.Entry); Changed?.Invoke();
        var user = num.Replace("#", "%23");
        var id = await Core.Call(_acc, $"sip:{user}@{S.Main.Domain.Trim()}", i => c.Id = i);
        if (id < 0) { Calls.Remove(c); c.Entry.Detail = "Anruf nicht möglich"; SaveJournal(); Changed?.Invoke(); return; }
        if (c.Declined) Core.Hangup(id, 0);
    }
    public void Answer(Call c)
    {
        _ringer.Stop();
        foreach (var a in Calls.Where(x => x != c && x.State == CS.Aktiv)) Core.Hold(a.Id, true);
        Core.Answer(c.Id);
    }
    public void Hangup(Call c)
    {
        c.Declined = true;
        if (c.Id >= 0) Core.Hangup(c.Id, c.Ringing ? 603 : 0);
        if (c.Ringing && Calls.Count(x => x.Ringing) == 1) _ringer.Stop();
    }
    public void ToggleHold(Call c)
    {
        if (c.State == CS.Aktiv) Core.Hold(c.Id, true);
        else if (c.State == CS.Gehalten) { foreach (var a in Calls.Where(x => x != c && x.State == CS.Aktiv)) Core.Hold(a.Id, true); Core.Hold(c.Id, false); }
    }
    public void SetMute(bool m) { Muted = m; Core.Mute(m); Changed?.Invoke(); }
    public void RingTest() => _ringer.Play(S.RingDevice, S.RingVolume, S.RingTone, true);
    public void SaveSettings() => Store.Save("settings.json", S);

    // ------------------------------------------------------------ Kontakte und Journal
    public Contact? Find(string number) => number == "" ? null : Contacts.FirstOrDefault(c => Numbers.Same(c.Number, number, S.AreaCode) || Numbers.Same(c.Number2, number, S.AreaCode));
    public string NameFor(string number, string fallback) => Find(number)?.Name ?? fallback;
    public void SaveContacts()
    {
        Contacts.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.CurrentCultureIgnoreCase));
        Store.Save("contacts.json", Contacts);
        foreach (var c in Calls) c.Name = NameFor(c.Number, c.Name);
        JournalChanged?.Invoke(); Changed?.Invoke();
    }
    void AddJournal(JournalEntry e) { Journal.Insert(0, e); if (Journal.Count > 1000) Journal.RemoveRange(1000, Journal.Count - 1000); SaveJournal(); }
    public void SaveJournal() { Store.Save("journal.json", Journal); JournalChanged?.Invoke(); }
    public int Missed => Journal.Count(j => !j.Seen && j.Result == CallResult.Verpasst && !Calls.Any(c => c.Entry == j));
    public void MarkSeen()
    {
        if (Missed == 0) return;
        foreach (var j in Journal) if (!Calls.Any(c => c.Entry == j)) j.Seen = true;
        SaveJournal();
    }
}

public static class Ext { public static string IfEmpty(this string s, string o) => s == "" ? o : s; }
