using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace ThreadKeeper;

/// <summary>A FoolFuuka-based 4chan archive (desuarchive, 4plebs, …). Url is the site root.</summary>
public sealed class ArchiveSite
{
    public string Name { get; set; } = "";
    public string Url { get; set; } = "";

    public ArchiveSite() { }
    public ArchiveSite(string name, string url) { Name = name; Url = url; }

    [JsonIgnore] public string Root => Url.TrimEnd('/');
    [JsonIgnore] public string Host => Uri.TryCreate(Url, UriKind.Absolute, out var u) ? u.Host : Url;
    public string ThreadUrl(ThreadRef r) => $"{Root}/{r.Board}/thread/{r.No}/";

    /// <summary>
    /// Tried in this order. Board coverage is discovered at runtime (FoolFuuka answers "No board selected"
    /// for boards a site doesn't archive). The last three currently put a Cloudflare browser check in front
    /// of their API; they are tried anyway and reported as blocked, in case that changes.
    /// </summary>
    public static List<ArchiveSite> Defaults() =>
    [
        new("desuarchive", "https://desuarchive.org"),
        new("4plebs", "https://archive.4plebs.org"),
        new("b4k", "https://arch.b4k.dev"),
        new("archived.moe", "https://archived.moe"),
        new("thebarchive", "https://thebarchive.com"),
        new("archiveofsins", "https://archiveofsins.com"),
    ];
}

/// <summary>A thread found on an archive, converted to 4chan API post objects.</summary>
public sealed class ArchiveFetch
{
    public required ArchiveSite Site { get; init; }
    public required JsonArray Posts { get; init; }
    /// <summary>Post number → archive URLs of its full file and thumbnail (either may be null).</summary>
    public required Dictionary<long, (string? Full, string? Thumb)> Media { get; init; }
}

public static class ArchiveReader
{
    // Remembered for the app session so we don't keep asking sites about boards they don't have.
    static readonly ConcurrentDictionary<string, bool> NoBoard = new();
    static readonly ConcurrentDictionary<string, bool> Blocked = new();

