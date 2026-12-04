using System.IO;
using System.Text.Json;

namespace ThreadKeeper;

public sealed class Settings
{
    public string LibraryFolder { get; set; } = DefaultLibrary;
    public string Theme { get; set; } = "Blue";
    /// <summary>Store threads in one file (thread.zip) once they're archived or 404.</summary>
    public bool PackEnded { get; set; } = true;
    /// <summary>Also save files that posts link to (catbox, vocaroo, imgur, …).</summary>
    public bool SaveLinks { get; set; } = true;
    public bool WatchNewThreads { get; set; } = true;
    public int RefreshMinutes { get; set; } = 5;
    /// <summary>Look up threads that are gone from 4chan on archive sites.</summary>
    public bool UseArchives { get; set; } = true;
    /// <summary>Archive sites to use, in order. Leave unset (null) for the built-in list.</summary>
    public List<ArchiveSite>? Archives { get; set; }

    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlyList<ArchiveSite> EffectiveArchives => Archives is { Count: > 0 } a ? a : ArchiveSite.Defaults();
    /// <summary>Thread list order: one of ThreadSort.Keys ("saved", "updated", "started", …).</summary>
    public string ListSort { get; set; } = "saved";
    public bool ListSortReversed { get; set; }
    /// <summary>Group the thread list by board, in the order of 4chan's front page.</summary>
    public bool ListGroupByBoard { get; set; }
    /// <summary>Hovering over a picture in the viewer shows it full size (or as tall as the viewer, if that's smaller).</summary>
    public bool HoverExpand { get; set; }
    public double Zoom { get; set; } = 1.0;
    public double ListWidth { get; set; } = 360;
    public double? WinLeft { get; set; }
    public double? WinTop { get; set; }
    public double? WinWidth { get; set; }
    public double? WinHeight { get; set; }
    public bool WinMaximized { get; set; }

    public static string DefaultLibrary =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "4chan Threads");

    static string Dir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ThreadKeeper");
    static string FilePath => Path.Combine(Dir, "settings.json");

    public static Settings Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<Settings>(File.ReadAllText(FilePath), Library.Json) ?? new Settings();
        }
        catch (Exception) { }
        return new Settings();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Dir);
            Library.WriteAtomic(FilePath, JsonSerializer.Serialize(this, Library.Json));
        }
        catch (Exception) { }
    }
}
