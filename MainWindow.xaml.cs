using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.VisualBasic.FileIO;
using Microsoft.Web.WebView2.Core;
using Microsoft.Win32;

namespace ThreadKeeper;

public partial class MainWindow : Window
{
    const string ViewerHost = "viewer.threadkeeper.example";
    const string ArchiveHost = "archive.threadkeeper.example";
    /// <summary>Files of packed threads, served out of thread.zip by OnPackRequest.</summary>
    const string PackHost = "pack.threadkeeper.example";

    readonly Settings _s = Settings.Load();
    readonly ChanClient _client = new();
    readonly SaveQueue _queue;
    readonly ObservableCollection<ThreadItem> _items = new();
    readonly ICollectionView _view;
    readonly DispatcherTimer _watchTimer = new() { Interval = TimeSpan.FromSeconds(20) };

    Library _lib;
    ThreadItem? _current;
    long? _currentNewAfter;
    long? _pendingScroll;
    bool _webReady;
    string _filter = "all";
    string[] _terms = [];
    string? _dismissedClip;
    List<ThreadRef> _clipRefs = new();
    string _idleText = "";

    public MainWindow()
    {
        InitializeComponent();
        Themes.Apply(_s.Theme);

        _lib = new Library(App.LibraryOverride ?? _s.LibraryFolder);
        _queue = new SaveQueue((job, progress, ct) =>
        {
            var opt = new SaveOptions(_s.WatchNewThreads, _s.UseArchives, _s.EffectiveArchives, _s.SaveLinks);
            if (job.RestoreOriginals) return ThreadSaver.RestoreOriginalsAsync(_client, job.Library, job.Ref, opt, progress, ct);
            if (job.LinksOnly) return ThreadSaver.LinksOnlyAsync(_client, job.Library, job.Ref, opt, progress, ct);
            return job.ArchiveOnly
                ? ThreadSaver.ArchiveOnlyAsync(_client, job.Library, job.Ref, opt, progress, ct)
                : ThreadSaver.SaveAsync(_client, job.Library, job.Ref, opt, progress, ct);
        });
        _queue.JobStarted += OnJobStarted;
        _queue.JobProgress += OnJobProgress;
        _queue.JobFinished += OnJobFinished;
        _queue.Idle += OnQueueIdle;

        _view = CollectionViewSource.GetDefaultView(_items);
        _view.Filter = o => o is ThreadItem t && PassesFilter(t);
        ThreadSort.Apply(_view, _s.ListSort, _s.ListSortReversed, _s.ListGroupByBoard);
        UpdateSortLabel();
        ThreadList.ItemsSource = _view;

        WatchNewCheck.IsChecked = _s.WatchNewThreads;
        _watchTimer.Tick += (_, _) => WatchTick();

        RestoreWindow();
    }

    // ───────────────────────────── startup / shutdown ─────────────────────────────

    void RestoreWindow()
    {
        if (_s.WinWidth is > 300 && _s.WinHeight is > 200)
        {
            Width = _s.WinWidth.Value;
            Height = _s.WinHeight.Value;
        }
        if (_s.WinLeft is { } l && _s.WinTop is { } t
            && l > SystemParameters.VirtualScreenLeft - 50 && t > SystemParameters.VirtualScreenTop - 50
            && l < SystemParameters.VirtualScreenLeft + SystemParameters.VirtualScreenWidth - 100
            && t < SystemParameters.VirtualScreenTop + SystemParameters.VirtualScreenHeight - 100)
        {
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = l;
            Top = t;
        }
        else
        {
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }
        if (_s.WinMaximized) WindowState = WindowState.Maximized;
        ListColumn.Width = new GridLength(Math.Clamp(_s.ListWidth, 260, 700));
    }

