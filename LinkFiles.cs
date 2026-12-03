using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace ThreadKeeper;

/// <summary>What happened to one link: saved, gone for good, or worth another try.</summary>
public sealed class LinkEntry
{
    /// <summary>The first post that has the link.</summary>
    public long Post { get; set; }
    /// <summary>"links/…" once saved.</summary>
    public string? File { get; set; }
    /// <summary>ok, missing (the host says it's gone), toobig, notmedia, failed (retried).</summary>
    public string Status { get; set; } = "failed";
    public long Size { get; set; }
    public string? Type { get; set; }
    public int Tries { get; set; }
    public DateTimeOffset Checked { get; set; }
}

/// <summary>
/// Files behind links that 4chan extensions usually embed (catbox, vocaroo, imgur, pomf, …), plus any direct link
/// to an image, video or sound. Saved into the thread's links/ folder; links.json maps each URL to its file.
/// </summary>
public static class LinkFiles
{
    public const string IndexName = "links.json";
    public const string Dir = "links";
    const long MaxBytes = 200L * 1024 * 1024;
    const int MaxTries = 3;

    static readonly HashSet<string> MediaExts = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".gif", ".webp", ".avif", ".bmp",
        ".webm", ".mp4", ".m4v", ".mov",
        ".mp3", ".ogg", ".oga", ".opus", ".wav", ".flac", ".m4a", ".aac",
    };

    public static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = true,
    };

    /// <summary>How to fetch a link. Api: the real file URL comes from a JSON API first (streamable).</summary>
    public sealed record Target(string Url, string Download, string Name, string? Referer = null, string? Api = null);

    // ───────────── finding links in posts ─────────────

    static readonly Regex TagRx = new(@"<[^>]+>", RegexOptions.Compiled);
    static readonly Regex UrlRx = new(@"https?://[^\s<>""'`]+[^\s<>""'`.,;:!?)\]}]", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    // Posted without "https://"; 4chan extensions still embed these.
    static readonly Regex BareRx = new(
        @"(?<![\w./@-])(?:(?:files|litter)\.catbox\.moe|voca\.ro|(?:www\.)?vocaroo\.com|pomf2\.lain\.la|qu\.ax|[a-z]\.uguu\.se|i\.imgur\.com|pixeldrain\.com|streamable\.com)/[^\s<>""'`]*[^\s<>""'`.,;:!?)\]}]",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>Every link in a post's comment, as https URLs (first occurrence wins).</summary>
    public static List<string> UrlsIn(string com)
    {
        // 4chan breaks long words with <wbr>; drop those, turn other tags into spaces.
        var text = WebUtility.HtmlDecode(TagRx.Replace(com.Replace("<wbr>", ""), m => m.Value.StartsWith("<br") ? "\n" : " "));
        var urls = new List<string>();
        foreach (Match m in UrlRx.Matches(text)) urls.Add(m.Value);
        var withScheme = string.Join("\n", urls);
        foreach (Match m in BareRx.Matches(text))
            if (!withScheme.Contains(m.Value, StringComparison.OrdinalIgnoreCase)) urls.Add("https://" + m.Value);
        return urls.Distinct().ToList();
    }

    // ───────────── which links point at a file ─────────────

    static readonly Regex IdExtRx = new(@"^/([A-Za-z0-9_-]{2,64})(\.[A-Za-z0-9]{2,5})$", RegexOptions.Compiled);

    public static Target? Resolve(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || (u.Scheme != "https" && u.Scheme != "http")) return null;
        var host = u.Host.ToLowerInvariant();
        var path = u.AbsolutePath;
        var https = "https://" + host + u.PathAndQuery;
        Match m;
        switch (host)
        {
            case "files.catbox.moe":
            case "litter.catbox.moe":
                m = IdExtRx.Match(path);
                return m.Success && MediaExts.Contains(m.Groups[2].Value)
                    ? new(https, https, $"{(host[0] == 'f' ? "catbox" : "litterbox")}-{m.Groups[1].Value}{m.Groups[2].Value.ToLowerInvariant()}")
                    : null;

            case "voca.ro":
            case "vocaroo.com":
            case "www.vocaroo.com":
                m = Regex.Match(path, @"^/(?:i/)?([A-Za-z0-9]{8,16})/?$");
                if (!m.Success || !m.Groups[1].Value.Any(c => char.IsDigit(c) || char.IsUpper(c))) return null;
                var id = m.Groups[1].Value;
                // Newer recordings (ids starting with "1") live on media1; the player sends a Referer, and so must we.
                var media = id.StartsWith('1') ? "media1" : "media";
                return new($"https://vocaroo.com/{id}", $"https://{media}.vocaroo.com/mp3/{id}", $"vocaroo-{id}.mp3", "https://vocaroo.com/");

            case "i.imgur.com":
                m = IdExtRx.Match(path);
                if (!m.Success) return null;
                var ext = m.Groups[2].Value.ToLowerInvariant();
                if (ext == ".gifv") ext = ".mp4";
                return MediaExts.Contains(ext)
                    ? new(https, $"https://i.imgur.com/{m.Groups[1].Value}{ext}", $"imgur-{m.Groups[1].Value}{ext}")
                    : null;

            case "pixeldrain.com":
                m = Regex.Match(path, @"^/(?:u|api/file)/([A-Za-z0-9]{4,16})/?$");
                return m.Success
                    ? new($"https://pixeldrain.com/u/{m.Groups[1].Value}", $"https://pixeldrain.com/api/file/{m.Groups[1].Value}",
                        $"pixeldrain-{m.Groups[1].Value}")   // extension from the content type
                    : null;

            case "streamable.com":
                m = Regex.Match(path, @"^/(?:e/)?([A-Za-z0-9]{4,12})/?$");
                return m.Success
                    ? new($"https://streamable.com/{m.Groups[1].Value}", "", $"streamable-{m.Groups[1].Value}.mp4",
                        Api: $"https://api.streamable.com/videos/{m.Groups[1].Value}")
                    : null;
        }

        // Any other direct link to a picture, video or sound (pomf, uguu, qu.ax, 4chan's own CDN, …).
        var pathExt = Path.GetExtension(path).ToLowerInvariant();
        if (!MediaExts.Contains(pathExt)) return null;
        if (host.EndsWith(".threadkeeper.example")) return null;
        var stem = Path.GetFileNameWithoutExtension(Uri.UnescapeDataString(path));
        var hash = Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(https)))[..6].ToLowerInvariant();
        return new(https, https, $"{Safe(host.Replace("www.", ""))}-{Safe(stem)}-{hash}{pathExt}");
    }

    static string Safe(string s)
    {
        s = Regex.Replace(s, @"[^A-Za-z0-9._-]+", "_").Trim('_', '.');
        return s.Length == 0 ? "file" : s.Length > 60 ? s[..60] : s;
    }

    // ───────────── links.json ─────────────

    public static Dictionary<string, LinkEntry> Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new();
        try { return JsonSerializer.Deserialize<Dictionary<string, LinkEntry>>(json, Json) ?? new(); }
        catch (JsonException) { return new(); }
    }

    /// <summary>links.json from the folder or the pack (empty if there's none yet).</summary>
    public static Dictionary<string, LinkEntry> Load(Library lib, ThreadRef r)
    {
        try
        {
            using var s = lib.OpenThreadFile(r, IndexName);
            if (s == null) return new();
            using var rd = new StreamReader(s);
            return Parse(rd.ReadToEnd());
        }
        catch (IOException) { return new(); }
    }

    /// <summary>Links in the thread that still need fetching.</summary>
    public static List<(string Url, long Post, Target Target)> Pending(JsonArray posts, Dictionary<string, LinkEntry> index)
    {
        var todo = new List<(string, long, Target)>();
        var seen = new HashSet<string>();
        foreach (var p in posts.OfType<JsonObject>())
        {
            if (Library.Str(p, "com") is not { Length: > 0 } com) continue;
            var no = Library.Long(p, "no") ?? 0;
            foreach (var url in UrlsIn(com))
            {
                if (Resolve(url) is not { } t || !seen.Add(t.Url)) continue;
                if (index.TryGetValue(t.Url, out var e) && (e.Status != "failed" || e.Tries >= MaxTries)) continue;
                todo.Add((t.Url, no, t));
            }
        }
        return todo;
    }

    // ───────────── downloading ─────────────

    public enum Outcome { Ok, Missing, Failed, TooBig, NotMedia }

    /// <summary>Fetches every pending link into dir/links (the thread must be a folder, not packed).</summary>
    public static async Task SaveAsync(ChanClient client, string dir, JsonArray posts, SaveResult res,
        IProgress<SaveProgress>? progress, CancellationToken ct)
    {
        var indexPath = Path.Combine(dir, IndexName);
        var index = Parse(File.Exists(indexPath) ? await File.ReadAllTextAsync(indexPath, ct).ConfigureAwait(false) : null);
        var todo = Pending(posts, index);
        if (todo.Count == 0) return;

        var linksDir = Path.Combine(dir, Dir);
        Directory.CreateDirectory(linksDir);
        int done = 0;
        foreach (var (url, post, t) in todo)
        {
            ct.ThrowIfCancellationRequested();
            progress?.Report(new(SavePhase.Links, done++, todo.Count, $"files from links {done}/{todo.Count}"));
            var e = index.TryGetValue(url, out var old) ? old : new LinkEntry();
            e.Post = post;
            e.Tries++;
            e.Checked = DateTimeOffset.Now;
            var (outcome, name, size, type) = await DownloadAsync(client, t, linksDir, ct).ConfigureAwait(false);
            e.Status = outcome switch
            {
                Outcome.Ok => "ok", Outcome.Missing => "missing", Outcome.TooBig => "toobig",
                Outcome.NotMedia => "notmedia", _ => "failed",
            };
            if (outcome == Outcome.Ok)
            {
                e.File = $"{Dir}/{name}";
                e.Size = size;
                e.Type = type;
                res.LinkFiles++;
                res.BytesDownloaded += size;
            }
            else if (outcome == Outcome.Failed) res.LinksFailed++;
            index[url] = e;
            Library.WriteAtomic(indexPath, JsonSerializer.Serialize(index, Json));
        }
        if (!Directory.EnumerateFileSystemEntries(linksDir).Any()) Directory.Delete(linksDir);
        progress?.Report(new(SavePhase.Links, todo.Count, todo.Count, "files from links done", Checkpoint: true));
    }

    static readonly Dictionary<string, string> ExtByType = new(StringComparer.OrdinalIgnoreCase)
    {
        ["image/jpeg"] = ".jpg", ["image/png"] = ".png", ["image/gif"] = ".gif", ["image/webp"] = ".webp",
        ["image/avif"] = ".avif", ["video/webm"] = ".webm", ["video/mp4"] = ".mp4", ["video/quicktime"] = ".mov",
        ["audio/mpeg"] = ".mp3", ["audio/ogg"] = ".ogg", ["audio/opus"] = ".opus", ["audio/wav"] = ".wav",
        ["audio/x-wav"] = ".wav", ["audio/flac"] = ".flac", ["audio/mp4"] = ".m4a", ["audio/aac"] = ".aac",
    };

    static async Task<(Outcome, string Name, long Size, string? Type)> DownloadAsync(ChanClient client, Target t, string linksDir,
        CancellationToken ct)
    {
        var http = client.Http;
        var download = t.Download;
        if (t.Api != null)
        {
            // streamable: {"files":{"mp4":{"url":"//cdn…"}}}; status 404 once the video is deleted.
            var api = await client.GetTextAsync(t.Api, ct).ConfigureAwait(false);
            if (api.Status == 404) return (Outcome.Missing, "", 0, null);
            if (api.Status != 200) return (Outcome.Failed, "", 0, null);
            try
            {
                var u = JsonNode.Parse(api.Body)?["files"]?["mp4"]?["url"]?.GetValue<string>();
                if (string.IsNullOrEmpty(u)) return (Outcome.Missing, "", 0, null);
                download = u.StartsWith("//") ? "https:" + u : u;
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException) { return (Outcome.Failed, "", 0, null); }
        }

        for (int attempt = 0; ; attempt++)
        {
            string? part = null;
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, download);
                if (t.Referer != null) req.Headers.Referrer = new Uri(t.Referer);
                using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                if (resp.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone or HttpStatusCode.Forbidden
                    or HttpStatusCode.UnavailableForLegalReasons)
                    return (Outcome.Missing, "", 0, null);
                if (resp.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable
                    or HttpStatusCode.BadGateway or HttpStatusCode.GatewayTimeout)
                {
                    if (attempt >= 3) return (Outcome.Failed, "", 0, null);
                    var ra = resp.Headers.RetryAfter;
                    var wait = ra?.Delta ?? TimeSpan.FromSeconds(5 * (attempt + 1));
                    await Task.Delay(TimeSpan.FromSeconds(Math.Clamp(wait.TotalSeconds, 1, 60)), ct).ConfigureAwait(false);
                    continue;
                }
                if (!resp.IsSuccessStatusCode) return (Outcome.Failed, "", 0, null);
                // imgur answers deleted images with a redirect to a placeholder.
                if (resp.RequestMessage?.RequestUri?.AbsolutePath.EndsWith("/removed.png") == true) return (Outcome.Missing, "", 0, null);

                var type = resp.Content.Headers.ContentType?.MediaType;
                if (type != null && (type.StartsWith("text/") || type.Contains("json") || type.Contains("xml")))
                    return (Outcome.NotMedia, "", 0, null);
                if (resp.Content.Headers.ContentLength > MaxBytes) return (Outcome.TooBig, "", 0, null);

                var name = t.Name;
                if (Path.GetExtension(name) is "" && type != null && ExtByType.TryGetValue(type, out var e)) name += e;
                if (!MediaExts.Contains(Path.GetExtension(name))) return (Outcome.NotMedia, "", 0, null);
                var dest = Path.Combine(linksDir, name);
                part = dest + ".part";
                long total = 0;
                await using (var fs = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, true))
                await using (var src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
                {
                    var buf = new byte[1 << 16];
                    int n;
                    while ((n = await src.ReadAsync(buf, ct).ConfigureAwait(false)) > 0)
                    {
                        total += n;
                        if (total > MaxBytes) break;
                        await fs.WriteAsync(buf.AsMemory(0, n), ct).ConfigureAwait(false);
                    }
                }
                if (total > MaxBytes) { File.Delete(part); return (Outcome.TooBig, "", 0, null); }
                if (total == 0) { File.Delete(part); return (Outcome.Missing, "", 0, null); }
                File.Move(part, dest, overwrite: true);
                return (Outcome.Ok, name, total, type);
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException
                                       || ex is TaskCanceledException && !ct.IsCancellationRequested)
            {
                if (part != null) try { File.Delete(part); } catch { }
                if (attempt >= 2) return (Outcome.Failed, "", 0, null);
                await Task.Delay(1500 * (attempt + 1), ct).ConfigureAwait(false);
            }
            catch
            {
                if (part != null) try { File.Delete(part); } catch { }
                throw;
            }
        }
    }
}
