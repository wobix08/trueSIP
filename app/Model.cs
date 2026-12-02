using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LeitungApp;

public class Account
{
    public string Number { get; set; } = "";
    public string Display { get; set; } = "";
    public string AuthName { get; set; } = "";
    public string PasswordEnc { get; set; } = "";
    public string Domain { get; set; } = "tel.t-online.de";
    public string Registrar { get; set; } = "tel.t-online.de";
    public string Proxy { get; set; } = "";
    public string Stun { get; set; } = "stun.t-online.de";
    public int RegInterval { get; set; } = 600;
    public int Transport { get; set; }          // 0 UDP, 1 TCP, 2 TLS
    public int Srtp { get; set; }               // 0 aus, 1 optional, 2 Pflicht

    [JsonIgnore]
    public string Password
    {
        get
        {
            if (PasswordEnc == "") return "";
            try { return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(PasswordEnc), null, DataProtectionScope.CurrentUser)); }
            catch { return ""; }
        }
        set => PasswordEnc = value == "" ? "" : Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(value), null, DataProtectionScope.CurrentUser));
    }
    [JsonIgnore] public bool Complete => Number.Trim() != "" && AuthName.Trim() != "" && PasswordEnc != "" && Domain.Trim() != "";
}

public class Settings
{
    public int Rev { get; set; }
    public List<Account> Accounts { get; set; } = [new()];   // Liste, damit später weitere Nummern dazukommen können
    public string RecDevice { get; set; } = "";
    public string PlayDevice { get; set; } = "";
    public string RingDevice { get; set; } = "";
    public int RingVolume { get; set; } = 70;
    public int RingTone { get; set; }
    public bool Echo { get; set; } = true;
    public bool AutoGain { get; set; } = true;
    public int MicVolume { get; set; } = 100;                // Prozent, gilt ohne Automatik
    public int SpkVolume { get; set; } = 100;
    public int Noise { get; set; } = 3;                      // 0 aus, 1 RNNoise, 2 DeepFilterNet, 3 Kombi aus beiden
    public int NoiseStrength { get; set; } = 2;              // 0 sanft, 1 mittel, 2 voll
    public string HideNumbers { get; set; } = "";
    public string AreaCode { get; set; } = "";
    public bool Dark { get; set; } = true;
    public bool TopOnCall { get; set; } = true;
    public double Left { get; set; } = double.NaN;
    public double Top { get; set; } = double.NaN;
    [JsonIgnore] public Account Main => Accounts[0];
    [JsonIgnore] public float NoiseLimit => NoiseStrength switch { 0 => 18f, 1 => 35f, _ => 100f };
}

public class Contact
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "";
    public string Number { get; set; } = "";
    public string Number2 { get; set; } = "";
    public string Note { get; set; } = "";
    [JsonIgnore] public string Initials
    {
        get
        {
            var p = Name.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            return p.Length == 0 ? "?" : (p.Length == 1 ? p[0][..1] : p[0][..1] + p[^1][..1]).ToUpperInvariant();
        }
    }
    [JsonIgnore] public string Sub => Number2 == "" ? Number : Number + "  ·  " + Number2;
}

public enum CallResult { Verpasst, Angenommen, Gewählt, Abgelehnt, Anderswo, NichtErreicht }

public class JournalEntry
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public DateTime When { get; set; } = DateTime.Now;
    public bool Incoming { get; set; }
    public string Number { get; set; } = "";
    public string RemoteName { get; set; } = "";
    public CallResult Result { get; set; }
    public int Seconds { get; set; }
    public string Detail { get; set; } = "";
    public List<SipHeader> Headers { get; set; } = [];
    public bool Seen { get; set; } = true;
}

public class SipHeader { public string n { get; set; } = ""; public string v { get; set; } = ""; }

