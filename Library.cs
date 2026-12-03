using System.IO;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace ThreadKeeper;

public enum ThreadStatus { Live, Archived, Gone }

/// <summary>Summary of a saved thread, stored as meta.json next to thread.json.</summary>
public sealed class ThreadMeta
{
    public string Board { get; set; } = "";
    public long No { get; set; }
    public string Subject { get; set; } = "";
    public string Teaser { get; set; } = "";
    public DateTimeOffset AddedAt { get; set; }
    public DateTimeOffset? LastChecked { get; set; }
    public DateTimeOffset? LastChanged { get; set; }
    public DateTimeOffset? ServerLastModified { get; set; }
    public ThreadStatus Status { get; set; }
    public bool Watching { get; set; }
    public int Posts { get; set; }
    public int Images { get; set; }
    public int DeletedPosts { get; set; }
    public long LastPostNo { get; set; }
    public long OpTime { get; set; }
    public long? OpTim { get; set; }
    public bool OpSpoiler { get; set; }
    public string? SemanticUrl { get; set; }
    /// <summary>Archive site that supplied posts or files (e.g. "desuarchive"), and the thread's page there.</summary>
    public string? ArchiveSource { get; set; }
    public string? ArchiveUrl { get; set; }
    /// <summary>Files 4chan answered 404 for. Not retried.</summary>
    public List<string> MissingFiles { get; set; } = new();
    /// <summary>Last time posts or files were written.</summary>
    public DateTimeOffset? FilesChangedAt { get; set; }
    /// <summary>Stored in one file (thread.zip). The folder/pack on disk is what counts; this is for the list.</summary>
    public bool Packed { get; set; }
    /// <summary>Files behind links in posts (catbox, vocaroo, …) have been looked for at least once.</summary>
    public bool LinksChecked { get; set; }
    /// <summary>
    /// Set by an earlier version that re-encoded images to save space (changing their MD5). While above 0,
    /// the original files still need to be fetched again.
    /// </summary>
    public long CompressSaved { get; set; }

    [JsonIgnore] public ThreadRef Ref => new(Board, No);
}

/// <summary>Per-thread reading state (view.json). Only the UI writes it.</summary>
public sealed class ViewState
{
    public long LastPost { get; set; }
    public int SeenPosts { get; set; }
    public long SeenMaxNo { get; set; }
}

/// <summary>
/// The library folder. Layout:
///   &lt;root&gt;/&lt;board&gt;/&lt;no&gt;/thread.json   posts as returned by the 4chan API, merged across refreshes
///   &lt;root&gt;/&lt;board&gt;/&lt;no&gt;/meta.json     ThreadMeta
///   &lt;root&gt;/&lt;board&gt;/&lt;no&gt;/view.json     ViewState
///   &lt;root&gt;/&lt;board&gt;/&lt;no&gt;/media/&lt;tim&gt;&lt;ext&gt;
///   &lt;root&gt;/&lt;board&gt;/&lt;no&gt;/thumbs/&lt;tim&gt;s.jpg  (only from older versions, where the full file is missing)
///   &lt;root&gt;/_flags/...                    flag and spoiler images shared by all threads
/// </summary>
public sealed class Library
{
    static readonly object MetaLock = new();
    static readonly Regex NoRx = new(@"^\d{1,12}$", RegexOptions.Compiled);

    public static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    public string Root { get; }

    public Library(string root)
    {
        Root = Path.GetFullPath(root);
    }

    public string ThreadDir(ThreadRef r) => Path.Combine(Root, r.Board, r.No.ToString());
    public string ThreadJsonPath(ThreadRef r) => Path.Combine(ThreadDir(r), "thread.json");
    public string FlagsDir => Path.Combine(Root, "_flags");
    public string SpoilerDir => Path.Combine(FlagsDir, "spoilers");

    public string PackPath(ThreadRef r) => Path.Combine(ThreadDir(r), ThreadPack.FileName);
    public bool IsPacked(ThreadRef r) => ThreadPack.IsPacked(ThreadDir(r));
    public bool Contains(ThreadRef r) => File.Exists(ThreadJsonPath(r)) || File.Exists(PackPath(r));

