using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace ThreadKeeper;

public sealed record SaveOptions(bool WatchIfNew, bool UseArchives, IReadOnlyList<ArchiveSite> Archives, bool SaveLinks = true);

public enum SavePhase { Posts, Flags, Media, Links }

/// <param name="Checkpoint">Files on disk changed in a way the UI should pick up (list entry, viewer).</param>
public sealed record SaveProgress(SavePhase Phase, int Done, int Total, string Text, bool Checkpoint = false);

public sealed class SaveResult
{
    public bool IsNew;
    public bool NotModified;
    public bool WentGone;
    public int NewPosts;
    public int NewlyDeleted;
    public int FilesDownloaded;
    public long BytesDownloaded;
    public int FilesFailed;
    public int FilesMissing;
    public ThreadStatus Status;
    /// <summary>Set when an archive site supplied posts or files.</summary>
    public string? ArchiveName;
    public int ArchivePosts;
    public int ArchiveFilesMissing;
    /// <summary>Files whose server put a Cloudflare browser check in front of them.</summary>
    public int FilesBlocked;
    public bool ArchiveTried;
    public bool ArchiveFound;
    public List<string> ArchiveNotes = new();
    /// <summary>Restore job: files that differed from 4chan's MD5, how many originals came back, how many didn't.</summary>
    public int RestoreChecked;
    public int Restored;
    public int RestoreFailed;
    /// <summary>Of those, how many failed only because the server was busy; they're tried again next start.</summary>
    public int RestoreRetryLater;
    public bool RestoreJob;
    /// <summary>Files saved from links in posts (catbox, vocaroo, …), and links that failed (retried next time).</summary>
    public int LinkFiles;
    public int LinksFailed;
    public bool LinksJob;
}

public sealed class ThreadNotFoundException(ThreadRef r, IReadOnlyList<string> archiveNotes, bool archivesTried)
    : Exception(BuildMessage(r, archiveNotes, archivesTried))
{
    static string BuildMessage(ThreadRef r, IReadOnlyList<string> notes, bool tried)
    {
        var s = $"{r} was not found on 4chan. It has probably been deleted or pruned already.";
        if (!tried) return s;
        s += notes.Count == 0
            ? " None of the archive sites cover this board."
            : " Archive sites: " + string.Join("; ", notes) + ".";
        return s;
    }
}

/// <summary>HTTP access to 4chan's public read-only API and media CDN.</summary>
public sealed class ChanClient : IDisposable
{
    public enum Outcome { Ok, NotModified, NotFound }
    public sealed record ApiResult(Outcome Outcome, string? Body, DateTimeOffset? LastModified);
    public enum FileOutcome { Ok, Missing, Failed, Blocked }

    /// <summary>Hosts that answered a file request with a Cloudflare browser check (this session).</summary>
    readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> _blockedHosts = new();

    readonly HttpClient _http;
    internal HttpClient Http => _http;
    readonly SemaphoreSlim _apiGate = new(1, 1);
    DateTime _nextApiCall = DateTime.MinValue;