public static class Store
{
    public const string Name = "trueSIP", OldName = "Leitung";   // bis 2.12.2026 hieß das Programm „Leitung“
    public const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    static bool Test => Environment.GetEnvironmentVariable("LEITUNG_DATA") is { Length: > 0 };
    static string AppData => Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
    public static readonly string Dir = Test ? Environment.GetEnvironmentVariable("LEITUNG_DATA")! : Path.Combine(AppData, Name);
    public static string AutoStartCmd => $"\"{Compat.ExePath}\" --tray";

    // Einmalig: Daten aus %APPDATA%\Leitung kopieren (das Original bleibt als Sicherung liegen)
    // und den alten Autostart-Eintrag auf trueSIP umschreiben. Läuft vor dem ersten Log-Eintrag.
    public static void Migrate()
    {
        if (Test) return;
        string old = Path.Combine(AppData, OldName), msg = "";
        try
        {
            if (!Directory.Exists(Dir) && Directory.Exists(old))
            {
                var tmp = Dir + ".neu";
                if (Directory.Exists(tmp)) Directory.Delete(tmp, true);
                foreach (var f in Directory.GetFiles(old, "*", SearchOption.AllDirectories))
                {
                    var t = Path.Combine(tmp, f.Substring(old.Length + 1));
                    Directory.CreateDirectory(Path.GetDirectoryName(t)!); File.Copy(f, t);
                }
                Directory.Move(tmp, Dir);
                msg = "Daten aus " + old + " übernommen. ";
            }
        }
        catch (Exception e) { msg = "Übernahme aus " + old + " fehlgeschlagen: " + e.Message + " "; }
        try
        {
            using var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RunKey, true);
            if (k?.GetValue(OldName) != null) { k.DeleteValue(OldName, false); k.SetValue(Name, AutoStartCmd); msg += "Autostart umgestellt."; }
        }
        catch (Exception e) { msg += "Autostart: " + e.Message; }
        if (msg != "") Log.App(msg);
    }
    static readonly JsonSerializerOptions Opt = new()
    {
        WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals, Converters = { new JsonStringEnumConverter() }
    };

    public static T Load<T>(string name) where T : new()
    {
        var p = Path.Combine(Dir, name);
        foreach (var f in new[] { p, p + ".bak" })
            try { if (File.Exists(f) && JsonSerializer.Deserialize<T>(File.ReadAllText(f), Opt) is { } v) return v; } catch (Exception e) { Log.App("Laden " + f + ": " + e.Message); }
        return new T();
    }
    public static void Save<T>(string name, T value)
    {
        try
        {
            Directory.CreateDirectory(Dir);
            var p = Path.Combine(Dir, name);
            File.WriteAllText(p + ".tmp", JsonSerializer.Serialize(value, Opt));
            if (File.Exists(p)) File.Replace(p + ".tmp", p, p + ".bak"); else File.Move(p + ".tmp", p);
        }
        catch (Exception e) { Log.App("Speichern " + name + ": " + e.Message); }
    }
}

public static class Log
{
    static readonly object L = new();
    public static string Dir => Path.Combine(Store.Dir, "logs");
    static void Write(string file, string text)
    {
        try { lock (L) { Directory.CreateDirectory(Dir); File.AppendAllText(Path.Combine(Dir, $"{file}-{DateTime.Now:yyyy-MM-dd}.log"), text); } } catch { }
    }
    public static void App(string t) => Write("app", $"{DateTime.Now:HH:mm:ss.fff} {t}\r\n");
    // Anmelde-Hashes gehören nicht ins Protokoll.
    public static void Sip(string t) => Write("sip", System.Text.RegularExpressions.Regex.Replace(t, "(response|nonce|cnonce)=\"[^\"]*\"", "$1=\"***\""));
    public static void Cleanup()
    {
        try { foreach (var f in Directory.GetFiles(Dir, "*.log")) if (File.GetLastWriteTime(f) < DateTime.Now.AddDays(-7)) File.Delete(f); } catch { }
    }
}
