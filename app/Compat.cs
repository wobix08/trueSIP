using System.Runtime.InteropServices;
using System.Text;

namespace LeitungApp;

// Kleine Ergänzungen für .NET Framework 4.8, die es erst in neueren .NET-Versionen gibt.
static class Compat
{
    public static bool Contains(this string s, string v, StringComparison c) => s.IndexOf(v, c) >= 0;
    public static string[] Split(this string s, char c, StringSplitOptions o) => s.Split([c], o);

    public static string Utf8(IntPtr p)
    {
        if (p == IntPtr.Zero) return "";
        int n = 0; while (Marshal.ReadByte(p, n) != 0) n++;
        var b = new byte[n]; Marshal.Copy(p, b, 0, n); return Encoding.UTF8.GetString(b);
    }
    public static bool StartsWith(this string s, char c) => s.Length > 0 && s[0] == c;
    public static bool IsDigit(char c) => c >= '0' && c <= '9';
    public static T Clamp<T>(T v, T min, T max) where T : IComparable<T> => v.CompareTo(min) < 0 ? min : v.CompareTo(max) > 0 ? max : v;
    public static string ExePath => System.Diagnostics.Process.GetCurrentProcess().MainModule!.FileName;
    public static string Hex(byte[] b) => BitConverter.ToString(b).Replace("-", "");
}