    public ChanClient()
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            MaxConnectionsPerServer = 4,
        };
        _http = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(5) };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("ThreadKeeper/1.0 (Windows; thread archiver)");
    }

    /// <summary>GET a.4cdn.org/{board}/thread/{no}.json. The API asks for at most one request per second.</summary>
    public async Task<ApiResult> GetThreadAsync(ThreadRef r, DateTimeOffset? ifModifiedSince, CancellationToken ct)
    {
        await _apiGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var wait = _nextApiCall - DateTime.UtcNow;
            if (wait > TimeSpan.Zero) await Task.Delay(wait, ct).ConfigureAwait(false);

            using var req = new HttpRequestMessage(HttpMethod.Get, $"https://a.4cdn.org/{r.Board}/thread/{r.No}.json");
            if (ifModifiedSince is { } since) req.Headers.IfModifiedSince = since;
            try
            {
                using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
                if (resp.StatusCode == HttpStatusCode.NotModified) return new(Outcome.NotModified, null, ifModifiedSince);
                if (resp.StatusCode == HttpStatusCode.NotFound) return new(Outcome.NotFound, null, null);
                resp.EnsureSuccessStatusCode();
                var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                return new(Outcome.Ok, body, resp.Content.Headers.LastModified);
            }
            finally
            {
                _nextApiCall = DateTime.UtcNow.AddSeconds(1.1);
            }
        }
        finally
        {
            _apiGate.Release();
        }
    }

    readonly Dictionary<string, int> _spoilerCounts = new();
    bool _boardsLoaded;

    /// <summary>How many custom spoiler images a board has (boards.json, read once per session). 0 = the default one.</summary>
    public async Task<int?> GetCustomSpoilersAsync(string board, CancellationToken ct)
    {
        await _apiGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!_boardsLoaded)
            {
                var wait = _nextApiCall - DateTime.UtcNow;
                if (wait > TimeSpan.Zero) await Task.Delay(wait, ct).ConfigureAwait(false);
                try
                {
                    var body = await _http.GetStringAsync("https://a.4cdn.org/boards.json", ct).ConfigureAwait(false);
                    foreach (var b in JsonNode.Parse(body)?["boards"]?.AsArray() ?? new JsonArray())
                        if (b is JsonObject o && Library.Str(o, "board") is { } name)
                            _spoilerCounts[name] = (int)(Library.Long(o, "custom_spoilers") ?? 0);
                    _boardsLoaded = true;
                }
                catch (HttpRequestException) { return null; }
                finally { _nextApiCall = DateTime.UtcNow.AddSeconds(1.1); }
            }
            return _spoilerCounts.GetValueOrDefault(board);
        }
        finally
        {
            _apiGate.Release();
        }
    }

    public sealed record TextResult(int Status, string Body, bool Challenge);

    readonly Dictionary<string, DateTime> _nextByHost = new();
    readonly SemaphoreSlim _hostGate = new(1, 1);

    /// <summary>GET for archive APIs: one request per second per host; detects Cloudflare challenge pages.</summary>
    public async Task<TextResult> GetTextAsync(string url, CancellationToken ct)
    {
        var host = new Uri(url).Host;
        await _hostGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_nextByHost.TryGetValue(host, out var next) && next > DateTime.UtcNow)
                await Task.Delay(next - DateTime.UtcNow, ct).ConfigureAwait(false);
            try
            {
                using var resp = await _http.GetAsync(url, ct).ConfigureAwait(false);
                var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                bool challenge = resp.Headers.TryGetValues("cf-mitigated", out var cf) && cf.Contains("challenge")
                                 || (int)resp.StatusCode is 403 or 503 && body.Contains("Just a moment", StringComparison.Ordinal);
                return new((int)resp.StatusCode, body, challenge);
            }
            finally
            {
                _nextByHost[host] = DateTime.UtcNow.AddSeconds(1);
            }
        }
        finally
        {
            _hostGate.Release();
        }
    }

    /// <summary>
    /// Downloads to dest via a .part file. Retries network errors and MD5 mismatches twice; "too many requests" and
    /// other temporary server answers are waited out (Retry-After, else a growing pause) up to 5 times.
    /// </summary>
    public async Task<(FileOutcome, long)> DownloadAsync(string url, string dest, string? md5Base64, CancellationToken ct)
    {
        var part = dest + ".part";
        var host = new Uri(url).Host;
        if (_blockedHosts.ContainsKey(host)) return (FileOutcome.Blocked, 0);
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                using var resp = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                if (resp.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone) return (FileOutcome.Missing, 0);
                if (resp.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.ServiceUnavailable
                    && (resp.Headers.Contains("cf-mitigated") || resp.Content.Headers.ContentType?.MediaType == "text/html"))
                {
                    _blockedHosts[host] = true;   // a browser check; retrying won't help
                    return (FileOutcome.Blocked, 0);
                }
                if (resp.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable
                    or HttpStatusCode.BadGateway or HttpStatusCode.GatewayTimeout)
                {
                    if (attempt >= 4) return (FileOutcome.Failed, 0);
                    var ra = resp.Headers.RetryAfter;
                    var wait = ra?.Delta ?? (ra?.Date is { } at ? at - DateTimeOffset.UtcNow : TimeSpan.FromSeconds(5 * (attempt + 1)));
                    wait = TimeSpan.FromSeconds(Math.Clamp(wait.TotalSeconds, 1, 60));
                    await Task.Delay(wait, ct).ConfigureAwait(false);
                    continue;
                }
                resp.EnsureSuccessStatusCode();

                await using (var fs = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, true))
                    await resp.Content.CopyToAsync(fs, ct).ConfigureAwait(false);

                if (md5Base64 != null && !await Md5MatchesAsync(part, md5Base64, ct).ConfigureAwait(false) && attempt < 2)
                {
                    File.Delete(part);
                    continue;
                }
                File.Move(part, dest, overwrite: true);
                return (FileOutcome.Ok, new FileInfo(dest).Length);
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException
                                       || ex is TaskCanceledException && !ct.IsCancellationRequested)
            {
                TryDelete(part);
                if (attempt >= 2) return (FileOutcome.Failed, 0);
                await Task.Delay(1500 * (attempt + 1), ct).ConfigureAwait(false);
            }
            catch
            {
                TryDelete(part);
                throw;
            }
        }
    }

    static async Task<bool> Md5MatchesAsync(string path, string expected, CancellationToken ct)
    {
        await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, true);
        var hash = await MD5.HashDataAsync(fs, ct).ConfigureAwait(false);
        return Convert.ToBase64String(hash) == expected;
    }

    static void TryDelete(string path)
    {
        try { File.Delete(path); } catch { }
    }

    public void Dispose() => _http.Dispose();
}