    public static async Task<(ArchiveFetch? Found, List<string> Notes)> FindAsync(ChanClient client,
        IEnumerable<ArchiveSite> sites, ThreadRef r, IReadOnlySet<long> knownNos, CancellationToken ct)
    {
        var notes = new List<string>();
        foreach (var site in sites)
        {
            if (string.IsNullOrWhiteSpace(site.Url) || !Uri.TryCreate(site.Url, UriKind.Absolute, out var u)
                || u.Scheme != Uri.UriSchemeHttps) continue;

            var boardKey = site.Host + "|" + r.Board;
            if (NoBoard.ContainsKey(boardKey)) continue;
            if (Blocked.ContainsKey(site.Host))
            {
                notes.Add($"{site.Name}: blocks apps (Cloudflare)");
                continue;
            }

            ChanClient.TextResult resp;
            try
            {
                resp = await client.GetTextAsync($"{site.Root}/_/api/chan/thread/?board={r.Board}&num={r.No}", ct)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
            {
                notes.Add($"{site.Name}: unreachable");
                continue;
            }

            if (resp.Challenge)
            {
                Blocked[site.Host] = true;
                notes.Add($"{site.Name}: blocks apps (Cloudflare)");
                continue;
            }

            JsonNode? root = null;
            try { root = JsonNode.Parse(resp.Body); } catch (Exception) { }
            var error = root is JsonObject o && o["error"] is JsonValue ev ? ev.ToString() : null;

            if (resp.Status == 422 || error?.Contains("No board", StringComparison.OrdinalIgnoreCase) == true)
            {
                NoBoard[boardKey] = true;
                continue;   // not worth a note: the site simply doesn't cover this board
            }
            if (error != null || root is not JsonObject obj || resp.Status != 200)
            {
                notes.Add($"{site.Name}: {(error != null ? "not archived" : $"error {resp.Status}")}");
                continue;
            }

            var thread = obj[r.No.ToString()] as JsonObject
                         ?? obj.Select(kv => kv.Value).OfType<JsonObject>().FirstOrDefault(t => t["op"] != null);
            if (thread?["op"] is not JsonObject)
            {
                notes.Add($"{site.Name}: unexpected answer");
                continue;
            }
            return (Convert(site, r, thread, knownNos), notes);
        }
        // Every reachable site said it doesn't carry this board: say that, not just which sites were blocked.
        if (!notes.Any(n => !n.EndsWith("(Cloudflare)")))
            notes.Insert(0, $"none of the archives that allow apps cover /{r.Board}/");
        return (null, notes);
    }

    // ───────────── FoolFuuka → 4chan API post objects ─────────────

    static readonly TimeZoneInfo Eastern = FindEastern();

    static TimeZoneInfo FindEastern()
    {
        try { return TimeZoneInfo.FindSystemTimeZoneById("Eastern Standard Time"); }
        catch (Exception) { return TimeZoneInfo.Utc; }
    }

    static readonly Dictionary<string, string> Capcodes = new()
    {
        ["M"] = "mod", ["A"] = "admin", ["D"] = "developer", ["V"] = "verified", ["F"] = "founder", ["G"] = "manager",
    };

    static ArchiveFetch Convert(ArchiveSite site, ThreadRef r, JsonObject thread, IReadOnlySet<long> knownNos)
    {
        var raw = new List<JsonObject> { (JsonObject)thread["op"]! };
        switch (thread["posts"])
        {
            case JsonObject po: raw.AddRange(po.Select(kv => kv.Value).OfType<JsonObject>()); break;
            case JsonArray pa: raw.AddRange(pa.OfType<JsonObject>()); break;
        }

        // Ghost posts (subnum != 0) were made on the archive itself, not on 4chan: leave them out.
        raw = raw.Where(p => (Num(p["subnum"]) ?? 0) == 0 && Num(p["num"]) is > 0).ToList();
        var nos = new HashSet<long>(knownNos);
        foreach (var p in raw) nos.Add(Num(p["num"])!.Value);

        var posts = new JsonArray();
        var media = new Dictionary<long, (string?, string?)>();
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        foreach (var fp in raw.OrderBy(p => Num(p["num"])))
        {
            long no = Num(fp["num"])!.Value;
            bool isOp = no == r.No || Num(fp["op"]) == 1;
            long time = Num(fp["timestamp"]) ?? 0;

            var p = new JsonObject
            {
                ["no"] = no,
                ["resto"] = isOp ? 0 : r.No,
                ["time"] = time,
                ["now"] = FormatNow(time),
                ["name"] = WebUtility.HtmlEncode(Str(fp["name"]) ?? "Anonymous"),
            };
            if (Str(fp["trip"]) is { Length: > 0 } trip) p["trip"] = trip;
            if (Str(fp["title"]) is { Length: > 0 } title) p["sub"] = WebUtility.HtmlEncode(title);
            if (Str(fp["poster_hash"]) is { Length: > 0 } id) p["id"] = id;
            if (Str(fp["poster_country"]) is { Length: > 0 } cc)
            {
                p["country"] = cc.ToUpperInvariant();
                if (Str(fp["poster_country_name"]) is { Length: > 0 } cn) p["country_name"] = cn;
            }
            if (Str(fp["capcode"]) is { } cap && Capcodes.TryGetValue(cap, out var capName)) p["capcode"] = capName;
            if (Str(fp["comment"]) is { Length: > 0 } com) p["com"] = CommentToHtml(com, r, nos);
            if (isOp)
            {
                if (Num(fp["sticky"]) == 1) p["sticky"] = 1;
                if (Num(fp["locked"]) == 1) p["closed"] = 1;
            }
            if (Num(fp["deleted"]) == 1)
                p["_deleted"] = Num(fp["timestamp_expired"]) is > 0 and var exp ? exp : now;

            if (fp["media"] is JsonObject m && Str(m["media_orig"]) is { Length: > 0 } orig)
            {
                var ext = Path.GetExtension(orig).ToLowerInvariant();
                long? tim = TimFromExif(Str(m["exif"])) ?? TimFromExif(Str(fp["exif"]));
                if (tim == null && long.TryParse(Path.GetFileNameWithoutExtension(orig), out var t)) tim = t;
                if (tim != null && ext.Length > 1)
                {
                    var fname = Str(m["media_filename"]) ?? orig;
                    p["tim"] = tim;
                    p["ext"] = ext;
                    p["filename"] = WebUtility.HtmlEncode(Path.GetFileNameWithoutExtension(fname));
                    if (Num(m["media_size"]) is { } sz) p["fsize"] = sz;
                    if (Num(m["media_w"]) is { } w) p["w"] = w;
                    if (Num(m["media_h"]) is { } h) p["h"] = h;
                    if (Num(m["preview_w"]) is { } tw) p["tn_w"] = tw;
                    if (Num(m["preview_h"]) is { } th) p["tn_h"] = th;
                    if (Str(m["media_hash"]) is { Length: > 0 } md5) p["md5"] = md5;
                    if (Num(m["spoiler"]) == 1) p["spoiler"] = 1;
                    if (Num(m["banned"]) == 1) p["_filedeleted"] = true;
                    media[no] = (Str(m["media_link"]), Str(m["thumb_link"]));
                }
            }
            p["_source"] = site.Name;
            posts.Add(p);
        }
        return new ArchiveFetch { Site = site, Posts = posts, Media = media };
    }

    static string FormatNow(long unix)
    {
        var et = TimeZoneInfo.ConvertTime(DateTimeOffset.FromUnixTimeSeconds(unix), Eastern);
        return et.ToString("MM/dd/yy(ddd)HH:mm:ss", CultureInfo.InvariantCulture);
    }

    static long? TimFromExif(string? exif)
    {
        if (string.IsNullOrEmpty(exif)) return null;
        try { return JsonNode.Parse(exif)?["tim"] is JsonValue v && v.TryGetValue<long>(out var t) ? t : null; }
        catch (Exception) { return null; }
    }

    // Archive values arrive as numbers, numeric strings, null or false.
    static long? Num(JsonNode? n)
    {
        if (n is not JsonValue v) return null;
        if (v.TryGetValue<long>(out var l)) return l;
        if (v.TryGetValue<string>(out var s) && long.TryParse(s, out l)) return l;
        return null;
    }

    static string? Str(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    // ───────────── archive comment markup → 4chan comment HTML ─────────────

    static readonly Regex CodeRx = new(@"\[code\](.*?)\[/code\]", RegexOptions.Singleline | RegexOptions.Compiled);
    static readonly Regex CrossRx = new(@"&gt;&gt;&gt;/([a-z0-9]{1,10})/(\d+)?", RegexOptions.Compiled);
    static readonly Regex QuoteRx = new(@"(?<!&gt;)&gt;&gt;(\d{1,12})", RegexOptions.Compiled);
    static readonly Regex NotGreenRx = new(@"^&gt;&gt;(?:\d|&gt;/)", RegexOptions.Compiled);
    static readonly Regex OtherTagRx = new(
        @"\[/?(?:sjis|shiftjis|math|eqn|moot|b|i|u|o|qstcolor[^\]]*|fortune[^\]]*)\]", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public static string CommentToHtml(string text, ThreadRef r, IReadOnlySet<long> threadNos)
    {
        var sb = new StringBuilder();
        var enc = WebUtility.HtmlEncode(text.Replace("\r\n", "\n"));
        int last = 0;
        foreach (Match m in CodeRx.Matches(enc))
        {
            AppendText(sb, enc[last..m.Index], r, threadNos);
            sb.Append("<pre class=\"prettyprint\">").Append(m.Groups[1].Value.Trim('\n').Replace("\n", "<br>")).Append("</pre>");
            last = m.Index + m.Length;
        }
        AppendText(sb, enc[last..], r, threadNos);
        return sb.ToString();
    }

    static void AppendText(StringBuilder sb, string enc, ThreadRef r, IReadOnlySet<long> nos)
    {
        if (enc.Length == 0) return;
        enc = enc.Replace("[spoiler]", "<s>").Replace("[/spoiler]", "</s>");
        enc = enc.Replace("[banned]", "<strong class=\"banned\">").Replace("[/banned]", "</strong>");
        enc = OtherTagRx.Replace(enc, "");

        var lines = enc.Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            if (i > 0) sb.Append("<br>");
            var line = lines[i];
            // ">text" is greentext; ">>123" and ">>>/g/" at the start of a line are links, not greentext.
            bool green = line.StartsWith("&gt;") && !NotGreenRx.IsMatch(line);
            line = CrossRx.Replace(line, m => m.Groups[2].Success
                ? $"<a href=\"//boards.4chan.org/{m.Groups[1].Value}/thread/{m.Groups[2].Value}\" class=\"quotelink\">&gt;&gt;&gt;/{m.Groups[1].Value}/{m.Groups[2].Value}</a>"
                : $"<a href=\"//boards.4chan.org/{m.Groups[1].Value}/\" class=\"quotelink\">&gt;&gt;&gt;/{m.Groups[1].Value}/</a>");
            line = QuoteRx.Replace(line, m =>
            {
                var n = long.Parse(m.Groups[1].Value);
                return nos.Contains(n)
                    ? $"<a href=\"#p{n}\" class=\"quotelink\">&gt;&gt;{n}</a>"
                    : $"<span class=\"deadlink\">&gt;&gt;{n}</span>";
            });
            sb.Append(green ? $"<span class=\"quote\">{line}</span>" : line);
        }
    }
}
