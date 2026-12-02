using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;

namespace LeitungApp;

// Die EXE trägt alle DLLs gepackt in sich (siehe Leitung.csproj).
// .NET-DLLs werden direkt aus dem Speicher geladen, die nativen einmal je Programmversion
// nach %LOCALAPPDATA%\Leitung\lib\<Version> ausgepackt, weil Windows sie nur von der Platte lädt.
static class Deps
{
    static readonly Assembly Me = typeof(Deps).Assembly;
    static readonly Dictionary<string, Assembly> Loaded = new(StringComparer.OrdinalIgnoreCase);

    public static void Init()
    {
        AppDomain.CurrentDomain.AssemblyResolve += (_, a) =>
        {
            string name = new AssemblyName(a.Name).Name;
            lock (Loaded)
            {
                if (Loaded.TryGetValue(name, out var asm)) return asm;
                var raw = Read(name + ".dll");
                if (raw == null) return null;
                return Loaded[name] = Assembly.Load(raw);
            }
        };
        LoadNative();
    }

    static byte[]? Read(string file)
    {
        using var s = Me.GetManifestResourceStream("dep/" + file);
        if (s == null) return null;
        using var z = new GZipStream(s, CompressionMode.Decompress); using var m = new MemoryStream();
        z.CopyTo(m); return m.ToArray();
    }

    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)] static extern IntPtr LoadLibraryW(string path);

    static void LoadNative()
    {
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), Store.Name, "lib");
        var dir = Path.Combine(root, Me.ManifestModule.ModuleVersionId.ToString("N").Substring(0, 12));
        foreach (var f in new[] { "nsfilter.dll", "leitung_core.dll" })
        {
            var p = Path.Combine(dir, f);
            if (!File.Exists(p))
            {
                Directory.CreateDirectory(dir);
                var tmp = p + "." + System.Diagnostics.Process.GetCurrentProcess().Id + ".tmp";
                File.WriteAllBytes(tmp, Read(f) ?? throw new FileNotFoundException(f));
                try { File.Move(tmp, p); } catch (IOException) when (File.Exists(p)) { File.Delete(tmp); }   // zweite Instanz war schneller
            }
        }
        // leitung_core lädt nsfilter aus seinem eigenen Ordner; DllImport findet das schon geladene Modul.
        if (LoadLibraryW(Path.Combine(dir, "leitung_core.dll")) == IntPtr.Zero)
            throw new DllNotFoundException("leitung_core.dll: Fehler " + Marshal.GetLastWin32Error());
        // Ältere Versionen aufräumen (geht nicht, solange eine noch läuft: dann beim nächsten Mal).
        try { foreach (var d in Directory.GetDirectories(root)) if (!string.Equals(d, dir, StringComparison.OrdinalIgnoreCase)) try { Directory.Delete(d, true); } catch { } } catch { }
        // Reste aus der Zeit als „Leitung“ (dort lagen nur diese DLLs).
        var old = Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(root)!)!, Store.OldName);
        try { Directory.Delete(Path.Combine(old, "lib"), true); if (Directory.GetFileSystemEntries(old).Length == 0) Directory.Delete(old); } catch { }
    }
}
