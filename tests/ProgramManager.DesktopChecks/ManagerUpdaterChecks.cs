using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ProgramManager;
using ProgramManager.Core;

internal static class ManagerUpdaterChecks
{
    public static void Run(string root)
    {
        var catalog = new Catalog { Apps = [new CatalogApp { Id = "manager", Name = "Program Manager", GitHubRepository = ManagerUpdater.Repository,
            Releases = [Release("0.3.0", Platforms.Modern), Release("0.3.0", Platforms.Legacy), Release("0.10.0", Platforms.Modern)] }] };
        Assert(ManagerUpdater.Select(catalog, "0.2.2", Platforms.Modern)!.Release.Version == "0.10.0", "numeric newest version");
        Assert(ManagerUpdater.Select(catalog, "0.2.2", Platforms.Legacy)!.Release.FileName.EndsWith("-win7.exe"), "Windows 7 installer selected");
        Assert(ManagerUpdater.Select(catalog, "0.10", Platforms.Modern) is null && ManagerUpdater.Select(catalog, "1.0", Platforms.Modern) is null, "equal version and downgrade ignored");
        var selected = ManagerUpdater.Select(catalog, "0.2.2", Platforms.Modern)!;
        var altered = Clone(catalog);
        altered.Apps[0].Releases[2].Size++;
        Reject(() => selected.RequireSame(altered), "release replacement between check and download");
        foreach (var change in new Action<AppRelease>[] { r => r.FileName = "Other-Setup.exe", r => r.FileName = "ProgramManager-Setup-0.9.0.exe", r => r.FileName = "ProgramManager-Setup-0.10.0-win7.exe", r => r.Sha256 = "" })
        {
            altered = Clone(catalog); change(altered.Apps[0].Releases[2]);
            Reject(() => ManagerUpdater.Select(altered, "0.2.2", Platforms.Modern), "unsafe update candidate");
        }
        altered = Clone(catalog); altered.Apps[0].GitHubRepository = "other/ProgramManager";
        Assert(ManagerUpdater.Select(altered, "0.2.2", Platforms.Modern) is null, "unrelated repository ignored");
        altered = Clone(catalog); altered.Apps[0].Releases.RemoveAll(r => r.Platform == Platforms.Legacy);
        Assert(ManagerUpdater.Select(altered, "0.2.2", Platforms.Legacy) is null, "no platform fallback");
        Assert(ManagerUpdater.ShouldNotify("0.3.0", "") && ManagerUpdater.ShouldNotify("0.10.0", "0.3") &&
            !ManagerUpdater.ShouldNotify("0.3.0", "0.3") && !ManagerUpdater.ShouldNotify("0.3.0", "0.4"), "new version balloon only once");
        var state = new AppState(Path.Combine(root, "manager-ui"));
        Assert(state.Settings.ManagerAutoCheck, "old settings default to automatic checks");
        var next = AppState.Clone(state.Settings); next.ManagerAutoCheck = false; next.ManagerNotifiedVersion = "0.3.0"; state.CommitSettings(next);
        var reloaded = new AppState(state.Root);
        Assert(!reloaded.Settings.ManagerAutoCheck && reloaded.Settings.ManagerNotifiedVersion == "0.3.0", "update settings survive restart");
        using (var form = new MainForm(reloaded, false))
        using (var menu = new ContextMenuStrip())
        {
            form.PopulateTrayMenu(menu);
            Assert(menu.Items.Cast<ToolStripItem>().Count(i => i.Text == "업데이트 확인" && i.Enabled) == 1, "one manual check covers both update sources");
            Assert(!menu.Items.Cast<ToolStripItem>().Any(i => i.Text?.Contains("0개") == true), "no empty update menu");
            typeof(MainForm).GetField("_managerUpdate", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(form, selected);
            form.PopulateTrayMenu(menu);
            var updates = menu.Items.OfType<ToolStripMenuItem>().Single(i => i.Text == "업데이트 1개");
            Assert(updates.DropDownItems.Cast<ToolStripItem>().Any(i => i.Text?.Contains("Program Manager " + Program.Version + " → 0.10.0") == true), "self update is named inside the shared update menu");
            typeof(MainForm).GetField("_busy", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(form, true);
            form.PopulateTrayMenu(menu);
            Assert(menu.Items.Cast<ToolStripItem>().Where(i => i.Text?.StartsWith("업데이트", StringComparison.Ordinal) == true).All(i => !i.Enabled), "no concurrent update install or check");
        }
        CheckCombined(root);
        Task.Run(() => DownloadCheck(root)).GetAwaiter().GetResult();
        Console.WriteLine("PASS: manager update source/platform/version/digest policy, one-time notification, persisted options, tray actions and on-demand download");
    }

    private static void CheckCombined(string root)
    {
        var source = new Source { Version = "0.10.0" };
        using var updater = new ManagerUpdater(Path.Combine(root, "combined-manager"), new GitHubApi("", source));
        var store = new CatalogStore(Path.Combine(root, "combined-catalog"));
        var package = Path.Combine(root, "combined-package.exe"); File.WriteAllBytes(package, [0x4d, 0x5a, 1, 2]);
        Task.Run(() => store.PublishAsync("example", "Example", "", "1.0", "", package, Platforms.Current)).GetAwaiter().GetResult();
        using var identity = HostIdentity.LoadOrCreate(Path.Combine(root, "combined-identity"));
        var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0); listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port; listener.Stop();
        var catalogRefreshes = 0;
        using var server = new CatalogServer(store, identity)
        {
            ManagerUpdates = updater.Store, RefreshManagerUpdatesAsync = (force, token) => updater.RefreshAsync(force, token),
            RefreshCatalogAsync = _ => { Interlocked.Increment(ref catalogRefreshes); return Task.FromResult(""); }
        };
        Task.Run(() => server.StartAsync(port)).GetAwaiter().GetResult();
        var state = new AppState(Path.Combine(root, "combined-client"));
        var settings = AppState.Clone(state.Settings);
        settings.AppAutoCheck = settings.ManagerAutoCheck = false;
        settings.ManagerNotifiedVersion = "0.10.0"; // Test lookup without displaying a real desktop notification.
        settings.PairingProtected = Secrets.Protect(identity.CreatePairing("127.0.0.1", port).Export()); state.CommitSettings(settings);
        using var form = new MainForm(state, false);
        var flags = BindingFlags.Instance | BindingFlags.NonPublic;
        void WaitFor(string field)
        {
            var deadline = DateTime.UtcNow.AddSeconds(20);
            while ((bool)typeof(MainForm).GetField(field, flags)!.GetValue(form)! && DateTime.UtcNow < deadline) { Application.DoEvents(); Thread.Sleep(1); }
            Assert(!(bool)typeof(MainForm).GetField(field, flags)!.GetValue(form)!, field + " finishes");
        }
        DesktopCheckRunner.ShowAndWaitForStartup(form);
        var search = (TextBox)typeof(MainForm).GetField("_search", flags)!.GetValue(form)!;
        search.Text = "local filter";
        var refresh = (Task<bool>)typeof(MainForm).GetMethod("RefreshLocalAsync", flags)!.Invoke(form, null)!;
        WaitFor("_busy");
        Assert(refresh.GetAwaiter().GetResult() && catalogRefreshes == 0 && state.Cache.CheckedUtc == default && search.Text == "local filter", "local refresh preserves its filter and does not contact the host");
        search.Text = "Example";
        LayoutCheck.Descendants(form).OfType<Button>().Single(b => b.Text == "새로고침").PerformClick();
        WaitFor("_busy");
        Assert(catalogRefreshes == 1 && state.Cache.Catalog.Apps.Single().Id == "example" && search.Text == "Example", "catalog refresh contacts the host and preserves the filter");
        var platform = (ComboBox)typeof(MainForm).GetField("_platform", flags)!.GetValue(form)!;
        foreach (var hidden in new[] { false, true })
        {
            if (hidden) form.Hide();
            search.Text = "no-match";
            platform.SelectedIndex = 1 - platform.SelectedIndex;
            typeof(MainForm).GetMethod("ShowAppUpdate", flags)!.Invoke(form, new object?[] { "example" });
            Application.DoEvents();
            Assert(search.Text == "", "tray navigation clears the icon filter");
            Assert(platform.Text == Platforms.Label(Platforms.Current), $"tray selects current Windows target; got {platform.SelectedIndex} '{platform.Text}'");
            var primary = (Button)typeof(MainForm).GetField("_primary", flags)!.GetValue(form)!;
            Assert(primary.Text == "설치" && primary.Enabled, $"tray update enables the installer; got '{primary.Text}', enabled={primary.Enabled}, parent={primary.Parent?.Enabled}");
        }
        using var menu = new ContextMenuStrip(); form.PopulateTrayMenu(menu);
        menu.Items.Cast<ToolStripItem>().Single(i => i.Text == "업데이트 확인").PerformClick();
        form.PopulateTrayMenu(menu);
        Assert(menu.Items.Cast<ToolStripItem>().Any(i => i.Text == "업데이트 확인 중…" && !i.Enabled), "combined check prevents duplicate clicks");
        WaitFor("_checkingUpdates");
        Assert(state.Cache.Catalog.Apps.Single().Id == "example" && source.Releases > 0 && source.Assets == 0, "one tray action fetches both catalogs without downloading installers");
        Assert(catalogRefreshes == 2, "actual client refresh requests host GitHub synchronization");
        Assert(CatalogRules.Version(((ManagerUpdate)typeof(MainForm).GetField("_managerUpdate", flags)!.GetValue(form)!).Release.Version) == CatalogRules.Version("0.10.0"), "new self version remains selectable without starting installation");
        var tray = (NotifyIcon)typeof(MainForm).GetField("_tray", flags)!.GetValue(form)!;
        Assert(tray.Text.Contains("업데이트 1개") && tray.Icon != form.Icon, "self updates share the badge and count");
        CheckStartup(root, server, settings.PairingProtected, store.Read(), interrupt: false);
        CheckStartup(root, server, settings.PairingProtected, store.Read(), interrupt: true);
        Task.Run(server.StopAsync).GetAwaiter().GetResult();
        Console.WriteLine("PASS: single tray check fetches app and Manager catalogs through pinned host; no automatic installer download");
    }

    private static void CheckStartup(string root, CatalogServer server, string pairing, Catalog cached, bool interrupt)
    {
        var requested = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var response = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        server.RefreshCatalogAsync = _ => { requested.TrySetResult(true); return response.Task; };
        var state = new AppState(Path.Combine(root, interrupt ? "startup-interrupt" : "startup-client"));
        state.Settings.PairingProtected = pairing;
        state.Settings.ManagerAutoCheck = false;
        var harmless = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "rundll32.exe");
        state.Settings.Programs.Add(new LocalProgram { Name = "Example 로컬", Path = harmless });
        cached.Apps.Single().Name = "Example cached";
        state.Cache = new CachedCatalog { Catalog = cached, Fingerprint = state.Pairing!.Fingerprint, CheckedUtc = DateTimeOffset.UtcNow.AddHours(-1) };
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        using var form = new MainForm(state, false);
        T Field<T>(string name) => (T)typeof(MainForm).GetField(name, flags)!.GetValue(form)!;
        void WaitUntil(Func<bool> done)
        {
            var deadline = DateTime.UtcNow.AddSeconds(20);
            while (!done() && DateTime.UtcNow < deadline) { Application.DoEvents(); Thread.Sleep(1); }
            Assert(done(), "startup refresh finishes in time");
        }
        var search = Field<TextBox>("_search");
        var icons = Field<FlowLayoutPanel>("_icons");
        var menu = Field<ContextMenuStrip>("_actions");
        var interactive = false;
        form.Shown += (_, _) => interactive = search.Enabled && !Field<bool>("_busy") && icons.Controls.Count == 2;
        try
        {
            form.Show();
            WaitUntil(() => requested.Task.IsCompleted);
            Assert(interactive && search.Focus() && !Field<bool>("_busy"), "search and cached icons work during startup and while the host is waiting");
            if (interrupt)
            {
                var refresh = (Task<bool>)typeof(MainForm).GetMethod("RefreshLocalAsync", flags)!.Invoke(form, null)!;
                WaitUntil(() => refresh.IsCompleted);
                Assert(refresh.GetAwaiter().GetResult() && Field<Task>("_automaticTask").IsCompleted && state.Cache.Catalog == cached && search.Enabled, "manual refresh preempts a waiting server without losing the cache");
                return;
            }
            search.Text = "로컬";
            Assert(icons.Controls.Count == 1 && icons.Controls[0].Text == "Example 로컬", "Korean filtering works before the first catalog reply");
            search.Text = "example";
            var local = icons.Controls.OfType<ProgramTile>().Single(t => t.Local != null);
            var cachedTile = icons.Controls.OfType<ProgramTile>().Single(t => t.App?.Name == "Example cached");
            Assert(local.Focus() && Field<Button>("_primary").Enabled, "local program is available before network response");
            Field<Button>("_primary").PerformClick();
            Assert(state.RecentPrograms.Single().Id == local.Local!.Id, "launch works while the host is waiting");
            typeof(ProgramTile).GetMethod("OnMouseDown", flags)!.Invoke(cachedTile, new object[] { new MouseEventArgs(MouseButtons.Right, 1, 10, 10, 0) });
            menu.Show(cachedTile, new Point(10, 10));
            Application.DoEvents();
            Assert(menu.Visible && Field<ProgramTile>("_selected") == cachedTile && menu.Items.Cast<ToolStripItem>().Any(i => i.Text == "설치" && i.Enabled), "right click operates on the cached icon during refresh");
            response.SetResult("");
            WaitUntil(() => Field<Task>("_automaticTask").IsCompleted);
            Assert(menu.Visible && !cachedTile.IsDisposed, "automatic refresh does not dismiss an open context menu");
            menu.Close();
            WaitUntil(() => cachedTile.App?.Name == "Example");
            Assert(search.Text == "example" && Field<ProgramTile>("_selected") == cachedTile && search.Enabled && state.RecentPrograms.Single().Id == local.Local!.Id, "fresh metadata preserves the search, selected icon and recent launch");
        }
        finally { response.TrySetResult(""); }
        Console.WriteLine("PASS: local and cached icons accept input before a delayed catalog reply");
    }