/// <summary>Saves or refreshes one thread: posts, flag/spoiler images, then full files (no thumbnails).</summary>
public static class ThreadSaver
{
    static readonly Regex ExtRx = new(@"^\.[a-z0-9]{2,5}$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex FlagRx = new(@"^[A-Za-z0-9_-]{1,12}$", RegexOptions.Compiled);

    // Fields 4chan removes when a file is deleted. We keep the old values so the saved copy still shows.
    static readonly string[] FileKeys =
        ["tim", "filename", "ext", "fsize", "md5", "w", "h", "tn_w", "tn_h", "spoiler", "custom_spoiler", "m_img"];

    public static async Task<SaveResult> SaveAsync(ChanClient client, Library lib, ThreadRef r, SaveOptions opt,
        IProgress<SaveProgress>? progress, CancellationToken ct)
    {
        var res = new SaveResult();
        EnsureUnpacked(lib, r);
        var threadPath = lib.ThreadJsonPath(r);
        bool exists = File.Exists(threadPath);
        res.IsNew = !exists;
        var oldMeta = exists ? lib.LoadMeta(r) : null;

        progress?.Report(new(SavePhase.Posts, 0, 0, "fetching posts…"));
        var api = await client.GetThreadAsync(r, exists ? oldMeta?.ServerLastModified : null, ct).ConfigureAwait(false);

        if (api.Outcome == ChanClient.Outcome.NotFound)
        {
            if (!exists)
            {
                // Already gone from 4chan: try to save it from an archive site instead.
                if (opt.UseArchives && await FillFromArchiveAsync(client, lib, r, opt, res, isNew: true, progress, ct)
                        .ConfigureAwait(false))
                    return res;
                throw new ThreadNotFoundException(r, res.ArchiveNotes, opt.UseArchives);
            }
            res.WentGone = oldMeta?.Status != ThreadStatus.Gone;
            res.Status = ThreadStatus.Gone;
            lib.UpdateMeta(r, m =>
            {
                m.Status = ThreadStatus.Gone;
                m.Watching = false;
                m.LastChecked = DateTimeOffset.Now;
            });
            // Just died: posts made since our last check (and files we never got) may be on an archive.
            if (res.WentGone && opt.UseArchives)
            {
                progress?.Report(new(SavePhase.Posts, 1, 1, "gone from 4chan", Checkpoint: true));
                await FillFromArchiveAsync(client, lib, r, opt, res, isNew: false, progress, ct).ConfigureAwait(false);
            }
            return res;
        }

        JsonArray posts;
        if (api.Outcome == ChanClient.Outcome.NotModified)
        {
            res.NotModified = true;
            posts = lib.LoadPosts(r);
        }
        else
        {
            var fresh = JsonNode.Parse(api.Body!)?["posts"]?.AsArray()
                        ?? throw new InvalidDataException("4chan returned a thread without posts.");
            var old = exists ? lib.LoadPosts(r) : new JsonArray();
            (posts, res.NewPosts, res.NewlyDeleted) = Merge(old, fresh);
            if (!exists) res.NewPosts = 0;   // "new posts" only makes sense on refresh
            Directory.CreateDirectory(lib.ThreadDir(r));
            Library.WriteAtomic(threadPath, new JsonObject { ["posts"] = posts }.ToJsonString());
        }

        var now = DateTimeOffset.Now;
        var meta = lib.UpdateMeta(r, m =>
        {
            if (res.IsNew)
            {
                m.AddedAt = now;
                m.Watching = opt.WatchIfNew;
            }
            Library.Summarize(m, posts);
            m.LastChecked = now;
            if (api.Outcome == ChanClient.Outcome.Ok) m.ServerLastModified = api.LastModified;
            if (res.IsNew || res.NewPosts > 0 || res.NewlyDeleted > 0) m.LastChanged = now;
            if (api.Outcome == ChanClient.Outcome.Ok) m.FilesChangedAt = now;
            if (m.Status != ThreadStatus.Live) m.Watching = false;   // archived threads can't change
        });
        res.Status = meta.Status;
        progress?.Report(new(SavePhase.Posts, 1, 1, "posts saved", Checkpoint: true));

        // ---- files ----
        var missing = new HashSet<string>(meta.MissingFiles);
        var dir = lib.ThreadDir(r);

        await SaveSiteImagesAsync(client, lib, r, posts, progress, ct).ConfigureAwait(false);

        var full = new List<FileJob>();
        foreach (var node in posts)
        {
            if (node is not JsonObject p || Library.Long(p, "tim") is not { } tim) continue;
            var ext = Library.Str(p, "ext") ?? "";
            if (!ExtRx.IsMatch(ext)) continue;

            var fullRel = $"media/{tim}{ext.ToLowerInvariant()}";
            if (!missing.Contains(fullRel) && !File.Exists(Path.Combine(dir, fullRel)))
                full.Add(new(fullRel, $"https://i.4cdn.org/{r.Board}/{tim}{ext}", Library.Str(p, "md5"),
                    Library.Long(p, "fsize") ?? 0));
        }

        if (full.Count > 0)
        {
            Directory.CreateDirectory(Path.Combine(dir, "media"));
            await DownloadAllAsync(client, dir, full, 3, SavePhase.Media, "files", res, missing, progress, ct)
                .ConfigureAwait(false);
        }
        ThreadPack.RemoveRedundantThumbs(dir);

        if (missing.Count != meta.MissingFiles.Count || res.FilesDownloaded > 0)
            lib.UpdateMeta(r, m =>
            {
                m.MissingFiles = missing.Order().ToList();
                if (res.FilesDownloaded > 0) m.FilesChangedAt = DateTimeOffset.Now;
            });

        await SaveLinksAsync(client, lib, r, posts, opt, res, progress, ct).ConfigureAwait(false);
        return res;
    }

    static async Task SaveLinksAsync(ChanClient client, Library lib, ThreadRef r, JsonArray posts, SaveOptions opt,
        SaveResult res, IProgress<SaveProgress>? progress, CancellationToken ct)
    {
        if (!opt.SaveLinks) return;
        await LinkFiles.SaveAsync(client, lib.ThreadDir(r), posts, res, progress, ct).ConfigureAwait(false);
        lib.UpdateMeta(r, m =>
        {
            m.LinksChecked = true;
            if (res.LinkFiles > 0) m.FilesChangedAt = DateTimeOffset.Now;
        });
    }

    /// <summary>
    /// For threads saved before links were followed (and archived/404 ones, which are never checked again):
    /// fetch the files their links point to. Doesn't touch a packed thread unless there's something to fetch.
    /// </summary>
    public static async Task<SaveResult> LinksOnlyAsync(ChanClient client, Library lib, ThreadRef r, SaveOptions opt,
        IProgress<SaveProgress>? progress, CancellationToken ct)
    {
        var res = new SaveResult { LinksJob = true, Status = lib.LoadMeta(r)?.Status ?? ThreadStatus.Gone };
        if (!lib.Contains(r)) return res;
        var posts = lib.LoadPosts(r);
        if (LinkFiles.Pending(posts, LinkFiles.Load(lib, r)).Count > 0)
        {
            EnsureUnpacked(lib, r);
            await LinkFiles.SaveAsync(client, lib.ThreadDir(r), posts, res, progress, ct).ConfigureAwait(false);
        }
        lib.UpdateMeta(r, m =>
        {
            m.LinksChecked = true;
            if (res.LinkFiles > 0) m.FilesChangedAt = DateTimeOffset.Now;
        });
        return res;
    }

    /// <summary>"Check archives" on an already-saved thread, without asking 4chan.</summary>
    public static async Task<SaveResult> ArchiveOnlyAsync(ChanClient client, Library lib, ThreadRef r, SaveOptions opt,
        IProgress<SaveProgress>? progress, CancellationToken ct)
    {
        var res = new SaveResult { Status = lib.LoadMeta(r)?.Status ?? ThreadStatus.Gone };
        EnsureUnpacked(lib, r);
        bool isNew = !lib.Contains(r);
        if (!await FillFromArchiveAsync(client, lib, r, opt, res, isNew, progress, ct).ConfigureAwait(false) && isNew)
            throw new ThreadNotFoundException(r, res.ArchiveNotes, true);
        return res;
    }

    /// <summary>
    /// Looks the thread up on the archive sites, adds posts our copy lacks (marked "_source"),
    /// and downloads any files we don't have from the archive's servers.
    /// Returns false if no archive had the thread.
    /// </summary>
    static async Task<bool> FillFromArchiveAsync(ChanClient client, Library lib, ThreadRef r, SaveOptions opt,
        SaveResult res, bool isNew, IProgress<SaveProgress>? progress, CancellationToken ct)
    {
        res.ArchiveTried = true;
        progress?.Report(new(SavePhase.Posts, 0, 0, "looking on archive sites…"));
        var existing = isNew ? new JsonArray() : lib.LoadPosts(r);
        var knownNos = existing.OfType<JsonObject>().Select(p => Library.Long(p, "no") ?? 0).ToHashSet();

        var (found, notes) = await ArchiveReader.FindAsync(client, opt.Archives, r, knownNos, ct).ConfigureAwait(false);
        res.ArchiveNotes = notes;
        if (found == null) return false;
        res.ArchiveFound = true;
        res.ArchiveName = found.Site.Name;
        if (isNew) res.IsNew = true;

        var (posts, added) = MergeArchive(existing, found.Posts);
        res.ArchivePosts = isNew ? 0 : added;
        if (posts.Count == 0) return false;

        var dir = lib.ThreadDir(r);
        Directory.CreateDirectory(dir);
        Library.WriteAtomic(lib.ThreadJsonPath(r), new JsonObject { ["posts"] = posts }.ToJsonString());

        var now = DateTimeOffset.Now;
        var meta = lib.UpdateMeta(r, m =>
        {
            if (isNew)
            {
                m.AddedAt = now;
                m.Status = ThreadStatus.Gone;   // only ever reached because 4chan answered 404
            }
            m.FilesChangedAt = now;
            m.Watching = false;
            Library.Summarize(m, posts);
            m.ArchiveSource = found.Site.Name;
            m.ArchiveUrl = found.Site.ThreadUrl(r);
            m.LastChecked = now;
            if (added > 0 || isNew) m.LastChanged = now;
        });
        res.Status = meta.Status;
        progress?.Report(new(SavePhase.Posts, 1, 1, $"posts from {found.Site.Name} saved", Checkpoint: true));

        await SaveSiteImagesAsync(client, lib, r, posts, progress, ct).ConfigureAwait(false);

        // Files: anything we lack that the archive has a link for. Our 4chan "missing" list doesn't apply here.
        var full = new List<FileJob>();
        foreach (var p in posts.OfType<JsonObject>())
        {
            if (Library.Long(p, "no") is not { } no || Library.Long(p, "tim") is not { } tim) continue;
            if (!found.Media.TryGetValue(no, out var links)) continue;
            var ext = (Library.Str(p, "ext") ?? "").ToLowerInvariant();
            if (!ExtRx.IsMatch(ext)) continue;

            var fullRel = $"media/{tim}{ext}";
            if (IsHttps(links.Full) && !File.Exists(Path.Combine(dir, fullRel)))
                full.Add(new(fullRel, links.Full!, Library.Str(p, "md5"), Library.Long(p, "fsize") ?? 0));
        }

        var scratch = new HashSet<string>();
        if (full.Count > 0)
        {
            Directory.CreateDirectory(Path.Combine(dir, "media"));
            await DownloadAllAsync(client, dir, full, 2, SavePhase.Media, $"files from {found.Site.Name}", res,
                scratch, progress, ct).ConfigureAwait(false);
        }
        // Archive 404s aren't 4chan 404s: don't let them count as "already deleted on 4chan".
        res.FilesMissing -= scratch.Count;
        res.ArchiveFilesMissing += scratch.Count;

        ThreadPack.RemoveRedundantThumbs(dir);
        lib.UpdateMeta(r, m =>
        {
            m.MissingFiles = m.MissingFiles.Where(f => !File.Exists(Path.Combine(dir, f))).ToList();
            if (res.FilesDownloaded > 0) m.FilesChangedAt = DateTimeOffset.Now;
        });
        await SaveLinksAsync(client, lib, r, posts, opt, res, progress, ct).ConfigureAwait(false);
        return true;
    }

    /// <summary>New posts and files are written into a folder; the thread gets packed again later.</summary>
    static void EnsureUnpacked(Library lib, ThreadRef r)
    {
        if (!lib.IsPacked(r)) return;
        ThreadPack.Unpack(lib.ThreadDir(r));
        lib.UpdateMeta(r, m => m.Packed = false);
    }

    /// <summary>
    /// Earlier versions re-encoded images of finished threads to save space, which changed their MD5.
    /// Fetches the original of every file that doesn't match 4chan's MD5 (from 4chan, else an archive site) and
    /// swaps it in only once its MD5 checks out. Files that can't be found again keep the re-encoded copy.
    /// </summary>
    public static async Task<SaveResult> RestoreOriginalsAsync(ChanClient client, Library lib, ThreadRef r, SaveOptions opt,
        IProgress<SaveProgress>? progress, CancellationToken ct)
    {
        var res = new SaveResult { RestoreJob = true, Status = lib.LoadMeta(r)?.Status ?? ThreadStatus.Gone };
        EnsureUnpacked(lib, r);
        var dir = lib.ThreadDir(r);
        var posts = lib.LoadPosts(r);

        progress?.Report(new(SavePhase.Media, 0, 0, "checking files against 4chan's MD5…"));
        var bad = new List<(long No, string Path, string Md5, string Rel, string Ext, long Tim)>();
        foreach (var p in posts.OfType<JsonObject>())
        {
            if (Library.Long(p, "tim") is not { } tim || Library.Str(p, "md5") is not { } md5) continue;
            var ext = (Library.Str(p, "ext") ?? "").ToLowerInvariant();
            if (!ExtRx.IsMatch(ext)) continue;
            var rel = $"media/{tim}{ext}";
            var path = Path.Combine(dir, rel);
            if (!File.Exists(path)) continue;
            await using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, true))
                if (Convert.ToBase64String(await MD5.HashDataAsync(fs, ct).ConfigureAwait(false)) == md5) continue;
            bad.Add((Library.Long(p, "no") ?? 0, path, md5, rel, ext, tim));
        }
        res.RestoreChecked = bad.Count;