    /// <summary>thread.json's text, from the folder or the pack.</summary>
    public string ReadThreadText(ThreadRef r)
    {
        var path = ThreadJsonPath(r);
        if (File.Exists(path) || !File.Exists(PackPath(r))) return File.ReadAllText(path);
        var idx = PackIndex.Load(PackPath(r));
        using var s = idx.Open(idx.Find("thread.json") ?? throw new IOException("The pack has no thread.json."));
        using var rd = new StreamReader(s);
        return rd.ReadToEnd();
    }

    /// <summary>The thread's saved files ("media/x.jpg", "thumbs/xs.jpg", "links/…"), from the folder or the pack.</summary>
    public List<string> ListFiles(ThreadRef r)
    {
        var files = new List<string>();
        var dir = ThreadDir(r);
        if (IsPacked(r))
        {
            files.AddRange(PackIndex.Load(PackPath(r)).Entries.Select(e => e.Name)
                .Where(n => n.StartsWith("media/") || n.StartsWith("thumbs/") || n.StartsWith(LinkFiles.Dir + "/")));
            return files;
        }
        foreach (var sub in new[] { "thumbs", "media", LinkFiles.Dir })
        {
            var d = Path.Combine(dir, sub);
            if (!Directory.Exists(d)) continue;
            foreach (var f in Directory.EnumerateFiles(d))
                if (!f.EndsWith(".part") && !f.EndsWith(".tmp") && !f.EndsWith(".orig")) files.Add($"{sub}/{Path.GetFileName(f)}");
        }
        return files;
    }