    async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        try { Directory.CreateDirectory(_lib.Root); } catch (Exception) { }
        LoadLibrary();
        UpdateToolbar();
        _watchTimer.Start();
        await InitWebAsync();
        WatchTick();
        // An earlier version re-encoded images of finished threads; put the originals (4chan's MD5) back.
        foreach (var i in _items.Where(i => i.Meta.CompressSaved > 0).ToList())
            _queue.Enqueue(new SaveJob(i.Ref, _lib, userInitiated: false) { RestoreOriginals = true });
        // Threads saved before links were followed: fetch what their catbox/vocaroo/… links point to.
        if (_s.SaveLinks)
            foreach (var i in _items.Where(i => !i.Meta.LinksChecked).ToList())
                _queue.Enqueue(new SaveJob(i.Ref, _lib, userInitiated: false) { LinksOnly = true });
        // Pack archived/404 threads in the background, once startup's own work has settled.
        await Task.Delay(TimeSpan.FromSeconds(8));
        if (_queue.Current == null) KickPack();
    }

    void Window_Closing(object? sender, CancelEventArgs e)
    {
        FlushViewState(_current);
        _queue.CancelAll();
        _packCts?.Cancel();
        _s.WinMaximized = WindowState == WindowState.Maximized;
        var b = WindowState == WindowState.Normal ? new Rect(Left, Top, Width, Height) : RestoreBounds;
        _s.WinLeft = b.Left;
        _s.WinTop = b.Top;
        _s.WinWidth = b.Width;
        _s.WinHeight = b.Height;
        _s.ListWidth = ListColumn.ActualWidth;
        if (Web.CoreWebView2 != null) _s.Zoom = Web.ZoomFactor;
        _s.Save();
    }

    void LoadLibrary()
    {
        _items.Clear();
        foreach (var meta in _lib.Scan())
            _items.Add(new ThreadItem(meta, _lib.LoadView(meta.Ref), _lib.Root));
        UpdateCount();
        UpdateEmptyState();
        SetIdleText(_items.Count == 0 ? "" : $"Library: {_lib.Root}");
    }

    // ───────────────────────────── WebView2 viewer ─────────────────────────────

    async Task InitWebAsync()
    {
        try
        {
            LoadViewer();
            var dataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "ThreadKeeper", "WebView2");
            var env = await CoreWebView2Environment.CreateAsync(null, dataDir);
            await Web.EnsureCoreWebView2Async(env);
        }
        catch (Exception ex)
        {
            EmptyTitle.Text = "The viewer could not start";
            EmptyBody.Text = "Thread Keeper shows threads with Microsoft Edge WebView2. " +
                             "Install the WebView2 Runtime from Microsoft and restart the app.\n\n" + ex.Message;
            return;
        }

        var core = Web.CoreWebView2;
        core.Settings.AreDevToolsEnabled = Debugger.IsAttached;
        core.Settings.AreHostObjectsAllowed = false;
        core.Settings.IsStatusBarEnabled = false;
        core.Settings.IsGeneralAutofillEnabled = false;
        core.Settings.IsPasswordAutosaveEnabled = false;
        MapLibrary();
        core.AddWebResourceRequestedFilter($"https://{ViewerHost}/*", CoreWebView2WebResourceContext.All);
        core.AddWebResourceRequestedFilter($"https://{PackHost}/*", CoreWebView2WebResourceContext.All);
        core.WebResourceRequested += (s, e) =>
        {
            if (new Uri(e.Request.Uri).Host.Equals(ViewerHost, StringComparison.OrdinalIgnoreCase)) OnViewerRequest(e);
            else OnPackRequest(s, e);
        };

        core.NavigationStarting += (_, a) =>
        {
            if (a.Uri.StartsWith($"https://{ViewerHost}/", StringComparison.OrdinalIgnoreCase)) return;
            a.Cancel = true;
            HandleDroppedText(a.Uri);   // a link dropped onto the viewer
        };
        core.NewWindowRequested += (_, a) =>
        {
            a.Handled = true;
            OpenExternal(a.Uri);
        };
        core.WebMessageReceived += OnWebMessage;
        Web.DefaultBackgroundColor = System.Drawing.Color.FromArgb(
            Themes.BackgroundOf(_s.Theme).R, Themes.BackgroundOf(_s.Theme).G, Themes.BackgroundOf(_s.Theme).B);
        Web.ZoomFactor = Math.Clamp(_s.Zoom, 0.25, 5);

        core.Navigate($"https://{ViewerHost}/viewer.html?v={_viewerStamp}");
    }

    string _viewerStamp = "";
    readonly Dictionary<string, byte[]> _viewerFiles = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The viewer page (embedded in the exe), served to WebView2 from memory by OnViewerRequest. It used to be
    /// copied to a folder and mapped to the host name, but WebView2 started refusing that folder (ERR_ACCESS_DENIED,
    /// "denied: …\viewer\viewer.html"), so no folder is involved any more. A content hash busts WebView2's cache.
    /// </summary>
    void LoadViewer()
    {
        var asm = Assembly.GetExecutingAssembly();
        foreach (var name in asm.GetManifestResourceNames().Where(n => n.StartsWith("tkviewer.")))
        {
            using var s = asm.GetManifestResourceStream(name)!;
            using var ms = new MemoryStream();
            s.CopyTo(ms);
            _viewerFiles[name["tkviewer.".Length..]] = ms.ToArray();
        }
        _viewerStamp = Convert.ToHexString(SHA1.HashData(_viewerFiles.OrderBy(f => f.Key).SelectMany(f => f.Value).ToArray()))[..10];
        foreach (var file in _viewerFiles.Keys.Where(f => f.EndsWith(".html")).ToList())
            _viewerFiles[file] = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(_viewerFiles[file]).Replace("{{v}}", _viewerStamp));

        // The copy older versions left in %LOCALAPPDATA%\ThreadKeeper\viewer isn't used any more.
        try
        {
            var old = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ThreadKeeper", "viewer");
            if (Directory.Exists(old)) Directory.Delete(old, true);
        }
        catch (Exception) { }
    }

    /// <summary>https://viewer.threadkeeper.example/{file}: viewer.html, viewer.css or viewer.js, from memory.</summary>
    void OnViewerRequest(CoreWebView2WebResourceRequestedEventArgs e)
    {
        var env = Web.CoreWebView2.Environment;
        var file = new Uri(e.Request.Uri).AbsolutePath.TrimStart('/');
        if (!_viewerFiles.TryGetValue(file, out var body))
        {
            e.Response = env.CreateWebResourceResponse(null, 404, "Not Found", "");
            return;
        }
        var type = Path.GetExtension(file).ToLowerInvariant() switch
        {
            ".html" => "text/html; charset=utf-8", ".css" => "text/css; charset=utf-8",
            ".js" => "text/javascript; charset=utf-8", _ => "application/octet-stream",
        };
        e.Response = env.CreateWebResourceResponse(new MemoryStream(body), 200, "OK",
            $"Content-Type: {type}\nContent-Length: {body.Length}");
    }

    void MapLibrary()
    {
        var core = Web.CoreWebView2;
        if (core == null) return;
        try { core.ClearVirtualHostNameToFolderMapping(ArchiveHost); } catch (Exception) { }
        Directory.CreateDirectory(_lib.Root);
        core.SetVirtualHostNameToFolderMapping(ArchiveHost, _lib.Root, CoreWebView2HostResourceAccessKind.Allow);
    }

    /// <summary>
    /// https://pack.threadkeeper.example/{board}/{no}/media/{file}: a file of a packed thread, read from thread.zip
    /// (or from the folder, if the thread was just unpacked). Honors Range requests, so videos can seek.
    /// The bytes are copied out, so no file stays open after the response.
    /// </summary>
    void OnPackRequest(object? sender, CoreWebView2WebResourceRequestedEventArgs e)
    {
        var env = Web.CoreWebView2.Environment;
        CoreWebView2WebResourceResponse NotFound() => env.CreateWebResourceResponse(null, 404, "Not Found", "");
        try
        {
            var parts = new Uri(e.Request.Uri).AbsolutePath.TrimStart('/').Split('/', 3);
            if (parts.Length < 3 || !ThreadRef.BoardRx.IsMatch(parts[0]) || !long.TryParse(parts[1], out var no)) { e.Response = NotFound(); return; }
            var rel = Uri.UnescapeDataString(parts[2]);
            if (!(rel.StartsWith("media/") || rel.StartsWith("thumbs/") || rel.StartsWith(LinkFiles.Dir + "/"))
                || rel.Contains("..") || rel.Contains('\\')) { e.Response = NotFound(); return; }
            var lib = _lib;
            var r = new ThreadRef(parts[0], no);

            long total;
            Func<long, long, byte[]> read;
            if (lib.IsPacked(r))
            {
                var idx = PackIndex.Load(lib.PackPath(r));
                if (idx.Find(rel) is not { } entry) { e.Response = NotFound(); return; }
                total = entry.Size;
                read = (from, len) =>
                {
                    using var st = entry.Method == 0 ? idx.OpenRange(entry, from, len) : idx.Open(entry);
                    if (entry.Method != 0) { var all = new MemoryStream(); st.CopyTo(all); return all.ToArray().AsSpan((int)from, (int)len).ToArray(); }
                    var buf = new byte[len];
                    st.ReadExactly(buf);
                    return buf;
                };
            }
            else
            {
                var path = Path.Combine(lib.ThreadDir(r), rel.Replace('/', '\\'));
                if (!File.Exists(path)) { e.Response = NotFound(); return; }
                total = new FileInfo(path).Length;
                read = (from, len) =>
                {
                    using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    fs.Position = from;
                    var buf = new byte[len];
                    fs.ReadExactly(buf);
                    return buf;
                };
            }

            var type = Path.GetExtension(rel).ToLowerInvariant() switch
            {
                ".jpg" or ".jpeg" => "image/jpeg", ".png" => "image/png", ".gif" => "image/gif", ".webp" => "image/webp",
                ".webm" => "video/webm", ".mp4" or ".m4v" => "video/mp4", ".mov" => "video/quicktime", ".pdf" => "application/pdf",
                ".avif" => "image/avif", ".bmp" => "image/bmp", ".mp3" => "audio/mpeg", ".ogg" or ".oga" or ".opus" => "audio/ogg",
                ".wav" => "audio/wav", ".flac" => "audio/flac", ".m4a" => "audio/mp4", ".aac" => "audio/aac",
                _ => "application/octet-stream",
            };
            var range = e.Request.Headers.Contains("Range") ? e.Request.Headers.GetHeader("Range") : null;
            var m = range == null ? null : System.Text.RegularExpressions.Regex.Match(range, @"^bytes=(\d*)-(\d*)$");
            if (m is { Success: true } && total > 0)
            {
                long from, to;
                if (m.Groups[1].Value == "") { from = Math.Max(0, total - long.Parse(m.Groups[2].Value)); to = total - 1; }
                else
                {
                    from = long.Parse(m.Groups[1].Value);
                    to = m.Groups[2].Value == "" ? total - 1 : Math.Min(total - 1, long.Parse(m.Groups[2].Value));
                }
                if (from >= total || to < from)
                {
                    e.Response = env.CreateWebResourceResponse(null, 416, "Range Not Satisfiable", $"Content-Range: bytes */{total}");
                    return;
                }
                to = Math.Min(to, from + 8 * 1024 * 1024 - 1);   // the player asks again for the rest
                var part = read(from, to - from + 1);
                e.Response = env.CreateWebResourceResponse(new MemoryStream(part), 206, "Partial Content",
                    $"Content-Type: {type}\nContent-Length: {part.Length}\nContent-Range: bytes {from}-{to}/{total}\nAccept-Ranges: bytes");
                return;
            }
            var body = read(0, total);
            e.Response = env.CreateWebResourceResponse(new MemoryStream(body), 200, "OK",
                $"Content-Type: {type}\nContent-Length: {body.Length}\nAccept-Ranges: bytes");
        }
        catch (Exception ex)
        {
            App.LogError(ex);
            e.Response = env.CreateWebResourceResponse(null, 500, "Error", "");
        }
    }

    void Post(object message)
    {
        if (!_webReady || Web.CoreWebView2 == null) return;
        Web.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(message));
    }

    void SendTheme() => Post(new { type = "theme", theme = Themes.Normalize(_s.Theme).ToLowerInvariant() });
    void SendPrefs() => Post(new { type = "prefs", hoverExpand = _s.HoverExpand });

    /// <summary>Sends the current thread to the viewer. preserve = keep the scroll position (refresh).</summary>
    void ShowCurrent(bool preserve)
    {
        UpdateToolbar();
        UpdateEmptyState();
        var item = _current;
        if (item == null)
        {
            Post(new { type = "clear" });
            return;
        }
        if (!_webReady) return;

        var r = item.Ref;
        var dir = _lib.ThreadDir(r);
        string data;
        bool packed;
        try
        {
            packed = _lib.IsPacked(r);
            data = _lib.ReadThreadText(r);
        }
        catch (Exception) { return; }

        if (!preserve)
            _currentNewAfter = item.View is { SeenMaxNo: > 0 } v && item.Meta.LastPostNo > v.SeenMaxNo ? v.SeenMaxNo : null;

        long? scrollTo = _pendingScroll;
        if (scrollTo == null && !preserve && item.View is { LastPost: > 0 } view) scrollTo = view.LastPost;
        _pendingScroll = null;

        List<string> files;
        try { files = _lib.ListFiles(r); }
        catch (Exception) { files = new(); }
        var flags = new List<string>();
        if (Directory.Exists(_lib.FlagsDir))
            foreach (var f in Directory.EnumerateFiles(_lib.FlagsDir, "*.*", System.IO.SearchOption.AllDirectories))
                if (f.EndsWith(".gif", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
                    flags.Add(Path.GetRelativePath(_lib.Root, f).Replace('\\', '/'));

        var links = new List<object>();
        if (files.Any(f => f.StartsWith(LinkFiles.Dir + "/")) || item.Meta.LinksChecked)
            foreach (var (url, le) in LinkFiles.Load(_lib, r))
                links.Add(new { url, post = le.Post, file = le.File, status = le.Status, size = le.Size });

        var header = new
        {
            type = "thread",
            board = r.Board,
            no = r.No,
            @base = $"https://{(packed ? PackHost : ArchiveHost)}/{r.Board}/{r.No}/",
            root = $"https://{ArchiveHost}/",
            preserve,
            scrollTo,
            newAfter = _currentNewAfter,
            files,
            flags,
            saved = _items.Select(i => i.Ref.Key).ToList(),
            links,
            status = item.Meta.Status.ToString().ToLowerInvariant(),
            archiveName = item.Meta.ArchiveSource,
            archiveUrl = item.Meta.ArchiveUrl,
            lastChecked = item.Meta.LastChecked?.ToUnixTimeSeconds(),
        };
        // Splice the raw thread JSON in rather than re-serializing it.
        var head = JsonSerializer.Serialize(header);
        var sb = new StringBuilder(head.Length + data.Length + 16);
        sb.Append(head, 0, head.Length - 1).Append(",\"data\":").Append(data).Append('}');
        Web.CoreWebView2.PostWebMessageAsJson(sb.ToString());

        // Everything up to here has now been seen.
        item.View ??= new ViewState();
        item.View.SeenPosts = item.Meta.Posts;
        item.View.SeenMaxNo = item.Meta.LastPostNo;
        item.ViewDirty = true;
        item.Changed();
        if (_filter == "new") _view.Refresh();
    }

    void OnWebMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        JsonElement m;
        try
        {
            using var doc = JsonDocument.Parse(e.WebMessageAsJson);
            m = doc.RootElement.Clone();
        }
        catch (Exception) { return; }
        if (m.ValueKind != JsonValueKind.Object || !m.TryGetProperty("type", out var typeEl)) return;

        switch (typeEl.GetString())
        {
            case "ready":
                _webReady = true;
                SendTheme();
                SendPrefs();
                ShowCurrent(preserve: false);
                break;

            case "pos":
                if (_current != null && Str(m, "board") == _current.Ref.Board && Long(m, "no") == _current.Ref.No
                    && Long(m, "post") is { } post)
                {
                    _current.View ??= new ViewState();
                    if (_current.View.LastPost != post)
                    {
                        _current.View.LastPost = post;
                        _current.ViewDirty = true;
                    }
                }
                break;

            case "open":
                if (Str(m, "board") is { } b && ThreadRef.BoardRx.IsMatch(b) && Long(m, "no") is { } no)
                    OpenRef(new ThreadRef(b, no), Long(m, "post"));
                break;

            case "external":
                if (Str(m, "url") is { } url) OpenExternal(url);
                break;

            case "lookup":
                if (Str(m, "key") is { } key && m.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array)
                    LookUpPosts(key, items.EnumerateArray().Select(x => x.GetString()).OfType<string>().Take(2000).ToList());
                break;

            case "openFile":
            case "showFile":
                if (Str(m, "path") is { } rel) OpenThreadFile(rel, select: typeEl.GetString() == "showFile");
                break;

            case "drop":
                HandleDroppedText(Str(m, "text"));
                break;

            case "refresh":
                Refresh_Click(this, new RoutedEventArgs());
                break;
        }

        static string? Str(JsonElement o, string k) =>
            o.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        static long? Long(JsonElement o, string k) =>
            o.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var l) ? l : null;
    }

    // ───────────────────────────── saving ─────────────────────────────

    void SaveRefs(IReadOnlyList<ThreadRef> refs, bool selectFirst)
    {
        int queued = 0;
        for (int i = 0; i < refs.Count; i++)
        {
            var r = refs[i];
            var select = selectFirst && i == 0;
            if (select && FindItem(r) is { } existing)
            {
                _pendingScroll = null;
                SelectItem(existing);
            }
            if (_queue.Enqueue(new SaveJob(r, _lib, userInitiated: true) { SelectWhenSaved = select })) queued++;
        }
        UpdateClipHint();
        if (queued == 0 && refs.Count > 0) SetStatus($"{refs[0]} is already being saved.");
    }

    void Save_Click(object sender, RoutedEventArgs e) => SaveFromBox();

    void UrlBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            SaveFromBox();
            e.Handled = true;
        }
    }

    void SaveFromBox()
    {
        var refs = ThreadRef.FindAll(UrlBox.Text, allowShortForm: true);
        if (refs.Count == 0)
        {
            SetStatus(string.IsNullOrWhiteSpace(UrlBox.Text)
                ? "Paste a link to a 4chan thread, like https://boards.4chan.org/g/thread/123456789"
                : "That doesn't look like a 4chan thread link. Expected something like boards.4chan.org/g/thread/123456789");
            UrlBox.Focus();
            return;
        }
        UrlBox.Clear();
        SaveRefs(refs, selectFirst: true);
    }

    void HandleDroppedText(string? text)
    {
        var refs = ThreadRef.FindAll(text, allowShortForm: false);
        if (refs.Count > 0) SaveRefs(refs, selectFirst: true);
        else if (text != null && Uri.TryCreate(text, UriKind.Absolute, out _)) OpenExternal(text);
    }

    void WatchNew_Click(object sender, RoutedEventArgs e)
    {
        _s.WatchNewThreads = WatchNewCheck.IsChecked == true;
        _s.Save();
    }

    void OnJobStarted(SaveJob job)
    {
        if (FindItem(job.Ref) is { } item) item.Busy = true;
        StopBtn.Visibility = Visibility.Visible;
        Progress.Visibility = Visibility.Visible;
        Progress.IsIndeterminate = true;
        SetStatus($"{job.Ref}: starting…{QueueSuffix()}");
    }

    void OnJobProgress(SaveJob job, SaveProgress p)
    {
        if (_queue.Current != job) return;
        SetStatus($"{job.Ref}: {p.Text}{QueueSuffix()}");
        if (p.Total > 0 && p.Phase == SavePhase.Media)
        {
            Progress.IsIndeterminate = false;
            Progress.Maximum = p.Total;
            Progress.Value = p.Done;
        }
        else
        {
            Progress.IsIndeterminate = true;
        }
        if (p.Checkpoint) PickUpChanges(job);
    }

    void OnJobFinished(SaveJob job, SaveResult? res, Exception? ex)
    {
        PickUpChanges(job);
        if (FindItem(job.Ref) is { } item) item.Busy = false;

        string? msg = null;
        switch (ex)
        {
            case null:
                msg = Describe(job, res!);
                break;
            case OperationCanceledException:
                msg = $"{job.Ref}: stopped.";
                break;
            case ThreadNotFoundException nf:
                msg = nf.Message;
                if (job.UserInitiated && FindItem(job.Ref) == null)
                    MessageBox.Show(this, nf.Message + "\n\n4chan only keeps threads for a limited time after they fall off the board.",
                        "Thread not found", MessageBoxButton.OK, MessageBoxImage.Information);
                break;
            case HttpRequestException hre:
                msg = $"{job.Ref}: couldn't reach 4chan ({hre.Message}). Try again later.";
                break;
            default:
                msg = $"{job.Ref}: {ex.Message}";
                break;
        }
        if (msg != null) SetIdleText(msg);
    }

    static string? Describe(SaveJob job, SaveResult r)
    {
        if (r.RestoreJob)
        {
            if (r.RestoreChecked == 0) return $"{job.Ref}: every file already matches 4chan's MD5.";
            var msg = $"{job.Ref}: put back {r.Restored} of {r.RestoreChecked} original files that an earlier version had re-encoded (MD5-checked)";
            int gone = r.RestoreFailed - r.RestoreRetryLater;
            if (gone > 0)
                msg += $"; {gone} couldn't be found again, so those keep the re-encoded copy (same pixels, different MD5)";
            if (r.RestoreRetryLater > 0)
                msg += $"; {r.RestoreRetryLater} weren't available right now (server busy) and will be tried again next start";
            return msg + ".";
        }
        if (r.LinksJob)
        {
            if (r.LinkFiles == 0 && r.LinksFailed == 0) return null;
            var msg = $"{job.Ref}: saved {r.LinkFiles} file{(r.LinkFiles == 1 ? "" : "s")} from links in posts ({ThreadSaver.FormatBytes(r.BytesDownloaded)})";
            if (r.LinksFailed > 0) msg += $"; {r.LinksFailed} couldn't be fetched right now and will be retried";
            return msg + ".";
        }
        var parts = new List<string>();
        if (r.IsNew && r.ArchiveFound) parts.Add($"gone from 4chan, saved from {r.ArchiveName}");
        else if (r.IsNew) parts.Add("saved");
        else if (r.WentGone) parts.Add("the thread is gone from 4chan (404). Your saved copy is kept");
        if (!r.IsNew && r.ArchiveFound)
            parts.Add(r.ArchivePosts > 0
                ? $"{r.ArchivePosts} post{(r.ArchivePosts == 1 ? "" : "s")} you didn't have recovered from {r.ArchiveName}"
                : $"checked {r.ArchiveName}, no posts you didn't have");
        if (r.ArchiveTried && !r.ArchiveFound && (job.ArchiveOnly || r.WentGone))
            parts.Add("not on any archive site" + (r.ArchiveNotes.Count > 0 ? $" ({string.Join("; ", r.ArchiveNotes)})" : ""));
        if (r.ArchiveFilesMissing > 0) parts.Add($"{r.ArchiveFilesMissing} files aren't on the archive either");
        if (r.FilesBlocked > 0)
            parts.Add(r.ArchiveFound
                ? $"{r.ArchiveName}'s image server blocks apps, so {r.FilesBlocked} files couldn't be fetched (posts only)"
                : $"{r.FilesBlocked} files were blocked by the server");
        else if (r.NewPosts > 0) parts.Add($"{r.NewPosts} new post{(r.NewPosts == 1 ? "" : "s")}");
        if (r.NewlyDeleted > 0) parts.Add($"{r.NewlyDeleted} post{(r.NewlyDeleted == 1 ? " was" : "s were")} deleted on 4chan (kept here)");
        if (r.FilesDownloaded > 0) parts.Add($"{r.FilesDownloaded} files ({ThreadSaver.FormatBytes(r.BytesDownloaded)})");
        if (r.FilesFailed > 0) parts.Add($"{r.FilesFailed} files failed — check again later to retry");
        if (r.LinkFiles > 0) parts.Add($"{r.LinkFiles} file{(r.LinkFiles == 1 ? "" : "s")} from links in posts");
        if (r.FilesMissing > 0) parts.Add($"{r.FilesMissing} files were already deleted on 4chan");
        if (!r.IsNew && r.Status == ThreadStatus.Archived && !r.WentGone) parts.Add("archived (no more replies possible)");

        if (parts.Count == 0)
            return job.UserInitiated ? $"{job.Ref}: nothing new. Last checked {DateTime.Now:t}." : null;
        return $"{job.Ref}: {string.Join(", ", parts)}.";
    }

    void OnQueueIdle()
    {
        StopBtn.Visibility = Visibility.Collapsed;
        Progress.Visibility = Visibility.Collapsed;
        SetStatus(_idleText);
        KickPack();
    }

    // ───────────────────────────── packing ended threads ─────────────────────────────

    CancellationTokenSource? _packCts;
    Task? _packTask;
    ThreadRef? _packRef;

    /// <summary>Starts the background pass that packs archived/404 threads into thread.zip.</summary>
    void KickPack()
    {
        if (_packTask is { IsCompleted: false } || !_s.PackEnded) return;
        _packCts = new CancellationTokenSource();
        _packTask = PackLoopAsync(_lib, _packCts.Token);
    }

    async Task PackLoopAsync(Library lib, CancellationToken ct)
    {
        int threads = 0;
        long bytes = 0;
        var tried = new HashSet<ThreadRef>();
        try
        {
            while (!ct.IsCancellationRequested && _s.PackEnded && lib == _lib)
            {
                // Not the thread being read (its files may be open in the viewer); it's packed after you move on.
                var item = _items.FirstOrDefault(i => i.Meta.Status != ThreadStatus.Live && i.Meta.CompressSaved == 0
                                                      && (i.Meta.LinksChecked || !_s.SaveLinks)
                                                      && i != _current && !i.Busy && !_queue.Contains(i.Ref)
                                                      && !tried.Contains(i.Ref) && File.Exists(lib.ThreadJsonPath(i.Ref)));
                if (item == null) break;
                var r = item.Ref;
                tried.Add(r);
                _packRef = r;
                if (_queue.Current == null) SetStatus($"Packing {r} into one file…");
                var dir = lib.ThreadDir(r);
                long size;
                try
                {
                    size = await Task.Run(() =>
                    {
                        var t = Thread.CurrentThread;
                        var old = t.Priority;
                        t.Priority = ThreadPriority.BelowNormal;
                        try { return ThreadPack.Pack(dir, ct); }
                        finally { t.Priority = old; }
                    }, ct);
                }
                catch (OperationCanceledException) { break; }
                catch (Exception ex)
                {
                    App.LogError(ex);
                    continue;
                }
                var meta = lib.UpdateMeta(r, m => m.Packed = true);
                item.Update(meta);
                if (item == _current) ShowCurrent(preserve: true);
                threads++;
                bytes += size;
            }
        }
        finally
        {
            _packRef = null;
            if (threads > 0)
            {
                var note = $"Packed {threads} archived/404 thread{(threads == 1 ? "" : "s")} into single files ({ThreadSaver.FormatBytes(bytes)}); every file kept byte-for-byte.";
                // Don't wipe out the result of a save that just finished.
                bool fresh = DateTime.UtcNow - _idleTextAt < TimeSpan.FromSeconds(60) && !_idleText.StartsWith("Packed") && !_idleText.StartsWith("Library:");
                SetIdleText(fresh && _idleText.Length > 0 ? $"{_idleText}   ·   {note}" : note);
            }
            else if (_queue.Current == null)
            {
                SetStatus(_idleText);
            }
        }
    }

    /// <summary>Stop packing (e.g. before deleting a thread); waits for the current thread at most 15 s.</summary>
    async Task StopPackAsync()
    {
        _packCts?.Cancel();
        if (_packTask != null) await Task.WhenAny(_packTask, Task.Delay(TimeSpan.FromSeconds(15)));
    }

    string QueueSuffix() => _queue.PendingCount > 0 ? $"   ({_queue.PendingCount} more queued)" : "";

    /// <summary>Reloads meta for a job's thread; adds it to the list on first save; refreshes the viewer.</summary>
    void PickUpChanges(SaveJob job)
    {
        if (job.Library != _lib) return;
        var meta = _lib.LoadMeta(job.Ref);
        if (meta == null) return;

        var item = FindItem(job.Ref);
        if (item == null)
        {
            item = new ThreadItem(meta, null, _lib.Root) { Busy = _queue.Current == job };
            _items.Add(item);
            UpdateCount();
            if (job.SelectWhenSaved)
            {
                ClearFiltersFor(item);
                SelectItem(item);
            }
            return;
        }

        item.Update(meta);
        if (item == _current) ShowCurrent(preserve: true);
        UpdateCount();
    }

    void Stop_Click(object sender, RoutedEventArgs e) => _queue.CancelCurrent();

    // ───────────────────────────── watching ─────────────────────────────

    void WatchTick()
    {
        var interval = TimeSpan.FromMinutes(Math.Max(1, _s.RefreshMinutes));
        var now = DateTimeOffset.Now;
        foreach (var item in _items.OrderBy(i => i.Meta.LastChecked ?? DateTimeOffset.MinValue))
        {
            if (!item.Meta.Watching || item.Meta.Status != ThreadStatus.Live) continue;
            if ((item.Meta.LastChecked ?? DateTimeOffset.MinValue) + interval > now) continue;
            if (_queue.Contains(item.Ref)) continue;
            _queue.Enqueue(new SaveJob(item.Ref, _lib, userInitiated: false));
        }
        // Persist reading positions now and then.
        foreach (var item in _items) if (item.ViewDirty && item != _current) FlushViewState(item);
        if (_current?.ViewDirty == true) FlushViewState(_current);
    }

    void FlushViewState(ThreadItem? item)
    {
        if (item?.View == null || !item.ViewDirty) return;
        _lib.SaveView(item.Ref, item.View);
        item.ViewDirty = false;
    }

    // ───────────────────────────── list ─────────────────────────────

    ThreadItem? FindItem(ThreadRef r) => _items.FirstOrDefault(i => i.Ref == r);

    void SelectItem(ThreadItem item)
    {
        if (!_view.Contains(item)) ClearFiltersFor(item);
        ThreadList.SelectedItem = item;
        ThreadList.ScrollIntoView(item);
    }

    void ClearFiltersFor(ThreadItem item)
    {
        if (PassesFilter(item)) return;
        SearchBox.Clear();
        foreach (var rb in FindChips()) rb.IsChecked = (string)rb.Tag == "all";
        _view.Refresh();
    }

    IEnumerable<RadioButton> FindChips() => Chips.Children.OfType<RadioButton>();

    void ThreadList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var next = ThreadList.SelectedItem as ThreadItem;
        if (next == _current) return;
        FlushViewState(_current);
        _current = next;
        ShowCurrent(preserve: false);
        if (_queue.Current == null) KickPack();   // the thread we just left may be ready to pack
    }

    bool PassesFilter(ThreadItem t)
    {
        bool ok = _filter switch
        {
            "watching" => t.Meta.Watching && t.Meta.Status == ThreadStatus.Live,
            "new" => t.Unseen > 0,
            "ended" => t.Meta.Status != ThreadStatus.Live,
            _ => true,
        };
        return ok && t.Matches(_terms);
    }

    void Filter_Checked(object sender, RoutedEventArgs e)
    {
        _filter = (string)((RadioButton)sender).Tag;
        if (_view == null) return;   // during InitializeComponent
        _view.Refresh();
        UpdateCount();
    }

    void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        _terms = SearchBox.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (_view == null) return;
        _view.Refresh();
        UpdateCount();
    }

    void SearchBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) SearchBox.Clear();
        else if (e.Key is Key.Down or Key.Enter && ThreadList.Items.Count > 0)
        {
            if (ThreadList.SelectedIndex < 0) ThreadList.SelectedIndex = 0;
            (ThreadList.ItemContainerGenerator.ContainerFromItem(ThreadList.SelectedItem) as ListBoxItem)?.Focus();
            e.Handled = true;
        }
    }

    void ThreadList_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Delete)
        {
            Delete_Click(sender, e);
            e.Handled = true;
        }
    }

    void UpdateCount()
    {
        int shown = _view.Cast<object>().Count();
        int watching = _items.Count(i => i.Meta.Watching && i.Meta.Status == ThreadStatus.Live);
        var text = shown == _items.Count ? $"{_items.Count} saved threads" : $"{shown} of {_items.Count} saved threads";
        if (watching > 0) text += $" · {watching} watched (checked every {_s.RefreshMinutes} min)";
        CountText.Text = text;
    }

    void UpdateEmptyState()
    {
        bool show = _current == null;
        Web.Visibility = show ? Visibility.Collapsed : Visibility.Visible;
        EmptyState.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (!show) return;
        if (_items.Count == 0)
        {
            EmptyTitle.Text = "No saved threads yet";
            EmptyBody.Text = "Copy a thread's address from your browser and paste it into the box on the left, " +
                             "or drag the link onto this window.\n\nPosts and full images/videos are saved to\n" + _lib.Root;
        }
        else
        {
            EmptyTitle.Text = "No thread selected";
            EmptyBody.Text = "Pick a thread on the left to read it.";
        }
    }

    void UpdateToolbar()
    {
        var item = _current;
        bool has = item != null;
        bool gone = has && item!.Meta.Status == ThreadStatus.Gone;
        RefreshBtn.IsEnabled = has && (!gone || _s.UseArchives);
        RefreshBtn.Content = gone ? "⟳ Check archives" : "⟳ Check now";
        RefreshBtn.ToolTip = gone
            ? "This thread is gone from 4chan. Look for posts and files you're missing on archive sites (F5)"
            : "Check this thread for new posts and missing files (F5)";
        OpenWebBtn.Content = gone && item!.Meta.ArchiveUrl != null ? $"Open on {item.Meta.ArchiveSource}" : "Open on 4chan";
        WatchBtn.IsEnabled = has && item!.Meta.Status == ThreadStatus.Live;
        WatchBtn.IsChecked = has && item!.Meta.Watching && item.Meta.Status == ThreadStatus.Live;
        OpenWebBtn.IsEnabled = has;
        FolderBtn.IsEnabled = has;
        DeleteBtn.IsEnabled = has;
        if (item == null)
        {
            TitleText.Text = "Thread Keeper";
            SubtitleText.Text = "";
            Title = "Thread Keeper";
            return;
        }
        TitleText.Text = $"/{item.Meta.Board}/ — {item.Title}";
        Title = $"/{item.Meta.Board}/ {item.Title} — Thread Keeper";
        var status = item.Meta.Status switch
        {
            ThreadStatus.Gone when item.Meta.ArchiveSource != null => $"Gone from 4chan (404) · posts/files from {item.Meta.ArchiveSource}",
            ThreadStatus.Gone => "Gone from 4chan (404)",
            ThreadStatus.Archived => "Archived on 4chan",
            _ => item.Meta.Watching ? "Live · watching" : "Live",
        };
        var checkedText = item.Meta.LastChecked is { } lc ? $"checked {Ago(lc)}" : "";
        SubtitleText.Text = $"No.{item.Meta.No} · {status} · saved {item.Meta.AddedAt.LocalDateTime:g}" +
                            (checkedText.Length > 0 ? " · " + checkedText : "");
    }

    static string Ago(DateTimeOffset t)
    {
        var d = DateTimeOffset.Now - t;
        if (d.TotalMinutes < 1) return "just now";
        if (d.TotalHours < 1) return $"{(int)d.TotalMinutes} min ago";
        if (d.TotalDays < 1) return $"{(int)d.TotalHours} h ago";
        return t.LocalDateTime.ToString("g");
    }

    // ───────────────────────────── commands ─────────────────────────────

    void Refresh_Click(object sender, RoutedEventArgs e)
    {
        if (_current == null) return;
        if (_current.Meta.Status == ThreadStatus.Gone)
        {
            if (!_s.UseArchives)
                SetStatus($"{_current.Ref} is gone from 4chan. Turn on ⚙ → Look up deleted threads on archive sites to check those.");
            else
                CheckArchives_Click(sender, e);
            return;
        }
        if (!_queue.Enqueue(new SaveJob(_current.Ref, _lib, userInitiated: true)))
            SetStatus($"{_current.Ref} is already being checked.");
    }

    void CheckArchives_Click(object sender, RoutedEventArgs e)
    {
        if (_current == null) return;
        if (!_queue.Enqueue(new SaveJob(_current.Ref, _lib, userInitiated: true) { ArchiveOnly = true }))
            SetStatus($"{_current.Ref} is already being checked.");
    }

    void Watch_Click(object sender, RoutedEventArgs e) => SetWatching(_current, WatchBtn.IsChecked == true);

    void ListWatch_Click(object sender, RoutedEventArgs e) => SetWatching(_current, ListWatchItem.IsChecked);

    void SetWatching(ThreadItem? item, bool on)
    {
        if (item == null) return;
        if (on && item.Meta.Status != ThreadStatus.Live)
        {
            UpdateToolbar();
            return;
        }
        var meta = _lib.UpdateMeta(item.Ref, m => m.Watching = on);
        item.Update(meta);
        UpdateToolbar();
        UpdateCount();
        if (on) _queue.Enqueue(new SaveJob(item.Ref, _lib, userInitiated: false));
        SetIdleText(on ? $"Watching {item.Ref}: checked every {_s.RefreshMinutes} min while Thread Keeper is open."
                       : $"Stopped watching {item.Ref}.");
    }

    void ListMenu_Opened(object sender, RoutedEventArgs e)
    {
        bool has = _current != null;
        foreach (var mi in ListMenu.Items.OfType<MenuItem>()) mi.IsEnabled = has;
        ListWatchItem.IsEnabled = has && _current!.Meta.Status == ThreadStatus.Live;
        ListWatchItem.IsChecked = has && _current!.Meta.Watching;
        ListArchiveItem.IsEnabled = has && _s.UseArchives;
        ListOpenArchiveItem.Visibility = has && _current!.Meta.ArchiveUrl != null ? Visibility.Visible : Visibility.Collapsed;
        if (has && _current!.Meta.ArchiveSource != null) ListOpenArchiveItem.Header = $"Open on {_current.Meta.ArchiveSource}";
    }

    void OpenWeb_Click(object sender, RoutedEventArgs e)
    {
        if (_current == null) return;
        OpenExternal(_current.Meta.Status == ThreadStatus.Gone && _current.Meta.ArchiveUrl != null
            ? _current.Meta.ArchiveUrl
            : _current.Ref.WebUrl);
    }

    void OpenFourChan_Click(object sender, RoutedEventArgs e)
    {
        if (_current != null) OpenExternal(_current.Ref.WebUrl);
    }

    void OpenArchive_Click(object sender, RoutedEventArgs e)
    {
        if (_current?.Meta.ArchiveUrl != null) OpenExternal(_current.Meta.ArchiveUrl);
    }

    void CopyLink_Click(object sender, RoutedEventArgs e)
    {
        if (_current == null) return;
        try
        {
            Clipboard.SetText(_current.Ref.WebUrl);
            _dismissedClip = _current.Ref.WebUrl;
        }
        catch (Exception) { }
    }

    void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        if (_current == null) return;
        var dir = _lib.ThreadDir(_current.Ref);
        if (Directory.Exists(dir)) Process.Start("explorer.exe", $"\"{dir}\"");
    }

    async void Delete_Click(object sender, RoutedEventArgs e)
    {
        var item = _current;
        if (item == null) return;
        if (_queue.Current?.Ref == item.Ref)
        {
            MessageBox.Show(this, "This thread is downloading right now. Press Stop first, then delete it.",
                "Thread Keeper", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var answer = MessageBox.Show(this,
            $"Move {item.BoardLabel} {item.Title}\n(No.{item.Meta.No}, {item.Meta.Posts} posts, {item.Meta.Images} files) to the Recycle Bin?",
            "Delete saved thread", MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel);
        if (answer != MessageBoxResult.OK) return;

        _queue.Remove(item.Ref);
        if (_packRef == item.Ref) await StopPackAsync();
        int index = ThreadList.SelectedIndex;
        _current = null;
        Post(new { type = "clear" });   // release media the viewer may hold open
        try
        {
            FileSystem.DeleteDirectory(_lib.ThreadDir(item.Ref), UIOption.OnlyErrorDialogs, RecycleOption.SendToRecycleBin);
        }
        catch (OperationCanceledException)
        {
            _current = item;
            ShowCurrent(false);
            return;
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Couldn't delete the thread folder:\n{ex.Message}", "Thread Keeper",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            _current = item;
            ShowCurrent(false);
            return;
        }
        _items.Remove(item);
        UpdateCount();
        if (ThreadList.Items.Count > 0)
        {
            ThreadList.SelectedIndex = Math.Min(Math.Max(0, index), ThreadList.Items.Count - 1);
            (ThreadList.ItemContainerGenerator.ContainerFromItem(ThreadList.SelectedItem) as ListBoxItem)?.Focus();
        }
        else
        {
            ShowCurrent(false);
        }
        SetIdleText($"Moved {item.Ref} to the Recycle Bin.");
    }

    void OpenRef(ThreadRef r, long? post)
    {
        if (FindItem(r) is { } item)
        {
            _pendingScroll = post;
            if (item == _current)
            {
                if (post != null) Post(new { type = "goto", post });
                _pendingScroll = null;
            }
            else
            {
                SelectItem(item);
            }
            return;
        }
        var answer = MessageBox.Show(this,
            $"{r} isn't saved.\n\nYes — save it now\nNo — open it on 4chan in your browser",
            "Thread Keeper", MessageBoxButton.YesNoCancel, MessageBoxImage.Question, MessageBoxResult.Yes);
        if (answer == MessageBoxResult.Yes) SaveRefs([r], selectFirst: true);
        else if (answer == MessageBoxResult.No) OpenExternal(r.WebUrl + (post != null ? $"#p{post}" : ""));
    }

    // ───────────── posts that live in other saved threads ─────────────

    readonly Dictionary<string, (DateTimeOffset? Stamp, HashSet<long> Nos)> _postNos = new();

    /// <summary>
    /// The viewer asks where quoted posts it doesn't have are ("co/123"); answers with the saved thread holding each.
    /// Only threads whose number range covers the post are opened, so this stays cheap in a big library.
    /// </summary>
    async void LookUpPosts(string key, List<string> items)
    {
        var lib = _lib;
        var metas = _items.Select(i => i.Meta).ToList();
        var found = await Task.Run(() =>
        {
            var res = new Dictionary<string, long>();
            foreach (var it in items.Distinct())
            {
                var parts = it.Split('/');
                if (parts.Length != 2 || !ThreadRef.BoardRx.IsMatch(parts[0]) || !long.TryParse(parts[1], out var no)) continue;
                var board = parts[0];
                foreach (var m in metas.Where(m => m.Board == board && m.No <= no && (no <= m.LastPostNo || m.LastPostNo == 0))
                                       .OrderByDescending(m => m.No))
                {
                    if (m.No == no || PostNosOf(lib, m).Contains(no)) { res[it] = m.No; break; }
                }
            }
            return res;
        });
        if (lib == _lib && found.Count > 0) Post(new { type = "lookup", key, found });
    }

    HashSet<long> PostNosOf(Library lib, ThreadMeta m)
    {
        var k = $"{m.Board}/{m.No}";
        var stamp = m.LastChanged ?? m.FilesChangedAt;
        lock (_postNos)
            if (_postNos.TryGetValue(k, out var c) && c.Stamp == stamp) return c.Nos;
        HashSet<long> nos;
        try
        {
            nos = lib.LoadPosts(new ThreadRef(m.Board, m.No)).OfType<System.Text.Json.Nodes.JsonObject>()
                .Select(p => Library.Long(p, "no") ?? 0).ToHashSet();
        }
        catch (Exception) { nos = new(); }
        lock (_postNos) _postNos[k] = (stamp, nos);
        return nos;
    }

    static void OpenExternal(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || (uri.Scheme != "https" && uri.Scheme != "http")) return;
        if (uri.Host.EndsWith(".threadkeeper.example")) return;
        try { Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true }); }
        catch (Exception) { }
    }

    void OpenThreadFile(string rel, bool select)
    {
        if (_current == null) return;
        var r = _current.Ref;
        var dir = _lib.ThreadDir(r);
        if (_lib.IsPacked(r))
        {
            try
            {
                if (select) { Process.Start("explorer.exe", $"/select,\"{_lib.PackPath(r)}\""); return; }
                // Hand the default app a copy outside the pack.
                var name = Path.GetFileName(rel);
                if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return;
                var tmpDir = Path.Combine(Path.GetTempPath(), "ThreadKeeper", "open");
                Directory.CreateDirectory(tmpDir);
                var tmp = Path.Combine(tmpDir, $"{r.Board}-{r.No}-{name}");
                if (!File.Exists(tmp))
                {
                    using var src = _lib.OpenThreadFile(r, rel);
                    if (src == null) return;
                    using (var dst = File.Create(tmp + ".part")) src.CopyTo(dst);
                    File.Move(tmp + ".part", tmp, overwrite: true);
                }
                Process.Start(new ProcessStartInfo(tmp) { UseShellExecute = true });
            }
            catch (Exception) { }
            return;
        }
        var full = Path.GetFullPath(Path.Combine(dir, rel.Replace('/', '\\')));
        if (!full.StartsWith(dir + "\\", StringComparison.OrdinalIgnoreCase) || !File.Exists(full)) return;
        try
        {
            if (select) Process.Start("explorer.exe", $"/select,\"{full}\"");
            else Process.Start(new ProcessStartInfo(full) { UseShellExecute = true });
        }
        catch (Exception) { }
    }

    // ───────────────────────────── settings menu ─────────────────────────────

    void MenuBtn_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = MenuBtn, Placement = PlacementMode.Bottom };

        var lib = new MenuItem { Header = "Library folder…" };
        lib.Click += (_, _) => ChooseLibrary();
        menu.Items.Add(lib);
        var openLib = new MenuItem { Header = "Open library folder" };
        openLib.Click += (_, _) => Process.Start("explorer.exe", $"\"{_lib.Root}\"");
        menu.Items.Add(openLib);
        menu.Items.Add(new Separator());

        var theme = new MenuItem { Header = "Theme" };
        foreach (var name in Themes.Names)
        {
            var mi = new MenuItem { Header = name, IsCheckable = true, IsChecked = Themes.Normalize(_s.Theme) == name };
            mi.Click += (_, _) => SetTheme(name);
            theme.Items.Add(mi);
        }
        menu.Items.Add(theme);

        var hover = new MenuItem
        {
            Header = "Show full-size picture on hover",
            IsCheckable = true,
            IsChecked = _s.HoverExpand,
            ToolTip = "Hovering over a picture or video in a thread shows it at full size, or as tall as the viewer " +
                      "if that's smaller.",
        };
        hover.Click += (_, _) =>
        {
            _s.HoverExpand = hover.IsChecked;
            _s.Save();
            SendPrefs();
        };
        menu.Items.Add(hover);

        var pack = new MenuItem
        {
            Header = "Pack archived and 404 threads into one file",
            IsCheckable = true,
            IsChecked = _s.PackEnded,
            ToolTip = "Once a thread can't change any more, store its posts and files in a single thread.zip (files kept " +
                      "byte-for-byte, so 4chan's MD5 still matches). It reads the same here; any zip tool can open it. " +
                      "Turning this off leaves already-packed threads packed.",
        };
        pack.Click += (_, _) =>
        {
            _s.PackEnded = pack.IsChecked;
            _s.Save();
            if (pack.IsChecked) KickPack(); else _packCts?.Cancel();
        };
        menu.Items.Add(pack);

        var linksItem = new MenuItem
        {
            Header = "Save files from links (catbox, vocaroo, …)",
            IsCheckable = true,
            IsChecked = _s.SaveLinks,
            ToolTip = "Also save what posts link to: catbox, litterbox, vocaroo, imgur, pomf, uguu, qu.ax, pixeldrain, " +
                      "streamable, and any direct link to a picture, video or sound (up to 200 MB each). " +
                      "YouTube and similar sites aren't downloaded.",
        };
        linksItem.Click += (_, _) =>
        {
            _s.SaveLinks = linksItem.IsChecked;
            _s.Save();
            if (_s.SaveLinks)
                foreach (var i in _items.Where(i => !i.Meta.LinksChecked).ToList())
                    _queue.Enqueue(new SaveJob(i.Ref, _lib, userInitiated: false) { LinksOnly = true });
        };
        menu.Items.Add(linksItem);

        var archives = new MenuItem
        {
            Header = "Look up deleted threads on archive sites",
            IsCheckable = true,
            IsChecked = _s.UseArchives,
            ToolTip = "When a thread is gone from 4chan, fetch it (or the posts and files your copy is missing) from " +
                      string.Join(", ", _s.EffectiveArchives.Select(a => a.Name)) + ".",
        };
        archives.Click += (_, _) =>
        {
            _s.UseArchives = archives.IsChecked;
            _s.Save();
            UpdateToolbar();
        };
        menu.Items.Add(archives);

        var every = new MenuItem { Header = "Check watched threads every" };
        foreach (var min in new[] { 2, 5, 10, 15, 30, 60 })
        {
            var mi = new MenuItem { Header = $"{min} minutes", IsCheckable = true, IsChecked = _s.RefreshMinutes == min };
            mi.Click += (_, _) =>
            {
                _s.RefreshMinutes = min;
                _s.Save();
                UpdateCount();
            };
            every.Items.Add(mi);
        }
        menu.Items.Add(every);

        var checkAll = new MenuItem { Header = "Check all watched threads now" };
        checkAll.Click += (_, _) =>
        {
            foreach (var i in _items.Where(i => i.Meta.Watching && i.Meta.Status == ThreadStatus.Live))
                _queue.Enqueue(new SaveJob(i.Ref, _lib, userInitiated: false));
        };
        menu.Items.Add(checkAll);

        menu.IsOpen = true;
    }

    // ───────────────────────────── list order ─────────────────────────────

    void SortBtn_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = SortBtn, Placement = PlacementMode.Top };
        var current = ThreadSort.Get(_s.ListSort);
        foreach (var o in ThreadSort.All)
        {
            var mi = new MenuItem { Header = o.Label, IsCheckable = true, IsChecked = o == current };
            mi.Click += (_, _) => SetSort(o.Key, _s.ListSortReversed, _s.ListGroupByBoard);
            menu.Items.Add(mi);
        }
        menu.Items.Add(new Separator());
        var rev = new MenuItem { Header = "Reverse order", IsCheckable = true, IsChecked = _s.ListSortReversed };
        rev.Click += (_, _) => SetSort(_s.ListSort, rev.IsChecked, _s.ListGroupByBoard);
        menu.Items.Add(rev);
        var group = new MenuItem
        {
            Header = "Group by board", IsCheckable = true, IsChecked = _s.ListGroupByBoard,
            ToolTip = "Boards in the order of 4chan's front page, each sorted as chosen above.",
        };
        group.Click += (_, _) => SetSort(_s.ListSort, _s.ListSortReversed, group.IsChecked);
        menu.Items.Add(group);
        menu.IsOpen = true;
    }

    void SetSort(string key, bool reversed, bool byBoard)
    {
        _s.ListSort = ThreadSort.Get(key).Key;
        _s.ListSortReversed = reversed;
        _s.ListGroupByBoard = byBoard;
        _s.Save();
        ThreadSort.Apply(_view, _s.ListSort, _s.ListSortReversed, _s.ListGroupByBoard);
        UpdateSortLabel();
        if (ThreadList.SelectedItem != null) ThreadList.ScrollIntoView(ThreadList.SelectedItem);
    }

    void UpdateSortLabel()
    {
        var o = ThreadSort.Get(_s.ListSort);
        // The arrow shows which way the list runs: ↓ biggest/newest/Z first, ↑ smallest/oldest/A first.
        bool desc = o.Descending != _s.ListSortReversed;
        SortBtn.Content = $"{(_s.ListGroupByBoard ? "By board, " : "Sort: ")}{o.Label.Replace(" (A–Z)", "")} {(desc ? "↓" : "↑")}";
    }

    void SetTheme(string name)
    {
        _s.Theme = name;
        _s.Save();
        Themes.Apply(name);
        foreach (var i in _items) i.Changed();
        var c = Themes.BackgroundOf(name);
        if (Web.CoreWebView2 != null) Web.DefaultBackgroundColor = System.Drawing.Color.FromArgb(c.R, c.G, c.B);
        SendTheme();
    }

    void ChooseLibrary()
    {
        var dlg = new OpenFolderDialog
        {
            Title = "Choose the folder where saved threads are kept",
            InitialDirectory = Directory.Exists(_lib.Root) ? _lib.Root : null,
        };
        if (dlg.ShowDialog(this) != true) return;

        FlushViewState(_current);
        _queue.CancelAll();
        _packCts?.Cancel();
        _s.LibraryFolder = dlg.FolderName;
        _s.Save();
        _lib = new Library(dlg.FolderName);
        MapLibrary();
        _current = null;
        LoadLibrary();
        ShowCurrent(false);
    }

    // ───────────────────────────── clipboard, drag & drop, keys ─────────────────────────────

    void Window_Activated(object? sender, EventArgs e) => UpdateClipHint();

    void UpdateClipHint()
    {
        string? text = null;
        try { if (Clipboard.ContainsText()) text = Clipboard.GetText(); }
        catch (Exception) { }
        _clipRefs = text == null || text == _dismissedClip
            ? new()
            : ThreadRef.FindAll(text, allowShortForm: false)
                .Where(r => FindItem(r) == null && !_queue.Contains(r)).ToList();
        if (_clipRefs.Count == 0)
        {
            ClipHint.Visibility = Visibility.Collapsed;
            return;
        }
        _dismissedClipCandidate = text;
        ClipHintText.Text = _clipRefs.Count == 1
            ? $"Copied link: {_clipRefs[0]}"
            : $"Copied {_clipRefs.Count} thread links";
        ClipHint.Visibility = Visibility.Visible;
    }

    string? _dismissedClipCandidate;

    void ClipSave_Click(object sender, RoutedEventArgs e)
    {
        if (_clipRefs.Count > 0) SaveRefs(_clipRefs.ToList(), selectFirst: true);
        _dismissedClip = _dismissedClipCandidate;
        ClipHint.Visibility = Visibility.Collapsed;
    }

    void ClipDismiss_Click(object sender, RoutedEventArgs e)
    {
        _dismissedClip = _dismissedClipCandidate;
        ClipHint.Visibility = Visibility.Collapsed;
    }

    static string? DroppedText(IDataObject data)
    {
        foreach (var fmt in new[] { "UniformResourceLocatorW", DataFormats.UnicodeText, DataFormats.Text, DataFormats.Html })
        {
            try
            {
                if (!data.GetDataPresent(fmt)) continue;
                var v = data.GetData(fmt);
                if (v is string s && s.Length > 0) return s;
                if (v is MemoryStream ms) return Encoding.Unicode.GetString(ms.ToArray()).TrimEnd('\0');
            }
            catch (Exception) { }
        }
        return null;
    }

    void Window_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = DroppedText(e.Data) is { } t && ThreadRef.FindAll(t, false).Count > 0
            ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    void Window_Drop(object sender, DragEventArgs e)
    {
        var text = DroppedText(e.Data);
        var refs = ThreadRef.FindAll(text, allowShortForm: false);
        if (refs.Count > 0) SaveRefs(refs, selectFirst: true);
        e.Handled = true;
    }

    void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        var ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
        var inText = Keyboard.FocusedElement is TextBox;
        var inWeb = Web.IsKeyboardFocusWithin;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;

        if (key == Key.F5 || (ctrl && key == Key.R))
        {
            // Never let the viewer page reload itself; F5 means "check this thread".
            if (key == Key.F5) Refresh_Click(this, e);
            e.Handled = true;
        }
        else if (ctrl && key == Key.L)
        {
            UrlBox.Focus();
            UrlBox.SelectAll();
            e.Handled = true;
        }
        else if (ctrl && key == Key.F && !inWeb)
        {
            SearchBox.Focus();
            SearchBox.SelectAll();
            e.Handled = true;
        }
        else if (ctrl && key == Key.V && !inText && !inWeb)
        {
            string? text = null;
            try { text = Clipboard.GetText(); } catch (Exception) { }
            var refs = ThreadRef.FindAll(text, allowShortForm: true);
            if (refs.Count > 0)
            {
                SaveRefs(refs, selectFirst: true);
                e.Handled = true;
            }
        }
    }

    // ───────────────────────────── status ─────────────────────────────

    void SetStatus(string text) => StatusText.Text = text;

    DateTime _idleTextAt;

    void SetIdleText(string text)
    {
        _idleText = text;
        _idleTextAt = DateTime.UtcNow;
        if (_queue.Current == null) SetStatus(text);
    }
}
