using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using CoSync.Protocol;

namespace CoSync.Editor
{
    /// <summary>What this machine last knew about one file.</summary>
    internal sealed class LocalRecord
    {
        /// <summary>The server's hash we last brought this file in line with ("" = we agreed it doesn't exist).</summary>
        public string Synced = "";
        /// <summary>Hash of the file on disk when we last looked, with the size and write time it had then.</summary>
        public string DiskHash = "";
        public long Size;
        public long MtimeTicks;
    }

    /// <summary>
    /// File sync's persistent state, kept in Library/CoSync (per machine, never synced):
    /// a mirror of the server's manifest and the local index. Comparing the two against the disk tells
    /// whether a difference came from this machine (upload), from the server (download), or from both (conflict).
    /// Not thread-safe; FileSync guards it with its lock.
    /// </summary>
    internal sealed class FileState
    {
        const int FormatVersion = 1;

        public readonly Dictionary<string, FileEntry> Mirror = new Dictionary<string, FileEntry>(FilePaths.Comparer);
        public readonly Dictionary<string, LocalRecord> Index = new Dictionary<string, LocalRecord>(FilePaths.Comparer);
        public long MirrorSeq;
        public string StoreId = "";
        public bool Dirty;

        readonly string path;

        public FileState(string path)
        {
            this.path = path;
        }

        public string ServerHash(string file) => Mirror.TryGetValue(file, out var e) && !e.Deleted ? e.Hash : "";

        /// <summary>Merges a manifest entry, ignoring ones older than what we already have.</summary>
        public bool Merge(FileEntry entry)
        {
            if (Mirror.TryGetValue(entry.Path, out var known) && known.Seq >= entry.Seq) return false;
            Mirror[entry.Path] = entry;
            if (entry.Seq > MirrorSeq) MirrorSeq = entry.Seq;
            Dirty = true;
            return true;
        }

        /// <summary>The server's store was replaced: forget it, but keep what we know about our own disk.</summary>
        public void ResetServer(string storeId)
        {
            Mirror.Clear();
            MirrorSeq = 0;
            StoreId = storeId;
            foreach (var record in Index.Values) record.Synced = "";
            Dirty = true;
        }

        public void Load()
        {
            if (!File.Exists(path)) return;
            try
            {
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read))
                using (var r = new BinaryReader(fs, Encoding.UTF8))
                {
                    if (r.ReadInt32() != FormatVersion) return;
                    StoreId = r.ReadString();
                    MirrorSeq = r.ReadInt64();
                    int mirrorCount = r.ReadInt32();
                    for (int i = 0; i < mirrorCount; i++)
                    {
                        var e = FileWire.ReadEntry(r);
                        Mirror[e.Path] = e;
                    }
                    int indexCount = r.ReadInt32();
                    for (int i = 0; i < indexCount; i++)
                    {
                        var key = r.ReadString();
                        Index[key] = new LocalRecord
                        {
                            Synced = r.ReadString(),
                            DiskHash = r.ReadString(),
                            Size = r.ReadInt64(),
                            MtimeTicks = r.ReadInt64(),
                        };
                    }
                }
            }
            catch (Exception e) when (e is IOException || e is InvalidDataException)
            {
                // A damaged state file only costs a rescan: start from nothing.
                UnityEngine.Debug.LogWarning("CoSync: file sync state was unreadable and has been reset (" + e.Message + ")");
                Mirror.Clear();
                Index.Clear();
                MirrorSeq = 0;
                StoreId = "";
            }
        }

        public void Save()
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            var temp = path + ".tmp";
            using (var fs = new FileStream(temp, FileMode.Create, FileAccess.Write))
            using (var w = new BinaryWriter(fs, Encoding.UTF8))
            {
                w.Write(FormatVersion);
                w.Write(StoreId);
                w.Write(MirrorSeq);
                w.Write(Mirror.Count);
                foreach (var e in Mirror.Values) FileWire.WriteEntry(w, e);
                w.Write(Index.Count);
                foreach (var pair in Index)
                {
                    w.Write(pair.Key);
                    w.Write(pair.Value.Synced);
                    w.Write(pair.Value.DiskHash);
                    w.Write(pair.Value.Size);
                    w.Write(pair.Value.MtimeTicks);
                }
            }
            if (File.Exists(path)) File.Replace(temp, path, null);
            else File.Move(temp, path);
            Dirty = false;
        }
    }

    /// <summary>A file's content hash and its chunk hashes, as the server stores it.</summary>
    internal sealed class FileDigest
    {
        public string Hash;
        public long Size;
        public long MtimeTicks;
        public List<byte[]> Chunks;

        /// <summary>Reads the whole file once, hashing each 4 MB chunk and the full content.</summary>
        public static FileDigest Compute(string fullPath)
        {
            var info = new FileInfo(fullPath);
            long mtime = info.LastWriteTimeUtc.Ticks;
            var chunks = new List<byte[]>();
            using (var full = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            using (var chunk = SHA256.Create())
            using (var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16))
            {
                var buffer = new byte[FileLimits.ChunkSize];
                long size = 0;
                while (true)
                {
                    int count = ReadFull(fs, buffer);
                    if (count == 0) break;
                    full.AppendData(buffer, 0, count);
                    chunks.Add(chunk.ComputeHash(buffer, 0, count));
                    size += count;
                    if (count < buffer.Length) break;
                }
                return new FileDigest
                {
                    Hash = FileWire.Hex(full.GetHashAndReset()),
                    Size = size,
                    MtimeTicks = mtime,
                    Chunks = chunks,
                };
            }
        }

        public static int ReadFull(Stream s, byte[] buffer)
        {
            int total = 0;
            while (total < buffer.Length)
            {
                int n = s.Read(buffer, total, buffer.Length - total);
                if (n == 0) break;
                total += n;
            }
            return total;
        }
    }
}
