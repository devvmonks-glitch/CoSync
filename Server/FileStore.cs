using System.Security.Cryptography;
using System.Text;
using CoSync.Protocol;

namespace CoSync.Server;

/// <summary>
/// The project's files as the server knows them:
/// - a content-addressed blob store of chunks (DATA_DIR/blobs/ab/abcdef…), shared across files and versions;
/// - a manifest (path → hash, size, chunk list), persisted as an append-only journal that's replayed on startup.
/// Deleted files stay in the manifest as tombstones so clients that were offline learn about the delete.
/// </summary>
public sealed class FileStore : IDisposable
{
    readonly string blobDir;
    readonly string journalPath;
    readonly object gate = new();
    readonly Dictionary<string, FileEntry> entries = new(FilePaths.Comparer);
    readonly FileStream journal;
    readonly BinaryWriter journalWriter;
    long seq;

    /// <summary>Random id of this store. Clients that cached another store's manifest start over.</summary>
    public string StoreId { get; }

    public FileStore(string dataDir, ILogger<FileStore> log)
    {
        var root = Path.Combine(dataDir, "files");
        blobDir = Path.Combine(root, "blobs");
        journalPath = Path.Combine(root, "manifest.journal");
        Directory.CreateDirectory(Path.Combine(blobDir, "tmp"));

        var idPath = Path.Combine(root, "store-id");
        if (!File.Exists(idPath)) File.WriteAllText(idPath, Guid.NewGuid().ToString("N"));
        StoreId = File.ReadAllText(idPath).Trim();

        int records = Load(log);
        if (records > entries.Count * 2 + 1000) Compact(log, records);

        journal = new FileStream(journalPath, FileMode.Append, FileAccess.Write, FileShare.Read);
        journalWriter = new BinaryWriter(journal, Encoding.UTF8, leaveOpen: true);
        log.LogInformation("File store: {Count} files, seq {Seq}", entries.Values.Count(e => !e.Deleted), seq);
    }

    public long Seq
    {
        get { lock (gate) return seq; }
    }

    public FileEntry? Get(string path)
    {
        lock (gate) return entries.TryGetValue(path, out var e) ? e : null;
    }

    /// <summary>Hash of the live file at this path, or "" if there is none.</summary>
    public string CurrentHash(string path)
    {
        var e = Get(path);
        return e is { Deleted: false } ? e.Hash : "";
    }

    /// <param name="since">0 = every live file; otherwise everything (tombstones included) changed after it.</param>
    public byte[] EncodeManifest(long since)
    {
        lock (gate)
        {
            var list = entries.Values.Where(e => since == 0 ? !e.Deleted : e.Seq > since).OrderBy(e => e.Seq).ToList();
            return FileWire.EncodeManifest(seq, list);
        }
    }

    public FileEntry ApplyPut(FileOp op, string author) => Append(new FileEntry
    {
        Path = op.Path,
        Hash = op.Hash,
        Size = op.Size,
        Author = author,
        Chunks = op.Chunks,
    });

    public FileEntry ApplyDelete(string path, string author) => Append(new FileEntry { Path = path, Deleted = true, Author = author });

    FileEntry Append(FileEntry entry)
    {
        lock (gate)
        {
            entry.Seq = ++seq;
            var data = Record(entry);
            journalWriter.Write(data.Length);
            journalWriter.Write(data);
            journalWriter.Flush();
            journal.Flush(flushToDisk: true);
            entries[entry.Path] = entry;
            return entry;
        }
    }

    // ---- Blobs ----

    public string BlobPath(byte[] hash)
    {
        var hex = FileWire.Hex(hash);
        return Path.Combine(blobDir, hex[..2], hex);
    }

    public bool HasBlob(byte[] hash) => File.Exists(BlobPath(hash));

    public long BlobSize(byte[] hash)
    {
        var info = new FileInfo(BlobPath(hash));
        return info.Exists ? info.Length : -1;
    }

    public enum PutResult { Stored, TooLarge, HashMismatch }

    /// <summary>Stores one chunk after checking that its content really hashes to the name it's stored under.</summary>
    public async Task<PutResult> PutBlobAsync(byte[] hash, Stream body, CancellationToken ct)
    {
        var buffer = new byte[FileLimits.ChunkSize + 1];
        int count = 0;
        while (true)
        {
            int read = await body.ReadAsync(buffer.AsMemory(count, buffer.Length - count), ct);
            if (read == 0) break;
            count += read;
            if (count > FileLimits.ChunkSize) return PutResult.TooLarge;
        }
        if (!SHA256.HashData(buffer.AsSpan(0, count)).AsSpan().SequenceEqual(hash)) return PutResult.HashMismatch;

        var path = BlobPath(hash);
        if (File.Exists(path)) return PutResult.Stored;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = Path.Combine(blobDir, "tmp", Guid.NewGuid().ToString("N"));
        await File.WriteAllBytesAsync(temp, buffer.AsMemory(0, count).ToArray(), ct);
        File.Move(temp, path, overwrite: true);
        return PutResult.Stored;
    }

    // ---- Journal ----

    static byte[] Record(FileEntry entry)
    {
        using var ms = new MemoryStream();
        using (var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true)) FileWire.WriteEntry(w, entry);
        return ms.ToArray();
    }

    int Load(ILogger log)
    {
        if (!File.Exists(journalPath)) return 0;
        int records = 0;
        long good = 0;
        using (var fs = new FileStream(journalPath, FileMode.Open, FileAccess.Read))
        using (var r = new BinaryReader(fs, Encoding.UTF8))
        {
            try
            {
                while (fs.Position < fs.Length)
                {
                    int length = r.ReadInt32();
                    if (length <= 0 || length > 64 * 1024 * 1024) break;
                    var data = r.ReadBytes(length);
                    if (data.Length != length) break;
                    using var record = new BinaryReader(new MemoryStream(data), Encoding.UTF8);
                    var entry = FileWire.ReadEntry(record);
                    entries[entry.Path] = entry;
                    seq = Math.Max(seq, entry.Seq);
                    records++;
                    good = fs.Position;
                }
            }
            catch (Exception e) when (e is EndOfStreamException or InvalidDataException)
            {
            }
            if (good < fs.Length) log.LogWarning("Manifest journal has a damaged tail after record {Records}; truncating it", records);
        }
        if (good < new FileInfo(journalPath).Length)
        {
            using var fs = new FileStream(journalPath, FileMode.Open, FileAccess.Write);
            fs.SetLength(good);
        }
        return records;
    }

    void Compact(ILogger log, int records)
    {
        var temp = journalPath + ".tmp";
        using (var fs = new FileStream(temp, FileMode.Create, FileAccess.Write))
        using (var w = new BinaryWriter(fs, Encoding.UTF8))
        {
            foreach (var entry in entries.Values.OrderBy(e => e.Seq))
            {
                var data = Record(entry);
                w.Write(data.Length);
                w.Write(data);
            }
            w.Flush();
            fs.Flush(flushToDisk: true);
        }
        File.Move(temp, journalPath, overwrite: true);
        log.LogInformation("Compacted manifest journal from {Records} to {Count} records", records, entries.Count);
    }

    public void Dispose()
    {
        lock (gate)
        {
            journalWriter.Dispose();
            journal.Dispose();
        }
    }
}
