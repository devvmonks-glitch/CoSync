#nullable disable
// Shared between the Unity package and the server (linked into CoSync.Server.csproj).
// File sync: a manifest of project files (path → content hash + chunk list), file locks and commits.
// File contents travel over HTTP as content-addressed chunks; only metadata goes over the WebSocket.
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace CoSync.Protocol
{
    public static class FileLimits
    {
        public const int ChunkSize = 4 * 1024 * 1024;
        public const int HashBytes = 32;               // SHA-256
        public const int MaxPathChars = 400;
        public const int MaxChunksPerFile = 16 * 1024; // 64 GB
        public const int MaxOpsPerCommit = 2000;
        public const int MaxManifestEntries = 2_000_000;
        public const int MaxLockPaths = 4096;
        public const int MaxReasonChars = 256;
    }

    /// <summary>One file in the server's manifest. Deleted entries (tombstones) have no hash or chunks.</summary>
    public sealed class FileEntry
    {
        public string Path = "";
        public string Hash = "";      // lowercase hex SHA-256 of the whole file; "" when deleted
        public long Size;
        public long Seq;
        public bool Deleted;
        public string Author = "";
        public List<byte[]> Chunks = new List<byte[]>();

        internal void Write(BinaryWriter w)
        {
            w.Write(Path);
            w.Write(Hash);
            w.Write(Size);
            w.Write(Seq);
            w.Write(Deleted);
            w.Write(Author);
            FileWire.WriteHashes(w, Chunks);
        }

        internal static FileEntry Read(BinaryReader r)
        {
            return new FileEntry
            {
                Path = Wire.ReadString(r, FileLimits.MaxPathChars),
                Hash = Wire.ReadString(r, 64),
                Size = r.ReadInt64(),
                Seq = r.ReadInt64(),
                Deleted = r.ReadBoolean(),
                Author = Wire.ReadString(r, ProtocolInfo.MaxNameChars),
                Chunks = FileWire.ReadHashes(r),
            };
        }
    }

    public enum FileOpKind : byte
    {
        Put = 1,
        Delete = 2,
    }

    public sealed class FileOp
    {
        public FileOpKind Kind;
        public string Path = "";
        /// <summary>The hash this edit was based on ("" = the file didn't exist). Scenes skip this check.</summary>
        public string BaseHash = "";
        public string Hash = "";
        public long Size;
        public List<byte[]> Chunks = new List<byte[]>();

        internal void Write(BinaryWriter w)
        {
            w.Write((byte)Kind);
            w.Write(Path);
            w.Write(BaseHash);
            if (Kind != FileOpKind.Put) return;
            w.Write(Hash);
            w.Write(Size);
            FileWire.WriteHashes(w, Chunks);
        }

        internal static FileOp Read(BinaryReader r)
        {
            var op = new FileOp
            {
                Kind = (FileOpKind)r.ReadByte(),
                Path = Wire.ReadString(r, FileLimits.MaxPathChars),
                BaseHash = Wire.ReadString(r, 64),
            };
            if (op.Kind == FileOpKind.Put)
            {
                op.Hash = Wire.ReadString(r, 64);
                op.Size = r.ReadInt64();
                op.Chunks = FileWire.ReadHashes(r);
            }
            else if (op.Kind != FileOpKind.Delete)
            {
                throw new InvalidDataException("Unknown file op " + (byte)op.Kind);
            }
            return op;
        }
    }

    /// <summary>
    /// Client → server: claim and/or release file locks (asset paths, without ".meta").
    /// The server answers with FileLocksChanged; claims on files someone else holds are ignored.
    /// </summary>
    public sealed class FileLockRequest : Message
    {
        public override MsgType Type => MsgType.FileLockRequest;
        public List<string> Claim = new List<string>();
        public List<string> Release = new List<string>();

        internal override void Write(BinaryWriter w)
        {
            Wire.WriteStrings(w, Claim);
            Wire.WriteStrings(w, Release);
        }

        internal override void Read(BinaryReader r)
        {
            Claim = Wire.ReadStrings(r, FileLimits.MaxLockPaths, FileLimits.MaxPathChars);
            Release = Wire.ReadStrings(r, FileLimits.MaxLockPaths, FileLimits.MaxPathChars);
        }
    }

    public sealed class FileLockInfo
    {
        public string Path = "";
        public string Owner = "";
    }

    /// <summary>Server → client. Full = replace everything you know (sent on join); otherwise a delta.</summary>
    public sealed class FileLocksChanged : Message
    {
        public override MsgType Type => MsgType.FileLocksChanged;
        public bool Full;
        public List<FileLockInfo> Locked = new List<FileLockInfo>();
        public List<string> Released = new List<string>();

        internal override void Write(BinaryWriter w)
        {
            w.Write(Full);
            w.Write(Locked.Count);
            foreach (var l in Locked)
            {
                w.Write(l.Path);
                w.Write(l.Owner);
            }
            Wire.WriteStrings(w, Released);
        }

        internal override void Read(BinaryReader r)
        {
            Full = r.ReadBoolean();
            int n = Wire.ReadCount(r, 100_000);
            Locked = new List<FileLockInfo>(n);
            for (int i = 0; i < n; i++)
            {
                Locked.Add(new FileLockInfo
                {
                    Path = Wire.ReadString(r, FileLimits.MaxPathChars),
                    Owner = Wire.ReadString(r, ProtocolInfo.MaxNameChars),
                });
            }
            Released = Wire.ReadStrings(r, 100_000, FileLimits.MaxPathChars);
        }
    }

    /// <summary>Client → server: publish file changes whose chunks are already uploaded.</summary>
    public sealed class FileCommit : Message
    {
        public override MsgType Type => MsgType.FileCommit;
        public int RequestId;
        public List<FileOp> Ops = new List<FileOp>();

        internal override void Write(BinaryWriter w)
        {
            w.Write(RequestId);
            w.Write(Ops.Count);
            foreach (var op in Ops) op.Write(w);
        }

        internal override void Read(BinaryReader r)
        {
            RequestId = r.ReadInt32();
            int n = Wire.ReadCount(r, FileLimits.MaxOpsPerCommit);
            Ops = new List<FileOp>(n);
            for (int i = 0; i < n; i++) Ops.Add(FileOp.Read(r));
        }
    }

    public sealed class FileOpResult
    {
        public string Path = "";
        public bool Ok;
        /// <summary>When rejected: "locked", "conflict", "missing_chunks" or "invalid".</summary>
        public string Code = "";
        public string Text = "";
    }

    /// <summary>Server → committer, sent before the FilesChanged broadcast of the accepted ops.</summary>
    public sealed class FileCommitResult : Message
    {
        public override MsgType Type => MsgType.FileCommitResult;
        public int RequestId;
        public List<FileOpResult> Results = new List<FileOpResult>();

        internal override void Write(BinaryWriter w)
        {
            w.Write(RequestId);
            w.Write(Results.Count);
            foreach (var res in Results)
            {
                w.Write(res.Path);
                w.Write(res.Ok);
                w.Write(res.Code);
                w.Write(res.Text);
            }
        }

        internal override void Read(BinaryReader r)
        {
            RequestId = r.ReadInt32();
            int n = Wire.ReadCount(r, FileLimits.MaxOpsPerCommit);
            Results = new List<FileOpResult>(n);
            for (int i = 0; i < n; i++)
            {
                Results.Add(new FileOpResult
                {
                    Path = Wire.ReadString(r, FileLimits.MaxPathChars),
                    Ok = r.ReadBoolean(),
                    Code = Wire.ReadString(r, 32),
                    Text = Wire.ReadString(r, FileLimits.MaxReasonChars),
                });
            }
        }
    }

    /// <summary>Server → everyone (including the committer): manifest entries that changed.</summary>
    public sealed class FilesChanged : Message
    {
        public override MsgType Type => MsgType.FilesChanged;
        public List<FileEntry> Entries = new List<FileEntry>();

        internal override void Write(BinaryWriter w)
        {
            w.Write(Entries.Count);
            foreach (var e in Entries) e.Write(w);
        }

        internal override void Read(BinaryReader r)
        {
            int n = Wire.ReadCount(r, FileLimits.MaxOpsPerCommit);
            Entries = new List<FileEntry>(n);
            for (int i = 0; i < n; i++) Entries.Add(FileEntry.Read(r));
        }
    }

    public static class FileWire
    {
        /// <summary>Body of GET /files/manifest: the manifest's latest seq, then the entries.</summary>
        public static byte[] EncodeManifest(long seq, ICollection<FileEntry> entries)
        {
            using (var ms = new MemoryStream())
            using (var w = new BinaryWriter(ms, Encoding.UTF8))
            {
                w.Write(seq);
                w.Write(entries.Count);
                foreach (var e in entries) e.Write(w);
                w.Flush();
                return ms.ToArray();
            }
        }

        public static List<FileEntry> DecodeManifest(Stream stream, out long seq)
        {
            using (var r = new BinaryReader(stream, Encoding.UTF8, true))
            {
                try
                {
                    seq = r.ReadInt64();
                    int n = Wire.ReadCount(r, FileLimits.MaxManifestEntries);
                    var list = new List<FileEntry>(Math.Min(n, 100_000));
                    for (int i = 0; i < n; i++) list.Add(FileEntry.Read(r));
                    return list;
                }
                catch (EndOfStreamException)
                {
                    throw new InvalidDataException("Truncated manifest");
                }
            }
        }

        /// <summary>One entry as a standalone record (the server's journal and the client's local mirror).</summary>
        public static void WriteEntry(BinaryWriter w, FileEntry e) => e.Write(w);

        public static FileEntry ReadEntry(BinaryReader r) => FileEntry.Read(r);

        internal static void WriteHashes(BinaryWriter w, List<byte[]> hashes)
        {
            w.Write(hashes.Count);
            foreach (var h in hashes) w.Write(h, 0, FileLimits.HashBytes);
        }

        internal static List<byte[]> ReadHashes(BinaryReader r)
        {
            int n = Wire.ReadCount(r, FileLimits.MaxChunksPerFile);
            var list = new List<byte[]>(n);
            for (int i = 0; i < n; i++)
            {
                var h = r.ReadBytes(FileLimits.HashBytes);
                if (h.Length != FileLimits.HashBytes) throw new EndOfStreamException();
                list.Add(h);
            }
            return list;
        }

        public static string Hex(byte[] bytes)
        {
            var sb = new StringBuilder(bytes.Length * 2);
            foreach (var b in bytes) sb.Append(b.ToString("x2"));
            return sb.ToString();
        }

        public static bool TryParseHash(string hex, out byte[] hash)
        {
            hash = null;
            if (hex == null || hex.Length != FileLimits.HashBytes * 2) return false;
            var bytes = new byte[FileLimits.HashBytes];
            for (int i = 0; i < bytes.Length; i++)
            {
                int hi = HexValue(hex[i * 2]), lo = HexValue(hex[i * 2 + 1]);
                if (hi < 0 || lo < 0) return false;
                bytes[i] = (byte)(hi * 16 + lo);
            }
            hash = bytes;
            return true;
        }

        public static bool IsHash(string hex) => TryParseHash(hex, out _);

        static int HexValue(char c)
        {
            if (c >= '0' && c <= '9') return c - '0';
            if (c >= 'a' && c <= 'f') return c - 'a' + 10;
            return -1; // lowercase only, so a hash has exactly one spelling
        }
    }

    /// <summary>Which project paths sync, and how they're spelled on the wire: relative, '/'-separated.</summary>
    public static class FilePaths
    {
        public static readonly StringComparer Comparer = StringComparer.OrdinalIgnoreCase;

        static readonly string[] Roots = { "Assets/", "ProjectSettings/", "Packages/" };

        static readonly HashSet<string> Reserved = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "CON", "PRN", "AUX", "NUL",
            "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
            "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
        };

        /// <summary>
        /// A safe relative path under one of the synced roots: no "..", no drive letters, no backslashes,
        /// no names Windows can't create. Both sides check this before touching disk.
        /// </summary>
        public static bool IsValid(string path)
        {
            if (string.IsNullOrEmpty(path) || path.Length > FileLimits.MaxPathChars) return false;
            bool rooted = false;
            foreach (var root in Roots)
            {
                if (path.StartsWith(root, StringComparison.Ordinal) && path.Length > root.Length) rooted = true;
            }
            if (!rooted) return false;

            foreach (var c in path)
            {
                if (c < 32 || c == '\\' || c == ':' || c == '*' || c == '?' || c == '"' || c == '<' || c == '>' || c == '|')
                    return false;
            }
            foreach (var segment in path.Split('/'))
            {
                if (segment.Length == 0 || segment == "." || segment == "..") return false;
                if (segment.EndsWith(".", StringComparison.Ordinal) || segment.EndsWith(" ", StringComparison.Ordinal)) return false;
                int dot = segment.IndexOf('.');
                if (Reserved.Contains(dot < 0 ? segment : segment.Substring(0, dot))) return false;
            }
            return true;
        }

        public static bool IsScene(string path) => path.EndsWith(".unity", StringComparison.OrdinalIgnoreCase);

        public static bool IsMeta(string path) => path.EndsWith(".meta", StringComparison.OrdinalIgnoreCase);

        /// <summary>Locks cover an asset and its .meta together.</summary>
        public static string LockKey(string path) => IsMeta(path) ? path.Substring(0, path.Length - 5) : path;
    }
}
