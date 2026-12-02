using System.Text;
using System.Text.RegularExpressions;

namespace LeitungApp;

public record Party(string Number, string Name);
public record CallerInfo(string Number, string Name, string Source, string DivertedFrom);

public static partial class Numbers
{
    /// Bereinigt eine Eingabe zum Wählen: "+49 (0)30 12-34" -> "+493012 34" ohne Leerzeichen.
    public static string Clean(string s)
    {
        s = s.Trim();
        if (s.StartsWith("tel:", StringComparison.OrdinalIgnoreCase)) s = s[4..];
        if (s.StartsWith('+') || s.StartsWith("00")) s = s.Replace("(0)", "");
        var b = new StringBuilder();
        foreach (var c in s) if (Compat.IsDigit(c) || c is '*' or '#' || (c == '+' && b.Length == 0)) b.Append(c);
        return b.ToString();
    }
    /// Einheitliche Form zum Vergleichen (+49...).
    public static string Norm(string s, string areaCode = "")
    {
        s = Clean(s);
        if (s.StartsWith("00")) return "+" + s[2..];
        if (s.StartsWith('+')) return s;
        if (s.StartsWith('0') && s.Length > 4) return "+49" + s[1..];
        if (s.StartsWith("49") && s.Length >= 11) return "+" + s;
        var ac = Clean(areaCode).TrimStart('0');
        if (ac != "" && s.Length >= 4 && s.All(Compat.IsDigit)) return "+49" + ac + s;
        return s;
    }
    public static bool Same(string a, string b, string area = "") => a != "" && b != "" && Norm(a, area) == Norm(b, area);

    public static string Pretty(string s)
    {
        var n = s.StartsWith("+49") ? "0" + s[3..] : s;
        return n;
    }

    /// Zerlegt "Name" &lt;sip:nummer@host;user=phone&gt; bzw. tel:-URIs.
    public static List<Party> Parse(string header)
    {
        var res = new List<Party>();
        foreach (Match m in Entry().Matches(header))
        {
            var user = Uri.UnescapeDataString(m.Groups["u"].Value);
            var semi = user.IndexOf(';'); if (semi >= 0) user = user[..semi];
            var name = m.Groups["q"].Success ? m.Groups["q"].Value.Replace("\\\"", "\"") : m.Groups["t"].Value.Trim();
            if (Norm(name) == Norm(user)) name = "";
            res.Add(new Party(user, name));
        }
        return res;
    }
    static readonly Regex EntryRx = new("(?:\"(?<q>(?:[^\"\\\\]|\\\\.)*)\"\\s*|(?<t>[^<\",:;]*))<?\\s*(?:sips?|tel):(?<u>[^@>;,\\s]+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static Regex Entry() => EntryRx;

    static bool Anonymous(Party p) => p.Number.Equals("anonymous", StringComparison.OrdinalIgnoreCase) || p.Number.Equals("unavailable", StringComparison.OrdinalIgnoreCase)
                                      || p.Number.Equals("unknown", StringComparison.OrdinalIgnoreCase) || p.Number == "";

    /// Wählt die echte Anrufernummer. Felder werden der Reihe nach geprüft; eigene Nummern und Durchwahlen
    /// (die bei Rufumleitungen oft in einem der Felder stehen) werden übersprungen.
    public static CallerInfo Pick(IEnumerable<SipHeader> headers, IEnumerable<string> own, string area)
    {
        var hs = headers.ToList();
        var ownNorm = own.Select(o => Norm(o, area)).Where(o => o != "").ToHashSet();
        bool Own(string n) => ownNorm.Contains(Norm(n, area));
        var div = hs.Where(h => h.n is "Diversion" or "History-Info").SelectMany(h => Parse(h.v)).Select(p => p.Number).Where(n => n != "").ToList();
        bool privacy = hs.Any(h => h.n == "Privacy" && h.v.Contains("id", StringComparison.OrdinalIgnoreCase));

        Party? first = null; string firstSrc = "";
        foreach (var src in new[] { "From", "P-Asserted-Identity", "P-Preferred-Identity", "Remote-Party-ID" })
            foreach (var p in hs.Where(h => h.n == src).SelectMany(h => Parse(h.v)))
            {
                if (Anonymous(p)) { if (src == "From") privacy = true; continue; }
                if (first == null) { first = p; firstSrc = src; }
                if (Own(p.Number)) continue;
                // Unterdrückte Rufnummer: nicht aus anderen Feldern rekonstruieren.
                if (privacy && src != "From") continue;
                return new(p.Number, p.Name, src, div.FirstOrDefault(d => Norm(d, area) != Norm(p.Number, area)) ?? "");
            }
        if (privacy || first == null) return new("", "Unterdrückte Nummer", "From", div.FirstOrDefault() ?? "");
        return new(first.Number, first.Name, firstSrc, div.FirstOrDefault(d => Norm(d, area) != Norm(first.Number, area)) ?? "");
    }
}