    private static async Task DownloadCheck(string root)
    {
        var source = new Source();
        using var updater = new ManagerUpdater(Path.Combine(root, "manager-download"), new GitHubApi("", source));
        var update = await updater.CheckAsync(null, "0.2.2", false, CancellationToken.None);
        Assert(update != null && source.Assets == 0, "update discovery downloads metadata only");
        await updater.CheckAsync(null, "0.2.2", false, CancellationToken.None);
        Assert(source.Releases == 1, "automatic check has six-hour metadata cache");
        var path = await updater.DownloadAsync(update!, null, CancellationToken.None);
        Assert(File.ReadAllBytes(path).SequenceEqual(source.Body) && source.Assets == 1 && source.Releases == 2, "download refreshes metadata and verifies bytes");
        source.Changed = true;
        try { await updater.DownloadAsync(update!, null, CancellationToken.None); throw new Exception("changed update accepted"); }
        catch (InvalidDataException) { }
        Assert(source.Assets == 1 && File.ReadAllBytes(path).SequenceEqual(source.Body), "changed release cannot replace verified download");
    }

    private static AppRelease Release(string version, string platform) => new() { Version = version, Platform = platform,
        FileName = "ProgramManager-Setup-" + version + (platform == Platforms.Legacy ? "-win7" : "") + ".exe", Size = 123,
        Sha256 = new string('A', 64), GitHubAssetId = platform == Platforms.Legacy ? 2 : 1, GitHubTag = "v" + version, PublishedUtc = DateTimeOffset.UtcNow };
    private static Catalog Clone(Catalog value) => JsonSerializer.Deserialize<Catalog>(JsonSerializer.Serialize(value))!;
    private static void Assert(bool value, string message) { if (!value) throw new Exception("ManagerUpdater: " + message); }
    private static void Reject(Action action, string message)
    { try { action(); } catch (InvalidDataException) { return; } throw new Exception("ManagerUpdater accepted " + message); }

