using System.Text.RegularExpressions;

namespace ThreadKeeper;

/// <summary>Identifies one thread: board + OP post number.</summary>
public readonly record struct ThreadRef(string Board, long No)
{
    public override string ToString() => $"/{Board}/{No}";
    public string WebUrl => $"https://boards.4chan.org/{Board}/thread/{No}";
    public string Key => $"{Board}/{No}";

    public static readonly Regex BoardRx = new(@"^[a-z0-9]{1,10}$", RegexOptions.Compiled);

    // boards.4chan.org/g/thread/123, boards.4channel.org/..., a.4cdn.org/g/thread/123.json, old /res/ links,
    // and the same thread on archive sites (desuarchive.org/g/thread/123/, archive.4plebs.org/..., warosu.org/...).
    static readonly Regex UrlRx = new(
        @"(?:4chan(?:nel)?\.org|4cdn\.org|desuarchive\.org|4plebs\.org|b4k\.(?:dev|co)|archived\.moe|thebarchive\.com" +
        @"|archiveofsins\.com|palanq\.win|warosu\.org|fireden\.net|arch\.b4k\.dev)/([a-z0-9]{1,10})/(?:thread|res)/(\d{1,12})",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    // ">>>/g/123456", "/g/123456", "g/123456" — only used for text the user typed.
    static readonly Regex ShortRx = new(
        @"(?<![\w/.])(?:>>>)?/?([a-z0-9]{1,10})/(?:thread/)?(\d{5,12})(?![\w/])",
        RegexOptions.Compiled);

    /// <summary>Finds every thread reference in a piece of text, without duplicates.</summary>
    public static List<ThreadRef> FindAll(string? text, bool allowShortForm)
    {
        var found = new List<ThreadRef>();
        if (string.IsNullOrWhiteSpace(text)) return found;

        foreach (Match m in UrlRx.Matches(text)) Add(m);
        if (allowShortForm)
            foreach (Match m in ShortRx.Matches(text)) Add(m);
        return found;

        void Add(Match m)
        {
            var board = m.Groups[1].Value.ToLowerInvariant();
            if (!long.TryParse(m.Groups[2].Value, out var no) || no <= 0) return;
            var r = new ThreadRef(board, no);
            if (!found.Contains(r)) found.Add(r);
        }
    }
}