        var todo = bad;
        var retry = new HashSet<string>();   // failed for a passing reason (rate limit, network): worth another try
        if (todo.Count > 0 && res.Status != ThreadStatus.Gone)
            todo = await SwapInOriginalsAsync(client, todo.Select(b => (b, (string?)$"https://i.4cdn.org/{r.Board}/{b.Tim}{b.Ext}")).ToList(),
                res, retry, "originals from 4chan", progress, ct).ConfigureAwait(false);
        if (todo.Count > 0 && opt.UseArchives)
        {
            progress?.Report(new(SavePhase.Media, 0, 0, "looking on archive sites…"));
            var known = posts.OfType<JsonObject>().Select(p => Library.Long(p, "no") ?? 0).ToHashSet();
            var (found, notes) = await ArchiveReader.FindAsync(client, opt.Archives, r, known, ct).ConfigureAwait(false);
            res.ArchiveNotes = notes;
            if (found != null)
            {
                res.ArchiveName = found.Site.Name;
                string? Url((long No, string Path, string Md5, string Rel, string Ext, long Tim) b) =>
                    found.Media.TryGetValue(b.No, out var l) && IsHttps(l.Full) ? l.Full : null;
                todo = await SwapInOriginalsAsync(client, todo.Select(b => (b, Url(b))).ToList(),
                    res, retry, $"originals from {found.Site.Name}", progress, ct).ConfigureAwait(false);
                // Archive image hosts rate-limit; give the ones that hit that a second go after a pause.
                if (todo.Any(b => retry.Contains(b.Path)))
                {
                    progress?.Report(new(SavePhase.Media, 0, 0, "archive site is busy; trying the rest again in 30 s…"));
                    await Task.Delay(TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
                    var again = todo.Where(b => retry.Contains(b.Path)).ToList();
                    var left = await SwapInOriginalsAsync(client, again.Select(b => (b, Url(b))).ToList(),
                        res, retry, $"originals from {found.Site.Name}, second try", progress, ct).ConfigureAwait(false);
                    todo = todo.Where(b => !retry.Contains(b.Path) || left.Contains(b)).ToList();
                }
            }
        }
        res.RestoreFailed = todo.Count;
        res.RestoreRetryLater = todo.Count(b => retry.Contains(b.Path));
        lib.UpdateMeta(r, m =>
        {
            // Files that are simply gone won't turn up by retrying; ones that hit a busy server are tried again next start.
            m.CompressSaved = res.RestoreRetryLater > 0 ? Math.Max(1, m.CompressSaved) : 0;
            if (res.Restored > 0) m.FilesChangedAt = DateTimeOffset.Now;
        });
        return res;
    }

