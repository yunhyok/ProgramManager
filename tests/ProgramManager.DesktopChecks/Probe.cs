// TEMPORARY: prints how this Windows machine behaves in situations that cannot be reproduced elsewhere.
// Removed again before the branch is merged.
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using ProgramManager;
using ProgramManager.Core;

internal static class Probe
{
    public static void Run(string root)
    {
        new Thread(() => { Thread.Sleep(150000); Console.WriteLine("PROBE watchdog: still running after 150 s, stopping"); Environment.Exit(3); }) { IsBackground = true }.Start();
        Step("runtime", () => System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription + ", OS " + Environment.OSVersion.Version + ", ANSI code page " + System.Globalization.CultureInfo.CurrentCulture.TextInfo.ANSICodePage + ", SecurityProtocol=" + ServicePointManager.SecurityProtocol);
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
        Step("explicit TLS 1.2 to api.github.com", () =>
        {
            var before = ServicePointManager.SecurityProtocol;
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            try
            {
                using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
                http.DefaultRequestHeaders.UserAgent.ParseAdd("ProgramManager-probe/1");
                using var response = Task.Run(() => http.GetAsync("https://api.github.com/zen")).GetAwaiter().GetResult();
                return "SecurityProtocol=" + ServicePointManager.SecurityProtocol + ", HTTP " + (int)response.StatusCode;
            }
            finally { ServicePointManager.SecurityProtocol = before; }
        });
        Step("installer cache icons", () =>
        {
            var inventory = InstalledPrograms.Read();
            var cache = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Installer") + Path.DirectorySeparatorChar;
            var icons = inventory.Entries.Select(e => (Entry: e, Icon: InstalledPrograms.IconPath(e.Icon))).Where(x => x.Icon.StartsWith(cache, StringComparison.OrdinalIgnoreCase)).ToList();
            var extensions = string.Join(", ", icons.GroupBy(x => Path.GetExtension(x.Icon).ToLowerInvariant()).Select(g => (g.Key.Length == 0 ? "(none)" : g.Key) + "=" + g.Count()));
            var examples = string.Join(" ; ", icons.Take(8).Select(x => x.Entry.Name + " => " + x.Icon + (File.Exists(x.Icon) ? "" : " (missing)")));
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
                else { fromCache++; if (taken.Count < 8) taken.Add(entry.Name + " => " + program.Path); }
            }
            return $"records={inventory.Entries.Count}, shortcuts={inventory.Shortcuts.Count}, icons in cache={icons.Count} [{extensions}], resolved={resolved}, program taken from cache={fromCache}, shortcuts resolving into cache={shortcutToCache}\n   icon examples: {examples}\n   taken: {string.Join(" ; ", taken)}";
        });
    }

    private static void Step(string name, Func<string> probe)
    {
        try { Console.WriteLine("PROBE " + name + ": " + probe()); }
        catch (Exception ex) { Console.WriteLine("PROBE " + name + ": FAILED " + ex.GetType().Name + ": " + ex.Message); }
    }
}
