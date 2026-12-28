using System.ComponentModel;
using System.Diagnostics;
using ProgramManager.Core;

namespace ProgramManager;

internal sealed class MainForm : Form
{
    private readonly AppState _state;
    private readonly NotifyIcon _tray;
    private readonly Icon? _ownedIcon;
    private readonly Icon _appUpdateIcon;
    private List<(LocalProgram Program, CatalogApp App, AppRelease Release)> _appUpdates = [];
    private bool _appBalloon;
    private readonly TabControl _tabs = Ui.Tabs();
    private readonly DataGridView _local = Ui.Grid(("프로그램", 26), ("설치 버전", 13), ("업데이트", 16), ("실행 경로", 45));
    private readonly DataGridView _catalog = Ui.Grid(("프로그램", 27), ("설치 버전", 13), ("배포 버전", 13), ("상태", 21), ("설명", 30));
    private readonly DataGridView _host = Ui.Grid(("프로그램", 26), ("GitHub 저장소", 30), ("Win 10/11", 15), ("Win 7/8", 15), ("배포본 수", 12));
    private readonly TextBox _localSearch = new() { Width = 250, AccessibleName = "내 프로그램 검색" };
    private readonly TextBox _catalogSearch = new() { Width = 250, AccessibleName = "배포 카탈로그 검색" };
    private readonly TextBox _hostSearch = new() { Width = 250, AccessibleName = "호스트 관리 검색" };
    private readonly ComboBox _platform = Ui.Choice();
    private readonly TextBox _details = new() { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, BackColor = Color.White, BorderStyle = BorderStyle.None, AccessibleName = "프로그램 설명과 버전 기록" };
    private readonly Label _summary = Ui.Label("", 10);
    private readonly Label _connection = Ui.Label("", 9);
    private readonly Label _receiveStatus = Ui.Label("", 10);
    private readonly Label _hostStatus = Ui.Label("호스트 기능을 켜면 다른 PC에 프로그램을 배포할 수 있습니다.", 10);
    private readonly ToolStripStatusLabel _status = new("준비");
    private readonly ToolStripProgressBar _progress = new() { Visible = false, Maximum = 100, Width = 150 };
    private readonly ToolStripDropDownButton _cancel = new("취소") { Visible = false };
    private Catalog _remote = new(), _published = new();
    private string _fingerprint = "";
    private HostIdentity? _identity;
    private CatalogServer? _server;
    private GitHubApi? _githubApi;
    private readonly object _githubLock = new();
    private readonly System.Windows.Forms.Timer _cacheTimer = new() { Interval = 60 * 60 * 1000 };
    private readonly System.Windows.Forms.Timer _managerTimer = new() { Interval = 6 * 60 * 60 * 1000 };
    private readonly CancellationTokenSource _managerLifetime = new();
    private readonly ManagerUpdater _managerUpdater;
    private ManagerUpdate? _managerUpdate;
    private bool _checkingManager, _checkingUpdates;
    private readonly TabPage _hostPage;
    private string _catalogWarning = "";
    private CancellationTokenSource? _operation;
    private bool _busy, _quitting, _settingsOpen, _disposed;

    public MainForm(AppState state, bool startInTray)
    {
        Ui.BeginForm(this);
        _state = state;
        _managerUpdater = new ManagerUpdater(state.Root);
        Text = Program.DisplayName;
        ForeColor = Ui.Ink;
        BackColor = Ui.Canvas;
        ClientSize = new Size(1110, 740);
        MinimumSize = new Size(900, 650);
        StartPosition = FormStartPosition.CenterScreen;
        _ownedIcon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
        Icon = _ownedIcon ?? SystemIcons.Application;
        _appUpdateIcon = Ui.UpdateIcon(Icon);

        var shell = new TableLayoutPanel { Dock = DockStyle.Fill, AutoScroll = true, RowCount = 3, ColumnCount = 1, Padding = new Padding(24, 20, 24, 12) };
        shell.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        shell.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        shell.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        shell.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        var header = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = 2, RowCount = 2 };
        header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        header.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        header.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        header.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        var heading = Ui.Label("프로그램 관리", 20, true);
        heading.Dock = DockStyle.Fill;
        header.Controls.Add(heading, 0, 0);
        var headerButtons = Ui.Bar(Ui.Button("설정", async (_, _) => await SettingsAsync()), Ui.Button("도움말", (_, _) => ShowHelp()));
        headerButtons.WrapContents = false;
        headerButtons.Dock = DockStyle.None;
        headerButtons.Anchor = AnchorStyles.Top | AnchorStyles.Right;
        header.Controls.Add(headerButtons, 1, 0);
        _summary.Dock = _connection.Dock = _hostStatus.Dock = DockStyle.Fill;
        _summary.ForeColor = _connection.ForeColor = _hostStatus.ForeColor = _receiveStatus.ForeColor = Ui.Muted;
        _connection.Margin = new Padding(0, 12, 0, 0);
        header.Controls.Add(_summary, 0, 1);
        header.SetColumnSpan(_summary, 2);
        shell.Controls.Add(header, 0, 0);
        shell.Controls.Add(_tabs, 0, 1);
        shell.Controls.Add(_connection, 0, 2);
        _cancel.Click += (_, _) => _operation?.Cancel();
        _platform.Items.AddRange([Platforms.Label(Platforms.Modern), Platforms.Label(Platforms.Legacy)]);
        _platform.AccessibleName = "대상 Windows";
        _platform.SelectedIndex = Platforms.Current == Platforms.Modern ? 0 : 1;
        _platform.SelectedIndexChanged += (_, _) => Render();