    static async Task<List<(long No, string Path, string Md5, string Rel, string Ext, long Tim)>> SwapInOriginalsAsync(
        ChanClient client, List<((long No, string Path, string Md5, string Rel, string Ext, long Tim) File, string? Url)> jobs,
        SaveResult res, HashSet<string> retry, string noun, IProgress<SaveProgress>? progress, CancellationToken ct)
    {
        var left = new List<(long No, string Path, string Md5, string Rel, string Ext, long Tim)>();
        int done = 0;
        foreach (var (f, url) in jobs)
        {
            ct.ThrowIfCancellationRequested();
            progress?.Report(new(SavePhase.Media, done++, jobs.Count, $"{noun} {done}/{jobs.Count}"));
            if (url == null) { left.Add(f); continue; }
            var orig = f.Path + ".orig";
            var (outcome, _) = await client.DownloadAsync(url, orig, f.Md5, ct).ConfigureAwait(false);
            if (outcome is ChanClient.FileOutcome.Failed or ChanClient.FileOutcome.Blocked) retry.Add(f.Path);
            else retry.Remove(f.Path);
            bool ok = false;
            if (outcome == ChanClient.FileOutcome.Ok)
            {
                await using (var fs = new FileStream(orig, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, true))
                    ok = Convert.ToBase64String(await MD5.HashDataAsync(fs, ct).ConfigureAwait(false)) == f.Md5;
                if (ok)
                {
                    var keepTime = File.GetLastWriteTimeUtc(f.Path);
                    File.Move(orig, f.Path, overwrite: true);
                    File.SetLastWriteTimeUtc(f.Path, keepTime);
                    res.Restored++;
                }
            }
            if (!ok)
            {
                try { File.Delete(orig); } catch { }
                left.Add(f);
            }
        }
        progress?.Report(new(SavePhase.Media, jobs.Count, jobs.Count, $"{noun} done", Checkpoint: true));
        return left;
    }

