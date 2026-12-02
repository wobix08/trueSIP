using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace LeitungApp;

public static class Dev
{
    public static bool Test => Environment.GetEnvironmentVariable("LEITUNG_TEST") == "1";
    public static List<string> Names(DataFlow flow)
    {
        using var e = new MMDeviceEnumerator();
        return e.EnumerateAudioEndPoints(flow, DeviceState.Active).Select(d => d.FriendlyName).ToList();
    }
    public static MMDevice? Find(DataFlow flow, string name)
    {
        using var e = new MMDeviceEnumerator();
        var all = e.EnumerateAudioEndPoints(flow, DeviceState.Active).ToList();
        var hit = name == "" ? null : all.FirstOrDefault(d => d.FriendlyName == name) ?? all.FirstOrDefault(d => d.FriendlyName.StartsWith(name));
        if (hit != null) return hit;
        try { return e.GetDefaultAudioEndpoint(flow, Role.Multimedia); } catch { return all.FirstOrDefault(); }
    }
}

public sealed class DeviceWatch : IMMNotificationClient, IDisposable
{
    readonly MMDeviceEnumerator _e = new(); readonly Action _changed;
    public DeviceWatch(Action changed) { _changed = changed; _e.RegisterEndpointNotificationCallback(this); }
    public void OnDeviceStateChanged(string id, DeviceState s) => _changed();
    public void OnDeviceAdded(string id) => _changed();
    public void OnDeviceRemoved(string id) => _changed();
    public void OnDefaultDeviceChanged(DataFlow f, Role r, string id) => _changed();
    public void OnPropertyValueChanged(string id, PropertyKey k) { }
    public void Dispose() { try { _e.UnregisterEndpointNotificationCallback(this); } catch { } _e.Dispose(); }
}

public sealed class Ringer
{
    public static readonly string[] Tones = ["Klar", "Klassisch", "Sanft"];
    WasapiOut? _out; DispatcherStop? _auto;
    sealed class DispatcherStop(System.Windows.Threading.DispatcherTimer t) { public void Cancel() => t.Stop(); }

    public void Play(string device, int volume, int tone, bool once = false)
    {
        Stop();
        if (Dev.Test) return;
        try
        {
            var dev = Dev.Find(DataFlow.Render, device); if (dev == null) return;
            var src = new RingSource(tone) { Volume = volume / 100f };
            _out = new WasapiOut(dev, AudioClientShareMode.Shared, true, 100);
            _out.Init(src); _out.Play();
            if (once)
            {
                var t = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(3.5) };
                t.Tick += (_, _) => Stop(); t.Start(); _auto = new(t);
            }
        }
        catch (Exception e) { Log.App("Klingeln: " + e.Message); Stop(); }
    }
    public void Stop() { _auto?.Cancel(); _auto = null; try { _out?.Stop(); _out?.Dispose(); } catch { } _out = null; }

    /// Kurzes „Dü-düt“ nach dem Auflegen, auf dem Gesprächsgerät (Kopfhörer).
    public static void HangupTone(string device, int volume)
    {
        if (Dev.Test) return;
        try
        {
            var dev = Dev.Find(DataFlow.Render, device); if (dev == null) return;
            // Schnelles „Dü-düt“: zwei kurze, tiefe, ausklingende Töne (380 Hz, dann 285 Hz); hinten Stille, damit nichts abgeschnitten wird
            const int sr = 48000; var buf = new float[(int)(sr * .45)]; double gain = Math.Min(1.5, volume / 100.0);
            void Note(double at, double f, double dur, double amp, double decay)
            {
                int s = (int)(at * sr), n = (int)(dur * sr);
                for (int i = 0; i < n; i++)
                {
                    double t = (double)i / sr, env = Math.Min(1, t / .005) * Math.Exp(-t * decay) * Math.Min(1, (dur - t) / .02);
                    buf[s + i] += (float)(gain * amp * env * Math.Sin(2 * Math.PI * f * t));
                }
            }
            Note(0, 380, .10, .20, 18); Note(.10, 285, .18, .25, 14);
            var bytes = new byte[buf.Length * 4]; Buffer.BlockCopy(buf, 0, bytes, 0, bytes.Length);
            var o = new WasapiOut(dev, AudioClientShareMode.Shared, true, 100);
            o.Init(new RawSourceWaveStream(bytes, 0, bytes.Length, WaveFormat.CreateIeeeFloatWaveFormat(sr, 1)));
            o.PlaybackStopped += (_, _) => { try { o.Dispose(); } catch { } };
            o.Play();
        }
        catch (Exception e) { Log.App("Auflegeton: " + e.Message); }
    }

    sealed class RingSource : ISampleProvider
    {
        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(48000, 2);
        public float Volume = .7f; readonly float[] _buf; int _pos;
        public RingSource(int tone)
        {
            const int sr = 48000; double len = tone == 1 ? 4.0 : 3.0; _buf = new float[(int)(sr * len)];
            void Note(double at, double f, double dur, double amp, double decay)
            {
                int s = (int)(at * sr), n = (int)(dur * sr);
                for (int i = 0; i < n && s + i < _buf.Length; i++)
                {
                    double t = (double)i / sr, env = Math.Min(1, t / .004) * Math.Exp(-t * decay) * Math.Min(1, (dur - t) / .02);
                    _buf[s + i] += (float)(amp * env * (Math.Sin(2 * Math.PI * f * t) + .28 * Math.Sin(4 * Math.PI * f * t) + .1 * Math.Sin(6 * Math.PI * f * t)));
                }
            }
            if (tone == 0) { double[] f = [659.25, 830.61, 987.77, 1318.5]; for (int r = 0; r < 2; r++) for (int i = 0; i < 4; i++) Note(r * .75 + i * .12, f[i], .7, .3, 5); }
            else if (tone == 1) { for (int i = 0; i < 40; i++) Note(i * .05, i % 2 == 0 ? 960 : 770, .055, .34, 3); }
            else { double[] f = [523.25, 783.99, 659.25]; for (int i = 0; i < 3; i++) Note(i * .34, f[i], 1.6, .34, 2.6); }
        }
        public int Read(float[] b, int o, int c)
        {
            for (int i = 0; i < c; i += 2) { var v = _buf[_pos] * Volume; b[o + i] = v; b[o + i + 1] = v; if (++_pos >= _buf.Length) _pos = 0; }
            return c;
        }
    }
}