        var launch = Ui.Button("실행", (_, _) => Launch(), true);
        var edit = Ui.Button("편집", (_, _) => EditLocal(Selected<LocalProgram>(_local)));
        var remove = Ui.Button("목록에서 제거", (_, _) => RemoveLocal());
        launch.Enabled = edit.Enabled = remove.Enabled = false;
        _local.SelectionChanged += (_, _) => launch.Enabled = edit.Enabled = remove.Enabled = Selected<LocalProgram>(_local) != null;
        _tabs.TabPages.Add(Page("내 프로그램", _localSearch, Ui.Button("설치 정보 새로고침", async (_, _) => await RefreshLocalAsync()), Ui.Bar(launch, Ui.Button("+ 프로그램 등록", (_, _) => EditLocal()), edit, remove), _local, Ui.Label("이 PC의 프로그램을 등록하고 실행합니다. 배포 앱과 연결하려면 ‘배포 카탈로그’에서 ‘기존 설치 연결’을 선택하세요.", 9)));
        var catalogPane = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2 };
        catalogPane.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        catalogPane.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        catalogPane.RowStyles.Add(new RowStyle(SizeType.Absolute, 120));
        catalogPane.Controls.Add(_catalog, 0, 0);
        var detailPanel = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2, Padding = new Padding(12), BackColor = Ui.Canvas, Margin = new Padding(0, 12, 0, 0) };
        detailPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        detailPanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        detailPanel.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        detailPanel.Controls.Add(Ui.Label("설명 및 버전 기록", 9, true), 0, 0);
        _details.BackColor = Ui.Canvas;
        detailPanel.Controls.Add(_details, 0, 1);
        catalogPane.Controls.Add(detailPanel, 0, 1);
        var install = Ui.Button("설치 / 업데이트", async (_, _) => await InstallAsync(), true);
        var link = Ui.Button("기존 설치 연결", async (_, _) => await LinkExistingAsync());
        var offlineHelp = Ui.Button("오프라인 설명", async (_, _) => await OpenDocumentationAsync(false));
        install.Enabled = link.Enabled = offlineHelp.Enabled = false;
        _catalog.SelectionChanged += (_, _) =>
        {
            var app = Selected<CatalogApp>(_catalog);
            var release = app is null ? null : Platforms.Latest(app, TargetPlatform);
            offlineHelp.Enabled = app != null;
            link.Enabled = app != null && TargetPlatform == Platforms.Current;
            install.Text = release?.IsArchive == true ? "ZIP 다운로드" : "설치 / 업데이트";
            // Enabled reads include the temporarily disabled parent during refresh.
            install.Enabled = app != null && release != null && (release.IsArchive || TargetPlatform == Platforms.Current);
        };
        _tabs.TabPages.Add(Page("배포 카탈로그", _catalogSearch, Ui.Button("목록 새로고침", async (_, _) => await RefreshAsync()), Ui.Bar(_platform, install, link, offlineHelp, Ui.Button("연결 설정", async (_, _) => await SettingsAsync("client"))), catalogPane, _receiveStatus));
        var history = Ui.Button("설명 / 이력", (_, _) => ShowHostHistory());
        var hostHelp = Ui.Button("오프라인 설명", async (_, _) => await OpenDocumentationAsync(true));
        history.Enabled = hostHelp.Enabled = false;
        _host.SelectionChanged += (_, _) => history.Enabled = hostHelp.Enabled = Selected<CatalogApp>(_host) != null;
        _hostPage = Page("호스트 관리", _hostSearch, Ui.Button("GitHub 동기화", async (_, _) => await SyncGitHubAsync()), Ui.Bar(Ui.Button("저장소 선택", async (_, _) => await SelectRepositoriesAsync(), true), history, hostHelp, Ui.Button("임시 파일 정리", (_, _) => ClearTemporaryFiles())), _host, _hostStatus);
        _tabs.TabPages.Add(_hostPage);
        _host.CellDoubleClick += (_, e) => { if (e.RowIndex >= 0) ShowHostHistory(); };
        _local.CellDoubleClick += (_, e) => { if (e.RowIndex >= 0) Launch(); };
        _local.KeyDown += (_, e) => { if (e.KeyCode == Keys.Enter) { e.Handled = true; e.SuppressKeyPress = true; Launch(); } };
        _catalog.SelectionChanged += (_, _) => ShowDetails();
        _local.AllowDrop = true;
        _local.DragEnter += (_, e) => e.Effect = e.Data?.GetDataPresent(DataFormats.FileDrop) == true ? DragDropEffects.Copy : DragDropEffects.None;
        _local.DragDrop += (_, e) =>
        {
            if (!_busy && e.Data?.GetData(DataFormats.FileDrop) is string[] paths)
                foreach (var path in paths) EditLocal(initialPath: path);
        };

        var statusStrip = new StatusStrip { BackColor = Color.White, ForeColor = Ui.Muted };
        _status.Spring = true;
        _status.TextAlign = ContentAlignment.MiddleLeft;
        statusStrip.Items.AddRange([_progress, _cancel, _status]);
        Controls.Add(shell);
        Controls.Add(statusStrip);
        var menu = new ContextMenuStrip();
        PopulateTrayMenu(menu);
        menu.Opening += (_, e) => { if (_settingsOpen) e.Cancel = true; else PopulateTrayMenu(menu); };
        _tray = new NotifyIcon { Icon = Icon, Text = Program.DisplayName, Visible = true, ContextMenuStrip = menu };
        _tray.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) ShowManager(); };
        _tray.BalloonTipClicked += async (_, _) => { if (_settingsOpen) return; if (_appBalloon) ShowAppUpdate(); else if (_managerUpdate != null) await InstallManagerUpdateAsync(); else ShowManager(); };
        FormClosing += (_, e) =>
        {
            if (_quitting || e.CloseReason == CloseReason.WindowsShutDown || e.CloseReason == CloseReason.TaskManagerClosing) return;
            e.Cancel = true;
            Hide();
        };
        Shown += async (_, _) =>
        {
            if (startInTray) Hide();
            await RunAsync("시작 중…", async _ => { LoadCatalogs(); await RestartHostAsync(); LoadCatalogs(); await RefreshInstalledAsync(); CleanupTemporaryFiles(false); });
            if (IsDisposed || _quitting) return;
            if (_state.Settings.AppAutoCheck && ActivePairing != null) await RefreshAsync(false);
            if (IsDisposed || _quitting) return;
            ShowManagerUpdateResult();
            if (_state.Settings.ManagerAutoCheck) await CheckManagerUpdateAsync(false);
        };
        _cacheTimer.Tick += async (_, _) =>
        {
            if (_busy || _settingsOpen || _checkingUpdates) return;
            CleanupTemporaryFiles(false);
            if (_state.Settings.AppAutoCheck && ActivePairing != null) await RefreshAsync(false);
        };
        _cacheTimer.Start();
        _managerTimer.Tick += async (_, _) => { if (!_settingsOpen && !_checkingUpdates && _state.Settings.ManagerAutoCheck) await CheckManagerUpdateAsync(false); };
        _managerTimer.Start();
        Render();
        ResumeLayout(true);
    }

    internal void PopulateTrayMenu(ContextMenuStrip menu)
    {
        foreach (var item in menu.Items.Cast<ToolStripItem>().ToArray()) item.Dispose();
        menu.Items.Clear();
        menu.Items.Add(new ToolStripMenuItem("최근 실행") { Enabled = false });
        var recent = _state.RecentPrograms;
        if (recent.Count == 0) menu.Items.Add(new ToolStripMenuItem("아직 실행한 프로그램이 없습니다") { Enabled = false });
        foreach (var program in recent)
        {
            var entry = new ToolStripMenuItem(program.Name.Replace("&", "&&"), null, (_, _) => Launch(program))
            {
                Tag = program.Id,
                Enabled = !_busy && File.Exists(program.Path),
                ToolTipText = File.Exists(program.Path) ? program.Path : "파일이 없습니다. 프로그램 목록에서 실행 경로를 확인하세요."
            };
            menu.Items.Add(entry);
        }
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(Program.DisplayName, null, (_, _) => ShowManager());
        menu.Items.Add("프로그램 목록", null, (_, _) => { _tabs.SelectedIndex = 0; ShowManager(); });
        if (UpdateCount > 0)
        {
            var updates = new ToolStripMenuItem("업데이트 " + UpdateCount + "개") { Enabled = !_busy && !_checkingManager && !_checkingUpdates };
            if (_managerUpdate is { } update)
                updates.DropDownItems.Add("Program Manager " + Program.Version + " → " + update.Release.Version + " · 업데이트 및 재시작", null, async (_, _) => await InstallManagerUpdateAsync());
            foreach (var appUpdate in _appUpdates)
                updates.DropDownItems.Add(appUpdate.Program.Name.Replace("&", "&&") + "  " + appUpdate.Program.InstalledVersion + " → " + appUpdate.Release.Version, null, (_, _) => ShowAppUpdate(appUpdate.App.Id));
            menu.Items.Add(updates);
        }
        menu.Items.Add(new ToolStripMenuItem(_checkingUpdates || _checkingManager ? "업데이트 확인 중…" : "업데이트 확인", null, async (_, _) => await CheckUpdatesAsync()) { Enabled = !_busy && !_checkingManager && !_checkingUpdates });
        menu.Items.Add("설정", null, async (_, _) => { ShowManager(); await SettingsAsync(); });
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("종료", null, async (_, _) => await QuitAsync());
    }

    private TabPage Page(string text, TextBox search, Button refresh, Control toolbar, Control body, Control? note = null)
    {
        var page = new TabPage(text) { BackColor = Color.White, Padding = new Padding(16) };
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, RowCount = note is null ? 3 : 4, ColumnCount = 1 };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        var searchLabel = Ui.Label("검색", 10, true);
        searchLabel.Margin = new Padding(0, 0, 12, 8);
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.Controls.Add(Ui.Bar(searchLabel, Ui.SearchField(search), refresh), 0, 0);
        search.TextChanged += (_, _) => Render();
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.Controls.Add(toolbar, 0, 1);
        if (note != null) { note.ForeColor = Ui.Muted; note.Margin = new Padding(0, 4, 0, 12); layout.RowStyles.Add(new RowStyle(SizeType.AutoSize)); layout.Controls.Add(note, 0, 2); }
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.Controls.Add(body, 0, note is null ? 2 : 3);
        page.Controls.Add(layout);
        return page;
    }

    private string TargetPlatform => _platform.SelectedIndex == 0 ? Platforms.Modern : Platforms.Legacy;
    private static T? Selected<T>(DataGridView grid) where T : class => grid.SelectedRows.Count > 0 ? grid.SelectedRows[0].Tag as T : null;
    private static bool Matches(string name, TextBox search) => name.IndexOf(search.Text.Trim(), StringComparison.CurrentCultureIgnoreCase) >= 0;

    private void LoadCatalogs()
    {
        _published = _state.Store.Read();
        var pair = ActivePairing;
        _fingerprint = pair?.Fingerprint ?? "";
        _remote = _state.Pairing is null && _state.Settings.HostEnabled ? _published : pair != null && _state.Cache.Fingerprint == pair.Fingerprint ? _state.Cache.Catalog : new Catalog();
    }

    private PairingInfo? ActivePairing => _state.Pairing ?? (_state.Settings.HostEnabled && _identity != null ? _identity.CreatePairing("127.0.0.1", _state.Settings.Port) : null);
    private int UpdateCount => _appUpdates.Count + (_managerUpdate is null ? 0 : 1);

    private void Render()
    {
        if (_state.Settings.HostEnabled && !_tabs.TabPages.Contains(_hostPage)) _tabs.TabPages.Add(_hostPage);
        else if (!_state.Settings.HostEnabled && _tabs.TabPages.Contains(_hostPage)) _tabs.TabPages.Remove(_hostPage);
        var localId = Selected<LocalProgram>(_local)?.Id;
        var catalogId = Selected<CatalogApp>(_catalog)?.Id;
        var hostId = Selected<CatalogApp>(_host)?.Id;
        _local.Rows.Clear();
        foreach (var item in _state.Settings.Programs.Where(p => Matches(p.Name, _localSearch)).OrderBy(p => p.Name))
        {
            var app = item.HostFingerprint == _fingerprint ? _remote.Apps.FirstOrDefault(a => a.Id == item.CatalogId) : null;
            var latest = app is null ? null : Platforms.Latest(app, Platforms.Current);
            var status = !File.Exists(item.Path) ? "경로 확인 필요" : latest is null ? "등록됨" : InstallStatus(item, latest);
            var row = _local.Rows[_local.Rows.Add(item.Name, item.InstalledVersion.Length > 0 ? item.InstalledVersion : "미확인", status, item.Path)];
            row.Tag = item;
            if (status == "업데이트 가능") row.DefaultCellStyle.ForeColor = Ui.Blue;
        }
        _catalog.Rows.Clear();
        foreach (var app in _remote.Apps.Where(a => Matches(a.Name, _catalogSearch)).OrderBy(a => a.Name))
        {
            var release = Platforms.Latest(app, TargetPlatform);
            var local = _state.FindInstalled(app.Id, _fingerprint);
            var row = _catalog.Rows[_catalog.Rows.Add(app.Name, local?.InstalledVersion ?? "—", ReleaseVersion(release), release is null ? "Windows 배포 대기" : InstallStatus(local, release), app.Description)];
            row.Tag = app;
        }
        _host.Rows.Clear();
        foreach (var app in _published.Apps.Where(a => Matches(a.Name, _hostSearch)).OrderBy(a => a.Name))
            _host.Rows[_host.Rows.Add(app.Name, app.GitHubRepository.Length > 0 ? app.GitHubRepository : app.Id, ReleaseVersion(Platforms.Latest(app, Platforms.Modern), "—"), ReleaseVersion(Platforms.Latest(app, Platforms.Legacy), "—"), app.Releases.Count)].Tag = app;
        RestoreSelection(_local, localId, x => ((LocalProgram)x).Id);
        RestoreSelection(_catalog, catalogId, x => ((CatalogApp)x).Id);
        RestoreSelection(_host, hostId, x => ((CatalogApp)x).Id);
        _appUpdates = _state.Settings.Programs.Where(p => p.HostFingerprint == _fingerprint)
            .Select(p => (Program: p, App: _remote.Apps.FirstOrDefault(a => a.Id == p.CatalogId)))
            .Where(p => p.App != null && Platforms.Latest(p.App, Platforms.Current) is AppRelease release && InstalledPrograms.IsUpdate(p.Program, release))
            .Select(p => (p.Program, App: p.App!, Release: Platforms.Latest(p.App!, Platforms.Current)!)).ToList();
        var updates = UpdateCount;
        if (_tray != null)
        {
            _tray.Icon = updates > 0 ? _appUpdateIcon : Icon;
            _tray.Text = Program.DisplayName + (updates > 0 ? " · 업데이트 " + updates + "개" : "");
        }
        _summary.Text = $"내 프로그램 {_state.Settings.Programs.Count}개   ·   업데이트 {updates}개   ·   {Platforms.Label(Platforms.Current)}   ·   {(_state.Settings.HostEnabled ? "호스트 + 클라이언트" : "클라이언트")}";
        _connection.Text = _state.Settings.HostEnabled && _state.Pairing is null ? "배포 접속 정보와 연결 코드: 설정 → 호스트 · 배포"
            : _fingerprint.Length == 0 ? "호스트 연결: 설정 → 클라이언트 · 연결"
            : _state.Cache.CheckedUtc == default ? "마지막 목록 확인: 확인 전 · 설정 → 클라이언트 · 연결에서 호스트를 확인할 수 있습니다."
            : $"마지막 목록 확인: {_state.Cache.CheckedUtc.LocalDateTime:g} · 설정 → 클라이언트 · 연결에서 호스트를 확인할 수 있습니다.";
        _receiveStatus.Text = _state.Pairing is PairingInfo connected ? $"받는 프로그램 · 호스트 {connected.Host}:{connected.Port} · 배포 앱 {_remote.Apps.Count}개\n이 목록은 설치 가능한 앱입니다. 설치하거나 ‘기존 설치 연결’을 해야 내 프로그램과 연결됩니다."
            : _state.Settings.HostEnabled ? $"이 PC에서 배포하는 앱 {_remote.Apps.Count}개 · 여기에서 이 PC에도 설치할 수 있습니다.\n다른 호스트의 목록을 받으려면 ‘연결 설정’을 선택하세요."
            : "다른 PC에서 프로그램 받기\n‘연결 설정’에서 호스트가 생성한 연결 코드를 등록하면 설치할 프로그램 목록이 표시됩니다.";
        if (_catalogWarning.Length > 0) _receiveStatus.Text += "\n" + _catalogWarning;
        ShowDetails();
    }

    private static void RestoreSelection(DataGridView grid, string? id, Func<object, string> getId)
    {
        if (grid.Rows.Count == 0) return;
        var row = grid.Rows.Cast<DataGridViewRow>().FirstOrDefault(r => r.Tag != null && getId(r.Tag) == id) ?? grid.Rows[0];
        grid.ClearSelection();
        grid.CurrentCell = row.Cells[0];
        row.Selected = true;
    }

    private static string InstallStatus(LocalProgram? local, AppRelease release)
    {
        if (release.IsArchive) return "ZIP 다운로드 가능";
        if (local is null) return "설치 가능";
        if (local.InstalledPlatform.Length > 0 && local.InstalledPlatform != release.Platform) return "다른 Windows용";
        if (!Version.TryParse(local.InstalledVersion, out _)) return "설치 버전 미확인";
        var compare = Platforms.Numeric(local.InstalledVersion).CompareTo(Platforms.Numeric(release.Version));
        return compare < 0 ? "업데이트 가능" : compare == 0 ? "최신" : "로컬 버전이 높음";
    }

    private static string ReleaseVersion(AppRelease? release, string missing = "배포본 없음") => release is null ? missing : release.Version + (release.IsPrerelease ? " · 시험판" : "");

    private void ShowDetails()
    {
        var app = Selected<CatalogApp>(_catalog);
        _details.Text = app is null ? _remote.Apps.Count == 0 && ActivePairing != null ? "호스트가 배포한 프로그램이 아직 없습니다. 호스트 PC의 ‘호스트 관리’에서 저장소를 선택하고 GitHub 동기화를 진행하세요." : "프로그램을 선택하면 설명과 변경 내역이 표시됩니다. 호스트 연결은 ‘설정 → 클라이언트 · 연결’에서 진행합니다." : Describe(app);
    }

    private static string Describe(CatalogApp app) => app.Name + "\r\n" + (app.GitHubRepository.Length > 0 ? "GitHub: " + app.GitHubRepository + "\r\n설치 파일과 설명은 요청할 때 호스트가 받아 전달합니다.\r\n" : "") + app.Description + "\r\n\r\n" + string.Join("\r\n\r\n", app.Releases.OrderByDescending(r => Platforms.Numeric(r.Version)).ThenBy(r => r.Platform).Select(r => $"v{r.Version}  ·  {Platforms.Label(r.Platform)}{(r.IsPrerelease ? "  ·  시험판" : "")}{(r.IsArchive ? "  ·  ZIP 다운로드" : "")}  ·  {r.PublishedUtc.LocalDateTime:yyyy-MM-dd}\r\n{r.Notes}\r\n{r.FileName}  ({r.Size / 1048576d:N1} MB)"));

    private void ShowHostHistory()
    {
        var app = Selected<CatalogApp>(_host);
        if (app is null || _busy) return;
        using var dialog = new Form();
        Ui.BeginForm(dialog);
        dialog.Text = app.Name + " · 설명 / 이력 · " + Program.DisplayName;
        dialog.ClientSize = new Size(720, 520);
        dialog.StartPosition = FormStartPosition.CenterParent;
        dialog.Padding = new Padding(16);
        dialog.BackColor = Color.White;
        dialog.Controls.Add(new TextBox { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, Text = Describe(app), BackColor = Color.White, BorderStyle = BorderStyle.None });
        dialog.ResumeLayout(true);
        dialog.ShowDialog(this);
    }

    private void EditLocal(LocalProgram? item = null, string? initialPath = null)
    {
        if (_busy) return;
        try
        {
            var result = Dialogs.EditLocal(this, item, initialPath: initialPath);
            if (result != null) SaveLocal(result);
        }
        catch (Exception ex) { ShowError(ex); }
    }

    private void SaveLocal(LocalProgram item)
    {
        _state.SaveProgram(item);
        Render();
    }

    private void Launch(LocalProgram? program = null)
    {
        var item = program ?? Selected<LocalProgram>(_local);
        if (_busy || item is null) return;
        try { _state.Launch(item); _status.Text = item.Name + " 실행 요청 완료"; }
        catch (Exception ex) { ShowError(ex); }
    }

    private void RemoveLocal()
    {
        var item = Selected<LocalProgram>(_local);
        if (item is null || _busy) return;
        if (MessageBox.Show(this, $"‘{item.Name}’을 관리 목록에서 제거할까요?\n설치된 프로그램과 바로가기 파일은 유지됩니다.", Program.DisplayName, MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
        try
        {
            var next = AppState.Clone(_state.Settings);
            next.Programs.RemoveAll(p => p.Id == item.Id);
            next.RecentProgramIds.RemoveAll(id => id.Equals(item.Id, StringComparison.OrdinalIgnoreCase));
            _state.CommitSettings(next);
            Render();
        }
        catch (Exception ex) { ShowError(ex); }
    }

    private Task<bool> RefreshLocalAsync() => RunAsync("이 PC의 설치 정보 확인 중…", async _ =>
    {
        await RefreshInstalledAsync();
        NotifyAppUpdates();
        _status.Text = $"내 프로그램 {_state.Settings.Programs.Count}개 설치 정보 확인 완료";
    });

    private async Task<bool> RefreshAsync(bool manual = true)
    {
        return await RunAsync("호스트에서 GitHub 최신 배포 목록 확인 중…", async token =>
        {
            _published = await Task.Run(() => _state.Store.Read(), token);
            var info = ActivePairing;
            if (info is null) { await RefreshInstalledAsync(); _status.Text = "호스트 미연결 · 설정 → 클라이언트 · 연결에서 호스트가 준 코드를 등록하세요."; return; }
            using var client = new CatalogClient(info);
            var catalog = await client.FetchCatalogAsync(token, refreshCatalog: true);
            _state.Cache = new CachedCatalog { Catalog = catalog, CheckedUtc = DateTimeOffset.UtcNow, Fingerprint = info.Fingerprint };
            _state.SaveCache();
            _remote = catalog;
            _catalogWarning = client.RefreshWarning;
            _published = _state.Store.Read();
            _fingerprint = info.Fingerprint;
            await RefreshInstalledAsync();
            NotifyAppUpdates();
            _status.Text = _catalogWarning.Length > 0 ? _catalogWarning : _remote.Apps.Count == 0 ? "호스트 연결 성공 · 배포 앱 0개. 호스트에서 저장소 선택을 확인하세요." : $"배포 목록 {_remote.Apps.Count}개 확인 완료";
        }, showErrors: manual);
    }

    private async Task RefreshInstalledAsync()
    {
        var programs = AppState.Clone(_state.Settings.Programs);
        var catalog = _remote;
        var fingerprint = _fingerprint;
        var detected = await Task.Run(() =>
        {
            var inventory = InstalledPrograms.Read();
            var results = new List<LocalProgram>();
            foreach (var program in programs)
            {
                var apps = catalog.Apps.Where(a => program.CatalogId.Length > 0 ? a.Id == program.CatalogId && program.HostFingerprint == fingerprint
                    : InstalledPrograms.Name(program.Name) == InstalledPrograms.Name(a.Name) || InstalledPrograms.Name(program.Name) == InstalledPrograms.Name(a.GitHubRepository.Split('/').Last())).ToArray();
                if (apps.Length != 1 || Platforms.Latest(apps[0], Platforms.Current) is null) continue;
                var found = inventory.Find(apps[0], program, out _);
                if (found is null) continue;
                InstalledPrograms.KeepConfirmedVersion(found, program);
                found.CatalogId = apps[0].Id; found.HostFingerprint = fingerprint; found.InstalledPlatform = Platforms.Current;
                // Preserve registered shortcuts and their launch arguments while the target is unchanged.
                if (InstalledPrograms.Executable(program.Path).Equals(InstalledPrograms.Executable(found.Path), StringComparison.OrdinalIgnoreCase)) found.Path = program.Path;
                if (System.Text.Json.JsonSerializer.Serialize(found) != System.Text.Json.JsonSerializer.Serialize(program)) results.Add(found);
            }
            return results;
        });
        foreach (var program in detected) _state.SaveProgram(program);
        Render();
    }

    private void ShowAppUpdate(string? id = null)
    {
        ShowManager();
        _platform.SelectedIndex = Platforms.Current == Platforms.Modern ? 0 : 1;
        _catalogSearch.Clear();
        _tabs.SelectedIndex = 1;
        id ??= _appUpdates.FirstOrDefault().App?.Id;
        foreach (DataGridViewRow row in _catalog.Rows)
            if (row.Tag is CatalogApp app && app.Id == id) { _catalog.CurrentCell = row.Cells[0]; row.Selected = true; break; }
        _status.Text = "설치 버전과 배포 버전을 확인한 뒤 ‘설치 / 업데이트’를 선택하세요.";
    }

    private void NotifyAppUpdates()
    {
        var key = _appUpdates.Count == 0 ? "" : Compat.Hash(System.Text.Encoding.UTF8.GetBytes(string.Join(";", _appUpdates
            .Select(u => u.Program.HostFingerprint + ":" + u.App.Id + ":" + u.Program.InstalledVersion + ":" + u.Release.Version).OrderBy(v => v, StringComparer.Ordinal))));
        if (key == _state.Settings.AppUpdateNotificationKey) return;
        var next = AppState.Clone(_state.Settings); next.AppUpdateNotificationKey = key; _state.CommitSettings(next);
        if (_appUpdates.Count == 0) return;
        _appBalloon = true;
        _tray.ShowBalloonTip(10000, "설치된 앱 업데이트 " + _appUpdates.Count + "개", "새 버전이 있는 앱: " + string.Join(", ", _appUpdates.Take(3).Select(u => u.Program.Name)) + "\n트레이의 ‘업데이트’ 메뉴에서 확인하세요.", ToolTipIcon.Info);
    }

    private async Task ConfigureGitHubAsync(CancellationToken token)
    {
        var api = await GitHubCredentials.CreateAsync(_state.Settings, token).ConfigureAwait(false);
        GitHubApi? old;
        lock (_githubLock)
        {
            if (_quitting || IsDisposed) { api.Dispose(); return; }
            old = _githubApi; _githubApi = api; _state.Store.GitHub = api;
        }
        old?.Dispose();
    }

    private async Task GitHubSettingsAsync(IWin32Window? owner = null)
    {
        if (_busy) return;
        var change = GitHubDialogs.Settings(owner ?? this, _state.Settings);
        if (change is null) return;
        await RunAsync("GitHub 설정 저장 중…", async token =>
        {
            var next = AppState.Clone(_state.Settings);
            next.GitHubOwner = change.Owner; next.UseGitHubCli = change.AuthMode == 0; next.CacheRetentionDays = change.RetentionDays;
            next.GitHubTokenProtected = change.AuthMode == 1 ? change.Token.Length > 0 ? Secrets.Protect(change.Token) : next.GitHubTokenProtected : "";
            _state.CommitSettings(next);
            await ConfigureGitHubAsync(token);
            _status.Text = "GitHub 설정을 저장했습니다. ‘저장소 선택’에서 배포할 프로그램을 고르세요.";
        });
    }

    private async Task SelectRepositoriesAsync()
    {
        if (_busy) return;
        if (!_state.Settings.HostEnabled) { _status.Text = "설정 → 일반에서 호스트 역할을 켜세요."; return; }
        await RunAsync("GitHub 저장소 목록을 가져오는 중…", async token =>
        {
            await ConfigureGitHubAsync(token);
            var account = _state.Settings.GitHubOwner;
            if (account.Length == 0) account = await _githubApi!.GetCurrentUserAsync(token);
            var repositories = await _githubApi!.ListRepositoriesAsync(account, token);
            var selected = GitHubDialogs.Sources(this, account, repositories, _state.Settings.GitHubRepositories, _state.Store.CheckGitHubRepositoryAsync);
            if (selected is null) { _status.Text = "저장소 선택을 취소했습니다."; return; }
            var previous = AppState.Clone(_state.Settings);
            var next = AppState.Clone(previous); next.GitHubOwner = account; next.GitHubRepositories = selected;
            _state.CommitSettings(next);
            GitHubSyncResult synced;
            try { synced = await _state.Store.RefreshGitHubAsync(selected, token, GitHubProgress()); }
            catch { _state.CommitSettings(previous); throw; }
            FinishGitHubSync(synced);
        });
    }

    private async Task SyncGitHubAsync()
    {
        if (_busy) return;
        if (!_state.Settings.HostEnabled) { _status.Text = "설정 → 일반에서 호스트 역할을 켜세요."; return; }
        if (_state.Settings.GitHubRepositories.Count == 0) { await SelectRepositoriesAsync(); return; }
        await RunAsync("GitHub Release 목록 동기화 중 · 설치 파일은 아직 받지 않습니다…", async token =>
        {
            await ConfigureGitHubAsync(token);
            var synced = await _state.Store.RefreshGitHubAsync(_state.Settings.GitHubRepositories, token, GitHubProgress());
            FinishGitHubSync(synced);
        });
    }

    private IProgress<GitHubSyncProgress> GitHubProgress() => new Progress<GitHubSyncProgress>(p =>
    {
        if (IsDisposed || !_busy) return;
        _progress.Style = ProgressBarStyle.Continuous;
        _progress.Value = p.Total == 0 ? 100 : Math.Max(0, Math.Min(100, p.Completed * 100 / p.Total));
        _status.Text = $"GitHub 동기화 {p.Completed}/{p.Total}개 처리" + (p.Repository.Length > 0 ? " · " + p.Repository + " 확인 완료" : "");
    });

    // A repository renamed on GitHub answers under its new name, and what is published for it is stored under that name.
    private void FollowRenamedRepositories(GitHubSyncResult result)
    {
        var next = AppState.Clone(_state.Settings);
        if (result.FollowRenames(next.GitHubRepositories)) _state.CommitSettings(next);
    }

    private void FinishGitHubSync(GitHubSyncResult result)
    {
        // Saving the new name can wait for the next sync; what was published is shown either way.
        try { FollowRenamedRepositories(result); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) { }
        _published = result.Catalog;
        LoadCatalogs(); Render();
        _progress.Style = ProgressBarStyle.Continuous; _progress.Value = 100;
        var failed = result.Checks.Count(c => c.App is null);
        _status.Text = $"GitHub 동기화 완료 · 성공 {result.Checks.Count - failed}개 · 확인 필요 {failed}개 · 설치 파일은 요청할 때 받습니다.";
        if (failed > 0) GitHubDialogs.ShowSyncResult(this, _status.Text, result);
    }

    private async Task OpenDocumentationAsync(bool host)
    {
        if (_busy) return;
        var selected = Selected<CatalogApp>(host ? _host : _catalog);
        if (selected is null) return;
        await RunAsync("호스트에서 오프라인 설명을 준비하는 중…", async token =>
        {
            string path;
            if (host)
            {
                var html = await _state.Store.FetchDocumentationAsync(selected.Id, token);
                Directory.CreateDirectory(_state.Documents);
                path = Path.Combine(_state.Documents, CatalogRules.Id(selected.Id) + ".html");
                File.WriteAllBytes(path, html);
            }
            else
            {
                using var client = new CatalogClient(ActivePairing ?? throw new InvalidOperationException("설정에서 호스트 연결 코드를 등록하세요."));
                var fresh = await client.FetchCatalogAsync(token);
                var app = fresh.Apps.SingleOrDefault(a => a.Id == selected.Id) ?? throw new InvalidDataException("배포 목록이 변경되어 선택한 프로그램을 찾을 수 없습니다. 목록을 새로고침한 후 다시 확인하세요.");
                path = await client.DownloadDocumentationAsync(app, _state.Documents, token);
            }
            Dialogs.ShowHtml(this, path);
            _status.Text = "오프라인 설명을 열었습니다. 이 페이지는 인터넷 없이 읽을 수 있습니다.";
        });
    }

    private void CleanupTemporaryFiles(bool all)
    {
        var age = all ? TimeSpan.Zero : TimeSpan.FromDays(_state.Settings.CacheRetentionDays);
        try
        {
            if (all) _state.Store.ClearCache(); else _state.Store.CleanupCache(age);
            if (all) _managerUpdater.Store.ClearCache(); else _managerUpdater.Store.CleanupCache(age);
            foreach (var directory in new[] { _state.Downloads, _state.Documents, _managerUpdater.Downloads })
            {
                if (!Directory.Exists(directory) || (File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0) continue;
                foreach (var path in Directory.GetFiles(directory))
                {
                    try
                    {
                        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0 || DateTime.UtcNow - File.GetLastWriteTimeUtc(path) < age) continue;
                        using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
                        File.Delete(path);
                    }
                    catch (IOException) { } catch (UnauthorizedAccessException) { }
                }
            }
        }
        catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private void ClearTemporaryFiles()
    {
        if (_busy) return;
        CleanupTemporaryFiles(true);
        _status.Text = "사용하지 않는 임시 파일을 정리했습니다. 필요한 파일은 다음 요청 때 다시 받습니다.";
    }

    private async Task LinkExistingAsync()
    {
        if (_busy) return;
        var app = Selected<CatalogApp>(_catalog);
        if (app is null) return;
        if (TargetPlatform != Platforms.Current) { _status.Text = "이 PC에 맞는 대상 Windows를 선택하세요."; return; }
        await RunAsync("설치된 프로그램을 찾고 있습니다…", async _ =>
        {
            var existing = _state.FindInstalled(app.Id, _fingerprint);
            var detection = await Task.Run(() => InstalledPrograms.Read().Detect(app, existing));
            if (detection.Program is LocalProgram found)
            {
                InstalledPrograms.KeepConfirmedVersion(found, existing);
                SaveDetected(found, app, _fingerprint);
                _status.Text = app.Name + " · 설치된 프로그램을 자동 연결했습니다.";
            }
            else
            {
                var result = Dialogs.EditLocal(this, detection.Suggestion ?? existing, app: app, fingerprint: _fingerprint, initialPath: detection.Suggestion is null && existing is null && detection.Folder.Length > 0 ? detection.Folder : null,
                    guidance: detection.Reason + " 실행 파일과 실제 설치 버전을 확인해 주세요. 버전을 모르면 비워 두세요.");
                if (result != null) { result.InstalledPlatform = Platforms.Current; SaveLocal(result); }
            }
            NotifyAppUpdates();
        });
    }

    internal void SaveDetected(LocalProgram found, CatalogApp app, string fingerprint)
    {
        var executable = InstalledPrograms.Executable(found.Path);
        var previous = _state.Settings.Programs.FirstOrDefault(p => p.Id == found.Id);
        var sameTarget = _state.Settings.Programs.Where(p => InstalledPrograms.Executable(p.Path).Equals(executable, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (previous is null && sameTarget.Length > 1) throw new InvalidDataException("같은 실행 파일의 등록 항목이 여러 개입니다. 기존 항목을 선택해 배포 프로그램과 연결해 주세요.");
        previous ??= sameTarget.SingleOrDefault();
        if (previous != null)
        {
            found.Id = previous.Id; found.Name = previous.Name;
            if (InstalledPrograms.Executable(previous.Path).Equals(executable, StringComparison.OrdinalIgnoreCase)) found.Path = previous.Path;
        }
        found.CatalogId = app.Id; found.HostFingerprint = fingerprint; found.InstalledPlatform = Platforms.Current;
        SaveLocal(found);
    }

    private async Task InstallAsync()
    {
        var selected = Selected<CatalogApp>(_catalog);
        if (_busy || selected is null) return;
        var release = Platforms.Latest(selected, TargetPlatform);
        if (release is null) { _status.Text = "선택한 Windows용 배포본이 없습니다."; return; }
        if (release.IsArchive)
        {
            var trial = release.IsPrerelease ? " · 시험판" : "";
            if (MessageBox.Show(this, $"{selected.Name} {release.Version}{trial}\n{Platforms.Label(release.Platform)} · {release.Size / 1048576d:N1} MB\n\n이 배포본은 ZIP 압축 파일입니다. Program Manager는 파일만 다운로드하며 자동으로 설치, 압축 해제 또는 ‘내 프로그램’ 등록을 하지 않습니다.\n\nWindows 다운로드 폴더에 저장할까요?", "ZIP 다운로드 · " + Program.DisplayName, MessageBoxButtons.OKCancel, MessageBoxIcon.Warning) != DialogResult.OK) return;
            await DownloadArchiveAsync(selected, release);
            return;
        }
        if (TargetPlatform != Platforms.Current) { _status.Text = "다른 Windows용 설치 파일입니다. 이 PC에 맞는 항목을 선택하세요."; return; }
        var old = _state.FindInstalled(selected.Id, _fingerprint);
        if (Version.TryParse(old?.InstalledVersion, out _) && Platforms.Numeric(old!.InstalledVersion) > Platforms.Numeric(release.Version))
        { _status.Text = "현재 설치 버전이 더 높습니다. 자동 다운그레이드는 진행하지 않습니다."; return; }
        if (MessageBox.Show(this, $"{selected.Name} {release.Version}\n{Platforms.Label(release.Platform)} · {release.Size / 1048576d:N1} MB\n\n{release.Notes}\n\n다운로드 후 관리자 권한으로 설치 프로그램을 실행할까요?", "설치 / 업데이트 · " + Program.DisplayName, MessageBoxButtons.OKCancel, MessageBoxIcon.Information) != DialogResult.OK) return;
        await RunAsync("호스트에서 설치 파일 준비 / 다운로드 중…", async token =>
        {
            var info = ActivePairing ?? throw new InvalidOperationException("호스트 연결이 필요합니다.");
            var installed = await Task.Run(() => InstalledPrograms.Read().Find(selected, old, out _));
            if (installed != null) InstalledPrograms.KeepConfirmedVersion(installed, old);
            if (installed != null && Version.TryParse(installed.InstalledVersion, out _) && Platforms.Numeric(installed.InstalledVersion) > Platforms.Numeric(release.Version))
                throw new InvalidOperationException("현재 설치된 버전이 배포 버전보다 높습니다. 다운그레이드는 진행하지 않습니다.");
            using var client = new CatalogClient(info);
            var fresh = await client.FetchCatalogAsync(token);
            var app = fresh.Apps.SingleOrDefault(a => a.Id == selected.Id);
            var verifiedRelease = app?.Releases.SingleOrDefault(r => r.Platform == release.Platform && Platforms.Numeric(r.Version) == Platforms.Numeric(release.Version));
            if (app is null || verifiedRelease is null || !SameInstaller(selected, release, app, verifiedRelease)) throw new InvalidDataException("배포 파일 정보가 변경되었습니다. 목록을 새로고침한 후 다시 확인하세요.");
            var package = await client.DownloadAsync(app, verifiedRelease, _state.Downloads, new Progress<int>(p => { if (!IsDisposed && _busy) { _progress.Style = ProgressBarStyle.Continuous; _progress.Value = Math.Max(0, Math.Min(100, p)); } }), token);
            token.ThrowIfCancellationRequested();
            _cancel.Visible = false;
            // Taken right before setup starts, so the uninstall records it writes stand out from everything already there.
            var evidence = await Task.Run(() => InstalledPrograms.Read().Evidence(verifiedRelease, package));
            _status.Text = "설치 프로그램 진행 중 · 관리자 권한 허용 후 설치 창에서 완료해 주세요.";
            using var process = StartInstaller(package);
            await Task.Run(() => process.WaitForExit());
            int exit = process.ExitCode;
            if (exit != 0 && exit != 3010) throw new InvalidOperationException($"설치 프로그램이 완료되지 않았습니다 (종료 코드 {exit}). 기존 설치 버전 기록을 유지합니다.");
            _status.Text = "설치 결과에서 실행 파일과 버전을 확인하고 있습니다…";
            var detection = new Detection();
            var confirmed = "";
            for (var attempt = 0; attempt < 6; attempt++)
            {
                detection = await Task.Run(() => InstalledPrograms.Read().Detect(app, installed ?? old, evidence));
                confirmed = InstalledPrograms.ConfirmedVersion(detection, verifiedRelease, exit);
                if (confirmed.Length > 0) break;
                if (attempt < 5) await Task.Delay(1000);
            }
            if (confirmed.Length > 0)
            {
                var found = detection.Program!;
                // Setup packaging can report another version than the release it was published as. What Windows reports
                // is kept as the baseline, so the recorded version is replaced only once that report changes.
                found.VersionConfirmed = !InstalledPrograms.SameVersion(found.InstalledVersion, confirmed);
                found.ReportedVersion = found.VersionConfirmed ? found.InstalledVersion : "";
                found.InstalledVersion = confirmed;
                SaveDetected(found, app, info.Fingerprint);
                _status.Text = app.Name + " " + confirmed + " · 내 프로그램에 자동 등록했습니다." + (exit == 3010 ? " · Windows 재시작 필요" : "");
            }
            else
            {
                ShowManager();
                var suggestion = detection.Program ?? detection.Suggestion;
                var guidance = detection.Fresh
                    ? detection.Reason + " 실행 파일을 확인해 주세요. 저장하면 " + verifiedRelease.Version + " 설치로 기록합니다."
                    : (detection.Reason.Length > 0 ? detection.Reason : "요청한 버전의 설치 완료를 확인하지 못했습니다. 설치가 취소되었거나 아직 진행 중일 수 있습니다.")
                        + " 실행 파일과 실제 설치 버전을 확인해 주세요. 설치를 끝까지 마쳤다면 설치된 버전은 " + verifiedRelease.Version + "입니다.";
                var result = Dialogs.EditLocal(this, suggestion ?? installed ?? old, app: app, release: detection.Fresh ? verifiedRelease : null, fingerprint: info.Fingerprint,
                    initialPath: suggestion is null && installed is null && old is null && detection.Folder.Length > 0 ? detection.Folder : null, guidance: guidance);
                if (result != null) { result.InstalledPlatform = Platforms.Current; SaveLocal(result); _status.Text = app.Name + " · 설치 확인 내용을 저장했습니다."; }
                else _status.Text = "자동 등록을 완료하지 못했습니다. 기존 기록은 유지됩니다. ‘기존 설치 연결’에서 다시 확인할 수 있습니다.";
            }
            NotifyAppUpdates();
        });
    }

    private async Task DownloadArchiveAsync(CatalogApp selected, AppRelease release, string? downloadsFolder = null)
    {
        await RunAsync("호스트에서 ZIP 파일 준비 / 다운로드 중…", async token =>
        {
            var info = ActivePairing ?? throw new InvalidOperationException("호스트 연결이 필요합니다.");
            using var client = new CatalogClient(info);
            var fresh = await client.FetchCatalogAsync(token);
            var app = fresh.Apps.SingleOrDefault(a => a.Id == selected.Id);
            var verifiedRelease = app?.Releases.SingleOrDefault(r => r.Platform == release.Platform && Platforms.Numeric(r.Version) == Platforms.Numeric(release.Version));
            if (app is null || verifiedRelease is null || !verifiedRelease.IsArchive || !SameInstaller(selected, release, app, verifiedRelease)) throw new InvalidDataException("배포 파일 정보가 변경되었습니다. 목록을 새로고침한 후 다시 확인하세요.");
            var downloads = Path.GetFullPath(downloadsFolder ?? ArchiveDownloads.DownloadsFolder());
            Directory.CreateDirectory(downloads);
            var staging = Path.Combine(downloads, ".program-manager-" + Guid.NewGuid().ToString("N") + ".tmp");
            Directory.CreateDirectory(staging);
            try
            {
                var package = await client.DownloadAsync(app, verifiedRelease, staging, new Progress<int>(p => { if (!IsDisposed && _busy) { _progress.Style = ProgressBarStyle.Continuous; _progress.Value = Math.Max(0, Math.Min(100, p)); } }), token);
                token.ThrowIfCancellationRequested();
                var destination = ArchiveDownloads.MoveVerified(package, verifiedRelease.FileName, downloads);
                _status.Text = "ZIP 파일을 다운로드했습니다 · " + destination;
            }
            finally { try { if (Directory.Exists(staging)) Directory.Delete(staging, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } }
        });
    }

    internal static ProcessStartInfo InstallerStartInfo(string package)
    {
        if (string.IsNullOrWhiteSpace(package) || package.Any(c => char.IsControl(c) || c == '"')
            || !(package.Length >= 3 && char.IsLetter(package[0]) && package[1] == ':' && (package[2] == '\\' || package[2] == '/')
                || package.StartsWith(@"\\", StringComparison.Ordinal)))
            throw new ArgumentException("설치 파일 경로가 올바르지 않습니다.", nameof(package));
        var full = Path.GetFullPath(package);
        var directory = Path.GetDirectoryName(full) ?? throw new ArgumentException("설치 파일 폴더를 확인할 수 없습니다.", nameof(package));
        var extension = Path.GetExtension(full);
        if (extension.Equals(".msi", StringComparison.OrdinalIgnoreCase))
            return new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "msiexec.exe"), "/i \"" + full + "\"")
            {
                UseShellExecute = true,
                Verb = "runas",
                WorkingDirectory = directory
            };
        if (!extension.Equals(".exe", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("EXE 또는 MSI 설치 파일만 실행할 수 있습니다.", nameof(package));
        return new ProcessStartInfo(full)
        {
            UseShellExecute = true,
            Verb = "runas",
            WorkingDirectory = directory
        };
    }

    internal static Process StartInstaller(string package, Func<ProcessStartInfo, Process?>? starter = null)
    {
        var start = InstallerStartInfo(package);
        try { return (starter != null ? starter(start) : Process.Start(start)) ?? throw new InvalidOperationException("설치 프로그램을 시작하지 못했습니다."); }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        { throw new InvalidOperationException("관리자 권한 실행이 취소되어 설치를 시작하지 않았습니다. 기존 설치 버전 기록을 유지합니다.", ex); }
    }

    internal static bool SameInstaller(CatalogApp selected, AppRelease release, CatalogApp current, AppRelease candidate) =>
        selected.Id == current.Id && selected.GitHubRepository == current.GitHubRepository
        && release.Platform == candidate.Platform && Platforms.Numeric(release.Version) == Platforms.Numeric(candidate.Version)
        && release.Size == candidate.Size && release.Sha256 == candidate.Sha256 && release.FileName == candidate.FileName
        && release.GitHubAssetId == candidate.GitHubAssetId && release.GitHubTag == candidate.GitHubTag && release.PublishedUtc == candidate.PublishedUtc
        && release.IsPrerelease == candidate.IsPrerelease;

    private async Task CheckUpdatesAsync()
    {
        if (_busy || _checkingManager || _checkingUpdates || _settingsOpen) return;
        _checkingUpdates = true;
        ShowManager();
        try
        {
            var hasHost = ActivePairing != null;
            var appsOk = !hasHost || await RefreshAsync();
            var managerOk = await CheckManagerUpdateAsync(true);
            if (!appsOk || !managerOk || _catalogWarning.Length > 0) _status.Text = "일부 업데이트를 확인하지 못했습니다. 배포 카탈로그의 안내와 연결 상태를 확인하세요.";
            else _status.Text = (hasHost ? "업데이트 확인 완료" : "Program Manager 확인 완료 · 설치된 앱 확인은 호스트 연결이 필요합니다.")
                + (UpdateCount > 0 ? $" · 업데이트 {UpdateCount}개: 트레이의 ‘업데이트’ 메뉴에서 선택하세요." : " · 새 업데이트 없음");
        }
        finally { _checkingUpdates = false; }
    }

    private async Task<bool> CheckManagerUpdateAsync(bool manual)
    {
        if (_busy || _checkingManager || IsDisposed) return false;
        _checkingManager = true;
        var pairing = _state.Settings.PairingProtected;
        try
        {
            if (manual) _status.Text = "Program Manager 새 버전을 확인하고 있습니다…";
            var update = await _managerUpdater.CheckAsync(_state.Pairing, Program.Version, manual, _managerLifetime.Token);
            if (IsDisposed || _quitting || pairing != _state.Settings.PairingProtected || (!manual && !_state.Settings.ManagerAutoCheck)) return false;
            _managerUpdate = update;
            if (update != null)
            {
                if (ManagerUpdater.ShouldNotify(update.Release.Version, _state.Settings.ManagerNotifiedVersion))
                {
                    var next = AppState.Clone(_state.Settings);
                    next.ManagerNotifiedVersion = update.Release.Version;
                    _state.CommitSettings(next);
                    _appBalloon = false;
                    _tray.ShowBalloonTip(10000, Program.DisplayName,
                        "새 버전 " + update.Release.Version + "이 있습니다. 트레이의 ‘업데이트’ 메뉴에서 Program Manager를 선택하세요.", ToolTipIcon.Info);
                }
                if (!_busy) _status.Text = "Program Manager " + update.Release.Version + " 업데이트 가능 · 트레이의 ‘업데이트’ 메뉴에서 선택";
            }
            Render();
            return true;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (manual && !IsDisposed) { _status.Text = "관리 프로그램 업데이트 확인 실패"; ShowError(ex); } }
        finally { _checkingManager = false; }
        return false;
    }

    private async Task InstallManagerUpdateAsync()
    {
        var update = _managerUpdate;
        if (_busy || _checkingManager || update is null || IsDisposed) return;
        ShowManager();
        if (!UpdateInstaller.IsInstalledApplication(AppContext.BaseDirectory))
        { ShowError(new InvalidOperationException("설치 프로그램으로 설치한 Program Manager에서 업데이트를 실행하세요.")); return; }
        if (MessageBox.Show(this, $"Program Manager {Program.Version} → {update.Release.Version}\n{Platforms.Label(update.Release.Platform)} · {update.Source}\n\n설치 파일을 받은 뒤 관리 프로그램을 종료하고 업데이트 후 다시 실행합니다. 등록한 프로그램과 설정은 유지됩니다.\n\n업데이트할까요?", Program.DisplayName, MessageBoxButtons.OKCancel, MessageBoxIcon.Information) != DialogResult.OK) return;
        var handedOff = false;
        await RunAsync("관리 프로그램 업데이트 다운로드 중…", async token =>
        {
            var path = await _managerUpdater.DownloadAsync(update, new Progress<int>(p =>
            {
                if (!IsDisposed && _busy) { _progress.Style = ProgressBarStyle.Continuous; _progress.Value = Math.Max(0, Math.Min(100, p)); }
            }), token);
            token.ThrowIfCancellationRequested();
            _cancel.Visible = false;
            _status.Text = "업데이트 설치 준비 중 · 잠시 후 다시 실행됩니다.";
            if (_server != null) await _server.StopAsync();
            try
            {
                UpdateInstaller.Start(path, update.Release.Sha256, update.Release.Version, AppContext.BaseDirectory, _state.Root, Process.GetCurrentProcess().Id);
                handedOff = true;
            }
            catch { await RestartHostAsync(); throw; }
        });
        if (handedOff) { _quitting = true; Close(); }
    }

    private void ShowManagerUpdateResult()
    {
        try
        {
            var result = UpdateInstaller.TakeResult(_state.Root);
            if (result is null) return;
            if (result.Status == "succeeded") _status.Text = "관리 프로그램 " + Program.Version + " 업데이트 완료";
            else
            {
                _status.Text = "이전 업데이트가 완료되지 않았습니다 · 현재 " + Program.Version;
                ShowManager();
                MessageBox.Show(this, _status.Text + "\n" + result.Message + "\n\n설치 로그: " + result.LogPath + "\n트레이 메뉴에서 새 버전을 확인하고 다시 시도할 수 있습니다.", Program.DisplayName, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }
        catch (Exception ex) { _status.Text = "업데이트 결과를 읽지 못했습니다: " + ex.Message; }
    }

    private Task SettingsAsync(string selectedTab = "general")
    {
        if (_busy || _settingsOpen) return Task.CompletedTask;
        _settingsOpen = true;
        try { Dialogs.Settings(this, _state, selectedTab, ApplySettingsAsync, () =>
        {
            if (_identity is null || _server is null) throw new InvalidOperationException("호스트가 실행 중이 아닙니다. 일반 탭에서 호스트 역할을 켜고 설정을 적용하세요.");
            return _identity.CreatePairing(_state.Settings.AdvertisedHost, _state.Settings.Port).Export();
        }, GitHubSettingsAsync); }
        finally { _settingsOpen = false; }
        return Task.CompletedTask;
    }

    private async Task ApplySettingsAsync(Dialogs.SettingsChange change, CancellationToken token)
    {
            if (_busy) throw new InvalidOperationException("진행 중인 작업이 끝난 뒤 설정을 적용하세요.");
            string protectedPairing = _state.Settings.PairingProtected;
            CachedCatalog? newCache = null;
            if (change.NewPairing.Length > 0)
            {
                var remote = await ConnectionSettings.CheckAsync(change.NewPairing, token);
                var info = PairingInfo.Parse(change.NewPairing);
                protectedPairing = Secrets.Protect(change.NewPairing);
                newCache = new CachedCatalog { Catalog = remote, CheckedUtc = DateTimeOffset.UtcNow, Fingerprint = info.Fingerprint };
            }
            if (change.Disconnect) protectedPairing = "";
            token.ThrowIfCancellationRequested();
            var previous = AppState.Clone(_state.Settings);
            var oldCache = _state.Cache;
            var next = AppState.Clone(_state.Settings);
            next.HostEnabled = change.HostEnabled; next.Port = change.Port; next.AdvertisedHost = change.Host; next.AutoStart = change.AutoStart; next.PairingProtected = protectedPairing;
            next.ManagerAutoCheck = change.ManagerAutoCheck;
            next.AppAutoCheck = change.AppAutoCheck;
            _managerUpdate = null;
            _state.CommitSettings(next);
            try
            {
                if (newCache != null) { _state.Cache = newCache; _state.SaveCache(); }
                if (newCache != null || change.Disconnect) _catalogWarning = "";
                if (next.HostEnabled != previous.HostEnabled || next.Port != previous.Port || next.AdvertisedHost != previous.AdvertisedHost || (next.HostEnabled && _server is null)) await RestartHostAsync();
                LoadCatalogs();
                await RefreshInstalledAsync();
                token.ThrowIfCancellationRequested();
            }
            catch
            {
                _state.CommitSettings(previous); _state.Cache = oldCache; _state.SaveCache();
                await RestartHostAsync();
                throw;
            }
            finally { LoadCatalogs(); Render(); }
            if (newCache != null) _tabs.SelectedIndex = 1;
            _status.Text = newCache is null ? "설정 적용 완료" : $"호스트 연결 저장 완료 · 배포 앱 {newCache.Catalog.Apps.Count}개를 불러왔습니다.";
    }

    private async Task RestartHostAsync()
    {
        if (_server != null) { await _server.StopAsync(); _server.Dispose(); _server = null; }
        if (!_state.Settings.HostEnabled) { _hostStatus.Text = "설정 → 일반에서 호스트 역할을 켜면 배포 목록을 관리할 수 있습니다."; return; }
        _identity ??= await Task.Run(() => HostIdentity.LoadOrCreate(Path.Combine(_state.Root, "identity")));
        string githubStatus = "";
        if (_state.Settings.GitHubRepositories.Count > 0)
        {
            try { await ConfigureGitHubAsync(CancellationToken.None); }
            catch (InvalidOperationException) { githubStatus = " · GitHub 로그인을 확인하세요. 보관된 파일은 계속 제공됩니다."; }
        }
        var server = new CatalogServer(_state.Store, _identity)
        {
            ManagerUpdates = _managerUpdater.Store,
            RefreshManagerUpdatesAsync = (force, token) => _managerUpdater.RefreshAsync(force, token),
            RefreshCatalogAsync = async token =>
            {
                var repositories = _state.Settings.GitHubRepositories;
                if (_state.Store.GitHub is null && repositories.Count > 0)
                    await ConfigureGitHubAsync(token).ConfigureAwait(false);
                var result = await _state.Store.RefreshGitHubAsync(repositories, token).ConfigureAwait(false);
                var failed = result.Checks.Count(c => c.App is null);
                try
                {
                    if (!IsDisposed && IsHandleCreated) BeginInvoke(new Action(() =>
                    {
                        if (IsDisposed) return;
                        // Saving the new name can wait for the next check; the list is shown either way.
                        try { FollowRenamedRepositories(result); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) { }
                        LoadCatalogs(); Render();
                    }));
                }
                catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException) { }
                return failed == 0 ? "" : $"GitHub 확인 실패 {failed}개 · 해당 앱은 이전 배포 정보를 유지했습니다. 호스트에서 GitHub 설정을 확인하세요.";
            }
        };
        try { await server.StartAsync(_state.Settings.Port); _server = server; }
        catch { server.Dispose(); _hostStatus.Text = "호스트 시작 실패 · 포트 사용 여부와 설정을 확인하세요."; throw; }
        _hostStatus.Text = $"다른 PC에 배포할 앱을 선택하고 새 버전을 동기화합니다.\n호스트 실행 중 · {_state.Settings.AdvertisedHost}:{_state.Settings.Port} · 주소·계정·연결 코드는 ‘설정 → 호스트 · 배포’에서 관리합니다.{githubStatus}";
    }

    private async Task<bool> RunAsync(string message, Func<CancellationToken, Task> work, bool showErrors = true)
    {
        if (_busy) return false;
        _busy = true;
        _tabs.Enabled = false;
        _operation = new CancellationTokenSource();
        _progress.Value = 0;
        _progress.Style = ProgressBarStyle.Marquee;
        _progress.Visible = _cancel.Visible = true;
        _status.Text = message;
        Exception? failure = null;
        try { await work(_operation.Token); if (!IsDisposed && _status.Text == message) _status.Text = "준비 완료"; return true; }
        catch (Exception) when (_operation.IsCancellationRequested) { if (!IsDisposed) _status.Text = "작업이 취소되었습니다."; }
        catch (Exception ex) { failure = ex; if (!IsDisposed) _status.Text = "작업 실패 · 기존 프로그램은 계속 실행할 수 있습니다."; }
        finally
        {
            _operation.Dispose(); _operation = null;
            _busy = false;
            if (!IsDisposed)
            {
                _tabs.Enabled = true;
                _progress.Visible = _cancel.Visible = false;
            }
        }
        if (failure != null && showErrors && !IsDisposed) ShowError(failure);
        return false;
    }

    private async Task QuitAsync()
    {
        if (_busy) { ShowManager(); _status.Text = "진행 중인 작업을 완료하거나 취소한 뒤 종료하세요."; return; }
        _quitting = true;
        if (_server != null) await _server.StopAsync();
        Close();
    }
    private void ShowError(Exception ex) => MessageBox.Show(this, ex.Message, Program.DisplayName, MessageBoxButtons.OK, MessageBoxIcon.Warning);
    private void ShowManager() { Show(); WindowState = FormWindowState.Normal; Activate(); }
    private void ShowHelp()
    {
        try
        {
            var sections = new[] { "launch", "client", "host" };
            var section = _tabs.SelectedIndex >= 0 && _tabs.SelectedIndex < sections.Length ? sections[_tabs.SelectedIndex] : "launch";
            Dialogs.ShowHtml(this, Path.Combine(AppContext.BaseDirectory, "guide.html"), section);
        }
        catch (Exception ex) { ShowError(ex); }
    }
    protected override void WndProc(ref Message m)
    {
        if ((uint)m.Msg == Program.ShowMessage) ShowManager();
        base.WndProc(ref m);
    }
    protected override void Dispose(bool disposing)
    {
        // Closing the window disposes it, and Program.Main disposes it once more when the message loop returns.
        if (disposing && !_disposed)
        {
            _disposed = true;
            _operation?.Cancel();
            _hostPage.Dispose();
            _managerTimer.Dispose();
            _managerLifetime.Cancel();
            _cacheTimer.Dispose();
            _tray.Visible = false;
            _tray.ContextMenuStrip?.Dispose();
            _tray.Dispose();
            _appUpdateIcon.Dispose();
            _server?.Dispose();
            _managerUpdater.Dispose();
            _managerLifetime.Dispose();
            _identity?.Dispose();
            GitHubApi? api;
            lock (_githubLock) { api = _githubApi; _githubApi = null; _state.Store.GitHub = null; }
            api?.Dispose();
        }
        base.Dispose(disposing);
        if (disposing) _ownedIcon?.Dispose();
    }
}
