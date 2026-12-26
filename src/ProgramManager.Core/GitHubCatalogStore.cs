using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ProgramManager.Core;

public sealed class PreparedPackage : IDisposable
{
    private Action? releaseLease;
    public Stream Content { get; }
    public AppRelease Release { get; }
    internal PreparedPackage(Stream content, AppRelease release, Action? releaseLease = null) { Content = content; Release = release; this.releaseLease = releaseLease; }
    public void Dispose() { try { Content.Dispose(); } finally { Interlocked.Exchange(ref releaseLease, null)?.Invoke(); } }
}

public sealed class GitHubRepositoryCheck
{
    public GitHubRepository Repository { get; set; } = new();
    public List<GitHubRelease>? Releases { get; set; }
    public CatalogApp? App { get; set; }
    public string Error { get; set; } = "";
}

public sealed class GitHubSyncResult
{
    public Catalog Catalog { get; set; } = new();
    public List<GitHubRepositoryCheck> Checks { get; set; } = [];
    /// <summary>Selected names that GitHub answered under another name in this sync, with the name it reported.</summary>
    public Dictionary<string, string> Renamed { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Gives each selection that GitHub answered under another name that name. What is published is stored under the reported name, so a
    /// selection that kept the old one would lose its publication as soon as a later check fails. A name that is selected as well is left alone.
    /// Returns whether a selection changed.
    /// </summary>
    public bool FollowRenames(List<GitHubSelection> selections)
    {
        var changed = false;
        foreach (var selection in selections)
        {
            if (!Renamed.TryGetValue(selection.Repository, out var name) || selections.Any(s => s.Repository.Equals(name, StringComparison.OrdinalIgnoreCase))) continue;
            selection.Repository = name;
            changed = true;
        }
        return changed;
    }
}

public sealed class GitHubSyncProgress
{
    public int Completed { get; set; }
    public int Total { get; set; }
    public string Repository { get; set; } = "";
}

public sealed partial class CatalogStore
{
    public GitHubApi? GitHub { get; set; }
    private readonly ConcurrentDictionary<string, SemaphoreSlim> cacheGates = new(StringComparer.Ordinal);
    private readonly object cacheLock = new();
    private readonly Dictionary<string, int> leases = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> downloads = new(StringComparer.OrdinalIgnoreCase);
    private string CacheRoot => Path.Combine(root, "temp");
    private readonly SemaphoreSlim syncGate = new(1, 1);

    public async Task<GitHubSyncResult> RefreshGitHubAsync(IEnumerable<GitHubSelection> selections, CancellationToken token = default, IProgress<GitHubSyncProgress>? progress = null)
    {
        await syncGate.WaitAsync(token).ConfigureAwait(false);
        try { return await RefreshGitHubCoreAsync(selections, token, progress).ConfigureAwait(false); }
        finally { syncGate.Release(); }
    }