    static bool IsHttps(string? url) =>
        url != null && Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme == Uri.UriSchemeHttps;

    /// <summary>Our posts (straight from 4chan) win; the archive only adds posts we never saw and fills gaps.</summary>
    static (JsonArray posts, int added) MergeArchive(JsonArray ours, JsonArray archive)
    {
        var byNo = new Dictionary<long, JsonObject>();
        foreach (var p in ours.OfType<JsonObject>())
            if (Library.Long(p, "no") is { } no) byNo[no] = (JsonObject)p.DeepClone();

        int added = 0;
        foreach (var a in archive.OfType<JsonObject>())
        {
            if (Library.Long(a, "no") is not { } no) continue;
            if (!byNo.TryGetValue(no, out var mine))
            {
                byNo[no] = (JsonObject)a.DeepClone();
                added++;
                continue;
            }
            // Archive knows the post was deleted (by a mod or its poster) after we last saw it.
            if (!mine.ContainsKey("_deleted") && a["_deleted"] is { } del) mine["_deleted"] = del.DeepClone();
            // We saved the post after its file was removed; the archive still has the file's details.
            if (!mine.ContainsKey("tim") && a.ContainsKey("tim"))
            {
                foreach (var key in FileKeys)
                    if (a[key] is { } v && !mine.ContainsKey(key)) mine[key] = v.DeepClone();
                mine["_filedeleted"] = true;
            }
        }

        var arr = new JsonArray();
        foreach (var p in byNo.OrderBy(kv => kv.Key).Select(kv => kv.Value)) arr.Add(p);
        return (arr, added);
    }

