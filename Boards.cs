namespace ThreadKeeper;

/// <summary>4chan's boards in the order of its front page, column by column, for grouping the thread list.</summary>
public static class Boards
{
    static readonly (string Category, (string Board, string Title)[] Boards)[] FrontPage =
    [
        ("Japanese Culture", [
            ("a", "Anime & Manga"), ("c", "Anime/Cute"), ("w", "Anime/Wallpapers"), ("m", "Mecha"),
            ("cgl", "Cosplay & EGL"), ("cm", "Cute/Male"), ("f", "Flash"), ("n", "Transportation"),
            ("jp", "Otaku Culture"), ("vt", "Virtual YouTubers")]),
        ("Video Games", [
            ("v", "Video Games"), ("vg", "Video Game Generals"), ("vm", "Video Games/Multiplayer"),
            ("vmg", "Video Games/Mobile"), ("vp", "Pokémon"), ("vr", "Retro Games"), ("vrpg", "Video Games/RPG"),
            ("vst", "Video Games/Strategy")]),
        ("Interests", [
            ("co", "Comics & Cartoons"), ("g", "Technology"), ("tv", "Television & Film"), ("k", "Weapons"),
            ("o", "Auto"), ("an", "Animals & Nature"), ("tg", "Traditional Games"), ("sp", "Sports"),
            ("xs", "Extreme Sports"), ("pw", "Professional Wrestling"), ("sci", "Science & Math"),
            ("his", "History & Humanities"), ("int", "International"), ("out", "Outdoors"), ("toy", "Toys")]),
        ("Creative", [
            ("i", "Oekaki"), ("po", "Papercraft & Origami"), ("p", "Photography"), ("ck", "Food & Cooking"),
            ("ic", "Artwork/Critique"), ("wg", "Wallpapers/General"), ("lit", "Literature"), ("mu", "Music"),
            ("fa", "Fashion"), ("3", "3DCG"), ("gd", "Graphic Design"), ("diy", "Do It Yourself"),
            ("wsg", "Worksafe GIF"), ("qst", "Quests")]),
        ("Other", [
            ("biz", "Business & Finance"), ("trv", "Travel"), ("fit", "Fitness"), ("x", "Paranormal"),
            ("adv", "Advice"), ("lgbt", "LGBT"), ("mlp", "Pony"), ("news", "Current News"),
            ("wsr", "Worksafe Requests"), ("vip", "Very Important Posts")]),
        ("Misc.", [
            ("b", "Random"), ("r9k", "ROBOT9001"), ("pol", "Politically Incorrect"), ("bant", "International/Random"),
            ("soc", "Cams & Meetups"), ("s4s", "Shit 4chan Says"), ("trash", "Off-Topic")]),
        ("Adult", [
            ("s", "Sexy Beautiful Women"), ("hc", "Hardcore"), ("hm", "Handsome Men"), ("h", "Hentai"),
            ("e", "Ecchi"), ("u", "Yuri"), ("d", "Hentai/Alternative"), ("y", "Yaoi"), ("t", "Torrents"),
            ("hr", "High Resolution"), ("gif", "Adult GIF"), ("aco", "Adult Cartoons"), ("r", "Adult Requests")]),
    ];

    static readonly Dictionary<string, (int Rank, string Title)> Info = FrontPage
        .SelectMany(c => c.Boards).Select((b, i) => (b.Board, i, b.Title))
        .ToDictionary(x => x.Board, x => (x.i, x.Title));

    /// <summary>Position on the front page; boards it doesn't list (gone or new ones) come last, A–Z.</summary>
    public static int Rank(string board) => Info.TryGetValue(board, out var b) ? b.Rank : int.MaxValue;

    /// <summary>"/co/ – Comics &amp; Cartoons", or just "/xyz/" for a board not listed.</summary>
    public static string Heading(string board) =>
        Info.TryGetValue(board, out var b) ? $"/{board}/ – {b.Title}" : $"/{board}/";
}