/// Nimmt ein paar Sekunden auf und spielt sie wahlweise ohne Filter, mit RNNoise, mit DeepFilterNet oder mit der Kombi ab.
public sealed class MicTest : IDisposable
{
    public short[]? Raw, Rn, Df, Mix; WasapiOut? _out;
    public async Task Record(string device, int seconds, Action<double, double> progress, float lim)
    {
        Stop(); Raw = Rn = Df = Mix = null;
        var dev = Dev.Find(DataFlow.Capture, device) ?? throw new InvalidOperationException("Kein Mikrofon gefunden.");
        using var cap = new WasapiCapture(dev, true, 50);
        var buf = new BufferedWaveProvider(cap.WaveFormat) { BufferDuration = TimeSpan.FromSeconds(seconds + 5), ReadFully = false };
        cap.DataAvailable += (_, a) => buf.AddSamples(a.Buffer, 0, a.BytesRecorded);
        var done = new TaskCompletionSource<bool>(); cap.RecordingStopped += (_, _) => done.TrySetResult(true);
        cap.StartRecording();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (sw.Elapsed.TotalSeconds < seconds) { progress(sw.Elapsed.TotalSeconds / seconds, dev.AudioMeterInformation.MasterPeakValue); await Task.Delay(50); }
        cap.StopRecording(); await Task.WhenAny(done.Task, Task.Delay(1500));
        Raw = await Task.Run(() =>
        {
            ISampleProvider sp = buf.ToSampleProvider();
            if (sp.WaveFormat.Channels > 1) { var ch = new MultiplexingSampleProvider([sp], 1); ch.ConnectInputToOutput(0, 0); sp = ch; }
            if (sp.WaveFormat.SampleRate != 48000) sp = new WdlResamplingSampleProvider(sp, 48000);
            var o = new List<short>(48000 * seconds); var f = new float[4800]; int n;
            while ((n = sp.Read(f, 0, f.Length)) > 0) for (int i = 0; i < n; i++) o.Add((short)Compat.Clamp(f[i] * 32767f, -32768f, 32767f));
            return o.ToArray();
        });
        if (Raw.Length < 4800) throw new InvalidOperationException("Es kam kein Ton vom Mikrofon. Prüf die Windows-Datenschutzeinstellung für das Mikrofon.");
        (Rn, Df, Mix) = await Task.Run(() => (Core.FilterOffline(1, lim, Raw), Core.FilterOffline(2, lim, Raw), Core.FilterOffline(3, lim, Raw)));
    }
    public void Play(short[] d, string device)
    {
        Stop();
        var dev = Dev.Find(DataFlow.Render, device); if (dev == null) return;
        var bytes = new byte[d.Length * 2]; Buffer.BlockCopy(d, 0, bytes, 0, bytes.Length);
        _out = new WasapiOut(dev, AudioClientShareMode.Shared, true, 100);
        _out.Init(new RawSourceWaveStream(bytes, 0, bytes.Length, new WaveFormat(48000, 16, 1))); _out.Play();
    }
    public void Stop() { try { _out?.Stop(); _out?.Dispose(); } catch { } _out = null; }
    public void Dispose() => Stop();
}
