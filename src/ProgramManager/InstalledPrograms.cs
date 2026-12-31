using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
using ProgramManager.Core;
using System.Diagnostics;
using System.Reflection;
using System.Security.Principal;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace ProgramManager;

/// <summary>What was on this PC just before a setup program ran, to tell the records it wrote from older ones.</summary>
internal sealed class InstallEvidence
{
    /// <summary>Uninstall records present before setup started, with the time Windows last wrote each.</summary>
    public readonly Dictionary<string, long> Before = new(StringComparer.Ordinal);
    /// <summary>The version the setup program was published as.</summary>
    public string Version = "";
    /// <summary>Product names the setup file states about itself.</summary>
    public string[] Names = [];
}

internal sealed class Detection
{
    /// <summary>The installation, when exactly one was found.</summary>
    public LocalProgram? Program;
    /// <summary>The best guess to offer for confirmation when there is no single answer.</summary>
    public LocalProgram? Suggestion;
    /// <summary>The install folder to start browsing in when the record names no program.</summary>
    public string Folder = "";
    public string Reason = "";
    /// <summary>The setup program that just ran wrote the uninstall record this result comes from.</summary>
    public bool Fresh;
}

internal sealed class InstalledPrograms
{
    internal sealed class Entry
    {
        public string Key = "", Name = "", Version = "", Location = "", Icon = "", Uninstall = "";
        /// <summary>When Windows last wrote the uninstall record (FILETIME); 0 when unknown.</summary>
        public long Stamp;
        public bool WindowsInstaller;
    }
    internal readonly List<Entry> Entries = [];
    internal readonly List<string> Shortcuts = [];
    private readonly Dictionary<string, string> _targets = new(StringComparer.OrdinalIgnoreCase);