    sealed record FileJob(string Rel, string Url, string? Md5, long Size);

    static async Task DownloadAllAsync(ChanClient client, string dir, List<FileJob> jobs, int width, SavePhase phase,
        string noun, SaveResult res, HashSet<string> missing, IProgress<SaveProgress>? progress, CancellationToken ct)
    {
        int done = 0;
        long totalBytes = jobs.Sum(j => j.Size);
        long doneBytes = 0;
        using var gate = new SemaphoreSlim(width);
        var gateLock = new object();

        string Text() => totalBytes > 0
            ? $"{noun} {done}/{jobs.Count} ({FormatBytes(doneBytes)} of {FormatBytes(totalBytes)})"
            : $"{noun} {done}/{jobs.Count}";

        progress?.Report(new(phase, 0, jobs.Count, Text()));
        var tasks = jobs.Select(async job =>
        {
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var (outcome, bytes) = await client.DownloadAsync(job.Url, Path.Combine(dir, job.Rel), job.Md5, ct)
                    .ConfigureAwait(false);
                lock (gateLock)
                {
                    done++;
                    doneBytes += job.Size;
                    switch (outcome)
                    {
                        case ChanClient.FileOutcome.Ok:
                            res.FilesDownloaded++;
                            res.BytesDownloaded += bytes;
                            break;
                        case ChanClient.FileOutcome.Missing:
                            res.FilesMissing++;
                            missing.Add(job.Rel);
                            break;
                        case ChanClient.FileOutcome.Blocked:
                            res.FilesBlocked++;
                            break;
                        default:
                            res.FilesFailed++;
                            break;
                    }
                    progress?.Report(new(phase, done, jobs.Count, Text()));
                }
            }
            finally
            {
                gate.Release();
            }
        }).ToList();
        await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    /// <summary>Country/board flags, and the board's spoiler image(s) if any file in the thread is spoilered.</summary>
    static async Task SaveSiteImagesAsync(ChanClient client, Library lib, ThreadRef r, JsonArray posts,
        IProgress<SaveProgress>? progress, CancellationToken ct)
    {
        var wanted = new Dictionary<string, string>();   // local path -> url
        if (posts.Any(n => n is JsonObject p && Library.Long(p, "spoiler") == 1))
        {
            // The OP says how many custom spoilers the board has; threads from archive sites don't, so ask boards.json.
            int? count = posts[0] is JsonObject op && Library.Long(op, "custom_spoiler") is { } cs ? (int)cs : null;
            Directory.CreateDirectory(lib.SpoilerDir);
            if (count == null && !Directory.EnumerateFiles(lib.SpoilerDir, $"spoiler-{r.Board}?*.*").Any())
                count = await client.GetCustomSpoilersAsync(r.Board, ct).ConfigureAwait(false);
            for (int i = 1; i <= Math.Min(count ?? 0, 10); i++)
                wanted[Path.Combine(lib.SpoilerDir, $"spoiler-{r.Board}{i}.png")] = $"https://s.4cdn.org/image/spoiler-{r.Board}{i}.png";
            wanted[Path.Combine(lib.SpoilerDir, "spoiler.png")] = "https://s.4cdn.org/image/spoiler.png";   // fallback
        }
        foreach (var node in posts)
        {
            if (node is not JsonObject p) continue;
            if (Library.Str(p, "country") is { } cc && FlagRx.IsMatch(cc))
            {
                var c = cc.ToLowerInvariant();
                wanted[Path.Combine(lib.FlagsDir, "country", c + ".gif")] = $"https://s.4cdn.org/image/country/{c}.gif";
            }
            if (Library.Str(p, "board_flag") is { } bf && FlagRx.IsMatch(bf))
            {
                var c = bf.ToLowerInvariant();
                wanted[Path.Combine(lib.FlagsDir, r.Board, c + ".gif")] = $"https://s.4cdn.org/image/flags/{r.Board}/{c}.gif";
            }
        }
        var todo = wanted.Where(kv => !File.Exists(kv.Key) && !File.Exists(kv.Key + ".missing")).ToList();
        if (todo.Count == 0) return;

        progress?.Report(new(SavePhase.Flags, 0, todo.Count, "flags and spoiler images…"));
        foreach (var (path, url) in todo)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var (outcome, _) = await client.DownloadAsync(url, path, null, ct).ConfigureAwait(false);
            if (outcome == ChanClient.FileOutcome.Missing)
                File.WriteAllText(path + ".missing", "");
        }
    }

    /// <summary>
    /// Merges a fresh API response into the saved posts. Posts that vanished stay, marked "_deleted"
    /// (unix time we noticed); files removed by 4chan keep their old fields, marked "_filedeleted".
    /// </summary>
    static (JsonArray posts, int added, int deleted) Merge(JsonArray old, JsonArray fresh)
    {
        long nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var oldByNo = new Dictionary<long, JsonObject>();
        foreach (var n in old)
            if (n is JsonObject o && Library.Long(o, "no") is { } no) oldByNo[no] = o;

        var merged = new List<(long no, JsonObject post)>();
        var seen = new HashSet<long>();
        int added = 0, deleted = 0;

        foreach (var n in fresh)
        {
            if (n is not JsonObject src || Library.Long(src, "no") is not { } no) continue;
            var p = (JsonObject)src.DeepClone();
            seen.Add(no);
            if (oldByNo.TryGetValue(no, out var prev))
            {
                if (!p.ContainsKey("tim") && prev.ContainsKey("tim"))
                {
                    foreach (var key in FileKeys)
                        if (prev.TryGetPropertyValue(key, out var v) && v != null && !p.ContainsKey(key))
                            p[key] = v.DeepClone();
                    p["_filedeleted"] = true;
                }
                else if (prev.ContainsKey("_filedeleted") && Library.Long(prev, "tim") == Library.Long(p, "tim"))
                {
                    p["_filedeleted"] = true;
                }
            }
            else
            {
                added++;
            }
            merged.Add((no, p));
        }

        foreach (var (no, prev) in oldByNo)
        {
            if (seen.Contains(no)) continue;
            var p = (JsonObject)prev.DeepClone();
            if (!p.ContainsKey("_deleted"))
            {
                p["_deleted"] = nowUnix;
                deleted++;
            }
            merged.Add((no, p));
        }

        var arr = new JsonArray();
        foreach (var (_, p) in merged.OrderBy(x => x.no)) arr.Add(p);
        return (arr, added, deleted);
    }

    public static string FormatBytes(long b) => b switch
    {
        < 1024 => $"{b} B",
        < 1024 * 1024 => $"{b / 1024.0:0} KB",
        < 1024L * 1024 * 1024 => $"{b / (1024.0 * 1024):0.0} MB",
        _ => $"{b / (1024.0 * 1024 * 1024):0.00} GB",
    };
}

