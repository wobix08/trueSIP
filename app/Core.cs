using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace LeitungApp;

public record AudioDev(string name, bool capture);

/// Dünne Schicht über leitung_core.dll. Alle Aufrufe laufen auf einem einzigen Steuer-Thread.
public static class Core
{
    const string D = "leitung_core.dll";
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate void EventCb(IntPtr json);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate void LogCb(int level, IntPtr text);

    [StructLayout(LayoutKind.Sequential)]
    struct StartCfg
    {
        [MarshalAs(UnmanagedType.LPUTF8Str)] public string bindIp, nameservers, stun, recDev, playDev, testWav;
        public int transport, localPort, ec, nullAudio, nsMode; public float nsLim;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct AccCfg
    {
        [MarshalAs(UnmanagedType.LPUTF8Str)] public string number, display, auth, password, domain, registrar, proxy, bindIp;
        public int regInterval, transport, srtp, useStun;
    }
    [DllImport(D)] static extern int sp_start(ref StartCfg c, EventCb e, LogCb l, [Out] byte[] err, int len);
    [DllImport(D)] static extern void sp_stop();
    [DllImport(D)] static extern int sp_account_add(ref AccCfg a);
    [DllImport(D)] static extern int sp_register(int acc, int on);
    [DllImport(D)] static extern int sp_call(int acc, [MarshalAs(UnmanagedType.LPUTF8Str)] string uri);
    [DllImport(D)] static extern int sp_answer(int id);
    [DllImport(D)] static extern int sp_hangup(int id, int code);
    [DllImport(D)] static extern int sp_hold(int id, int on);
    [DllImport(D)] static extern void sp_mute(int on);
    [DllImport(D)] static extern int sp_dtmf(int id, [MarshalAs(UnmanagedType.LPUTF8Str)] string d);
    [DllImport(D)] static extern int sp_rtp(int id, out int tx);
    [DllImport(D)] static extern void sp_set_gain(int auto, float mic, float spk);
    [DllImport(D)] static extern void sp_gain_info(out float gain, out float outDb);
    [DllImport(D)] static extern void sp_wait_beep();
    [DllImport(D)] static extern void sp_set_ns(int mode, float lim);
    [DllImport(D)] static extern void sp_set_audio([MarshalAs(UnmanagedType.LPUTF8Str)] string rec, [MarshalAs(UnmanagedType.LPUTF8Str)] string play, int ec);
    [DllImport(D)] static extern void sp_refresh_devices();
    [DllImport(D)] static extern int sp_devices([Out] byte[] b, int len);
    [DllImport(D)] static extern void sp_levels(out int mic, out int filtered, out int us);
    [DllImport(D)] static extern int sp_ns_offline(int mode, float lim, short[] i, [Out] short[] o, int n);

    static readonly BlockingCollection<Action> Q = [];
    static readonly EventCb Ev = OnEv; static readonly LogCb Lg = OnLog;   // Felder, damit die GC sie nicht einsammelt
    public static event Action<JsonElement>? Event;
    static readonly BlockingCollection<string> LogQ = new(20000);

