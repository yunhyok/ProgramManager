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
    private readonly List<(LocalProgram Program, CatalogApp App, AppRelease Release)> _appUpdates = [];
    private bool _appBalloon;
    private readonly TableLayoutPanel _workspace = new() { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 5 };
    private readonly FlowLayoutPanel _icons = new() { Dock = DockStyle.Fill, AutoScroll = true, AccessibleName = "프로그램", AccessibleRole = AccessibleRole.List, AllowDrop = true, Margin = Padding.Empty };
    private readonly ContextMenuStrip _actions = new();
    private readonly TextBox _search = new() { Width = 220, AccessibleName = "프로그램 검색" };
    private readonly TextBox _hostSearch = new() { Width = 220, AccessibleName = "호스트 관리 검색" };
    private readonly ComboBox _platform = Ui.Choice(240);
    private readonly TextBox _details = new() { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, BorderStyle = BorderStyle.None, AccessibleName = "프로그램 설명과 버전 기록" };
    private readonly Label _heading = Ui.Label("프로그램 관리", 20, true);
    private readonly Label _summary = Ui.Label("", 10);
    private readonly Label _connection = Ui.Label("", 9);
    private readonly Label _notice = Ui.Label("", 9);
    private readonly FlowLayoutPanel _clientBar, _hostBar;
    private readonly Button _register, _switch, _primary, _more;
    private ProgramTile? _selected;
    private InstalledPrograms _inventory = new();
    private bool _showHost, _renderPending;
    private string _hostStatus = "호스트 기능을 켜면 다른 PC에 프로그램을 배포할 수 있습니다.";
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
    private string _catalogWarning = "";
    private CancellationTokenSource? _operation, _automatic;
    private Task _automaticTask = Task.CompletedTask;
    private bool _busy, _quitting, _settingsOpen, _disposed;

    public MainForm(AppState state, bool startInTray)
    {
        Ui.BeginForm(this);
        _state = state;
        _managerUpdater = new ManagerUpdater(state.Root);
        Text = Program.DisplayName;
        ForeColor = ProgramTile.Ink;
        BackColor = Color.FromArgb(32, 34, 38);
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
        _heading.Dock = DockStyle.Fill;
        _heading.ForeColor = ForeColor;
        header.Controls.Add(_heading, 0, 0);
        Button ActionButton(string text, EventHandler action, bool primary = false)
        {
            var button = Ui.Button(text, action, primary);
            button.BackColor = primary ? Color.FromArgb(56, 108, 176) : ProgramTile.PanelColor;
            button.ForeColor = ProgramTile.Ink;
            button.FlatAppearance.BorderColor = primary ? button.BackColor : Color.FromArgb(84, 92, 106);
            button.FlatAppearance.MouseOverBackColor = primary ? Color.FromArgb(64, 121, 192) : Color.FromArgb(61, 67, 77);
            button.FlatAppearance.MouseDownBackColor = Color.FromArgb(40, 79, 129);
            button.GotFocus += (_, _) => button.FlatAppearance.BorderColor = ProgramTile.Accent;
            button.LostFocus += (_, _) => button.FlatAppearance.BorderColor = primary ? button.BackColor : Color.FromArgb(84, 92, 106);
            return button;
        }
        _switch = ActionButton("호스트 관리", (_, _) => ShowPrograms(!_showHost));
        _register = ActionButton("+ 프로그램 등록", (_, _) => EditLocal(), true);
        var headerButtons = Ui.Bar(_register, _switch, ActionButton("설정", async (_, _) => await SettingsAsync()), ActionButton("도움말", (_, _) => ShowHelp()));
        headerButtons.WrapContents = false;
        headerButtons.Dock = DockStyle.None;
        headerButtons.Anchor = AnchorStyles.Top | AnchorStyles.Right;
        header.Controls.Add(headerButtons, 1, 0);
        _summary.Dock = _connection.Dock = _notice.Dock = DockStyle.Fill;
        _summary.ForeColor = _connection.ForeColor = _notice.ForeColor = ProgramTile.Muted;
        _connection.Margin = new Padding(0, 10, 0, 0);
        _notice.Margin = new Padding(4, 0, 0, 8);
        header.Controls.Add(_summary, 0, 1);
        header.SetColumnSpan(_summary, 2);
        shell.Controls.Add(header, 0, 0);
        shell.Controls.Add(_workspace, 0, 1);
        shell.Controls.Add(_connection, 0, 2);
        _cancel.Click += (_, _) => _operation?.Cancel();
        _platform.Items.AddRange([Platforms.Label(Platforms.Modern), Platforms.Label(Platforms.Legacy)]);
        _platform.AccessibleName = "대상 Windows";
        _platform.SelectedIndex = Platforms.Current == Platforms.Modern ? 0 : 1;
        _platform.SelectedIndexChanged += (_, _) => Render();
        _platform.BackColor = Color.FromArgb(29, 32, 37);
        _platform.ForeColor = ForeColor;
        _platform.FlatStyle = FlatStyle.Flat;

        Control Search(TextBox box)
        {
            var field = Ui.SearchField(box);
            box.ForeColor = ForeColor;
            field.BackColor = box.BackColor = _platform.BackColor;
            box.TextChanged += (_, _) => Render();
            return field;
        }
        Label SearchLabel()
        {
            var label = Ui.Label("검색", 10, true);
            label.ForeColor = ForeColor;
            return label;
        }
        _clientBar = Ui.Bar(SearchLabel(), Search(_search), _platform,
            ActionButton("새로고침", async (_, _) => await RefreshAsync()),
            ActionButton("연결 설정", async (_, _) => await SettingsAsync("client")));
        _hostBar = Ui.Bar(SearchLabel(), Search(_hostSearch), ActionButton("GitHub 동기화", async (_, _) => await SyncGitHubAsync()),
            ActionButton("저장소 선택", async (_, _) => await SelectRepositoriesAsync(), true),
            ActionButton("임시 파일 정리", (_, _) => ClearTemporaryFiles()));
        _workspace.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        _workspace.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        _workspace.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        _workspace.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        _workspace.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        _workspace.RowStyles.Add(new RowStyle(SizeType.Absolute, 112));
        _workspace.Controls.Add(_clientBar, 0, 0);
        _workspace.Controls.Add(_hostBar, 0, 1);
        _workspace.Controls.Add(_notice, 0, 2);
        _workspace.Controls.Add(_icons, 0, 3);

        var details = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, Padding = new Padding(14, 12, 6, 10), BackColor = ProgramTile.PanelColor, Margin = new Padding(4, 10, 4, 0) };
        details.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        details.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        details.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        _details.BackColor = details.BackColor;
        _details.ForeColor = ForeColor;
        details.Controls.Add(_details, 0, 0);
        _primary = ActionButton("실행", async (_, _) => await PrimaryAsync(), true);
        _more = ActionButton("작업 ▾", (sender, _) => { var button = (Button)sender!; _actions.Show(button, new Point(0, button.Height)); });
        var buttons = Ui.Bar(_primary, _more);
        buttons.WrapContents = false;
        buttons.Anchor = AnchorStyles.Right;
        buttons.Dock = DockStyle.None;
        details.Controls.Add(buttons, 1, 0);
        _workspace.Controls.Add(details, 0, 4);
        _actions.Opening += (_, e) =>
        {
            if (_actions.SourceControl is ProgramTile tile && tile.Parent == _icons && _selected != tile) SelectTile(tile);
            if (_busy || _settingsOpen || _selected == null) { e.Cancel = true; return; }
            PopulateActions();
            e.Cancel = false;
        };
        _actions.Closed += (_, _) =>
        {
            if (!_renderPending || _disposed) return;
            _renderPending = false;
            BeginInvoke(new Action(Render));
        };
        _icons.DragEnter += (_, e) => e.Effect = !_showHost && !_busy && e.Data?.GetDataPresent(DataFormats.FileDrop) == true ? DragDropEffects.Copy : DragDropEffects.None;
        _icons.DragDrop += (_, e) =>
        {
            if (!_showHost && !_busy && e.Data?.GetData(DataFormats.FileDrop) is string[] paths)
                foreach (var path in paths) EditLocal(initialPath: path);
        };

        var statusStrip = new StatusStrip { BackColor = ProgramTile.PanelColor, ForeColor = ProgramTile.Muted };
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
            _automaticTask = RefreshAutomaticallyAsync(startup: true);
            await _automaticTask;
            if (IsDisposed || _quitting) return;
            ShowManagerUpdateResult();
            if (_state.Settings.ManagerAutoCheck) await CheckManagerUpdateAsync(false);
        };
        _cacheTimer.Tick += (_, _) =>
        {
            if (_busy || _settingsOpen || _checkingUpdates || _automatic != null) return;
            _automaticTask = RefreshAutomaticallyAsync(startup: false);
        };
        _cacheTimer.Start();
        _managerTimer.Tick += async (_, _) => { if (!_settingsOpen && !_checkingUpdates && _state.Settings.ManagerAutoCheck) await CheckManagerUpdateAsync(false); };
        _managerTimer.Start();
        if (!_state.Settings.HostEnabled) LoadCatalogs();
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
        menu.Items.Add("프로그램 목록", null, (_, _) => { ShowPrograms(); ShowManager(); });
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

    private string TargetPlatform => _platform.SelectedIndex == 0 ? Platforms.Modern : Platforms.Legacy;

    private void LoadCatalogs(Catalog? published = null)
    {
        _published = _state.Settings.HostEnabled ? published ?? _state.Store.Read() : new Catalog();
        var pair = ActivePairing;
        _fingerprint = pair?.Fingerprint ?? "";
        _remote = _state.Pairing is null && _state.Settings.HostEnabled ? _published : pair != null && _state.Cache.Fingerprint == pair.Fingerprint ? _state.Cache.Catalog : new Catalog();
    }

    private PairingInfo? ActivePairing => _state.Pairing ?? (_state.Settings.HostEnabled && _identity != null ? _identity.CreatePairing("127.0.0.1", _state.Settings.Port) : null);
    private int UpdateCount => _appUpdates.Count + (_managerUpdate is null ? 0 : 1);

    private void ShowPrograms(bool host = false)
    {
        if (_showHost == host) return;
        _showHost = host && _state.Settings.HostEnabled;
        Render();
    }

    private void Render()
    {
        _showHost &= _state.Settings.HostEnabled;
        _switch.Visible = _state.Settings.HostEnabled;
        _register.Visible = !_showHost;
        _switch.Text = _showHost ? "프로그램으로 돌아가기" : "호스트 관리";
        _heading.Text = _showHost ? "호스트 관리" : "프로그램 관리";
        _clientBar.Visible = !_showHost;
        _hostBar.Visible = _showHost;

        var filter = (_showHost ? _hostSearch : _search).Text.Trim();
        bool Matches(string name) => name.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0;
        var programs = _state.Settings.Programs;
        var apps = _remote.Apps.ToDictionary(a => a.Id);
        var linked = new HashSet<string>();
        _appUpdates.Clear();
        var items = new List<(LocalProgram? Local, CatalogApp? App)>();
        foreach (var local in programs)
        {
            CatalogApp? app = null;
            if (local.HostFingerprint == _fingerprint && apps.TryGetValue(local.CatalogId, out app))
            {
                linked.Add(app.Id);
                if (Platforms.Latest(app, Platforms.Current) is AppRelease release && InstalledPrograms.IsUpdate(local, release, _inventory.Target(local.Path)))
                    _appUpdates.Add((local, app, release));
            }
            if (!_showHost && (Matches(local.Name) || app != null && Matches(app.Name))) items.Add((local, app));
        }
        foreach (var app in _showHost ? _published.Apps : _remote.Apps)
            if ((_showHost || !linked.Contains(app.Id)) && Matches(app.Name)) items.Add((null, app));

        // Keep a menu and its target stable until the user finishes the click.
        if (_actions.Visible) { _renderPending = true; return; }
        var previous = _selected;
        var hadFocus = _icons.ContainsFocus;
        _icons.SuspendLayout();
        static (bool, string) Key(LocalProgram? local, CatalogApp? app) => (local != null, local?.Id ?? app!.Id);
        var previousTiles = _icons.Controls.OfType<ProgramTile>().ToDictionary(t => Key(t.Local, t.App));
        var position = 0;
        foreach (var (local, app) in items.OrderBy(i => i.Local == null).ThenBy(i => i.Local?.Name ?? i.App!.Name))
        {
            var release = app == null ? null : Platforms.Latest(app, TargetPlatform);
            var target = local == null ? "" : _inventory.Target(local.Path);
            var update = local != null && _appUpdates.Any(u => u.Program == local);
            string caption;
            if (_showHost) caption = $"배포본 {app!.Releases.Count}개";
            else if (local == null) caption = release == null ? "배포 대기" : release.IsArchive ? "ZIP 다운로드" : InstallStatus(null, release);
            else if (target.Length == 0) caption = "경로 확인 필요";
            else if (update) caption = "업데이트 가능";
            else caption = local.InstalledVersion.Length > 0 ? "v" + local.InstalledVersion : "등록됨";
            var key = Key(local, app);
            if (previousTiles.TryGetValue(key, out var tile) && tile.Target == target)
                previousTiles.Remove(key);
            else
            {
                tile = new ProgramTile(target) { ContextMenuStrip = _actions };
                tile.GotFocus += (_, _) => SelectTile(tile);
                tile.DoubleClick += async (_, _) => { if (tile.Local != null && File.Exists(tile.Local.Path)) Launch(tile.Local); else await PrimaryAsync(); };
            }
            tile.Bind(local, app, update, caption, _showHost);
            if (tile.Parent == null) _icons.Controls.Add(tile);
            if (_icons.Controls[position] != tile) _icons.Controls.SetChildIndex(tile, position);
            position++;
        }
        foreach (var tile in previousTiles.Values) tile.Dispose();
        _icons.ResumeLayout(true);
        var tiles = _icons.Controls.OfType<ProgramTile>();
        var selected = tiles.FirstOrDefault(t => previous?.Local != null && t.Local?.Id == previous.Local.Id)
            ?? tiles.FirstOrDefault(t => previous?.App != null && t.App?.Id == previous.App.Id) ?? tiles.FirstOrDefault();
        SelectTile(selected);
        if (selected != null && selected != previous)
        {
            if (hadFocus) selected.Focus();
            _icons.ScrollControlIntoView(selected);
        }
        UpdateSummary();
    }

    private void UpdateSummary()
    {
        var updates = UpdateCount;
        if (_tray != null)
        {
            _tray.Icon = updates > 0 ? _appUpdateIcon : Icon;
            _tray.Text = Program.DisplayName + (updates > 0 ? " · 업데이트 " + updates + "개" : "");
        }
        _summary.Text = _showHost ? $"배포 프로그램 {_published.Apps.Count}개   ·   저장소 {_state.Settings.GitHubRepositories.Count}개"
            : $"등록 {_state.Settings.Programs.Count}개   ·   배포 {_remote.Apps.Count}개   ·   업데이트 {updates}개";
        _connection.Text = _state.Settings.HostEnabled && _state.Pairing is null ? "배포 접속 정보와 연결 코드  ·  설정 → 호스트 · 배포"
            : _fingerprint.Length == 0 ? "호스트 미연결  ·  ‘연결 설정’에서 호스트가 제공한 연결 코드를 등록하세요."
            : (_state.Pairing is { } pair ? $"호스트 {pair.Host}:{pair.Port}" : "호스트") + "   ·   " + (_state.Cache.CheckedUtc == default ? "목록 확인 전" : $"마지막 확인 {_state.Cache.CheckedUtc.LocalDateTime:g}");
        _notice.Text = _showHost ? _hostStatus : "두 번 클릭하여 실행 또는 설치   ·   오른쪽 클릭으로 작업 선택";
        if (!_showHost && _catalogWarning.Length > 0) _notice.Text += "\n" + _catalogWarning;
    }

    private void SelectTile(ProgramTile? tile)
    {
        if (_selected is { IsDisposed: false } && _selected != tile) { _selected.TabStop = false; _selected.Invalidate(); }
        _selected = tile;
        _more.Enabled = tile != null;
        if (tile == null)
        {
            _primary.Enabled = false;
            _primary.Text = _showHost ? "설명 / 이력" : "실행";
            _details.Text = (_showHost ? _hostSearch : _search).Text.Trim().Length > 0 ? "검색 결과가 없습니다."
                : _showHost ? "‘저장소 선택’에서 배포할 프로그램을 선택하세요."
                : "‘+ 프로그램 등록’으로 실행 파일이나 바로가기를 추가하세요. 호스트에 연결하면 설치할 수 있는 프로그램도 여기에 표시됩니다.";
            return;
        }
        tile.TabStop = true;
        tile.Invalidate();
        var app = tile.App;
        var local = tile.Local;
        var release = app == null ? null : Platforms.Latest(app, TargetPlatform);
        var launch = LaunchFirst(tile);
        _primary.Text = _showHost ? "설명 / 이력" : launch ? "실행"
            : app != null ? PackageAction(tile, release) : "편집";
        _primary.Enabled = _showHost || launch || app == null || CanInstall(local, release);
        var title = tile.Text;
        if (_showHost)
            title += "   ·   Win 10/11  " + ReleaseVersion(Platforms.Latest(app!, Platforms.Modern), "—") + "   ·   Win 7/8  " + ReleaseVersion(Platforms.Latest(app!, Platforms.Legacy), "—");
        else
        {
            if (local != null) title += "   ·   설치 " + (local.InstalledVersion.Length > 0 ? local.InstalledVersion : "버전 미확인");
            if (app != null) title += "   ·   배포 " + ReleaseVersion(release) + (release == null ? "" : "   ·   " + (local != null && tile.Target.Length == 0 ? tile.Caption : InstallStatus(local, release)));
        }
        _details.Text = title + (local == null ? "" : "\r\n" + (tile.Target.Length > 0 ? tile.Target : local.Path))
            + (app == null ? "" : "\r\n" + Describe(app));
    }

    private static bool CanInstall(LocalProgram? local, AppRelease? release) => release != null && (release.IsArchive ||
        release.Platform == Platforms.Current && (!Version.TryParse(local?.InstalledVersion, out _) || Platforms.Numeric(local!.InstalledVersion) <= Platforms.Numeric(release.Version)));

    private static string PackageAction(ProgramTile tile, AppRelease? release) => release?.IsArchive == true ? "ZIP 다운로드"
        : tile.Local == null ? "설치" : tile.HasUpdate && release?.Platform == Platforms.Current ? "업데이트" : "재설치";

    private bool LaunchFirst(ProgramTile tile) => tile.Local != null && File.Exists(tile.Local.Path) && !(tile.HasUpdate && TargetPlatform == Platforms.Current);

    private async Task PrimaryAsync()
    {
        if (_selected == null || _busy || _settingsOpen || !_primary.Enabled) return;
        if (_showHost) ShowHistory();
        else if (LaunchFirst(_selected)) Launch(_selected.Local!);
        else if (_selected.App == null) EditLocal(_selected.Local);
        else await InstallAsync();
    }

    private void PopulateActions()
    {
        foreach (var item in _actions.Items.Cast<ToolStripItem>().ToArray()) item.Dispose();
        var tile = _selected!;
        var local = tile.Local;
        var app = tile.App;
        if (local != null) _actions.Items.Add("실행", null, (_, _) => Launch(local)).Enabled = File.Exists(local.Path);
        if (app != null)
        {
            if (!_showHost)
            {
                var release = Platforms.Latest(app, TargetPlatform);
                _actions.Items.Add(PackageAction(tile, release), null, async (_, _) => await InstallAsync()).Enabled = CanInstall(local, release);
                _actions.Items.Add("기존 설치 연결", null, async (_, _) => await LinkExistingAsync()).Enabled = TargetPlatform == Platforms.Current;
            }
            _actions.Items.Add("설명 / 이력", null, (_, _) => ShowHistory());
            _actions.Items.Add("오프라인 설명", null, async (_, _) => await OpenDocumentationAsync(_showHost));
        }
        if (local != null)
        {
            _actions.Items.Add(new ToolStripSeparator());
            _actions.Items.Add("편집", null, (_, _) => EditLocal(local));
            _actions.Items.Add("설치 정보 새로고침", null, async (_, _) => await RefreshLocalAsync());
            _actions.Items.Add("목록에서 제거", null, (_, _) => RemoveLocal(local));
            _actions.Items.Add("프로그램 제거…", null, async (_, _) => await UninstallAsync(local));
        }
    }

    private static string InstallStatus(LocalProgram? local, AppRelease release)
    {
        if (release.IsArchive) return "ZIP 다운로드 가능";
        if (release.Platform != Platforms.Current) return "다른 Windows용";
        if (local is null) return "설치 가능";
        if (local.InstalledPlatform.Length > 0 && local.InstalledPlatform != release.Platform) return "다른 Windows용";
        if (!Version.TryParse(local.InstalledVersion, out _)) return "설치 버전 미확인";
        var compare = Platforms.Numeric(local.InstalledVersion).CompareTo(Platforms.Numeric(release.Version));
        return compare < 0 ? "업데이트 가능" : compare == 0 ? "최신" : "로컬 버전이 높음";
    }

    private static string ReleaseVersion(AppRelease? release, string missing = "배포본 없음") => release is null ? missing : release.Version + (release.IsPrerelease ? " · 시험판" : "");

    private static string Describe(CatalogApp app) => (app.GitHubRepository.Length > 0 ? "GitHub: " + app.GitHubRepository + "\r\n" : "") + app.Description + "\r\n\r\n" + string.Join("\r\n\r\n", app.Releases.OrderByDescending(r => Platforms.Numeric(r.Version)).ThenBy(r => r.Platform).Select(r => $"v{r.Version}  ·  {Platforms.Label(r.Platform)}{(r.IsPrerelease ? "  ·  시험판" : "")}{(r.IsArchive ? "  ·  ZIP 다운로드" : "")}  ·  {r.PublishedUtc.LocalDateTime:yyyy-MM-dd}\r\n{r.Notes}\r\n{r.FileName}  ({r.Size / 1048576d:N1} MB)"));

    private void ShowHistory()
    {
        var app = _selected?.App;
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
        _automatic?.Cancel();
        _state.SaveProgram(item);
        _inventory = new InstalledPrograms();
        Render();
    }

    private void Launch(LocalProgram item)
    {
        if (_busy) return;
        try { _state.Launch(item); _status.Text = item.Name + " 실행 요청 완료"; }
        catch (Exception ex) { ShowError(ex); }
    }

    private void RemoveLocal(LocalProgram item)
    {
        if (_busy) return;
        if (MessageBox.Show(this, $"‘{item.Name}’을 관리 목록에서 제거할까요?\n설치된 프로그램과 바로가기 파일은 유지됩니다.", Program.DisplayName, MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
        try { Forget(item); }
        catch (Exception ex) { ShowError(ex); }
    }

    private void Forget(LocalProgram item)
    {
        var next = AppState.Clone(_state.Settings);
        _automatic?.Cancel();
        next.Programs.RemoveAll(p => p.Id == item.Id);
        next.RecentProgramIds.RemoveAll(id => id.Equals(item.Id, StringComparison.OrdinalIgnoreCase));
        _state.CommitSettings(next);
        Render();
    }

    private Task<bool> UninstallAsync(LocalProgram local) => RunAsync("Windows 설치 정보 확인 중…", async token =>
    {
        var target = InstalledPrograms.Executable(local.Path);
        var entry = await Task.Run(() => InstalledPrograms.Read().RemovalEntry(local, target), token);
        token.ThrowIfCancellationRequested();
        _cancel.Visible = false;
        var command = entry == null ? null : InstalledPrograms.InteractiveUninstall(entry, target);
        var info = (entry?.Name ?? local.Name) + " " + entry?.Version + "\n" + (target.Length > 0 ? target : local.Path);
        var prompt = command == null ? "직접 제거할 설치를 확인하지 못했습니다. Windows의 ‘프로그램 및 기능’을 열까요?" : "이 PC에서 프로그램을 제거할까요?";
        if (MessageBox.Show(this, info + "\n\n" + prompt, "프로그램 제거 · " + Program.DisplayName, MessageBoxButtons.YesNo,
            MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
        { _status.Text = "프로그램 제거를 취소했습니다."; return; }

        _status.Text = "제거 창에서 작업을 완료하세요.";
        if (command == null)
        {
            var system = Environment.GetFolderPath(Environment.SpecialFolder.System);
            using var panel = Process.Start(new ProcessStartInfo(Path.Combine(system, "control.exe"), "\"" + Path.Combine(system, "appwiz.cpl") + "\"") { UseShellExecute = true });
            if (entry == null) { _status.Text = "Windows에서 제거한 뒤 필요하면 ‘목록에서 제거’를 선택하세요."; return; }
            if (MessageBox.Show(this, info + "\n\nWindows에서 제거를 완료한 뒤 확인을 누르세요.", "설치 정보 확인", MessageBoxButtons.OKCancel) != DialogResult.OK)
            { _status.Text = "제거 확인을 취소했습니다. 등록 정보는 유지됩니다."; return; }
        }
        else
        {
            try
            {
                using var process = Process.Start(command) ?? throw new InvalidOperationException("제거 프로그램을 시작하지 못했습니다.");
                await Task.Run(() => process.WaitForExit());
                if (process.ExitCode != 0) { _status.Text = $"제거가 완료되지 않았습니다 (종료 코드 {process.ExitCode}). 등록 정보는 유지됩니다."; return; }
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode == 1223) { _status.Text = "프로그램 제거를 취소했습니다."; return; }
        }
        for (var attempt = 0; attempt < 10; attempt++)
        {
            if (InstalledPrograms.Removed(entry!, target))
            {
                Forget(local);
                _status.Text = local.Name + " 제거 완료";
                return;
            }
            await Task.Delay(500);
        }
        _status.Text = "Windows 설치 기록 또는 파일이 남아 있어 등록 정보를 유지합니다.";
        Render();
    });

    private Task<bool> RefreshLocalAsync() => RunAsync("이 PC의 설치 정보 확인 중…", async token =>
    {
        await RefreshInstalledAsync(token);
        NotifyAppUpdates();
        _status.Text = $"프로그램 {_state.Settings.Programs.Count}개 설치 정보 확인 완료";
    });

    private async Task RefreshAutomaticallyAsync(bool startup)
    {
        using var cancel = new CancellationTokenSource();
        _automatic = cancel;
        var token = cancel.Token;
        var fetching = false;
        try
        {
            if (startup && _state.Settings.HostEnabled)
            {
                var published = await Task.Run(_state.Store.Read);
                if (IsDisposed || _quitting) return;
                await RestartHostAsync();
                if (IsDisposed || _quitting) return;
                LoadCatalogs(published);
                Render();
            }
            if (startup) await RefreshInstalledAsync(token);
            await Task.Run(() => CleanupTemporaryFiles(false), token);
            token.ThrowIfCancellationRequested();
            if (!_state.Settings.AppAutoCheck || ActivePairing is null) return;
            fetching = true;
            _status.Text = "호스트에서 새 배포 목록 확인 중…";
            await RefreshCatalogAsync(token);
        }
        catch (Exception) when (token.IsCancellationRequested)
        {
            if (!IsDisposed && !_busy && !_quitting && fetching) _status.Text = "자동 확인을 취소했습니다.";
        }
        catch (Exception ex)
        {
            if (IsDisposed || _quitting) return;
            _status.Text = "자동 확인 실패 · 기존 프로그램은 계속 실행할 수 있습니다.";
            if (startup && !fetching) ShowError(ex);
        }
        finally { _automatic = null; }
    }

    private Task StopAutomaticRefreshAsync()
    {
        _automatic?.Cancel();
        return _automaticTask;
    }

    private Task<bool> RefreshAsync() => RunAsync("호스트에서 GitHub 최신 배포 목록 확인 중…", RefreshCatalogAsync);

    private async Task RefreshCatalogAsync(CancellationToken token)
    {
        var info = ActivePairing;
        if (info is null) { await RefreshInstalledAsync(token); _status.Text = "호스트 미연결 · 설정 → 클라이언트 · 연결에서 호스트가 준 코드를 등록하세요."; return; }
        using var client = new CatalogClient(info);
        var catalog = await client.FetchCatalogAsync(token, refreshCatalog: true);
        token.ThrowIfCancellationRequested();
        _state.Cache = new CachedCatalog { Catalog = catalog, CheckedUtc = DateTimeOffset.UtcNow, Fingerprint = info.Fingerprint };
        await Task.Run(_state.SaveCache);
        token.ThrowIfCancellationRequested();
        _remote = catalog;
        _catalogWarning = client.RefreshWarning;
        _fingerprint = info.Fingerprint;
        await RefreshInstalledAsync(token);
        NotifyAppUpdates();
        _status.Text = _catalogWarning.Length > 0 ? _catalogWarning : _remote.Apps.Count == 0 ? "호스트 연결 성공 · 배포 앱 0개. 호스트에서 저장소 선택을 확인하세요." : $"배포 목록 {_remote.Apps.Count}개 확인 완료";
    }

    private async Task RefreshInstalledAsync(CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var programs = AppState.Clone(_state.Settings.Programs);
        var catalog = _remote;
        var fingerprint = _fingerprint;
        var metadata = new Dictionary<string, LocalProgram>();
        var moved = new List<LocalProgram>();
        var detected = await Task.Run(() =>
        {
            var inventory = programs.Count > 0 && catalog.Apps.Count > 0 ? InstalledPrograms.Read() : new InstalledPrograms();
            foreach (var program in programs)
            {
                token.ThrowIfCancellationRequested();
                var target = inventory.Target(program.Path);
                var apps = catalog.Apps.Where(a => program.CatalogId.Length > 0 ? a.Id == program.CatalogId && program.HostFingerprint == fingerprint
                    : InstalledPrograms.Name(program.Name) == InstalledPrograms.Name(a.Name) || InstalledPrograms.Name(program.Name) == InstalledPrograms.Name(a.GitHubRepository.Split('/').Last())).ToArray();
                if (apps.Length != 1 || Platforms.Latest(apps[0], Platforms.Current) is null) continue;
                var found = inventory.Find(apps[0], program, out _);
                if (found is null) continue;
                InstalledPrograms.KeepConfirmedVersion(found, program);
                found.CatalogId = apps[0].Id; found.HostFingerprint = fingerprint; found.InstalledPlatform = Platforms.Current;
                // Preserve registered shortcuts and their launch arguments while the target is unchanged.
                if (!target.Equals(inventory.Target(found.Path), StringComparison.OrdinalIgnoreCase)) { moved.Add(found); continue; }
                found.Path = program.Path;
                if (System.Text.Json.JsonSerializer.Serialize(found) == System.Text.Json.JsonSerializer.Serialize(program)) continue;
                AppState.ValidateLaunchPath(found.Path);
                metadata.Add(found.Id, found);
            }
            return inventory;
        }, token);
        token.ThrowIfCancellationRequested();
        _inventory = detected;
        if (metadata.Count > 0)
        {
            var next = AppState.Clone(_state.Settings);
            next.Programs = next.Programs.Select(p => metadata.TryGetValue(p.Id, out var updated) ? updated : p).ToList();
            _state.CommitSettings(next);
        }
        foreach (var program in moved) _state.SaveProgram(program);
        Render();
    }

    private void ShowAppUpdate(string? id = null)
    {
        ShowManager();
        _platform.SelectedIndex = Platforms.Current == Platforms.Modern ? 0 : 1;
        ShowPrograms();
        _search.Clear();
        id ??= _appUpdates.FirstOrDefault().App?.Id;
        var target = _icons.Controls.OfType<ProgramTile>().FirstOrDefault(t => t.App?.Id == id && t.HasUpdate)
            ?? _icons.Controls.OfType<ProgramTile>().FirstOrDefault(t => t.App?.Id == id);
        if (id == null || target == null) { _status.Text = "배포 목록에서 해당 프로그램을 찾을 수 없습니다."; return; }
        SelectTile(target);
        _icons.ScrollControlIntoView(target);
        target.Focus();
        _status.Text = "설치 버전과 배포 버전을 확인한 뒤 ‘업데이트’를 선택하세요.";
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
        LoadCatalogs(result.Catalog); Render();
        _progress.Style = ProgressBarStyle.Continuous; _progress.Value = 100;
        var failed = result.Checks.Count(c => c.App is null);
        _status.Text = $"GitHub 동기화 완료 · 성공 {result.Checks.Count - failed}개 · 확인 필요 {failed}개 · 설치 파일은 요청할 때 받습니다.";
        if (failed > 0) GitHubDialogs.ShowSyncResult(this, _status.Text, result);
    }

    private async Task OpenDocumentationAsync(bool host)
    {
        if (_busy) return;
        var selected = _selected?.App;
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
        var app = _selected?.App;
        if (app is null || _showHost) return;
        if (TargetPlatform != Platforms.Current) { _status.Text = "이 PC에 맞는 대상 Windows를 선택하세요."; return; }
        await RunAsync("설치된 프로그램을 찾고 있습니다…", async _ =>
        {
            var existing = _selected?.Local ?? _state.FindInstalled(app.Id, _fingerprint);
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
        var selected = _selected?.App;
        if (_busy || _showHost || selected is null) return;
        var release = Platforms.Latest(selected, TargetPlatform);
        if (release is null) { _status.Text = "선택한 Windows용 배포본이 없습니다."; return; }
        if (release.IsArchive)
        {
            var trial = release.IsPrerelease ? " · 시험판" : "";
            if (MessageBox.Show(this, $"{selected.Name} {release.Version}{trial}\n{Platforms.Label(release.Platform)} · {release.Size / 1048576d:N1} MB\n\n이 배포본은 ZIP 압축 파일입니다. Program Manager는 파일만 다운로드하며 자동으로 설치, 압축 해제 또는 실행 항목 등록을 하지 않습니다.\n\nWindows 다운로드 폴더에 저장할까요?", "ZIP 다운로드 · " + Program.DisplayName, MessageBoxButtons.OKCancel, MessageBoxIcon.Warning) != DialogResult.OK) return;
            await DownloadArchiveAsync(selected, release);
            return;
        }
        if (TargetPlatform != Platforms.Current) { _status.Text = "다른 Windows용 설치 파일입니다. 이 PC에 맞는 항목을 선택하세요."; return; }
        var old = _selected?.Local ?? _state.FindInstalled(selected.Id, _fingerprint);
        if (Version.TryParse(old?.InstalledVersion, out _) && Platforms.Numeric(old!.InstalledVersion) > Platforms.Numeric(release.Version))
        { _status.Text = "현재 설치 버전이 더 높습니다. 자동 다운그레이드는 진행하지 않습니다."; return; }
        var action = PackageAction(_selected!, release);
        if (MessageBox.Show(this, $"{selected.Name} {release.Version}\n{Platforms.Label(release.Platform)} · {release.Size / 1048576d:N1} MB\n\n{release.Notes}\n\n다운로드 후 관리자 권한으로 설치 프로그램을 실행할까요?", action + " · " + Program.DisplayName, MessageBoxButtons.OKCancel, MessageBoxIcon.Information) != DialogResult.OK) return;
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
                _status.Text = app.Name + " " + confirmed + " · 실행 항목을 자동 등록했습니다." + (exit == 3010 ? " · Windows 재시작 필요" : "");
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
            if (!appsOk || !managerOk || _catalogWarning.Length > 0) _status.Text = "일부 업데이트를 확인하지 못했습니다. 화면의 안내와 연결 상태를 확인하세요.";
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
            UpdateSummary();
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
            await StopAutomaticRefreshAsync();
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
            if (newCache != null) { ShowPrograms(); _search.Clear(); }
            _status.Text = newCache is null ? "설정 적용 완료" : $"호스트 연결 저장 완료 · 배포 앱 {newCache.Catalog.Apps.Count}개를 불러왔습니다.";
    }

    private async Task RestartHostAsync()
    {
        if (_server != null) { await _server.StopAsync(); _server.Dispose(); _server = null; }
        if (!_state.Settings.HostEnabled) { _hostStatus = "설정 → 일반에서 호스트 역할을 켜면 배포 목록을 관리할 수 있습니다."; return; }
        if (_identity is null)
        {
            var identity = await Task.Run(() => HostIdentity.LoadOrCreate(Path.Combine(_state.Root, "identity")));
            if (IsDisposed || _quitting) { identity.Dispose(); return; }
            _identity = identity;
        }
        string githubStatus = "";
        if (_state.Settings.GitHubRepositories.Count > 0)
        {
            try { await ConfigureGitHubAsync(CancellationToken.None); }
            catch (InvalidOperationException) { githubStatus = " · GitHub 로그인을 확인하세요. 보관된 파일은 계속 제공됩니다."; }
        }
        if (IsDisposed || _quitting) return;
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
                        LoadCatalogs(result.Catalog); Render();
                    }));
                }
                catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException) { }
                return failed == 0 ? "" : $"GitHub 확인 실패 {failed}개 · 해당 앱은 이전 배포 정보를 유지했습니다. 호스트에서 GitHub 설정을 확인하세요.";
            }
        };
        try { await server.StartAsync(_state.Settings.Port); _server = server; }
        catch { server.Dispose(); _hostStatus = "호스트 시작 실패 · 포트 사용 여부와 설정을 확인하세요."; throw; }
        _hostStatus = $"다른 PC에 배포할 앱을 선택하고 새 버전을 동기화합니다.\n호스트 실행 중 · {_state.Settings.AdvertisedHost}:{_state.Settings.Port} · 주소·계정·연결 코드는 ‘설정 → 호스트 · 배포’에서 관리합니다.{githubStatus}";
    }

    private async Task<bool> RunAsync(string message, Func<CancellationToken, Task> work, bool showErrors = true)
    {
        if (_busy) return false;
        _busy = true;
        _workspace.Enabled = _switch.Enabled = _register.Enabled = false;
        _operation = new CancellationTokenSource();
        _progress.Value = 0;
        _progress.Style = ProgressBarStyle.Marquee;
        _progress.Visible = _cancel.Visible = true;
        _status.Text = message;
        Exception? failure = null;
        try
        {
            await StopAutomaticRefreshAsync();
            _operation.Token.ThrowIfCancellationRequested();
            await work(_operation.Token);
            if (!IsDisposed && _status.Text == message) _status.Text = "준비 완료";
            return true;
        }
        catch (Exception) when (_operation.IsCancellationRequested) { if (!IsDisposed) _status.Text = "작업이 취소되었습니다."; }
        catch (Exception ex) { failure = ex; if (!IsDisposed) _status.Text = "작업 실패 · 기존 프로그램은 계속 실행할 수 있습니다."; }
        finally
        {
            _operation.Dispose(); _operation = null;
            _busy = false;
            if (!IsDisposed)
            {
                _workspace.Enabled = _switch.Enabled = _register.Enabled = true;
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
        await StopAutomaticRefreshAsync();
        if (_server != null) await _server.StopAsync();
        Close();
    }
    private void ShowError(Exception ex) => MessageBox.Show(this, ex.Message, Program.DisplayName, MessageBoxButtons.OK, MessageBoxIcon.Warning);
    private void ShowManager() { Show(); WindowState = FormWindowState.Normal; Activate(); }
    private void ShowHelp()
    {
        try
        {
            var section = _showHost ? "host" : "screens";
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
            _automatic?.Cancel();
            _actions.Dispose();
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