    private async Task<GitHubSyncResult> RefreshGitHubCoreAsync(IEnumerable<GitHubSelection> selections, CancellationToken token, IProgress<GitHubSyncProgress>? progress)
    {
        var selected = selections.ToList();
        if (selected.Count > 200 || selected.Any(s => s is null) || selected.Select(s => GitHubApi.RepositoryName(s.Repository)).Distinct(StringComparer.OrdinalIgnoreCase).Count() != selected.Count)
            throw new InvalidDataException("배포 저장소는 중복 없이 최대 200개까지 선택할 수 있습니다.");
        var github = GitHub;
        if (selected.Count != 0 && github is null) throw new InvalidOperationException("호스트의 GitHub 연결을 먼저 설정하세요.");
        var checks = new List<GitHubRepositoryCheck>();
        token.ThrowIfCancellationRequested();
        progress?.Report(new GitHubSyncProgress { Total = selected.Count });
        foreach (var selection in selected)
        {
            token.ThrowIfCancellationRequested();
            var info = new GitHubRepository { FullName = selection.Repository };
            GitHubRepositoryCheck check;
            try
            {
                info = await github!.GetRepositoryAsync(selection.Repository, token).ConfigureAwait(false);
                check = await CheckGitHubRepositoryAsync(info, selection, token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ExpectedRepositoryFailure(ex, token)) { check = FailedRepository(info, ex); }
            checks.Add(check);
            progress?.Report(new GitHubSyncProgress { Completed = checks.Count, Total = selected.Count, Repository = selection.Repository });
        }
        token.ThrowIfCancellationRequested();
        using var writerLock = new FileStream(Path.Combine(root, ".publish.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var catalog = Read();
        var selectedNames = new HashSet<string>(selected.Select(s => s.Repository), StringComparer.OrdinalIgnoreCase);
        catalog.Apps.RemoveAll(a => a.GitHubRepository != "" && !selectedNames.Contains(a.GitHubRepository));
        // Explicitly disabling previews also removes cached previews when GitHub is unavailable.
        foreach (var selection in selected.Where(s => !s.IncludePrereleases))
            catalog.Apps.SingleOrDefault(a => a.GitHubRepository.Equals(selection.Repository, StringComparison.OrdinalIgnoreCase))?.Releases.RemoveAll(r => r.IsPrerelease);
        catalog.Apps.RemoveAll(a => a.Releases.Count == 0);
        var renamed = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < checks.Count; i++)
        {
            var app = checks[i].App;
            if (app is null) continue;
            var previous = catalog.Apps.SingleOrDefault(a => a.GitHubRepository.Equals(selected[i].Repository, StringComparison.OrdinalIgnoreCase));
            var conflict = catalog.Apps.Any(a => a != previous && (a.Id == app.Id || a.GitHubRepository.Equals(app.GitHubRepository, StringComparison.OrdinalIgnoreCase)));
            if (conflict || (previous is null && catalog.Apps.Count >= 200))
            {
                checks[i].App = null;
                checks[i].Error = conflict ? checks[i].Repository.FullName + ": 같은 저장소 또는 프로그램 ID가 이미 카탈로그에 있습니다. 중복 선택을 해제하세요." : checks[i].Repository.FullName + ": 카탈로그는 기존 직접 게시 프로그램을 포함해 최대 200개입니다. 다른 배포 선택을 해제하세요.";
                continue;
            }
            if (previous is null) catalog.Apps.Add(app);
            else catalog.Apps[catalog.Apps.IndexOf(previous)] = app;
            if (!app.GitHubRepository.Equals(selected[i].Repository, StringComparison.OrdinalIgnoreCase)) renamed[selected[i].Repository] = app.GitHubRepository;
        }
        CatalogRules.Validate(catalog);
        token.ThrowIfCancellationRequested();
        JsonFiles.Write(CatalogPath, catalog);
        return new GitHubSyncResult { Catalog = catalog, Checks = checks, Renamed = renamed };
    }

    public async Task<GitHubRepositoryCheck> CheckGitHubRepositoryAsync(GitHubRepository info, GitHubSelection selection, CancellationToken token = default)
    {
        var github = GitHub ?? throw new InvalidOperationException("호스트의 GitHub 연결을 먼저 설정하세요.");
        token.ThrowIfCancellationRequested();
        try
        {
            var releases = await github.GetReleasesAsync(selection.Repository, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            return EvaluateGitHubRepository(info, releases, selection);
        }
        catch (Exception ex) when (ExpectedRepositoryFailure(ex, token)) { return FailedRepository(info, ex); }
    }

    public static GitHubRepositoryCheck EvaluateGitHubRepository(GitHubRepository info, List<GitHubRelease> releases, GitHubSelection selection)
    {
        var check = new GitHubRepositoryCheck { Repository = info, Releases = releases };
        try
        {
            selection.Validate();
            GitHubApi.RepositoryName(info.FullName);
            if (releases is null || releases.Count > 100) throw new InvalidDataException("GitHub 릴리스 목록이 없거나 허용 개수를 넘습니다.");
            var repoName = info.FullName.Split('/')[1];
            var slug = Regex.Replace(repoName.ToLowerInvariant(), "[^a-z0-9-]", "-");
            var app = new CatalogApp { Id = "gh-" + slug.Substring(0, Math.Min(slug.Length, 48)) + "-" + Key(info.FullName.ToLowerInvariant()).Substring(0, 8), Name = repoName, Description = info.Description, GitHubRepository = info.FullName };
            var versions = new HashSet<string>(StringComparer.Ordinal);
            var eligible = releases.Where(r => !r.Draft && r.Version != "" && (selection.IncludePrereleases || !r.Prerelease))
                .OrderByDescending(r => CatalogRules.Version(r.Version)).ThenBy(r => r.Prerelease).ThenByDescending(r => r.PublishedUtc).Take(30).ToList();
            foreach (var release in eligible)
            {
                if (versions.Contains(release.Version + "/win10-x64") && versions.Contains(release.Version + "/win7")) continue;
                if (release.MetadataError != "") throw new InvalidDataException(release.MetadataError);
                foreach (var platform in new[] { "win10-x64", "win7" })
                {
                    var pattern = platform == "win7" ? selection.LegacyAssetPattern : selection.ModernAssetPattern;
                    if (versions.Contains(release.Version + "/" + platform)) continue;
                    var asset = SelectAsset(release, platform, pattern, info.FullName);
                    if (asset is null || !versions.Add(release.Version + "/" + platform)) continue;
                    var notes = release.Prerelease ? "시험판 · " + release.Tag + "\n" + release.Notes : release.Notes;
                    var notesLength = Math.Min(notes.Length, 30000);
                    if (notesLength > 0 && notesLength < notes.Length && char.IsHighSurrogate(notes[notesLength - 1])) notesLength--;
                    app.Releases.Add(new AppRelease { Platform = platform, Version = release.Version, Notes = notes.Substring(0, notesLength), FileName = asset.Name, Sha256 = asset.Sha256, Size = asset.Size, PublishedUtc = release.PublishedUtc, GitHubAssetId = asset.Id, GitHubTag = release.Tag, IsPrerelease = release.Prerelease });
                }
            }
            if (app.Releases.Count == 0) throw new InvalidDataException(info.FullName + ": " + UnavailableReason(releases, eligible, selection));
            if (selection.ModernAssetPattern != "" && app.Releases.All(r => r.Platform != "win10-x64")) throw new InvalidDataException(info.FullName + ": Windows 10/11 파일 패턴과 일치하는 EXE/MSI/ZIP이 없습니다.");
            if (selection.LegacyAssetPattern != "" && app.Releases.All(r => r.Platform != "win7")) throw new InvalidDataException(info.FullName + ": Windows 7 파일 패턴과 일치하는 EXE/MSI/ZIP이 없습니다.");
            CatalogRules.Validate(new Catalog { Apps = [app] });
            check.App = app;
        }
        catch (Exception ex) when (ex is InvalidDataException or RegexMatchTimeoutException or FormatException) { check.Error = ex.Message; }
        return check;
    }

    private static string UnavailableReason(List<GitHubRelease> releases, List<GitHubRelease> eligible, GitHubSelection selection)
    {
        if (releases.Count == 0) return "GitHub Release가 없습니다. EXE/MSI/ZIP을 첨부한 릴리스를 게시하세요.";
        var published = releases.Where(r => !r.Draft).ToList();
        if (published.Count == 0) return "초안(Draft) 릴리스만 있습니다. 릴리스를 게시해야 배포할 수 있습니다.";
        var versioned = published.Where(r => r.Version != "").ToList();
        if (versioned.Count == 0) return "지원하는 버전 태그가 없습니다. v1.2.3 또는 v1.2.3-rc.1 형식을 사용하세요. 확인한 태그: " + string.Join(", ", published.Take(3).Select(r => r.Tag));
        if (eligible.Count == 0) return "시험판이 제외되어 있습니다. ‘시험판 포함’을 체크하면 다시 판정합니다. 확인한 태그: " + string.Join(", ", versioned.Take(3).Select(r => r.Tag));
        var assets = eligible.SelectMany(r => r.Assets).ToList();
        if (assets.Count == 0)
        {
            var other = eligible.SelectMany(r => r.OtherAssetNames).Distinct().ToList();
            return other.Count == 0 ? "릴리스에 첨부된 배포 파일이 없습니다. GitHub의 자동 생성 소스 압축 파일은 배포 파일로 취급하지 않습니다."
                : "지원하는 EXE/MSI/ZIP이 없습니다. 첨부 파일: " + string.Join(", ", other.Take(4));
        }
        var names = string.Join(", ", assets.Select(a => a.Name).Distinct().Take(4));
        if (selection.ModernAssetPattern != "" || selection.LegacyAssetPattern != "") return "파일 패턴과 일치하는 배포 파일이 없습니다. 패턴을 확인하세요. 확인한 EXE/MSI/ZIP: " + names;
        return "자동 선택할 Windows 배포 파일이 없습니다. Setup/Install EXE, MSI 또는 ZIP인지, 대상 아키텍처가 맞는지 확인한 뒤 파일 패턴을 지정하세요. 확인한 파일: " + names;
    }

    private static bool ExpectedRepositoryFailure(Exception ex, CancellationToken token) => !token.IsCancellationRequested && ex is HttpRequestException or IOException or InvalidDataException or JsonException or FormatException or RegexMatchTimeoutException or OperationCanceledException;
    private static GitHubRepositoryCheck FailedRepository(GitHubRepository info, Exception ex) => new() { Repository = info, Error = ex is OperationCanceledException ? info.FullName + ": GitHub 응답 시간이 초과되었습니다. 다시 확인하세요." : ex.Message };

    private static GitHubAsset? SelectAsset(GitHubRelease release, string platform, string pattern, string repository)
    {
        var assets = release.Assets.Where(a =>
        {
            if (pattern != "") return Regex.IsMatch(a.Name, "\\A" + Regex.Escape(pattern).Replace("\\*", ".*").Replace("\\?", ".") + "\\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
            var name = a.Name.ToLowerInvariant();
            if (!name.Contains("setup") && !name.Contains("install") && !name.EndsWith(".msi", StringComparison.Ordinal) && !name.EndsWith(".zip", StringComparison.Ordinal)) return false;
            if (Regex.IsMatch(name, "(?:^|[-_.])(linux|darwin|macos|osx|android)(?:[-_.]|$)")) return false;
            if (Regex.IsMatch(name, "(?:^|[-_.])(arm64|aarch64|arm)(?:[-_.]|$)")) return false;
            if (platform != "win7" && Regex.IsMatch(name, "(?:^|[-_.])(x86|win32)(?:[-_.]|$)")) return false;
            var modern = Regex.IsMatch(name, "win(?:dows)?[-_.]?(?:10|11)", RegexOptions.CultureInvariant);
            var legacy = Regex.IsMatch(name, "win(?:dows)?[-_.]?7|legacy", RegexOptions.CultureInvariant)
                || !modern && Regex.IsMatch(name, "net[-_.]?4[._-]?[0-9]", RegexOptions.CultureInvariant);
            return platform == "win7" ? legacy : modern || !legacy;
        }).ToList();
        // Prefer a setup when both formats are published; an explicit pattern can select the ZIP.
        if (pattern == "" && assets.Any(a => !a.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))) assets.RemoveAll(a => a.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase));
        if (assets.Count > 1) throw new InvalidDataException(repository + " " + release.Tag + " (" + platform + "): 배포 파일 후보가 여러 개입니다 (" + string.Join(", ", assets.Select(a => a.Name)) + "). 저장소 선택에서 파일 패턴을 지정하세요.");
        return assets.SingleOrDefault();
    }

    public async Task<PreparedPackage> PreparePackageAsync(string id, string version, string platform = "win10-x64", CancellationToken token = default)
    {
        var app = FindApp(id);
        var normalized = CatalogRules.NormalizeVersion(version);
        CatalogRules.Platform(platform);
        var release = app.Releases.SingleOrDefault(r => CatalogRules.Version(r.Version) == CatalogRules.Version(normalized) && r.Platform == platform) ?? throw new FileNotFoundException("버전이 없습니다.");
        if (app.GitHubRepository == "") return new PreparedPackage(new FileStream(GetPackagePath(id, version, platform), FileMode.Open, FileAccess.Read, FileShare.Read), release);
        var key = Key(app.GitHubRepository.ToLowerInvariant() + "/" + release.GitHubAssetId + "/" + release.Size + "/" + release.Sha256);
        var path = Path.Combine(CacheRoot, key + Path.GetExtension(release.FileName).ToLowerInvariant());
        var gate = cacheGates.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            EnsureCache();
            var hash = "";
            var hasCached = false;
            lock (cacheLock)
            {
                downloads.Add(path);
                if (File.Exists(path) && File.Exists(path + ".sha256"))
                {
                    RejectLink(path); RejectLink(path + ".sha256");
                    hasCached = true;
                }
            }
            if (hasCached)
            {
                // gate serializes this key and downloads protects path from CleanupCache; hash outside cacheLock.
                using (var cached = File.OpenRead(path)) hash = cached.Length == release.Size ? Compat.Hash(cached, token) : "";
                var recorded = new FileInfo(path + ".sha256").Length == 64 ? File.ReadAllText(path + ".sha256") : "";
                if (hash == "" || !hash.Equals(recorded, StringComparison.OrdinalIgnoreCase) || (release.Sha256 != "" && !hash.Equals(release.Sha256, StringComparison.OrdinalIgnoreCase)))
                {
                    lock (cacheLock)
                    {
                        if (leases.ContainsKey(path)) throw new InvalidDataException("사용 중인 캐시 파일이 변경되었습니다. 전송 완료 후 다시 시도하세요.");
                        File.Delete(path); File.Delete(path + ".sha256");
                    }
                    hash = "";
                }
            }
            if (hash == "")
            {
                var temporary = path + ".part";
                try
                {
                    var github = GitHub ?? throw new InvalidOperationException("캐시에 없는 설치 파일을 받으려면 호스트에서 GitHub에 연결해야 합니다.");
                    RejectLink(temporary);
                    using (var output = new FileStream(temporary, FileMode.Create, FileAccess.ReadWrite, FileShare.None, 81920, true))
                    {
                        await github.DownloadAssetAsync(app.GitHubRepository, release.GitHubAssetId, output, release.Size, token).ConfigureAwait(false);
                        await output.FlushAsync(token).ConfigureAwait(false); output.Flush(true); output.Position = 0;
                        hash = Compat.Hash(output, token);
                        if (release.Sha256 != "" && !hash.Equals(release.Sha256, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("GitHub 설치 파일 SHA-256 검증에 실패했습니다.");
                    }
                    token.ThrowIfCancellationRequested();
                    lock (cacheLock)
                    {
                        RejectLink(path); RejectLink(path + ".sha256");
                        Compat.Replace(temporary, path);
                        File.WriteAllText(path + ".sha256", hash, new UTF8Encoding(false));
                    }
                }
                finally { lock (cacheLock) { Compat.TryDelete(temporary); } }
            }
            lock (cacheLock)
            {
                release.Sha256 = hash;
                if (!leases.ContainsKey(path))
                {
                    try { File.SetLastWriteTimeUtc(path, DateTime.UtcNow); File.SetLastWriteTimeUtc(path + ".sha256", DateTime.UtcNow); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                }
                var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, true);
                leases.TryGetValue(path, out var count); leases[path] = count + 1;
                return new PreparedPackage(stream, release, () => { lock (cacheLock) { if (--leases[path] == 0) leases.Remove(path); } });
            }
        }
        finally { lock (cacheLock) downloads.Remove(path); gate.Release(); }
    }

    public async Task<byte[]> FetchDocumentationAsync(string id, CancellationToken token = default)
    {
        var app = FindApp(id);
        var key = Key("docs-v2/" + JsonSerializer.Serialize(app, JsonFiles.Options));
        var path = Path.Combine(CacheRoot, key + ".html");
        var temporary = path + ".part";
        var gate = cacheGates.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            EnsureCache();
            lock (cacheLock)
            {
                if (File.Exists(path))
                {
                    RejectLink(path);
                    if (new FileInfo(path).Length > CatalogRules.MaxDocumentationBytes) throw new InvalidDataException("캐시된 설명 파일이 너무 큽니다.");
                    var cached = File.ReadAllBytes(path);
                    try { File.SetLastWriteTimeUtc(path, DateTime.UtcNow); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                    return cached;
                }
                downloads.Add(path);
            }
            var readme = app.GitHubRepository == "" ? app.Description : await (GitHub ?? throw new InvalidOperationException("설명 파일을 받으려면 호스트에서 GitHub에 연결해야 합니다.")).GetReadmeAsync(app.GitHubRepository, token).ConfigureAwait(false);
            var bytes = RenderDocumentation(app, readme);
            if (bytes.Length > CatalogRules.MaxDocumentationBytes) throw new InvalidDataException("설명 페이지가 허용 크기를 넘습니다.");
            token.ThrowIfCancellationRequested();
            lock (cacheLock)
            {
                RejectLink(path); RejectLink(temporary);
                File.WriteAllBytes(temporary, bytes); Compat.Replace(temporary, path);
            }
            return bytes;
        }
        finally { lock (cacheLock) { downloads.Remove(path); Compat.TryDelete(temporary); } gate.Release(); }
    }

    public void CleanupCache(TimeSpan maxIdle)
    {
        if (maxIdle < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(maxIdle));
        lock (cacheLock)
        {
            if (!Directory.Exists(CacheRoot)) return;
            RejectLink(CacheRoot);
            var cutoff = DateTime.UtcNow - maxIdle;
            foreach (var path in Directory.GetFiles(CacheRoot))
            {
                if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0 || File.GetLastWriteTimeUtc(path) > cutoff) continue;
                if (leases.Keys.Any(active => string.Equals(path, active, StringComparison.OrdinalIgnoreCase) || path.StartsWith(active + ".", StringComparison.OrdinalIgnoreCase)) || downloads.Any(active => string.Equals(path, active, StringComparison.OrdinalIgnoreCase) || path.StartsWith(active + ".", StringComparison.OrdinalIgnoreCase))) continue;
                try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        }
    }
    public void ClearCache() => CleanupCache(TimeSpan.Zero);
    private CatalogApp FindApp(string id) { CatalogRules.Id(id); return Read().Apps.SingleOrDefault(a => a.Id == id) ?? throw new FileNotFoundException("프로그램이 없습니다."); }
    private void EnsureCache() { lock (cacheLock) { Directory.CreateDirectory(CacheRoot); RejectLink(CacheRoot); } }
    private static void RejectLink(string path) { if ((File.Exists(path) || Directory.Exists(path)) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new IOException("캐시 폴더와 파일에는 연결 경로를 사용할 수 없습니다."); }
    private static string Key(string value) => Compat.Hash(Encoding.UTF8.GetBytes(value)).ToLowerInvariant();

    private static byte[] RenderDocumentation(CatalogApp app, string readme)
    {
        var html = new StringBuilder("<!doctype html><html lang=\"ko\"><head><meta charset=\"utf-8\"><meta http-equiv=\"X-UA-Compatible\" content=\"IE=edge\"><meta http-equiv=\"Content-Security-Policy\" content=\"default-src 'none'; style-src 'unsafe-inline'; base-uri 'none'; form-action 'none'\"><meta name=\"viewport\" content=\"width=device-width,initial-scale=1\"><title>");
        html.Append(WebUtility.HtmlEncode(app.Name)).Append(" — 프로그램 설명</title><style>body{margin:0;font:16px/1.7 'Malgun Gothic',sans-serif;color:#203047}.document{box-sizing:border-box;max-width:960px;margin:40px auto;padding:0 24px;word-wrap:break-word}h1,h2,h3{line-height:1.35}h2{margin-top:2em;border-bottom:1px solid #ccd5e0;padding-bottom:.4em}pre{white-space:pre-wrap;overflow-wrap:anywhere;background:#f3f6fa;padding:16px;border-radius:6px}p{overflow-wrap:anywhere}.meta{color:#52647c}li{overflow-wrap:anywhere}table{border-collapse:collapse;width:100%;margin:16px 0}th,td{border:1px solid #ccd5e0;padding:8px;text-align:left}th{background:#f3f6fa}blockquote{border-left:4px solid #ccd5e0;margin-left:0;padding-left:16px}code{font-family:Consolas,monospace}a{color:#265cca}</style></head><body><div class=\"document\"><h1>").Append(WebUtility.HtmlEncode(app.Name)).Append("</h1><p class=\"meta\">호스트가 내려받은 오프라인 설명 · ").Append(DateTimeOffset.UtcNow.ToString("yyyy-MM-dd HH:mm 'UTC'")).Append("</p><p>").Append(WebUtility.HtmlEncode(app.Description)).Append("</p><p class=\"meta\">").Append(WebUtility.HtmlEncode(app.GitHubRepository)).Append("</p><h2>프로그램 설명 (README)</h2>");
        html.Append(OfflineMarkdown.Render(readme));
        html.Append("<h2>배포 버전과 변경 이력</h2>");
        foreach (var group in app.Releases.OrderByDescending(r => CatalogRules.Version(r.Version)).GroupBy(r => r.Version))
        {
            html.Append("<h3>").Append(WebUtility.HtmlEncode(group.Key)).Append("</h3><p class=\"meta\">").Append(WebUtility.HtmlEncode(string.Join(" · ", group.Select(r => r.Platform + " / " + r.FileName)))).Append("</p>");
            html.Append(OfflineMarkdown.Render(group.First().Notes));
        }
        html.Append("</div></body></html>");
        return new UTF8Encoding(false).GetBytes(html.ToString());
    }

}
