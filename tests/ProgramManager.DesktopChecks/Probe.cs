// TEMPORARY: prints how this Windows machine behaves in situations that cannot be reproduced elsewhere.
// Removed again before the branch is merged.
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using ProgramManager;
using ProgramManager.Core;

internal static class Probe
{
    private const BindingFlags Flags = BindingFlags.Instance | BindingFlags.NonPublic;

    public static void Run(string root)
    {
        Step("runtime", () => System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription + ", ANSI code page " + System.Globalization.CultureInfo.CurrentCulture.TextInfo.ANSICodePage + ", SecurityProtocol=" + ServicePointManager.SecurityProtocol);
        Step("close disposes a modeless form", () => { var form = new Form(); var handle = form.Handle; form.Close(); return "IsDisposed=" + form.IsDisposed; });
        Step("main form closed then disposed again", () =>
        {
            var state = new AppState(Path.Combine(root, "probe-exit"));
            state.Settings.ManagerAutoCheck = state.Settings.AppAutoCheck = false;
            var form = new MainForm(state, true);
            var handle = form.Handle;
            typeof(MainForm).GetField("_quitting", Flags)!.SetValue(form, true);
            form.Close();
            var first = "IsDisposed after Close=" + form.IsDisposed;
            try { form.Dispose(); return first + "; second Dispose: no exception"; }
            catch (Exception ex) { return first + "; second Dispose threw " + ex.GetType().Name + ": " + ex.Message; }
        });
        Step("production viewer, ASCII folder", () => Viewer(Document(root, "ascii folder"), null));
        Step("production viewer, Hangul folder", () => Viewer(Document(root, "한글 폴더"), null));
        Step("plain browser, Hangul folder, Navigate(AbsoluteUri string)", () => Viewer(Document(root, "한글 폴더 2"), false));
        Step("plain browser, Hangul folder, Navigate(Uri)", () => Viewer(Document(root, "한글 폴더 3"), true));
        Step("tcp", () =>
        {
            var listener = new TcpListener(IPAddress.IPv6Any, 0);
            listener.Server.DualMode = true;
            listener.Start();
            try
            {
                var port = ((IPEndPoint)listener.LocalEndpoint).Port;
                string Try(Func<TcpClient> make, string host)
                {
                    try
                    {
                        using var client = make();
                        var task = Task.Run(() => client.ConnectAsync(host, port));
                        return task.Wait(5000) ? "connected" : "timeout";
                    }
                    catch (Exception ex) { var inner = ex is AggregateException a ? a.GetBaseException() : ex; return inner.GetType().Name + ": " + inner.Message; }
                }
                TcpClient Dual() => new TcpClient(AddressFamily.InterNetworkV6) { Client = { DualMode = true } };
                return string.Join(" | ", new[] { "::1", "127.0.0.1", "localhost" }.SelectMany(host => new[] { "plain " + host + " -> " + Try(() => new TcpClient(), host), "dual " + host + " -> " + Try(Dual, host) }))
                    + " | OSSupportsIPv6=" + Socket.OSSupportsIPv6;
            }
            finally { listener.Stop(); }
        });
        Step("installer cache icons", () =>
        {
            var inventory = InstalledPrograms.Read();
            var cache = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Installer") + Path.DirectorySeparatorChar;
            var icons = inventory.Entries.Select(e => (Entry: e, Icon: InstalledPrograms.IconPath(e.Icon))).Where(x => x.Icon.StartsWith(cache, StringComparison.OrdinalIgnoreCase)).ToList();
            var extensions = string.Join(", ", icons.GroupBy(x => Path.GetExtension(x.Icon).ToLowerInvariant()).Select(g => (g.Key.Length == 0 ? "(none)" : g.Key) + "=" + g.Count()));
            var examples = string.Join(" ; ", icons.Take(6).Select(x => x.Entry.Name + " => " + x.Icon + (File.Exists(x.Icon) ? "" : " (missing)")));
            int resolved = 0, fromCache = 0, shortcutToCache = 0; var taken = new List<string>();
            foreach (var entry in inventory.Entries)
            {
                var detection = inventory.Detect(new CatalogApp { Id = "probe", Name = entry.Name }, null);
                var program = detection.Program ?? detection.Suggestion;
                if (program is null) continue;
                resolved++;
                var target = InstalledPrograms.Executable(program.Path);
                if (!target.StartsWith(cache, StringComparison.OrdinalIgnoreCase)) continue;
                if (Path.GetExtension(program.Path).Equals(".lnk", StringComparison.OrdinalIgnoreCase)) shortcutToCache++;
                else { fromCache++; if (taken.Count < 6) taken.Add(entry.Name + " => " + program.Path); }
            }
            return $"records={inventory.Entries.Count}, shortcuts={inventory.Shortcuts.Count}, icons in cache={icons.Count} [{extensions}], resolved={resolved}, program taken from cache={fromCache}, shortcuts resolving into cache={shortcutToCache}\n   icon examples: {examples}\n   taken: {string.Join(" ; ", taken)}";
        });
    }

    private static string Document(string root, string folder)
    {
        var directory = Path.Combine(root, folder);
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "probe.html");
        File.WriteAllText(path, "<!DOCTYPE html><html><head><meta charset=\"utf-8\"><title>probe</title></head><body><h1 id=\"top\">probe</h1><table><tr><td>cell</td></tr></table><p id=\"end\">end</p></body></html>");
        return path;
    }

    // production == null: Dialogs.ShowHtml; otherwise a bare WebBrowser navigated with the Uri overload (true) or the escaped string (false).
    private static string Viewer(string path, bool? uri)
    {
        var result = "not inspected";
        using var owner = new Form();
        using var timer = new System.Windows.Forms.Timer { Interval = 50 };
        var deadline = DateTime.UtcNow.AddSeconds(12);
        timer.Tick += (_, _) =>
        {
            var dialog = Application.OpenForms.Cast<Form>().LastOrDefault(f => f.Modal);
            if (dialog is null) return;
            try
            {
                var browser = dialog.Controls.OfType<WebBrowser>().Single();
                var tables = browser.Document?.GetElementsByTagName("table").Count ?? -1;
                if ((browser.ReadyState != WebBrowserReadyState.Complete || tables <= 0) && DateTime.UtcNow < deadline) return;
                timer.Stop();
                result = $"ReadyState={browser.ReadyState}, tables={tables}, title={browser.DocumentTitle}, url={browser.Url}";
            }
            catch (Exception ex) { timer.Stop(); result = "inspection failed: " + ex.GetType().Name + ": " + ex.Message; }
            dialog.Close();
        };
        timer.Start();
        if (uri is null) Dialogs.ShowHtml(owner, path, "end");
        else
        {
            using var form = new Form { ClientSize = new Size(600, 400) };
            var browser = new WebBrowser { Dock = DockStyle.Fill, ScriptErrorsSuppressed = true };
            var navigating = new List<string>();
            browser.Navigating += (_, e) => navigating.Add(e.Url?.ToString() ?? "(null)");
            form.Controls.Add(browser);
            form.Shown += (_, _) => { if (uri.Value) browser.Navigate(new Uri(path)); else browser.Navigate(new Uri(path).AbsoluteUri); };
            form.ShowDialog(owner);
            result += ", navigating=[" + string.Join(" , ", navigating) + "]";
        }
        timer.Stop();
        return result;
    }

    private static void Step(string name, Func<string> probe)
    {
        try { Console.WriteLine("PROBE " + name + ": " + probe()); }
        catch (Exception ex) { Console.WriteLine("PROBE " + name + ": FAILED " + ex.GetType().Name + ": " + ex.Message); }
    }
}