    private sealed class Source : HttpMessageHandler
    {
        public readonly byte[] Body = Encoding.UTF8.GetBytes("installer fixture validated without execution");
        public int Assets, Releases;
        public string Version = "0.3.0";
        public bool Changed;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert(request.Headers.Authorization is null, "public update needs no credentials");
            var path = request.RequestUri!.AbsolutePath;
            object payload;
            if (path == "/repos/" + ManagerUpdater.Repository) payload = new { full_name = ManagerUpdater.Repository, description = "Program Manager", @private = false };
            else if (path == "/repos/" + ManagerUpdater.Repository + "/releases")
            {
                Releases++;
                using var sha = SHA256.Create();
                var hash = BitConverter.ToString(sha.ComputeHash(Body)).Replace("-", "");
                payload = new[] { new { draft = false, prerelease = false, tag_name = "v" + Version, body = "Update", published_at = "2026-09-10T00:00:00Z",
                    assets = new[] { new { id = Changed ? 99 : 1, name = "ProgramManager-Setup-" + Version + ".exe", size = Body.Length, digest = "sha256:" + hash } } } };
            }
            else if (path == "/repos/" + ManagerUpdater.Repository + "/releases/assets/1")
            { Assets++; return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Body) }); }
            else throw new Exception("Unexpected self-update request " + path);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json") });
        }
    }
}
