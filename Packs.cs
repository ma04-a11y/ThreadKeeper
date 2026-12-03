using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;

namespace ThreadKeeper;

/// <summary>
/// A thread folder's thread.json, media\ and thumbs\ stored in one file, thread.zip, next to meta.json/view.json.
/// It's an ordinary zip: images and videos are stored as-is (byte-identical, same MD5 as on 4chan), only
/// thread.json is compressed. Any zip tool can open it; the app reads files straight out of it.
///
/// Which copy counts: thread.json in the folder means the thread is unpacked (any thread.zip is stale);
/// otherwise thread.zip holds it. Packing removes thread.json first and unpacking writes it last,
/// so an interruption at any point leaves one complete copy in charge.
/// </summary>
public static class ThreadPack
{
    public const string FileName = "thread.zip";

    public static bool IsPacked(string dir) =>
        !File.Exists(Path.Combine(dir, "thread.json")) && File.Exists(Path.Combine(dir, FileName));

    /// <summary>Packs an unpacked thread folder. Returns the pack's size.</summary>
    public static long Pack(string dir, CancellationToken ct)
    {
        var json = Path.Combine(dir, "thread.json");
        if (!File.Exists(json)) throw new InvalidOperationException("Nothing to pack.");
        RemoveRedundantThumbs(dir);

        var files = new List<(string Rel, string Path)> { ("thread.json", json) };
        var links = Path.Combine(dir, LinkFiles.IndexName);
        if (File.Exists(links)) files.Add((LinkFiles.IndexName, links));
        foreach (var sub in new[] { "media", "thumbs", LinkFiles.Dir })
        {
            var d = Path.Combine(dir, sub);
            if (!Directory.Exists(d)) continue;
            foreach (var f in Directory.EnumerateFiles(d).Order())
                if (!f.EndsWith(".part") && !f.EndsWith(".tmp") && !f.EndsWith(".orig"))
                    files.Add(($"{sub}/{Path.GetFileName(f)}", f));
        }

        var pack = Path.Combine(dir, FileName);
        var tmp = pack + ".tmp";
        try
        {
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.ReadWrite, FileShare.None, 1 << 16))
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
            {
                foreach (var (rel, path) in files)
                {
                    ct.ThrowIfCancellationRequested();
                    var e = zip.CreateEntry(rel, rel.EndsWith(".json") ? CompressionLevel.SmallestSize : CompressionLevel.NoCompression);
                    e.LastWriteTime = File.GetLastWriteTime(path);
                    using var src = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16);
                    using var dst = e.Open();
                    src.CopyTo(dst);
                }
            }

            // Read every file back through our own reader before anything is deleted.
            PackIndex.Forget(tmp);
            var idx = PackIndex.Load(tmp);
            foreach (var (rel, path) in files)
            {
                ct.ThrowIfCancellationRequested();
                var e = idx.Find(rel) ?? throw new IOException($"{rel} is missing from the pack.");
                if (e.Size != new FileInfo(path).Length) throw new IOException($"{rel} has the wrong size in the pack.");
                using var a = idx.Open(e);
                using var b = File.OpenRead(path);
                if (!SHA256.HashData(a).AsSpan().SequenceEqual(SHA256.HashData(b)))
                    throw new IOException($"{rel} doesn't match in the pack.");
            }
            PackIndex.Forget(tmp);
            PackIndex.Forget(pack);
            File.Move(tmp, pack, overwrite: true);
        }
        catch
        {
            PackIndex.Forget(tmp);
            try { File.Delete(tmp); } catch { }
            throw;
        }

        // The pack is complete: hand over to it, then clear out the loose copies.
        File.Delete(json);
        foreach (var (rel, path) in files.Skip(1)) TryDelete(path);
        foreach (var sub in new[] { "media", "thumbs", LinkFiles.Dir }) TryDeleteDirIfEmpty(Path.Combine(dir, sub));
        return new FileInfo(pack).Length;
    }

    /// <summary>Turns a packed thread back into a folder (before new posts or files are saved into it).</summary>
    public static void Unpack(string dir)
    {
        var pack = Path.Combine(dir, FileName);
        var json = Path.Combine(dir, "thread.json");
        if (File.Exists(json))
        {
            // Already a folder; a leftover pack is stale.
            if (File.Exists(pack)) { PackIndex.Forget(pack); TryDelete(pack); }
            return;
        }
        if (!File.Exists(pack)) return;

        var idx = PackIndex.Load(pack);
        foreach (var e in idx.Entries.Where(e => e.Name != "thread.json"))
        {
            var dest = Path.Combine(dir, e.Name.Replace('/', Path.DirectorySeparatorChar));
            if (!IsInside(dir, dest)) continue;
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            if (File.Exists(dest) && new FileInfo(dest).Length == e.Size) continue;
            using (var src = idx.Open(e))
            using (var dst = new FileStream(dest + ".tmp", FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16))
                src.CopyTo(dst);
            File.Move(dest + ".tmp", dest, overwrite: true);
            File.SetLastWriteTime(dest, e.Modified);
        }
        var je = idx.Find("thread.json") ?? throw new IOException("The pack has no thread.json.");
        using (var src = idx.Open(je))
        using (var dst = File.Create(json + ".tmp"))
            src.CopyTo(dst);
        File.Move(json + ".tmp", json);   // the folder is in charge from here
        PackIndex.Forget(pack);
        TryDelete(pack);
    }

    static bool IsInside(string dir, string path) =>
        Path.GetFullPath(path).StartsWith(Path.GetFullPath(dir) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    /// <summary>Thumbnails saved by earlier versions; the viewer now scales the full file instead.</summary>
    public static void RemoveRedundantThumbs(string dir)
    {
        var thumbs = Path.Combine(dir, "thumbs");
        var media = Path.Combine(dir, "media");
        if (!Directory.Exists(thumbs)) return;
        try
        {
            var full = Directory.Exists(media)
                ? Directory.EnumerateFiles(media).Where(f => !f.EndsWith(".part"))
                    .Select(f => Path.GetFileNameWithoutExtension(f)).ToHashSet()
                : new HashSet<string>();
            foreach (var t in Directory.EnumerateFiles(thumbs, "*s.jpg"))
                if (full.Contains(Path.GetFileNameWithoutExtension(t)[..^1])) TryDelete(t);   // keep only-copies
            TryDeleteDirIfEmpty(thumbs);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    static void TryDelete(string path)
    {
        try { File.Delete(path); } catch { }
    }

    static void TryDeleteDirIfEmpty(string dir)
    {
        try { if (Directory.Exists(dir) && !Directory.EnumerateFileSystemEntries(dir).Any()) Directory.Delete(dir); }
        catch { }
    }
}

/// <summary>
/// Reads a zip's directory once (cached per file), then opens entries as seekable windows onto the file,
/// so videos can be streamed with byte ranges. Each Open uses its own file handle.
/// </summary>
public sealed class PackIndex
{
    public sealed record Entry(string Name, long HeaderOffset, long CompressedSize, long Size, int Method, DateTime Modified);

    static readonly ConcurrentDictionary<string, (DateTime Stamp, long Length, PackIndex Index)> Cache = new(StringComparer.OrdinalIgnoreCase);

    readonly string _path;
    readonly Dictionary<string, Entry> _byName;
    public IReadOnlyCollection<Entry> Entries => _byName.Values;

    PackIndex(string path, Dictionary<string, Entry> byName)
    {
        _path = path;
        _byName = byName;
    }

    public Entry? Find(string name) => _byName.GetValueOrDefault(name);

    public static void Forget(string path) => Cache.TryRemove(Path.GetFullPath(path), out _);

    public static PackIndex Load(string path)
    {
        path = Path.GetFullPath(path);
        var fi = new FileInfo(path);
        if (Cache.TryGetValue(path, out var c) && c.Stamp == fi.LastWriteTimeUtc && c.Length == fi.Length) return c.Index;
        var idx = Read(path);
        Cache[path] = (fi.LastWriteTimeUtc, fi.Length, idx);
        return idx;
    }

    /// <summary>A stream of the entry's bytes: seekable for stored files, a plain decompressing stream otherwise.</summary>
    public Stream Open(Entry e)
    {
        var fs = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 1 << 16);
        try
        {
            Span<byte> lh = stackalloc byte[30];
            fs.Position = e.HeaderOffset;
            fs.ReadExactly(lh);
            if (BinaryPrimitives.ReadUInt32LittleEndian(lh) != 0x04034b50) throw new InvalidDataException("Bad zip entry header.");
            long data = e.HeaderOffset + 30 + BinaryPrimitives.ReadUInt16LittleEndian(lh[26..]) + BinaryPrimitives.ReadUInt16LittleEndian(lh[28..]);
            var window = new WindowStream(fs, data, e.CompressedSize);
            return e.Method switch
            {
                0 => window,
                8 => new DeflateStream(window, CompressionMode.Decompress),
                _ => throw new InvalidDataException($"Unsupported zip compression method {e.Method}."),
            };
        }
        catch
        {
            fs.Dispose();
            throw;
        }
    }

    /// <summary>A byte range of a stored entry (for HTTP range requests).</summary>
    public Stream OpenRange(Entry e, long from, long length)
    {
        var s = Open(e);
        if (s is not WindowStream w) { s.Dispose(); throw new NotSupportedException(); }
        return w.Slice(from, length);
    }

    static PackIndex Read(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        long len = fs.Length;
        int tailLen = (int)Math.Min(len, 65536 + 22);
        var tail = new byte[tailLen];
        fs.Position = len - tailLen;
        fs.ReadExactly(tail);
        int eocd = -1;
        for (int i = tailLen - 22; i >= 0; i--)
            if (BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(i)) == 0x06054b50) { eocd = i; break; }
        if (eocd < 0) throw new InvalidDataException("Not a zip file.");

        long count = BinaryPrimitives.ReadUInt16LittleEndian(tail.AsSpan(eocd + 10));
        long cdSize = BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(eocd + 12));
        long cdOffset = BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(eocd + 16));
        if (count == 0xFFFF || cdSize == 0xFFFFFFFF || cdOffset == 0xFFFFFFFF)
        {
            // ZIP64: the locator sits right before the classic end record.
            int loc = eocd - 20;
            if (loc < 0 || BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(loc)) != 0x07064b50)
                throw new InvalidDataException("Bad ZIP64 locator.");
            long z64 = BinaryPrimitives.ReadInt64LittleEndian(tail.AsSpan(loc + 8));
            var rec = new byte[56];
            fs.Position = z64;
            fs.ReadExactly(rec);
            if (BinaryPrimitives.ReadUInt32LittleEndian(rec) != 0x06064b50) throw new InvalidDataException("Bad ZIP64 record.");
            count = BinaryPrimitives.ReadInt64LittleEndian(rec.AsSpan(32));
            cdSize = BinaryPrimitives.ReadInt64LittleEndian(rec.AsSpan(40));
            cdOffset = BinaryPrimitives.ReadInt64LittleEndian(rec.AsSpan(48));
        }
        if (cdSize > 256L * 1024 * 1024 || cdOffset + cdSize > len) throw new InvalidDataException("Bad zip directory.");

        var cd = new byte[cdSize];
        fs.Position = cdOffset;
        fs.ReadExactly(cd);
        var byName = new Dictionary<string, Entry>(StringComparer.Ordinal);
        int p = 0;
        for (long n = 0; n < count; n++)
        {
            var h = cd.AsSpan(p);
            if (BinaryPrimitives.ReadUInt32LittleEndian(h) != 0x02014b50) throw new InvalidDataException("Bad zip directory entry.");
            int method = BinaryPrimitives.ReadUInt16LittleEndian(h[10..]);
            ushort dosTime = BinaryPrimitives.ReadUInt16LittleEndian(h[12..]), dosDate = BinaryPrimitives.ReadUInt16LittleEndian(h[14..]);
            long comp = BinaryPrimitives.ReadUInt32LittleEndian(h[20..]);
            long size = BinaryPrimitives.ReadUInt32LittleEndian(h[24..]);
            int nameLen = BinaryPrimitives.ReadUInt16LittleEndian(h[28..]);
            int extraLen = BinaryPrimitives.ReadUInt16LittleEndian(h[30..]);
            int commentLen = BinaryPrimitives.ReadUInt16LittleEndian(h[32..]);
            long offset = BinaryPrimitives.ReadUInt32LittleEndian(h[42..]);
            var name = System.Text.Encoding.UTF8.GetString(h.Slice(46, nameLen));
            var extra = h.Slice(46 + nameLen, extraLen);
            for (int x = 0; x + 4 <= extra.Length;)
            {
                int id = BinaryPrimitives.ReadUInt16LittleEndian(extra[x..]), sz = BinaryPrimitives.ReadUInt16LittleEndian(extra[(x + 2)..]);
                if (id == 1)
                {
                    int q = x + 4;
                    if (size == 0xFFFFFFFF) { size = BinaryPrimitives.ReadInt64LittleEndian(extra[q..]); q += 8; }
                    if (comp == 0xFFFFFFFF) { comp = BinaryPrimitives.ReadInt64LittleEndian(extra[q..]); q += 8; }
                    if (offset == 0xFFFFFFFF) offset = BinaryPrimitives.ReadInt64LittleEndian(extra[q..]);
                }
                x += 4 + sz;
            }
            if (!name.EndsWith('/'))
                byName[name] = new Entry(name, offset, comp, size, method, DosTime(dosDate, dosTime));
            p += 46 + nameLen + extraLen + commentLen;
        }
        return new PackIndex(path, byName);
    }

    static DateTime DosTime(ushort date, ushort time)
    {
        try { return new DateTime(1980 + (date >> 9), (date >> 5) & 15, date & 31, time >> 11, (time >> 5) & 63, (time & 31) * 2); }
        catch { return DateTime.Now; }
    }

    sealed class WindowStream(FileStream fs, long start, long length) : Stream
    {
        long _pos;

        public WindowStream Slice(long from, long len)
        {
            from = Math.Clamp(from, 0, length);
            return new WindowStream(fs, start + from, Math.Clamp(len, 0, length - from));
        }

        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => length;
        public override long Position { get => _pos; set => _pos = Math.Clamp(value, 0, length); }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            long left = length - _pos;
            if (left <= 0) return 0;
            if (buffer.Length > left) buffer = buffer[..(int)left];
            fs.Position = start + _pos;
            int n = fs.Read(buffer);
            _pos += n;
            return n;
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            Position = origin switch { SeekOrigin.Begin => offset, SeekOrigin.Current => _pos + offset, _ => length + offset };
            return _pos;
        }

        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing) fs.Dispose();
            base.Dispose(disposing);
        }
    }
}