    public static InstalledPrograms Read()
    {
        var result = new InstalledPrograms();
        // HKCU\Software is one key shared by the 32-bit and 64-bit views; only HKLM\Software has a separate 32-bit view.
        var roots = new List<(RegistryHive Hive, RegistryView View)> { (RegistryHive.CurrentUser, RegistryView.Registry32), (RegistryHive.LocalMachine, RegistryView.Registry32) };
        if (Environment.Is64BitOperatingSystem) roots.Add((RegistryHive.LocalMachine, RegistryView.Registry64));
        foreach (var (hive, view) in roots)
        {
            try
            {
                using var root = RegistryKey.OpenBaseKey(hive, view);
                using var uninstall = root.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Uninstall");
                if (uninstall is null) continue;
                foreach (var name in uninstall.GetSubKeyNames())
                {
                    try
                    {
                        using var key = uninstall.OpenSubKey(name);
                        if (key is null || key.GetValue("SystemComponent") is int hidden && hidden == 1) continue;
                        string Text(string field) => key.GetValue(field) as string ?? "";
                        if (Text("DisplayName").Length == 0) continue;
                        var location = Text("InstallLocation").Trim().Trim('"');
                        result.Entries.Add(new Entry
                        {
                            Key = hive + "|" + view + "|" + name, Name = Text("DisplayName"), Version = NumericVersion(Text("DisplayVersion")),
                            Location = location.Length > 0 ? location : Text("Inno Setup: App Path").Trim(), Icon = Text("DisplayIcon"), Uninstall = Text("UninstallString"), WindowsInstaller = key.GetValue("WindowsInstaller") is 1, Stamp = LastWrite(key)
                        });
                    }
                    catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException) { }
                }
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException) { }
        }
        foreach (var folder in new[] { Environment.SpecialFolder.Programs, Environment.SpecialFolder.CommonPrograms })
            result.Shortcuts.AddRange(Files(Environment.GetFolderPath(folder), "*.lnk", 4));
        foreach (var folder in new[] { Environment.SpecialFolder.DesktopDirectory, Environment.SpecialFolder.CommonDesktopDirectory })
            result.Shortcuts.AddRange(Files(Environment.GetFolderPath(folder), "*.lnk", 0));
        return result;
    }

    internal Entry? RemovalEntry(LocalProgram local, string target)
    {
        if (!SafeLocalPath(target) || HasReparsePoint(target) || SamePath(target, Application.ExecutablePath)) return null;
        var matches = Entries.Where(e => SamePath(IconPath(e.Icon), target)
            || Inside(target, e.Location) && (e.Key == local.InstallationKey || Name(e.Name) == Name(Path.GetFileNameWithoutExtension(target)))).ToArray();
        if (matches.Length != 1 || local.InstallationKey.Length > 0 && matches[0].Key != local.InstallationKey) return null;
        return matches[0];
    }

    internal static bool Removed(Entry entry, string target)
    {
        // Failed access is not evidence that Windows removed either the registration or the program.
        var parts = entry.Key.Split('|');
        if (parts.Length != 3 || parts[0] is not ("CurrentUser" or "LocalMachine") || parts[1] is not ("Registry32" or "Registry64")
            || parts[2].Length == 0 || parts[2].Contains('\\')) return false;
        using var root = RegistryKey.OpenBaseKey(parts[0] == "CurrentUser" ? RegistryHive.CurrentUser : RegistryHive.LocalMachine,
            parts[1] == "Registry32" ? RegistryView.Registry32 : RegistryView.Registry64);
        using var key = root.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Uninstall\" + parts[2]);
        if (key != null) return false;
        try { File.GetAttributes(target); return false; }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return true; }
    }

    internal static ProcessStartInfo? InteractiveUninstall(Entry entry, string target)
    {
        using var identity = WindowsIdentity.GetCurrent();
        if (new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator)) return null;
        if (entry.WindowsInstaller)
        {
            if (!Guid.TryParseExact(entry.Key.Split('|').Last(), "B", out var product) || product == Guid.Empty) return null;
            return new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "msiexec.exe"), "/x " + product.ToString("B")) { UseShellExecute = true };
        }
        // Never replay arbitrary registry arguments. Other uninstallers go through Programs and Features.
        var command = entry.Uninstall.Trim();
        var path = command.StartsWith("\"", StringComparison.Ordinal) && command.EndsWith("\"", StringComparison.Ordinal) && command.Length > 2
            ? command.Substring(1, command.Length - 2) : command.Any(char.IsWhiteSpace) ? "" : command;
        if (!SafeLocalPath(path) || !SamePath(Path.GetDirectoryName(path)!, Path.GetDirectoryName(target)!)
            || !Regex.IsMatch(Path.GetFileName(path), @"\Aunins\d{3}\.exe\z", RegexOptions.IgnoreCase) || HasReparsePoint(path)) return null;
        try
        {
            var info = FileVersionInfo.GetVersionInfo(path);
            if (info.FileDescription != "Setup/Uninstall" || string.IsNullOrWhiteSpace(info.ProductName) || Name(info.ProductName!) != Name(entry.Name)) return null;
            return new ProcessStartInfo(path) { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(path)! };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return null; }
    }

    private static bool SafeLocalPath(string value)
    {
        if (!Regex.IsMatch(value, @"\A[A-Za-z]:[\\/]") || value.IndexOf(':', 2) >= 0 || value.Any(char.IsControl) || value.IndexOfAny(['"', '%']) >= 0) return false;
        return value.Substring(3).Split('\\', '/').All(s => s.Length > 0 && s.IndexOfAny(Path.GetInvalidFileNameChars()) < 0
            && !s.EndsWith(".", StringComparison.Ordinal) && !s.EndsWith(" ", StringComparison.Ordinal));
    }

    private static bool HasReparsePoint(string path)
    {
        try
        {
            for (var current = path; current != null; current = Path.GetDirectoryName(current))
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) return true;
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return true; }
    }

    /// <summary>The state to record immediately before a setup program starts.</summary>
    public InstallEvidence Evidence(AppRelease release, string package)
    {
        var evidence = new InstallEvidence { Version = release.Version, Names = InstallerNames(package) };
        foreach (var entry in Entries) evidence.Before[entry.Key] = entry.Stamp;
        return evidence;
    }

    /// <summary>Product names a setup program carries in its version resource; Inno Setup fills them from AppName unless told otherwise.</summary>
    public static string[] InstallerNames(string package)
    {
        try
        {
            var info = FileVersionInfo.GetVersionInfo(package);
            return new[] { info.ProductName, info.FileDescription }.SelectMany(n => new[] { n ?? "", ProductNames.FromInstallerTitle(n) })
                .Select(n => n.Trim()).Where(n => n.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return []; }
    }

    public LocalProgram? Find(CatalogApp app, LocalProgram? existing, out string reason)
    {
        var detection = Detect(app, existing);
        reason = detection.Reason;
        return detection.Program;
    }

    /// <summary>
    /// Finds the installation of a catalog app. With <paramref name="evidence"/> from before a setup run, the uninstall
    /// records that setup wrote come first; otherwise, and when it wrote none, the records are matched by the registered
    /// record, the registered program file or the names the app goes by.
    /// </summary>
    public Detection Detect(CatalogApp app, LocalProgram? existing, InstallEvidence? evidence = null)
    {
        var result = new Detection();
        var aliases = Aliases(app, evidence?.Names);
        bool Matches(string text) => aliases.Contains(Name(text));
        var target = existing is null ? "" : Target(existing.Path);
        var storedKey = existing?.InstallationKey ?? "";
        Entry[] entries = [], written = [];
        if (evidence != null)
        {
            // A record the setup created or rewrote is accepted when something else ties it to this app: it is the record
            // registered earlier, it carries a name the app or its setup file goes by, or it carries the version just installed.
            written = Entries.Where(e => !evidence.Before.TryGetValue(e.Key, out var stamp) || stamp != e.Stamp).ToArray();
            entries = written.Where(e => storedKey.Length > 0 && e.Key == storedKey).ToArray();
            if (entries.Length == 0) entries = written.Where(e => Matches(e.Name)).ToArray();
            if (entries.Length == 0) entries = written.Where(e => SameVersion(e.Version, evidence.Version)).ToArray();
            result.Fresh = entries.Length > 0;
        }
        // The registered record identifies the program for as long as it exists; a setup that registers under another
        // key leaves it behind, and then the program file and the names decide.
        if (entries.Length == 0 && storedKey.Length > 0) entries = Entries.Where(e => e.Key == storedKey).ToArray();
        if (entries.Length == 0)
            entries = Entries.Where(e => target.Length > 0 ? SamePath(IconPath(e.Icon), target) || Matches(e.Name) && Inside(target, Folder(e, out _)) : Matches(e.Name)).ToArray();

        LocalProgram? Candidate(string path, Entry? entry)
        {
            var exe = Target(path);
            if (!Launchable(exe)) return null;
            var candidate = existing is null ? new LocalProgram { Name = app.Name } : AppState.Clone(existing);
            candidate.Path = path;
            if (entry != null) candidate.InstallationKey = entry.Key;
            // Always what Windows reports; callers decide whether a version confirmed some other way outranks it.
            candidate.InstalledVersion = entry?.Version.Length > 0 ? entry.Version : FileVersion(exe);
            candidate.VersionConfirmed = false; candidate.ReportedVersion = "";
            return candidate;
        }
        var candidates = new List<LocalProgram>();
        foreach (var entry in entries)
        {
            var paths = Programs(entry, Matches, existing, target);
            candidates.AddRange(paths.Select(p => Candidate(p, entry)).Where(c => c != null)!);
        }
        if (candidates.Count == 0)
        {
            // No record leads to a program file: keep the registered one, else take shortcuts named after the app.
            var record = entries.Length == 1 ? entries[0] : null;
            var paths = target.Length > 0 ? new[] { existing!.Path } : Shortcuts.Where(p => Matches(Path.GetFileNameWithoutExtension(p)));
            candidates.AddRange(paths.Select(p => Candidate(p, record)).Where(c => c != null)!);
        }
        var unique = candidates.GroupBy(p => Target(p.Path) + "|" + p.InstalledVersion, StringComparer.OrdinalIgnoreCase).Select(g => g.First()).ToArray();
        if (unique.Length == 1) { result.Program = unique[0]; return result; }
        if (unique.Length > 1)
        {
            var names = unique.Select(p => Path.GetFileName(Target(p.Path))).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            result.Suggestion = unique[0];
            result.Reason = "실행 파일 후보가 여러 개입니다" + (names.Length > 1 ? " (" + string.Join(", ", names.Take(3)) + (names.Length > 3 ? " 등" : "") + ")" : "") + ". 사용할 프로그램을 확인해 주세요.";
            return result;
        }
        if (entries.Length > 0)
        {
            result.Folder = entries.Select(e => Folder(e, out _)).FirstOrDefault(Directory.Exists) ?? "";
            result.Reason = "Windows 설치 기록 ‘" + Short(entries[0].Name) + "’은(는) 찾았지만 실행 파일을 정하지 못했습니다.";
            return result;
        }
        // Setup wrote a single record that nothing ties to this app. Background updaters write records too, so it is
        // only offered for confirmation, never registered on its own.
        if (written.Length == 1)
        {
            var guess = written[0];
            var guessKey = Name(guess.Name);
            result.Suggestion = Programs(guess, text => Name(text) == guessKey, null, "").Select(p => Candidate(p, guess)).FirstOrDefault(c => c != null);
            result.Folder = Folder(guess, out _) is { Length: > 0 } folder && Directory.Exists(folder) ? folder : "";
            result.Reason = "설치 중에 기록된 ‘" + Short(guess.Name) + "’이(가) 이 앱인지 이름이나 버전으로 확인하지 못했습니다.";
            return result;
        }
        result.Reason = "Windows 설치 기록이나 실행 파일에서 설치 결과를 확인하지 못했습니다.";
        return result;
    }

    // Program files an uninstall record leads to, most specific source first.
    private List<string> Programs(Entry entry, Func<string, bool> matches, LocalProgram? existing, string target)
    {
        var icon = IconPath(entry.Icon);
        var folder = Folder(entry, out var declared);
        var own = Name(entry.Name);
        bool Named(string text) => matches(text) || own.Length > 0 && Name(text) == own;
        bool Owns(string exe) => SamePath(exe, icon) || Inside(exe, folder);
        var paths = new List<string>();
        // The program registered earlier, while the record still covers it: keeps the user's shortcut and its arguments.
        if (target.Length > 0 && Owns(target)) { paths.Add(existing!.Path); return paths; }
        paths.AddRange(Shortcuts.Where(p => Named(Path.GetFileNameWithoutExtension(p)) && Owns(Target(p))));
        if (paths.Count == 0 && Launchable(icon)) paths.Add(icon);
        if (paths.Count > 0 || folder.Length == 0) return paths;
        var top = Files(folder, "*.exe", 0).Where(Launchable).ToArray();
        var named = top.Where(p => Named(Path.GetFileNameWithoutExtension(p))).ToArray();
        if (named.Length == 0)
        {
            var all = Files(folder, "*.exe", 1).Where(Launchable).ToArray();
            named = all.Where(p => Named(Path.GetFileNameWithoutExtension(p))).ToArray();
            // An unnamed program is taken only from the folder the record itself declares, and only when it is the one choice.
            if (named.Length == 0 && declared) named = top.Length == 1 ? top : all.Length == 1 ? all : [];
        }
        paths.AddRange(named);
        return paths;
    }

    // Names an app is installed under: its catalog name, repository and id, the setup file names of its releases and,
    // for the setup that just ran, the product names that file declares.
    private static HashSet<string> Aliases(CatalogApp app, IEnumerable<string>? declared)
    {
        var names = new HashSet<string>(new[] { app.Name, app.GitHubRepository.Split('/').Last(), app.Id }.Select(Name).Where(n => n.Length > 0), StringComparer.Ordinal);
        foreach (var name in app.Releases.Select(r => ProductNames.FromInstallerFile(r.FileName)).Concat(declared ?? []).Select(Name).Where(n => n.Length >= 3)) names.Add(name);
        return names;
    }

    // Where a record says the program lives: its install folder, else the folder of its own uninstaller.
    private static string Folder(Entry entry, out bool declared)
    {
        declared = entry.Location.Length > 0;
        if (declared) return entry.Location;
        var command = Environment.ExpandEnvironmentVariables(entry.Uninstall.Trim());
        int end;
        var path = command.StartsWith("\"", StringComparison.Ordinal) ? (end = command.IndexOf('"', 1)) > 1 ? command.Substring(1, end - 1) : ""
            : (end = command.IndexOf(".exe", StringComparison.OrdinalIgnoreCase)) > 0 ? command.Substring(0, end + 4) : "";
        try
        {
            if (path.Length == 0 || !Path.IsPathRooted(path)) return "";
            // msiexec, rundll32 and other Windows tools uninstall many products; their folder says nothing about this one.
            var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            return windows.Length > 0 && Inside(path, windows) ? "" : Path.GetDirectoryName(Path.GetFullPath(path)) ?? "";
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return ""; }
    }

    internal string Target(string path)
    {
        if (!_targets.TryGetValue(path, out var executable)) _targets[path] = executable = Executable(path);
        return executable;
    }

    private static string Short(string text) => text.Length > 60 ? text.Substring(0, 60) + "…" : text;

    public static string Name(string value) => ProductNames.Key(value);
    public static string NumericVersion(string value)
    {
        var match = Regex.Match(value.Trim(), @"\A[vV]?(\d+(?:\.\d+){1,3})(?=$|[+\-\s])");
        return match.Success && Version.TryParse(match.Groups[1].Value, out var version) && version > new Version(0, 0, 0, 0) ? match.Groups[1].Value : "";
    }
    public static string FileVersion(string path)
    {
        try
        {
            var info = FileVersionInfo.GetVersionInfo(path);
            foreach (var text in new[] { info.ProductVersion, info.FileVersion }) { var version = NumericVersion(text ?? ""); if (version.Length > 0) return version; }
            // The version texts are free-form ("1, 2, 3, 4"); the numeric fields beside them always have four parts.
            foreach (var parts in new[] { new[] { info.ProductMajorPart, info.ProductMinorPart, info.ProductBuildPart, info.ProductPrivatePart }, new[] { info.FileMajorPart, info.FileMinorPart, info.FileBuildPart, info.FilePrivatePart } })
            { var version = NumericVersion(string.Join(".", parts)); if (version.Length > 0) return CatalogRules.NormalizeVersion(version); }
            return "";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return ""; }
    }
    public static bool SameVersion(string left, string right) => Version.TryParse(left, out _) && Version.TryParse(right, out _) && Platforms.Numeric(left) == Platforms.Numeric(right);
    public static bool IsUpdate(LocalProgram program, AppRelease release, string? target = null) => !release.IsArchive && program.InstalledPlatform == Platforms.Current && release.Platform == Platforms.Current
        && (target ?? Executable(program.Path)).Length > 0 && Version.TryParse(program.InstalledVersion, out _)
        && Platforms.Numeric(program.InstalledVersion) < Platforms.Numeric(release.Version);
    public static bool ConfirmsInstall(LocalProgram? program, AppRelease release, int exitCode) => !release.IsArchive && (exitCode == 0 || exitCode == 3010) && release.Platform == Platforms.Current
        && program != null && Executable(program.Path).Length > 0 && Version.TryParse(program.InstalledVersion, out _)
        && Platforms.Numeric(program.InstalledVersion) >= Platforms.Numeric(release.Version);

    /// <summary>
    /// The version to record after a setup run, or "" when the run is not confirmed. A setup that finished and wrote the
    /// program's uninstall record installed the release it was downloaded as, whatever version its packaging reports;
    /// without such a record, only a reported version at or above the release confirms it.
    /// </summary>
    public static string ConfirmedVersion(Detection detection, AppRelease release, int exitCode)
    {
        var program = detection.Program;
        if (release.IsArchive || exitCode != 0 && exitCode != 3010 || release.Platform != Platforms.Current || program is null || Executable(program.Path).Length == 0) return "";
        return detection.Fresh ? release.Version : ConfirmsInstall(program, release, exitCode) ? program.InstalledVersion : "";
    }

    /// <summary>
    /// Carries a version that the user or a completed setup run confirmed over to a fresh detection, for as long as
    /// Windows keeps reporting what it reported when that version was confirmed.
    /// </summary>
    public static void KeepConfirmedVersion(LocalProgram found, LocalProgram? stored)
    {
        if (stored is null) return;
        var reported = found.InstalledVersion;
        if (reported.Length == 0) { found.InstalledVersion = stored.InstalledVersion; found.VersionConfirmed = stored.VersionConfirmed; found.ReportedVersion = stored.ReportedVersion; }
        else if (stored.VersionConfirmed && stored.InstalledVersion.Length > 0 && (stored.ReportedVersion.Length == 0 || SameVersion(stored.ReportedVersion, reported)))
        { found.InstalledVersion = stored.InstalledVersion; found.VersionConfirmed = true; found.ReportedVersion = reported; }
    }

    internal static string IconPath(string value)
    {
        var text = Environment.ExpandEnvironmentVariables(value.Trim());
        if (text.StartsWith("\"", StringComparison.Ordinal)) { var end = text.IndexOf('"', 1); return end > 1 ? text.Substring(1, end - 1) : ""; }
        return Regex.Replace(text, @",\s*-?\d+\s*$", "");
    }
    public static string Executable(string path)
    {
        if (!File.Exists(path)) return "";
        if (Path.GetExtension(path).Equals(".exe", StringComparison.OrdinalIgnoreCase)) return path;
        if (!Path.GetExtension(path).Equals(".lnk", StringComparison.OrdinalIgnoreCase)) return "";
        object? shell = null, shortcut = null;
        try
        {
            shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell")!);
            shortcut = shell!.GetType().InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, [path]);
            var target = shortcut!.GetType().InvokeMember("TargetPath", BindingFlags.GetProperty, null, shortcut, null) as string ?? "";
            return Launchable(target) ? target : "";
        }
        catch (Exception ex) when (ex is COMException or TargetInvocationException or ArgumentException) { return ""; }
        finally { if (shortcut != null) Marshal.FinalReleaseComObject(shortcut); if (shell != null) Marshal.FinalReleaseComObject(shell); }
    }
    private static bool Launchable(string path) => File.Exists(path) && Path.GetExtension(path).Equals(".exe", StringComparison.OrdinalIgnoreCase)
        && !Regex.IsMatch(Path.GetFileNameWithoutExtension(path), @"\A(?:unins|uninstall|setup|updater|update|crash|maintenance|(?:cmd|powershell|pwsh|pythonw?|wscript|cscript|rundll32|msiexec|explorer|dotnet)$)", RegexOptions.IgnoreCase);
    private static bool SamePath(string left, string right) => left.Length > 0 && right.Length > 0 && string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
    private static bool Inside(string file, string folder)
    {
        try { return Path.IsPathRooted(folder) && Path.IsPathRooted(file) && Path.GetFullPath(file).StartsWith(Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return false; }
    }
    private static IEnumerable<string> Files(string folder, string pattern, int depth)
    {
        if (!Directory.Exists(folder)) yield break;
        string[] files, directories;
        try
        {
            if ((File.GetAttributes(folder) & FileAttributes.ReparsePoint) != 0) yield break;
            files = Directory.GetFiles(folder, pattern).Take(2000).ToArray();
            directories = depth > 0 ? Directory.GetDirectories(folder).Take(200).ToArray() : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { yield break; }
        foreach (var file in files) yield return file;
        foreach (var directory in directories) foreach (var file in Files(directory, pattern, depth - 1)) yield return file;
    }

    // The time Windows last wrote a registry key. A setup program that installs or updates a product rewrites its
    // uninstall record, so a changed time marks the records that belong to the setup that just ran.
    private static long LastWrite(RegistryKey key)
    {
        try { return RegQueryInfoKey(key.Handle, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, out var time) == 0 ? time : 0; }
        catch (Exception ex) when (ex is ObjectDisposedException or EntryPointNotFoundException or System.Security.SecurityException or UnauthorizedAccessException) { return 0; }
    }

    [DllImport("advapi32.dll", EntryPoint = "RegQueryInfoKeyW", CharSet = CharSet.Unicode)]
    private static extern int RegQueryInfoKey(SafeRegistryHandle key, IntPtr className, IntPtr classLength, IntPtr reserved, IntPtr subKeys, IntPtr longestSubKey, IntPtr longestClass,
        IntPtr values, IntPtr longestValueName, IntPtr longestValue, IntPtr securityDescriptor, out long lastWriteTime);
}

internal static class ArchiveDownloads
{
    private static readonly Guid DownloadsFolderId = new("374DE290-123F-4565-9164-39C4925E467B");

    public static string DownloadsFolder()
    {
        var id = DownloadsFolderId;
        var result = SHGetKnownFolderPath(ref id, 0, IntPtr.Zero, out var pointer);
        try
        {
            if (result != 0) Marshal.ThrowExceptionForHR(result);
            return Path.GetFullPath(Marshal.PtrToStringUni(pointer) ?? throw new IOException("Windows 다운로드 폴더를 찾지 못했습니다."));
        }
        finally { if (pointer != IntPtr.Zero) Marshal.FreeCoTaskMem(pointer); }
    }

    public static string MoveVerified(string source, string originalFileName, string? downloadsFolder = null)
    {
        source = Path.GetFullPath(source);
        CatalogRules.PackageName(originalFileName);
        if (!Path.GetExtension(originalFileName).Equals(".zip", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("ZIP 파일 이름이 올바르지 않습니다.");
        var directory = Path.GetFullPath(downloadsFolder ?? DownloadsFolder());
        Directory.CreateDirectory(directory);
        var stem = Path.GetFileNameWithoutExtension(originalFileName);
        var extension = Path.GetExtension(originalFileName);
        for (var suffix = 0; ; suffix++)
        {
            var destination = Path.Combine(directory, suffix == 0 ? originalFileName : $"{stem} ({suffix}){extension}");
            try { File.Move(source, destination); return destination; }
            catch (IOException) when (File.Exists(source) && File.Exists(destination)) { }
        }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHGetKnownFolderPath(ref Guid rfid, uint flags, IntPtr token, out IntPtr path);
}
