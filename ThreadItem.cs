using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Windows.Media.Imaging;

namespace ThreadKeeper;

/// <summary>One row in the saved-threads list.</summary>
public sealed class ThreadItem : INotifyPropertyChanged
{
    readonly string _root;
    ImageSource? _thumb;
    bool _busy;

    public ThreadItem(ThreadMeta meta, ViewState? view, string libraryRoot)
    {
        Meta = meta;
        View = view;
        _root = libraryRoot;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public ThreadMeta Meta { get; private set; }
    public ViewState? View { get; set; }
    public bool ViewDirty { get; set; }
    public ThreadRef Ref => Meta.Ref;
    public DateTimeOffset AddedAt => Meta.AddedAt;

    // Sort keys for the list (see ThreadSort).
    /// <summary>When new posts last arrived in this copy (or when it was saved).</summary>
    public DateTimeOffset UpdatedAt => Meta.LastChanged ?? Meta.AddedAt;
    /// <summary>When the thread was started on 4chan (Unix time of the first post).</summary>
    public long StartedAt => Meta.OpTime;
    public int Replies => Math.Max(0, Meta.Posts - 1);
    public int Files => Meta.Images;
    /// <summary>Where the board is on 4chan's front page (for grouping by board).</summary>
    public int BoardRank => Boards.Rank(Meta.Board);
    /// <summary>The group a thread is in when grouped by board: "/co/ – Comics &amp; Cartoons".</summary>
    public string BoardHeading => Boards.Heading(Meta.Board);
    /// <summary>Title for A–Z order: case-insensitive, ignoring leading quotes, '>' and other punctuation.</summary>
    public string TitleKey => new string(Title.SkipWhile(c => !char.IsLetterOrDigit(c)).ToArray()).ToLowerInvariant();

    public bool Busy
    {
        get => _busy;
        set { _busy = value; Changed(); }
    }

    public string BoardLabel => $"/{Meta.Board}/";

    public string Title =>
        !string.IsNullOrWhiteSpace(Meta.Subject) ? Meta.Subject
        : !string.IsNullOrWhiteSpace(Meta.Teaser) ? Meta.Teaser
        : $"No.{Meta.No}";

    public string Snippet => string.IsNullOrWhiteSpace(Meta.Subject) ? "" : Meta.Teaser;
    public Visibility SnippetVisibility => Snippet.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    public string Stats
    {
        get
        {
            var s = $"{Math.Max(0, Meta.Posts - 1)} replies · {Meta.Images} files";
            if (Meta.DeletedPosts > 0) s += $" · {Meta.DeletedPosts} deleted";
            if (Meta.Packed) s += " · packed";
            return s + " · " + Meta.AddedAt.LocalDateTime.ToString("d MMM yyyy");
        }
    }

    public int Unseen => View != null && Meta.Posts > View.SeenPosts ? Meta.Posts - View.SeenPosts : 0;
    public string UnseenLabel => Unseen > 0 ? $"+{Unseen} new" : "";

    public string StatusLabel =>
        Busy ? "Saving…"
        : Meta.Status switch
        {
            ThreadStatus.Gone => Meta.ArchiveSource != null ? $"404 · {Meta.ArchiveSource}" : "404",
            ThreadStatus.Archived => "Archived",
            _ => Meta.Watching ? "● Watching" : "Live",
        };

    public Brush StatusBrush => (Brush)Application.Current.Resources[
        Busy ? "Accent"
        : Meta.Status switch
        {
            ThreadStatus.Gone => "Bad",
            ThreadStatus.Archived => "Warn",
            _ => Meta.Watching ? "Good" : "SubFg",
        }];

    static readonly SemaphoreSlim ThumbGate = new(2);
    bool _thumbLoading, _thumbFinal;
    long? _thumbTim;

    /// <summary>
    /// The OP's file scaled down (there are no saved thumbnails): decoded off the UI thread, since full images
    /// can be large. Spoilered OPs show the board's spoiler image, like 4chan's catalog.
    /// </summary>
    public ImageSource? Thumb
    {
        get
        {
            if (Meta.OpTim is not { } tim) return null;
            if ((_thumb != null && _thumbTim == tim && _thumbFinal) || _thumbLoading) return _thumb;
            _thumbLoading = true;
            string root = _root, board = Meta.Board, dir = Path.Combine(_root, Meta.Board, Meta.No.ToString());
            long no = Meta.No;
            bool spoiler = Meta.OpSpoiler;
            var ui = TaskScheduler.FromCurrentSynchronizationContext();
            Task.Run(async () =>
            {
                await ThumbGate.WaitAsync().ConfigureAwait(false);
                try { return ListThumbs.Load(root, dir, board, no, tim, spoiler); }
                finally { ThumbGate.Release(); }
            }).ContinueWith(t =>
            {
                _thumbLoading = false;
                if (t.IsCompletedSuccessfully && t.Result.Image is { } img)
                {
                    _thumb = img;
                    _thumbTim = tim;
                    _thumbFinal = t.Result.Final;
                    PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Thumb)));
                }
            }, ui);
            return _thumb;
        }
    }

    public void Update(ThreadMeta meta)
    {
        Meta = meta;
        if (!_thumbFinal || _thumbTim != meta.OpTim) _thumbFinal = false;   // look again (file may have arrived)
        Changed();
    }

    /// <summary>Re-raise everything (theme change, view state change).</summary>
    public void Changed() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));

    public bool Matches(string[] terms)
    {
        if (terms.Length == 0) return true;
        foreach (var t in terms)
        {
            if (BoardLabel.Contains(t, StringComparison.OrdinalIgnoreCase)) continue;
            if (Meta.No.ToString().Contains(t)) continue;
            if (Meta.Subject.Contains(t, StringComparison.OrdinalIgnoreCase)) continue;
            if (Meta.Teaser.Contains(t, StringComparison.OrdinalIgnoreCase)) continue;
            return false;
        }
        return true;
    }
}