    static Core()
    {
        new Thread(() => { foreach (var a in Q.GetConsumingEnumerable()) try { a(); } catch (Exception e) { Log.App("Core: " + e); } }) { IsBackground = true, Name = "Core" }.Start();
        new Thread(() =>
        {
            var sb = new StringBuilder();
            foreach (var t in LogQ.GetConsumingEnumerable()) { sb.Append(t); if (LogQ.Count == 0 || sb.Length > 60000) { Log.Sip(sb.ToString()); sb.Clear(); } }
        }) { IsBackground = true, Name = "Log", Priority = ThreadPriority.BelowNormal }.Start();
    }
    static void OnEv(IntPtr p)
    {
        try { using var d = JsonDocument.Parse(Compat.Utf8(p).IfEmpty("{}")); Event?.Invoke(d.RootElement.Clone()); }
        catch (Exception e) { Log.App("Event: " + e.Message); }
    }
    static void OnLog(int l, IntPtr p) { try { LogQ.TryAdd(Compat.Utf8(p)); } catch { } }
    public static void Post(Action a) => Q.Add(a);
    public static Task<T> Run<T>(Func<T> f)
    {
        var t = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        Q.Add(() => { try { t.SetResult(f()); } catch (Exception e) { t.SetException(e); } });
        return t.Task;
    }
    public static Task<string> Start(Settings s, string ip, string ns) => Run(() =>
    {
        sp_stop();
        bool test = Environment.GetEnvironmentVariable("LEITUNG_TEST") == "1";
        var c = new StartCfg
        {
            bindIp = ip, nameservers = ns, stun = s.Main.Stun.Trim(), recDev = s.RecDevice, playDev = s.PlayDevice, testWav = test ? Environment.GetEnvironmentVariable("LEITUNG_WAV") ?? "" : "",
            transport = s.Main.Transport, localPort = 0, ec = s.Echo ? 1 : 0, nullAudio = test ? 1 : 0, nsMode = s.Noise, nsLim = s.NoiseLimit
        };
        var err = new byte[512];
        return sp_start(ref c, Ev, Lg, err, err.Length) == 0 ? "" : Encoding.UTF8.GetString(err).TrimEnd('\0');
    });
    public static Task<int> AddAccount(Account a, string ip) => Run(() =>
    {
        string reg = a.Registrar.Trim() == "" ? a.Domain.Trim() : a.Registrar.Trim(), px = a.Proxy.Trim();
        var c = new AccCfg
        {
            number = Numbers.Norm(a.Number), display = a.Display.Trim(), auth = a.AuthName.Trim(), password = a.Password, domain = a.Domain.Trim(),
            registrar = reg, proxy = px == reg ? "" : px, bindIp = ip, regInterval = Compat.Clamp(a.RegInterval, 60, 3600), transport = a.Transport, srtp = a.Srtp,
            useStun = a.Stun.Trim() != "" ? 1 : 0
        };
        return sp_account_add(ref c);
    });
    public static Task Stop() => Run(() => { sp_stop(); return 0; });
    public static void Register(int acc) => Post(() => sp_register(acc, 1));
    /// setId wird auf dem UI-Thread ausgeführt, bevor ein späteres Ereignis dieses Anrufs dort ankommt.
    public static Task<int> Call(int acc, string uri, Action<int> setId) => Run(() => { var id = sp_call(acc, uri); System.Windows.Application.Current.Dispatcher.Invoke(() => setId(id)); return id; });
    public static void Answer(int id) => Post(() => sp_answer(id));
    public static void Hangup(int id, int code) => Post(() => sp_hangup(id, code));
    public static void Hold(int id, bool on) => Post(() => { var r = sp_hold(id, on ? 1 : 0); if (r != 0) Log.App($"Hold({id},{on}) = {r}"); });
    public static void Mute(bool on) => sp_mute(on ? 1 : 0);
    public static void Dtmf(int id, string d) => Post(() => sp_dtmf(id, d));
    public static Task<(int rx, int tx)> Rtp(int id) => Run(() => { int r = sp_rtp(id, out var t); return (r, t); });
    public static void SetGain(Settings s) => sp_set_gain(s.AutoGain ? 1 : 0, s.MicVolume / 100f, s.SpkVolume / 100f);
    public static (float gain, float outDb) GainInfo() { sp_gain_info(out var g, out var o); return (g, o); }
    public static void WaitBeep() => Post(sp_wait_beep);
    public static void SetNoise(Settings s) => Post(() => sp_set_ns(s.Noise, s.NoiseLimit));
    public static void SetAudio(Settings s) => Post(() => sp_set_audio(s.RecDevice, s.PlayDevice, s.Echo ? 1 : 0));
    public static void RefreshDevices() => Post(sp_refresh_devices);
    public static Task<List<AudioDev>> Devices() => Run(() =>
    {
        var b = new byte[16384]; int n = sp_devices(b, b.Length);
        return n <= 0 ? [] : JsonSerializer.Deserialize<List<AudioDev>>(b.AsSpan(0, n)) ?? [];
    });
    public static (int mic, int filtered, int us) Levels() { sp_levels(out var m, out var f, out var u); return (m, f, u); }
    public static short[]? FilterOffline(int mode, float lim, short[] data)
    {
        var o = new short[data.Length];
        return sp_ns_offline(mode, lim, data, o, data.Length) == 1 ? o : null;
    }
}
