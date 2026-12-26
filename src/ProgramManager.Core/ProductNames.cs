using System.Text.RegularExpressions;

namespace ProgramManager.Core;

/// <summary>
/// Reduces the names an installer gives a program (uninstall title, shortcut, setup file) to one comparable key,
/// so "My App", "My App version 1.2.3 (64-bit)" and "MyApp-Setup-1.2.3-x64.exe" are recognized as the same program.
/// </summary>
public static class ProductNames
{
    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    // Decorations are stripped from the end, so those patterns are matched from the end: a text that does not end
    // in one is rejected at once instead of being retried from every position.
    private const RegexOptions Tail = Options | RegexOptions.RightToLeft;
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(1);
    private const int Longest = 260;

    // 1.2 · v1.2.3 · 1.2.3-rc.1 · 1.2.3b2
    private const string Number = @"v?\d+(?:\.\d+)+(?:[-+._]?[0-9a-z])*";

    // Inno Setup 6 and older title the uninstall record "<name> version <version>" by default, with the word
    // translated by the setup language (NameAndVersion in its language files). 7.0 dropped the word.
    private const string VersionWord = "(?:version|versão|versió|versión|versione|versie|versio|versi|verze|verzió|verzia|verzija|versija|versjon|wersja|vers|ver|release|build|rev|버전|バージョン|版本|версия|версія|верзија|útgáfa|različica|έκδοση)";

    private const string Architecture = @"x86_64|x64|x86|amd64|arm64|ia64|win64|win32|64[\s-]?bits?|32[\s-]?bits?|64비트|32비트";

    // What installers append in brackets to tell otherwise identical records apart.
    private const string Mark = Architecture + "|all users|current user|user|모든 사용자|현재 사용자|remove only|[a-z]{2}-[a-z]{2}";
    private const string Bracketed = "(?:" + Mark + "|(?:" + VersionWord + @"[\s:.]*)?" + Number + ")";

    private static readonly Regex[] Decorations = new[]
    {
        // My App (64-bit) · My App (All users, 64-bit) · My App (x64 en-US) · My App (wersja 1.2.3)
        @"\s*[(\[]\s*" + Bracketed + @"(?:[\s,;/]+" + Bracketed + @")*\s*[)\]]\s*\z",
        // My App 1.2.3 x64
        @"[\s,_\-]+(?:" + Architecture + @")\s*\z",
        // My App 1.2.3 · My App v1.2.3 · My App version 1.2.3 · My App 버전 1.2.3 · My App, версия 1.2.3 · My App - 1.2.3
        @"(?:\A|[\s,:;_\-–—]+)(?:" + VersionWord + @"[\s:.]*)?" + Number + @"\s*\z",
        // My App version 3 · My App 1.2.3 build 45
        @"[\s,:;_\-–—]+" + VersionWord + @"[\s:.#]*\d+\s*\z",
        // Turkish, Uzbek and Basque put the word after the number: My App 1.2.3 sürümü
        @"[\s,]+" + Number + @"[\s\-]*(?:sürümü|versiya|bertsioa)\s*\z"
    }.Select(pattern => new Regex(pattern, Tail, Limit)).ToArray();

    /// <summary>The product name without version, architecture and install-scope decorations.</summary>
    public static string Clean(string? value)
    {
        var text = (value ?? "").Trim();
        if (text.Length > Longest) return text;
        try
        {
            for (var pass = 0; pass < 8; pass++)
            {
                var before = text;
                foreach (var decoration in Decorations) text = decoration.Replace(text, "");
                text = text.Trim().TrimEnd(',', ':', ';', '-', '–', '—', '_').TrimEnd();
                if (text == before) break;
            }
        }
        catch (RegexMatchTimeoutException) { }
        return text;
    }

    /// <summary>Comparison key of a product name: decorations removed, letters and digits only, lower case.</summary>
    public static string Key(string? value) => new(Clean(value).Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());

    /// <summary>"MyApp-Setup-1.2.3-x64.exe" → "MyApp"; empty when the file name says nothing about the product.</summary>
    public static string FromInstallerFile(string? fileName)
    {
        try
        {
            var stem = Path.GetFileNameWithoutExtension(fileName ?? "");
            if (stem.Length > Longest) return "";
            stem = Regex.Replace(stem, @"(?<![0-9a-z])v?\d+(?:\.\d+)+(?:[-._]?(?:rc|beta|alpha|preview|pre|dev)[-._]?\d*)?(?![0-9a-z])", " ", Options, Limit);
            var tokens = Regex.Split(stem, @"[\s._\-+()\[\]]+").Where(t => t.Length > 0).ToList();
            // Packaging words after the name are not part of it; the same words inside the name are ("power-setup-tool").
            bool Packaging(string token) => Regex.IsMatch(token, @"\A(?:\d{4,}|64|32|bits?|setup|installer|install|x86_64|x64|x86|amd64|arm64|ia64|win64|win32|win|windows|win7|win8|win10|win11|64bit|32bit|portable|release|legacy|latest|full|offline|standalone|rc\d*|beta\d*|alpha\d*|preview\d*)\z", Options, Limit);
            while (tokens.Count > 0 && Packaging(tokens[tokens.Count - 1])) tokens.RemoveAt(tokens.Count - 1);
            while (tokens.Count > 0 && Regex.IsMatch(tokens[0], @"\A(?:setup|installer|install)\z", Options, Limit)) tokens.RemoveAt(0);
            // MyAppSetup-1.2.3.exe
            return Regex.Replace(string.Join(" ", tokens), @"(?<=[0-9\p{L}])(?:setup|installer)\z", "", Options, Limit).Trim();
        }
        catch (Exception ex) when (ex is RegexMatchTimeoutException or ArgumentException) { return ""; }
    }

    /// <summary>"My App Setup" → "My App": the product a setup program names in its own version resource.</summary>
    public static string FromInstallerTitle(string? title)
    {
        var text = (title ?? "").Trim();
        if (text.Length > Longest) return "";
        try { return Regex.Replace(text, @"[\s\-:]*(?:setup|installer|installation|install|설치\s*프로그램|설치|셋업)\s*\z", "", Tail, Limit).Trim(); }
        catch (RegexMatchTimeoutException) { return ""; }
    }
}