/// <summary>Small images for the thread list, made from full files.</summary>
static class ListThumbs
{
    const int Px = 112;
    static readonly string[] ImageExts = [".jpg", ".jpeg", ".png", ".gif", ".webp", ".bmp"];

    public static (ImageSource? Image, bool Final) Load(string root, string dir, string board, long no, long tim, bool spoiler)
    {
        if (spoiler && SpoilerImage(root, board, no) is { } sp && FromStream(File.OpenRead(sp)) is { } spImg) return (spImg, true);

        // The thread may be a folder or packed into thread.zip; the library reads either.
        var lib = new Library(root);
        var r = new ThreadRef(board, no);
        List<string> files;
        try { files = lib.ListFiles(r); }
        catch (Exception) { return (null, false); }
        var full = files.FirstOrDefault(f => f.StartsWith($"media/{tim}."));
        if (full != null)
        {
            var ext = Path.GetExtension(full).ToLowerInvariant();
            ImageSource? img = null;
            if (ImageExts.Contains(ext))
            {
                try { img = FromStream(lib.OpenThreadFile(r, full)); } catch (Exception) { }
            }
            else if (!lib.IsPacked(r))
            {
                img = ShellThumbnail(Path.Combine(dir, full.Replace('/', Path.DirectorySeparatorChar)));
            }
            else
            {
                // Windows needs a file to make a video thumbnail from: a temporary copy out of the pack.
                var tmp = Path.Combine(Path.GetTempPath(), "ThreadKeeper", "listthumb", $"{board}-{tim}{ext}");
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(tmp)!);
                    using (var src = lib.OpenThreadFile(r, full))
                    using (var dst = File.Create(tmp))
                        src?.CopyTo(dst);
                    img = ShellThumbnail(tmp);
                }
                catch (Exception) { }
                finally { try { File.Delete(tmp); } catch { } }
            }
            if (img != null) return (img, true);
        }
        // Saved by an older version, whose full file never arrived.
        var legacy = $"thumbs/{tim}s.jpg";
        if (!files.Contains(legacy)) return (null, false);
        try { return (FromStream(lib.OpenThreadFile(r, legacy)), false); }
        catch (Exception) { return (null, false); }
    }

    /// <summary>Same choice as the viewer: one of the board's custom spoilers by post number, else the default.</summary>
    public static string? SpoilerImage(string root, string board, long no)
    {
        var dir = Path.Combine(root, "_flags", "spoilers");
        if (!Directory.Exists(dir)) return null;
        var rx = new System.Text.RegularExpressions.Regex($@"^spoiler-{board}(\d+)\.png$");
        var custom = Directory.EnumerateFiles(dir, $"spoiler-{board}*.png")
            .Select(f => (f, m: rx.Match(Path.GetFileName(f)))).Where(x => x.m.Success)
            .OrderBy(x => int.Parse(x.m.Groups[1].Value)).Select(x => x.f).ToList();
        if (custom.Count > 0) return custom[(int)(no % custom.Count)];
        var def = Path.Combine(dir, "spoiler.png");
        return File.Exists(def) ? def : null;
    }

    static ImageSource? FromStream(Stream? stream)
    {
        if (stream == null) return null;
        try
        {
            var ms = new MemoryStream();
            using (stream) stream.CopyTo(ms);
            // Decode at list size; pick the side so the short edge still fills the square.
            ms.Position = 0;
            var dec = BitmapDecoder.Create(ms, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
            int w = dec.Frames[0].PixelWidth, h = dec.Frames[0].PixelHeight;
            ms.Position = 0;
            var bi = new BitmapImage();
            bi.BeginInit();
            bi.CacheOption = BitmapCacheOption.OnLoad;
            bi.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;   // (IgnoreImageCache throws with a StreamSource)
            if (w >= h) bi.DecodePixelHeight = Math.Min(Px, h); else bi.DecodePixelWidth = Math.Min(Px, w);
            bi.StreamSource = ms;
            bi.EndInit();
            bi.Freeze();
            return bi;
        }
        catch (Exception) { return null; }
    }

    // Videos: ask Windows for a frame (works where a codec for the format is installed).
    [ComImport, Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IShellItemImageFactory
    {
        [PreserveSig] int GetImage(SIZE size, int flags, out IntPtr hbm);
    }

    [StructLayout(LayoutKind.Sequential)]
    struct SIZE { public int cx, cy; }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
    static extern void SHCreateItemFromParsingName(string path, IntPtr pbc, [MarshalAs(UnmanagedType.LPStruct)] Guid riid,
        [MarshalAs(UnmanagedType.Interface)] out IShellItemImageFactory factory);

    [DllImport("gdi32.dll")]
    static extern bool DeleteObject(IntPtr h);

    static ImageSource? ShellThumbnail(string path)
    {
        ImageSource? result = null;
        var t = new Thread(() =>
        {
            try
            {
                SHCreateItemFromParsingName(path, IntPtr.Zero, typeof(IShellItemImageFactory).GUID, out var f);
                const int ThumbnailOnly = 0x8, BiggerSizeOk = 0x1;
                if (f.GetImage(new SIZE { cx = Px, cy = Px }, ThumbnailOnly | BiggerSizeOk, out var hbm) == 0 && hbm != IntPtr.Zero)
                {
                    try
                    {
                        var src = Imaging.CreateBitmapSourceFromHBitmap(hbm, IntPtr.Zero, Int32Rect.Empty,
                            BitmapSizeOptions.FromEmptyOptions());
                        src.Freeze();
                        result = src;
                    }
                    finally { DeleteObject(hbm); }
                }
                Marshal.ReleaseComObject(f);
            }
            catch (Exception) { }
        });
        t.SetApartmentState(ApartmentState.STA);
        t.IsBackground = true;
        t.Start();
        t.Join(TimeSpan.FromSeconds(10));
        return result;
    }
}

/// <summary>The thread list's sort orders. Each has a natural direction; "Reverse order" flips it.</summary>
public static class ThreadSort
{
    public sealed record Order(string Key, string Label, string Property, bool Descending);

    public static readonly Order[] All =
    [
        new("saved", "Date saved", nameof(ThreadItem.AddedAt), true),
        new("updated", "Last new posts", nameof(ThreadItem.UpdatedAt), true),
        new("started", "Thread started", nameof(ThreadItem.StartedAt), true),
        new("replies", "Replies", nameof(ThreadItem.Replies), true),
        new("files", "Files", nameof(ThreadItem.Files), true),
        new("title", "Title (A–Z)", nameof(ThreadItem.TitleKey), false),
    ];

    public static Order Get(string? key) => All.FirstOrDefault(o => o.Key == key) ?? All[0];

    /// <summary>
    /// Sets the view's order: the chosen key, then newest saved first for ties. Grouped by board, the groups run in
    /// the order of 4chan's front page and the chosen order applies inside each one.
    /// </summary>
    public static void Apply(System.ComponentModel.ICollectionView view, string? key, bool reversed, bool byBoard)
    {
        var o = Get(key);
        using (view.DeferRefresh())
        {
            view.SortDescriptions.Clear();
            view.GroupDescriptions.Clear();
            if (byBoard)
            {
                // Groups appear in the order of their first item, so sort by the board's place first.
                view.SortDescriptions.Add(new SortDescription(nameof(ThreadItem.BoardRank), ListSortDirection.Ascending));
                view.SortDescriptions.Add(new SortDescription(nameof(ThreadItem.BoardHeading), ListSortDirection.Ascending));
                view.GroupDescriptions.Add(new System.Windows.Data.PropertyGroupDescription(nameof(ThreadItem.BoardHeading)));
            }
            view.SortDescriptions.Add(new SortDescription(o.Property,
                o.Descending != reversed ? ListSortDirection.Descending : ListSortDirection.Ascending));
            if (o.Property != nameof(ThreadItem.AddedAt))
                view.SortDescriptions.Add(new SortDescription(nameof(ThreadItem.AddedAt), ListSortDirection.Descending));
        }
        // Re-sort as items change (new posts, a thread's title arriving, …), not only when the order is picked.
        if (view is ICollectionViewLiveShaping live && live.CanChangeLiveSorting)
        {
            live.LiveSortingProperties.Clear();
            foreach (var sd in view.SortDescriptions) live.LiveSortingProperties.Add(sd.PropertyName);
            live.IsLiveSorting = true;
        }
    }
}