    /// <summary>Opens one of the thread's files ("media/x.jpg") from the folder or the pack; null if absent.</summary>
    public Stream? OpenThreadFile(ThreadRef r, string rel)
    {
        if (IsPacked(r))
        {
            var idx = PackIndex.Load(PackPath(r));
            return idx.Find(rel) is { } e ? idx.Open(e) : null;
        }
        var path = Path.Combine(ThreadDir(r), rel.Replace('/', Path.DirectorySeparatorChar));
        return File.Exists(path) ? new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete) : null;
    }

    public List<ThreadMeta> Scan()
    {
        var list = new List<ThreadMeta>();
        if (!Directory.Exists(Root)) return list;
        foreach (var boardDir in SafeDirs(Root))
        {
            var board = Path.GetFileName(boardDir);
            if (!ThreadRef.BoardRx.IsMatch(board)) continue;
            foreach (var threadDir in SafeDirs(boardDir))
            {
                var name = Path.GetFileName(threadDir);
                if (!NoRx.IsMatch(name) || !long.TryParse(name, out var no)) continue;
                var r = new ThreadRef(board, no);
                if (!Contains(r)) continue;
                var meta = LoadMeta(r) ?? RebuildMeta(r, threadDir);
                if (meta != null) list.Add(meta);
            }
        }
        return list;
    }

    static IEnumerable<string> SafeDirs(string dir)
    {
        try { return Directory.GetDirectories(dir); }
        catch (Exception) { return Array.Empty<string>(); }
    }

    ThreadMeta? RebuildMeta(ThreadRef r, string dir)
    {
        try
        {
            var posts = LoadPosts(r);
            if (posts.Count == 0) return null;
            return UpdateMeta(r, m =>
            {
                m.AddedAt = Directory.GetCreationTime(dir);
                Summarize(m, posts);
            });
        }
        catch (Exception) { return null; }
    }

    public ThreadMeta? LoadMeta(ThreadRef r)
    {
        var path = Path.Combine(ThreadDir(r), "meta.json");
        lock (MetaLock)
        {
            try
            {
                if (!File.Exists(path)) return null;
                var m = JsonSerializer.Deserialize<ThreadMeta>(File.ReadAllText(path), Json);
                if (m == null) return null;
                m.Board = r.Board;   // folder name wins over file contents
                m.No = r.No;
                return m;
            }
            catch (Exception) { return null; }
        }
    }

    /// <summary>Read-modify-write of meta.json under a lock, so the UI and the downloader don't overwrite each other.</summary>
    public ThreadMeta UpdateMeta(ThreadRef r, Action<ThreadMeta> change)
    {
        lock (MetaLock)
        {
            var m = LoadMeta(r) ?? new ThreadMeta { AddedAt = DateTimeOffset.Now };
            m.Board = r.Board;
            m.No = r.No;
            change(m);
            Directory.CreateDirectory(ThreadDir(r));
            WriteAtomic(Path.Combine(ThreadDir(r), "meta.json"), JsonSerializer.Serialize(m, Json));
            return m;
        }
    }

    public ViewState? LoadView(ThreadRef r)
    {
        try
        {
            var path = Path.Combine(ThreadDir(r), "view.json");
            return File.Exists(path) ? JsonSerializer.Deserialize<ViewState>(File.ReadAllText(path), Json) : null;
        }
        catch (Exception) { return null; }
    }

    public void SaveView(ThreadRef r, ViewState v)
    {
        try
        {
            if (!Directory.Exists(ThreadDir(r))) return;
            WriteAtomic(Path.Combine(ThreadDir(r), "view.json"), JsonSerializer.Serialize(v, Json));
        }
        catch (Exception) { /* reading position is a convenience */ }
    }

    public JsonArray LoadPosts(ThreadRef r)
    {
        if (!Contains(r)) return new JsonArray();
        var node = JsonNode.Parse(ReadThreadText(r));
        return node?["posts"]?.AsArray() is { } arr ? (JsonArray)arr.DeepClone() : new JsonArray();
    }

    public static void WriteAtomic(string path, string text)
    {
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, text, new UTF8Encoding(false));
        File.Move(tmp, path, overwrite: true);
    }

    /// <summary>Fills the list-facing fields of the meta from the saved posts.</summary>
    public static void Summarize(ThreadMeta m, JsonArray posts)
    {
        if (posts.Count == 0 || posts[0] is not JsonObject op) return;
        m.Subject = PlainText(Str(op, "sub")).Trim();
        m.Teaser = Teaser(PlainText(Str(op, "com")));
        m.SemanticUrl = Str(op, "semantic_url");
        m.OpTime = Long(op, "time") ?? 0;
        m.OpTim = Long(op, "tim");
        m.OpSpoiler = Long(op, "spoiler") == 1;
        m.Posts = posts.Count;
        m.Images = posts.Count(p => p is JsonObject o && o.ContainsKey("tim"));
        m.DeletedPosts = posts.Count(p => p is JsonObject o && o.ContainsKey("_deleted"));
        m.LastPostNo = posts.Max(p => p is JsonObject o ? Long(o, "no") ?? 0 : 0);
        if (m.Status != ThreadStatus.Gone)
            m.Status = Long(op, "archived") == 1 ? ThreadStatus.Archived : ThreadStatus.Live;
    }

    public static string? Str(JsonObject o, string key) =>
        o.TryGetPropertyValue(key, out var v) && v is JsonValue jv && jv.TryGetValue<string>(out var s) ? s : null;

    public static long? Long(JsonObject o, string key) =>
        o.TryGetPropertyValue(key, out var v) && v is JsonValue jv && jv.TryGetValue<long>(out var l) ? l : null;

    static readonly Regex BrRx = new(@"<br\s*/?>", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex TagRx = new(@"<[^>]*>", RegexOptions.Compiled);
    static readonly Regex WsRx = new(@"\s+", RegexOptions.Compiled);

    public static string PlainText(string? html)
    {
        if (string.IsNullOrEmpty(html)) return "";
        var s = BrRx.Replace(html, "\n");
        s = TagRx.Replace(s, "");
        return WebUtility.HtmlDecode(s);
    }

    static string Teaser(string text)
    {
        var s = WsRx.Replace(text, " ").Trim();
        return s.Length > 240 ? s[..240] + "…" : s;
    }
}