/// <summary>One-at-a-time job queue. Runs on the UI thread's context; the work itself awaits off-thread.</summary>
public sealed class SaveQueue(Func<SaveJob, IProgress<SaveProgress>, CancellationToken, Task<SaveResult>> run)
{
    readonly LinkedList<SaveJob> _pending = new();
    bool _pumping;

    public SaveJob? Current { get; private set; }
    public int PendingCount => _pending.Count;

    public event Action<SaveJob>? JobStarted;
    public event Action<SaveJob, SaveProgress>? JobProgress;
    public event Action<SaveJob, SaveResult?, Exception?>? JobFinished;
    public event Action? Idle;

    public bool Contains(ThreadRef r) => Current?.Ref == r || _pending.Any(j => j.Ref == r);

    /// <summary>User jobs go ahead of background refreshes. Returns false if the thread was already queued.</summary>
    public bool Enqueue(SaveJob job)
    {
        if (Current?.Ref == job.Ref) return false;
        var existing = _pending.FirstOrDefault(j => j.Ref == job.Ref);
        if (existing != null)
        {
            if (!job.UserInitiated || existing.UserInitiated) return false;
            _pending.Remove(existing);
        }

        if (job.UserInitiated)
        {
            var lastUser = _pending.Last;
            while (lastUser != null && !lastUser.Value.UserInitiated) lastUser = lastUser.Previous;
            if (lastUser == null) _pending.AddFirst(job);
            else _pending.AddAfter(lastUser, job);
        }
        else
        {
            _pending.AddLast(job);
        }

        if (!_pumping) _ = PumpAsync();
        return true;
    }

    public void CancelCurrent() => Current?.Cts.Cancel();

    public void CancelAll()
    {
        _pending.Clear();
        Current?.Cts.Cancel();
    }

    public bool Remove(ThreadRef r)
    {
        var j = _pending.FirstOrDefault(x => x.Ref == r);
        return j != null && _pending.Remove(j);
    }

    async Task PumpAsync()
    {
        _pumping = true;
        try
        {
            while (_pending.First is { } node)
            {
                _pending.RemoveFirst();
                var job = node.Value;
                Current = job;
                JobStarted?.Invoke(job);
                var progress = new Progress<SaveProgress>(p => JobProgress?.Invoke(job, p));
                SaveResult? result = null;
                Exception? error = null;
                try
                {
                    result = await run(job, progress, job.Cts.Token);
                }
                catch (Exception ex)
                {
                    error = ex;
                }
                Current = null;
                JobFinished?.Invoke(job, result, error);
                job.Cts.Dispose();
            }
        }
        finally
        {
            _pumping = false;
        }
        Idle?.Invoke();
    }
}

public sealed class SaveJob(ThreadRef r, Library lib, bool userInitiated)
{
    public ThreadRef Ref { get; } = r;
    public Library Library { get; } = lib;
    public bool UserInitiated { get; } = userInitiated;
    public bool SelectWhenSaved { get; init; }
    /// <summary>Only consult archive sites (don't ask 4chan).</summary>
    public bool ArchiveOnly { get; init; }
    /// <summary>Re-fetch original files that an earlier version re-encoded.</summary>
    public bool RestoreOriginals { get; init; }
    /// <summary>Only fetch files from links in posts (catbox, vocaroo, …).</summary>
    public bool LinksOnly { get; init; }
    public CancellationTokenSource Cts { get; } = new();
}
