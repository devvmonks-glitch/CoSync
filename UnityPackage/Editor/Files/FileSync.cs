using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CoSync.Protocol;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace CoSync.Editor
{
    /// <summary>
    /// Keeps Assets/, ProjectSettings/ and Packages/ in step with the server.
    ///
    /// A background engine compares three things for every path that might have changed:
    /// the server's manifest (mirrored locally), the local index (what we last synced), and the disk.
    ///   disk changed, server didn't  → upload chunks, then commit
    ///   server changed, disk didn't  → download chunks, then write the file on the main thread
    ///   both changed                 → scenes: our save wins; anything else: keep ours in CoSyncConflicts/, take theirs
    /// Paths become "dirty" through a FileSystemWatcher, Unity's asset postprocessor, server broadcasts and a full
    /// scan on every connect, so nothing depends on catching every single event.
    /// </summary>
    [InitializeOnLoad]
    internal static class FileSync
    {
        const string PausedKey = "CoSync.FilesPaused";
        const long SettleTicks = TimeSpan.TicksPerSecond; // don't hash a file that's still being written
        const int MaxCommitBytes = 700 * 1024;

        static readonly string[] Roots = { "Assets", "ProjectSettings", "Packages" };

        public static readonly string ProjectRoot;
        static readonly string stateDir, chunkDir, stagingDir, conflictsDir;
        static readonly FileState state;
        static readonly object gate = new object(); // guards state, dirty, forceServer, ignored, status

        static readonly HashSet<string> dirty = new HashSet<string>(FilePaths.Comparer);
        static readonly HashSet<string> forceServer = new HashSet<string>(FilePaths.Comparer);
        static readonly HashSet<string> ignored = new HashSet<string>(FilePaths.Comparer);
        static readonly List<string> ignorePatterns = new List<string>();
        static readonly SemaphoreSlim wake = new SemaphoreSlim(0);
        static readonly ConcurrentQueue<Action> mainThread = new ConcurrentQueue<Action>();
        static readonly ConcurrentDictionary<int, TaskCompletionSource<FileCommitResult>> pendingCommits =
            new ConcurrentDictionary<int, TaskCompletionSource<FileCommitResult>>();
        static readonly List<Ready> ready = new List<Ready>(); // main thread only
        static readonly List<FileSystemWatcher> watchers = new List<FileSystemWatcher>();

        static CancellationTokenSource engineCts;
        static FileTransfer transfer;
        static volatile bool needScan, needManifest;
        static long fetchSince;
        static int nextRequestId;
        static double nextSave, nextApplyRetry;

        // Progress, for the CoSync window. Guarded by gate.
        static string phase = "";
        static int uploadsLeft, downloadsLeft;
        static long bytesDone, bytesTotal;
        public static readonly List<string> RecentActivity = new List<string>();

        public static bool Paused { get; private set; }
        public static bool Running => engineCts != null;

        /// <summary>A downloaded file (or delete) waiting to be put in place on the main thread.</summary>
        sealed class Ready
        {
            public string Path;
            public FileEntry Entry;     // null = delete
            public string Staged;       // downloaded content, or null for deletes
            public long ExpectSize;     // disk state when we decided; -1 = file absent
            public long ExpectMtime;
            public bool KeepLocalCopy;
        }

        static FileSync()
        {
            ProjectRoot = Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
            stateDir = Path.Combine(ProjectRoot, "Library", "CoSync");
            chunkDir = Path.Combine(stateDir, "chunks");
            stagingDir = Path.Combine(ProjectRoot, "Temp", "CoSync", "staging");
            conflictsDir = Path.Combine(ProjectRoot, "CoSyncConflicts");
            state = new FileState(Path.Combine(stateDir, "files.bin"));
            state.Load();
            LoadIgnoreFile();
            RefreshEmbeddedPackages();
            UnityEditor.PackageManager.Events.registeredPackages += _ => RefreshEmbeddedPackages();
            Paused = SessionState.GetBool(PausedKey, false);

            EditorApplication.update += Update;
            AssemblyReloadEvents.beforeAssemblyReload += () => { Stop(); SaveState(); };
            EditorApplication.quitting += () => { Stop(); SaveState(); };
            EditorSceneManager.sceneClosed += scene => MarkDirty(scene.path);
            EditorApplication.playModeStateChanged += change =>
            {
                if (change == PlayModeStateChange.EnteredEditMode) ApplyReady();
            };
        }

        // ---- Hooks from the client ----

        public static void OnConnected()
        {
            Stop();
            if (Paused)
            {
                SetPhase("Paused");
                return;
            }
            var settings = CoSyncSettings.Instance;
            transfer = new FileTransfer(FileTransfer.BaseUriFor(settings.serverUrl), settings.token.Trim(), settings.serverFingerprint);
            lock (gate) fetchSince = state.MirrorSeq;
            needManifest = true;
            needScan = true;
            StartWatchers();
            engineCts = new CancellationTokenSource();
            var ct = engineCts.Token;
            Task.Run(() => EngineLoop(ct));
        }

        public static void OnDisconnected()
        {
            Stop();
            SetPhase("");
        }

        public static void SetPaused(bool paused)
        {
            Paused = paused;
            SessionState.SetBool(PausedKey, paused);
            if (CoSyncClient.State == ConnectionState.Connected)
            {
                if (paused) Stop();
                else OnConnected();
            }
            SetPhase(paused ? "Paused" : "");
        }

        static void Stop()
        {
            StopWatchers();
            if (engineCts != null)
            {
                engineCts.Cancel();
                engineCts = null;
            }
            foreach (var pending in pendingCommits.Values) pending.TrySetCanceled();
            pendingCommits.Clear();
            transfer?.Dispose();
            transfer = null;
        }

        public static void OnFilesChanged(FilesChanged message)
        {
            lock (gate)
            {
                foreach (var entry in message.Entries)
                {
                    if (state.Merge(entry)) dirty.Add(entry.Path);
                }
            }
            wake.Release();
        }

        public static void OnCommitResult(FileCommitResult result)
        {
            if (pendingCommits.TryRemove(result.RequestId, out var tcs)) tcs.TrySetResult(result);
        }

        /// <summary>Thread-safe. Accepts project-relative paths with either slash.</summary>
        public static void MarkDirty(string path)
        {
            if (string.IsNullOrEmpty(path)) return;
            path = path.Replace('\\', '/');
            lock (gate)
            {
                dirty.Add(path);
                if (!FilePaths.IsMeta(path)) dirty.Add(path + ".meta");
            }
            wake.Release();
        }

        public static (string phase, int up, int down, long done, long total) Progress
        {
            get { lock (gate) return (phase, uploadsLeft, downloadsLeft, bytesDone, bytesTotal); }
        }

        // ---- Detection ----

        static void StartWatchers()
        {
            StopWatchers();
            foreach (var root in Roots)
            {
                var dir = Path.Combine(ProjectRoot, root);
                if (!Directory.Exists(dir)) continue;
                var watcher = new FileSystemWatcher(dir)
                {
                    IncludeSubdirectories = true,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
                    InternalBufferSize = 64 * 1024,
                };
                watcher.Changed += (s, e) => OnWatcherEvent(e.FullPath);
                watcher.Created += (s, e) => OnWatcherEvent(e.FullPath);
                watcher.Deleted += (s, e) => OnWatcherEvent(e.FullPath);
                watcher.Renamed += (s, e) => { OnWatcherEvent(e.OldFullPath); OnWatcherEvent(e.FullPath); };
                watcher.Error += (s, e) => { needScan = true; wake.Release(); }; // overflowed: rescan everything
                watcher.EnableRaisingEvents = true;
                watchers.Add(watcher);
            }
        }

        static void StopWatchers()
        {
            foreach (var w in watchers) w.Dispose();
            watchers.Clear();
        }

        static void OnWatcherEvent(string fullPath)
        {
            var rel = Relative(fullPath);
            if (rel == null) return;
            lock (gate)
            {
                dirty.Add(rel);
                // A folder was renamed or deleted: everything we knew under it may have changed too.
                var prefix = rel + "/";
                foreach (var key in state.Index.Keys) if (key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) dirty.Add(key);
            }
            if (Directory.Exists(fullPath))
            {
                try
                {
                    foreach (var file in Directory.EnumerateFiles(fullPath, "*", SearchOption.AllDirectories))
                    {
                        var r = Relative(file);
                        if (r != null) lock (gate) dirty.Add(r);
                    }
                }
                catch (IOException) { }
            }
            wake.Release();
        }

        static string Relative(string fullPath)
        {
            if (!fullPath.StartsWith(ProjectRoot, StringComparison.OrdinalIgnoreCase) || fullPath.Length <= ProjectRoot.Length + 1) return null;
            return fullPath.Substring(ProjectRoot.Length + 1).Replace('\\', '/');
        }

        static string Full(string rel) => Path.Combine(ProjectRoot, rel.Replace('/', Path.DirectorySeparatorChar));

        /// <summary>
        /// Whether a path takes part in sync. Unity itself skips hidden files and folders ending in "~";
        /// .cosyncignore (project root) can exclude more: one path prefix or "*.ext" per line, # for comments.
        /// </summary>
        public static bool IsSyncable(string path)
        {
            if (!FilePaths.IsValid(path)) return false;
            var segments = path.Split('/');
            // Packages/: the manifest, its lock file and packages embedded in the project. Unity maps every other
            // Packages/<name> path to wherever that package really lives (cache, local folder), so it isn't ours to sync.
            if (segments[0] == "Packages")
            {
                bool projectFile = segments.Length == 2 && (segments[1] == "manifest.json" || segments[1] == "packages-lock.json");
                if (!projectFile && (segments.Length < 3 || !embeddedPackages.Contains(segments[1]))) return false;
            }
            foreach (var segment in segments)
            {
                if (segment.StartsWith(".", StringComparison.Ordinal) || segment.EndsWith("~", StringComparison.Ordinal)) return false;
            }
            var name = path.Substring(path.LastIndexOf('/') + 1);
            if (name.Equals("Thumbs.db", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)) return false;
            foreach (var pattern in ignorePatterns)
            {
                if (pattern.StartsWith("*", StringComparison.Ordinal) ? path.EndsWith(pattern.Substring(1), StringComparison.OrdinalIgnoreCase)
                                                                      : path.StartsWith(pattern, StringComparison.OrdinalIgnoreCase))
                    return false;
            }
            return true;
        }

        static volatile HashSet<string> embeddedPackages = new HashSet<string>(FilePaths.Comparer);

        static void RefreshEmbeddedPackages()
        {
            // Read on the main thread, swapped in whole, so the engine thread only ever sees a complete set.
            embeddedPackages = new HashSet<string>(
                UnityEditor.PackageManager.PackageInfo.GetAllRegisteredPackages()
                    .Where(p => p.source == UnityEditor.PackageManager.PackageSource.Embedded)
                    .Select(p => Path.GetFileName(p.resolvedPath)),
                FilePaths.Comparer);
        }

        static void LoadIgnoreFile()
        {
            ignorePatterns.Clear();
            var file = Path.Combine(ProjectRoot, ".cosyncignore");
            if (!File.Exists(file)) return;
            foreach (var raw in File.ReadAllLines(file))
            {
                var line = raw.Trim().Replace('\\', '/');
                if (line.Length > 0 && !line.StartsWith("#", StringComparison.Ordinal)) ignorePatterns.Add(line);
            }
        }

        // ---- Engine (thread pool) ----

        static async Task EngineLoop(CancellationToken ct)
        {
            try
            {
                if (Directory.Exists(stagingDir)) Directory.Delete(stagingDir, true);
                Directory.CreateDirectory(stagingDir);
                Directory.CreateDirectory(chunkDir);

                while (!ct.IsCancellationRequested)
                {
                    try
                    {
                        await Pass(ct);
                    }
                    catch (Exception) when (ct.IsCancellationRequested)
                    {
                        return; // stopped (disconnect, pause, domain reload) mid-pass
                    }
                    catch (Exception e)
                    {
                        Log("File sync error: " + (e.InnerException ?? e).Message + " — retrying in 5 s.", warning: true);
                        SetPhase("Error: " + (e.InnerException ?? e).Message);
                        // The failed pass already took its paths off the dirty list: look at everything again.
                        needManifest = true;
                        needScan = true;
                        await Task.Delay(5000, ct);
                        continue;
                    }
                    await wake.WaitAsync(TimeSpan.FromMilliseconds(1000), ct);
                }
            }
            catch (OperationCanceledException) { }
        }

        static async Task Pass(CancellationToken ct)
        {
            if (needManifest)
            {
                needManifest = false;
                SetPhase("Fetching file list…");
                await FetchManifest(ct);
            }
            if (needScan)
            {
                needScan = false;
                SetPhase("Scanning project files…");
                ScanAll();
            }

            List<string> paths;
            lock (gate)
            {
                if (dirty.Count == 0)
                {
                    if (phase.Length > 0 && !phase.StartsWith("Error", StringComparison.Ordinal)) phase = "";
                    uploadsLeft = downloadsLeft = 0;
                    bytesDone = bytesTotal = 0;
                    return;
                }
                paths = dirty.ToList();
                dirty.Clear();
            }

            var uploads = new List<(FileOp op, FileDigest digest)>();
            var downloads = new List<(Ready item, FileEntry entry)>();
            var settling = new List<string>();
            SetPhase($"Checking {paths.Count} file(s)…");
            foreach (var path in paths)
            {
                ct.ThrowIfCancellationRequested();
                Decide(path, uploads, downloads, settling);
            }
            if (settling.Count > 0)
            {
                _ = Task.Delay(1500, ct).ContinueWith(_ => { foreach (var p in settling) MarkDirty(p); }, TaskScheduler.Default);
            }

            lock (gate)
            {
                uploadsLeft = uploads.Count;
                downloadsLeft = downloads.Count;
                bytesDone = 0;
                bytesTotal = uploads.Sum(u => u.digest?.Size ?? 0) + downloads.Sum(d => d.entry?.Size ?? 0);
            }
            if (uploads.Count > 0) await Upload(uploads, ct);
            if (downloads.Count > 0) await Download(downloads, ct);
            if (uploads.Count == 0 && downloads.Count == 0) lock (gate) { if (dirty.Count == 0) ClearChunkCache(); }
        }

        static async Task FetchManifest(CancellationToken ct)
        {
            long since;
            lock (gate) since = fetchSince;
            var (entries, seq, storeId) = await transfer.GetManifestAsync(since, ct);
            lock (gate)
            {
                if (storeId != state.StoreId)
                {
                    // A different (or reset) server: start over from its full manifest.
                    bool hadStore = state.StoreId.Length > 0;
                    state.ResetServer(storeId);
                    if (since != 0)
                    {
                        fetchSince = 0;
                        needManifest = true;
                        return;
                    }
                    if (hadStore) Log("The server's file store changed; re-checking every file.");
                }
                foreach (var entry in entries)
                {
                    if (state.Merge(entry)) dirty.Add(entry.Path);
                }
                if (seq > state.MirrorSeq) state.MirrorSeq = seq;
                fetchSince = state.MirrorSeq;
                state.Dirty = true;
            }
        }

        static void ScanAll()
        {
            var found = new List<string>();
            foreach (var root in Roots)
            {
                var dir = Path.Combine(ProjectRoot, root);
                if (!Directory.Exists(dir)) continue;
                foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
                {
                    var rel = Relative(file);
                    if (rel != null && IsSyncable(rel)) found.Add(rel);
                }
            }
            lock (gate)
            {
                dirty.UnionWith(found);
                dirty.UnionWith(state.Index.Keys);
                foreach (var e in state.Mirror.Values) if (!e.Deleted) dirty.Add(e.Path);
            }
        }

        /// <summary>Works out what one path needs. Runs on the engine thread; hashes the file if it changed.</summary>
        static void Decide(string path, List<(FileOp, FileDigest)> uploads, List<(Ready, FileEntry)> downloads, List<string> settling)
        {
            if (!IsSyncable(path)) return;
            var full = Full(path);
            if (Directory.Exists(full)) return;

            FileEntry entry;
            LocalRecord record;
            bool forced;
            lock (gate)
            {
                if (ignored.Contains(path)) return;
                state.Mirror.TryGetValue(path, out entry);
                state.Index.TryGetValue(path, out record);
                forced = forceServer.Remove(path);
            }
            string server = entry != null && !entry.Deleted ? entry.Hash : "";
            string synced = record?.Synced ?? "";

            var info = new FileInfo(full);
            bool exists = info.Exists;
            long size = exists ? info.Length : -1;
            long mtime = exists ? info.LastWriteTimeUtc.Ticks : 0;
            string disk = "";
            FileDigest digest = null;
            if (exists)
            {
                if (record != null && record.DiskHash.Length > 0 && record.Size == size && record.MtimeTicks == mtime)
                {
                    disk = record.DiskHash;
                }
                else
                {
                    if (DateTime.UtcNow.Ticks - mtime < SettleTicks)
                    {
                        settling.Add(path);
                        return;
                    }
                    try { digest = FileDigest.Compute(full); }
                    catch (IOException) { settling.Add(path); return; } // locked by another program; try again shortly
                    catch (UnauthorizedAccessException) { return; }
                    disk = digest.Hash;
                    size = digest.Size;
                    mtime = digest.MtimeTicks;
                }
            }

            if (disk == server)
            {
                lock (gate)
                {
                    if (disk.Length == 0) state.Index.Remove(path);
                    else state.Index[path] = new LocalRecord { Synced = server, DiskHash = disk, Size = size, MtimeTicks = mtime };
                    state.Dirty = true;
                }
                return;
            }

            bool localChanged = record == null ? disk.Length > 0 : disk != record.DiskHash;
            bool serverChanged = server != synced;

            if (!forced && localChanged && (!serverChanged || FilePaths.IsScene(path) || server.Length == 0))
            {
                // Ours is newer — or it's a scene (scene content is already shared live, so the last save wins),
                // or the server lost the file and ours brings it back.
                // A new asset goes out together with its .meta; sent alone, the receiver's Unity would import it
                // first and invent a different GUID.
                if (exists && path.StartsWith("Assets/", StringComparison.Ordinal) && !FilePaths.IsMeta(path) && !File.Exists(full + ".meta"))
                {
                    settling.Add(path);
                    return;
                }
                if (exists && digest == null)
                {
                    try { digest = FileDigest.Compute(full); }
                    catch (IOException) { settling.Add(path); return; }
                }
                // Based on the server's current version: equal to what we last synced, unless ours wins regardless.
                var op = exists
                    ? new FileOp { Kind = FileOpKind.Put, Path = path, BaseHash = server, Hash = digest.Hash, Size = digest.Size, Chunks = digest.Chunks }
                    : new FileOp { Kind = FileOpKind.Delete, Path = path, BaseHash = server };
                uploads.Add((op, digest));
                return;
            }

            // Take the server's version. Keep ours aside if it had changes of its own that would otherwise be lost.
            var item = new Ready
            {
                Path = path,
                Entry = server.Length > 0 ? entry : null,
                ExpectSize = size,
                ExpectMtime = mtime,
                KeepLocalCopy = exists && localChanged,
            };
            downloads.Add((item, item.Entry));
        }

        static async Task Upload(List<(FileOp op, FileDigest digest)> uploads, CancellationToken ct)
        {
            SetPhase($"Uploading {uploads.Count} file(s)…");
            var puts = uploads.Where(u => u.op.Kind == FileOpKind.Put).ToList();
            var missing = await transfer.MissingAsync(puts.SelectMany(u => u.op.Chunks), ct);

            // Upload each file's missing chunks, re-reading them from disk; if the file changed meanwhile, skip it.
            var changedMeanwhile = new HashSet<string>(FilePaths.Comparer);
            using (var limiter = new SemaphoreSlim(FileTransfer.Parallelism))
            {
                var tasks = new List<Task>();
                foreach (var (op, digest) in puts)
                {
                    ct.ThrowIfCancellationRequested();
                    var needed = Enumerable.Range(0, op.Chunks.Count).Where(i => missing.Contains(FileWire.Hex(op.Chunks[i]))).ToList();
                    if (needed.Count == 0)
                    {
                        AddProgress(op.Size);
                        continue;
                    }
                    var path = op.Path;
                    tasks.Add(Task.Run(async () =>
                    {
                        using (var fs = new FileStream(Full(path), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                        using (var sha = System.Security.Cryptography.SHA256.Create())
                        {
                            foreach (int i in needed)
                            {
                                var buffer = new byte[FileLimits.ChunkSize];
                                fs.Position = (long)i * FileLimits.ChunkSize;
                                int count = FileDigest.ReadFull(fs, buffer);
                                if (!sha.ComputeHash(buffer, 0, count).SequenceEqual(op.Chunks[i]))
                                {
                                    lock (changedMeanwhile) changedMeanwhile.Add(path);
                                    return;
                                }
                                await limiter.WaitAsync(ct);
                                try
                                {
                                    await transfer.PutChunkAsync(op.Chunks[i], buffer, count, ct);
                                    missing.Remove(FileWire.Hex(op.Chunks[i]));
                                }
                                finally { limiter.Release(); }
                                AddProgress(count);
                            }
                        }
                    }, ct));
                }
                await Task.WhenAll(tasks);
            }

            // Commit in batches that fit in one message; a file and its .meta go together because they're adjacent.
            var ordered = uploads.Where(u => !changedMeanwhile.Contains(u.op.Path)).OrderBy(u => FilePaths.LockKey(u.op.Path), FilePaths.Comparer).ToList();
            foreach (var p in changedMeanwhile) MarkDirty(p);
            var batch = new List<(FileOp op, FileDigest digest)>();
            int bytes = 0;
            foreach (var u in ordered)
            {
                int size = u.op.Path.Length * 3 + 200 + u.op.Chunks.Count * FileLimits.HashBytes;
                if (batch.Count > 0 && (bytes + size > MaxCommitBytes || batch.Count >= FileLimits.MaxOpsPerCommit))
                {
                    await Commit(batch, ct);
                    batch.Clear();
                    bytes = 0;
                }
                batch.Add(u);
                bytes += size;
            }
            if (batch.Count > 0) await Commit(batch, ct);
        }

        static async Task Commit(List<(FileOp op, FileDigest digest)> batch, CancellationToken ct)
        {
            int id = Interlocked.Increment(ref nextRequestId);
            var tcs = new TaskCompletionSource<FileCommitResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            pendingCommits[id] = tcs;
            var message = new FileCommit { RequestId = id, Ops = batch.Select(b => b.op).ToList() };
            mainThread.Enqueue(() => CoSyncClient.Send(message));

            var finished = await Task.WhenAny(tcs.Task, Task.Delay(TimeSpan.FromSeconds(60), ct));
            if (finished != tcs.Task)
            {
                pendingCommits.TryRemove(id, out _);
                throw new TimeoutException("The server didn't answer a file commit.");
            }
            var result = await tcs.Task;

            var byPath = batch.ToDictionary(b => b.op.Path, b => b, FilePaths.Comparer);
            lock (gate)
            {
                foreach (var r in result.Results)
                {
                    if (!byPath.TryGetValue(r.Path, out var item)) continue;
                    uploadsLeft = Math.Max(0, uploadsLeft - 1);
                    if (r.Ok)
                    {
                        if (item.op.Kind == FileOpKind.Delete) state.Index.Remove(r.Path);
                        else state.Index[r.Path] = new LocalRecord { Synced = item.op.Hash, DiskHash = item.op.Hash, Size = item.digest.Size, MtimeTicks = item.digest.MtimeTicks };
                        state.Dirty = true;
                        continue;
                    }
                    switch (r.Code)
                    {
                        case "locked":
                        case "conflict":
                            // Someone else owns or already changed this file: keep our copy aside and take theirs.
                            forceServer.Add(r.Path);
                            dirty.Add(r.Path);
                            LogLocked(r.Path + ": " + r.Text + " Your version is saved in CoSyncConflicts/.", warning: true);
                            break;
                        case "missing_chunks":
                            dirty.Add(r.Path);
                            break;
                        default:
                            ignored.Add(r.Path);
                            LogLocked(r.Path + " can't be synced: " + r.Text, warning: true);
                            break;
                    }
                }
            }
            foreach (var r in result.Results.Where(r => r.Ok)) Log("Shared " + r.Path);
        }

        static async Task Download(List<(Ready item, FileEntry entry)> downloads, CancellationToken ct)
        {
            SetPhase($"Downloading {downloads.Count} file(s)…");
            using (var limiter = new SemaphoreSlim(FileTransfer.Parallelism))
            {
                var tasks = downloads.Where(d => d.entry != null).Select(d => Task.Run(async () =>
                {
                    var chunkTasks = d.entry.Chunks.Select(async hash =>
                    {
                        await limiter.WaitAsync(ct);
                        try { AddProgress(await transfer.FetchChunkAsync(hash, chunkDir, ct)); }
                        finally { limiter.Release(); }
                    });
                    await Task.WhenAll(chunkTasks);
                    d.item.Staged = Assemble(d.entry);
                }, ct)).ToList();
                await Task.WhenAll(tasks);
            }

            var items = downloads.Select(d => d.item).ToList();
            mainThread.Enqueue(() =>
            {
                ready.AddRange(items);
                ApplyReady();
            });
        }

        /// <summary>Concatenates cached chunks into a staging file and checks the result against the file's hash.</summary>
        static string Assemble(FileEntry entry)
        {
            var staged = Path.Combine(stagingDir, Guid.NewGuid().ToString("N"));
            using (var hash = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256))
            using (var output = new FileStream(staged, FileMode.CreateNew, FileAccess.Write))
            {
                foreach (var chunk in entry.Chunks)
                {
                    var data = File.ReadAllBytes(Path.Combine(chunkDir, FileWire.Hex(chunk)));
                    hash.AppendData(data);
                    output.Write(data, 0, data.Length);
                }
                if (FileWire.Hex(hash.GetHashAndReset()) != entry.Hash)
                {
                    output.Dispose();
                    File.Delete(staged);
                    throw new IOException(entry.Path + " didn't match its hash after download.");
                }
            }
            return staged;
        }

        static void ClearChunkCache()
        {
            try
            {
                foreach (var file in Directory.EnumerateFiles(chunkDir)) File.Delete(file);
            }
            catch (IOException) { }
        }

        // ---- Main thread ----

        static void Update()
        {
            while (mainThread.TryDequeue(out var action))
            {
                try { action(); }
                catch (Exception e) { Debug.LogException(e); }
            }
            if (EditorApplication.timeSinceStartup >= nextSave)
            {
                nextSave = EditorApplication.timeSinceStartup + 10;
                SaveState();
            }
            if (ready.Count > 0 && EditorApplication.timeSinceStartup >= nextApplyRetry)
            {
                nextApplyRetry = EditorApplication.timeSinceStartup + 1;
                ApplyReady(); // held back earlier by compiling or importing
            }
        }

        static void SaveState()
        {
            lock (gate)
            {
                if (!state.Dirty) return;
                try { state.Save(); }
                catch (IOException e) { Debug.LogWarning("CoSync: couldn't save file sync state: " + e.Message); }
            }
        }

        /// <summary>
        /// Puts downloaded files in place and refreshes the AssetDatabase once for the whole batch.
        /// Waits while playing or compiling; leaves scenes that are open alone (their content arrives through
        /// live scene ops) until they're closed.
        /// </summary>
        static void ApplyReady()
        {
            if (ready.Count == 0 || EditorApplication.isPlayingOrWillChangePlaymode || EditorApplication.isCompiling || EditorApplication.isUpdating)
                return;

            var openScenes = new HashSet<string>(FilePaths.Comparer);
            for (int i = 0; i < SceneManager.sceneCount; i++) openScenes.Add(SceneManager.GetSceneAt(i).path);

            // Deletes first (deepest paths first, so folders empty out before their .meta goes), then .meta files
            // before their assets, so Unity never imports an asset without its meta and invents a new GUID.
            var batch = ready
                .OrderBy(r => r.Entry == null ? 0 : FilePaths.IsMeta(r.Path) ? 1 : 2)
                .ThenByDescending(r => r.Entry == null ? r.Path.Length : 0)
                .ToList();
            ready.Clear();

            bool refresh = false, packages = false, settings = false;
            foreach (var item in batch)
            {
                try
                {
                    if (openScenes.Contains(item.Path))
                    {
                        DeleteQuietly(item.Staged);
                        continue; // picked up again by the sceneClosed hook
                    }
                    if (ApplyOne(item))
                    {
                        refresh = true;
                        packages |= item.Path.Equals("Packages/manifest.json", StringComparison.OrdinalIgnoreCase);
                        settings |= item.Path.StartsWith("ProjectSettings/", StringComparison.OrdinalIgnoreCase);
                    }
                }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
                {
                    Debug.LogWarning($"CoSync: couldn't update {item.Path}: {e.Message}");
                    DeleteQuietly(item.Staged);
                    MarkDirty(item.Path);
                }
            }

            if (!refresh) return;
            AssetDatabase.Refresh();
            if (packages) UnityEditor.PackageManager.Client.Resolve();
            if (settings) Log("Project settings were changed by a teammate. Restart Unity to be sure every setting is reloaded.", warning: true);
            EditorApplication.RepaintProjectWindow();
        }

        /// <returns>True if the disk changed.</returns>
        static bool ApplyOne(Ready item)
        {
            var full = Full(item.Path);
            var info = new FileInfo(full);
            bool unchanged = info.Exists ? item.ExpectSize == info.Length && item.ExpectMtime == info.LastWriteTimeUtc.Ticks : item.ExpectSize < 0;
            if (!unchanged)
            {
                // Edited again since we decided: look at it afresh.
                DeleteQuietly(item.Staged);
                MarkDirty(item.Path);
                return false;
            }

            if (item.KeepLocalCopy && info.Exists)
            {
                var copy = ConflictPath(item.Path);
                Directory.CreateDirectory(Path.GetDirectoryName(copy));
                File.Copy(full, copy, true);
                Log($"{item.Path} was also changed by a teammate. Your version was kept as {Relative(copy)}.", warning: true);
            }

            FileLocks.MakeWritable(item.Path);
            if (item.Entry == null)
            {
                if (info.Exists) File.Delete(full);
                if (FilePaths.IsMeta(item.Path)) DeleteEmptyFolder(full.Substring(0, full.Length - 5));
                lock (gate)
                {
                    state.Index.Remove(item.Path);
                    state.Dirty = true;
                }
                Log("Removed " + item.Path + Author(item.Path));
            }
            else
            {
                Directory.CreateDirectory(Path.GetDirectoryName(full));
                if (FilePaths.IsMeta(item.Path) && IsFolderMeta(item.Staged)) Directory.CreateDirectory(full.Substring(0, full.Length - 5));
                if (info.Exists) File.Replace(item.Staged, full, null);
                else File.Move(item.Staged, full);
                var written = new FileInfo(full);
                lock (gate)
                {
                    state.Index[item.Path] = new LocalRecord
                    {
                        Synced = item.Entry.Hash,
                        DiskHash = item.Entry.Hash,
                        Size = written.Length,
                        MtimeTicks = written.LastWriteTimeUtc.Ticks,
                    };
                    state.Dirty = true;
                }
                Log("Updated " + item.Path + Author(item.Path));
            }
            FileLocks.RefreshReadOnly(item.Path);
            return true;
        }

        static string Author(string path)
        {
            lock (gate) return state.Mirror.TryGetValue(path, out var e) && e.Author.Length > 0 ? " (" + e.Author + ")" : "";
        }

        static bool IsFolderMeta(string file)
        {
            using (var reader = new StreamReader(file))
            {
                for (int i = 0; i < 10; i++)
                {
                    var line = reader.ReadLine();
                    if (line == null) break;
                    if (line.Trim() == "folderAsset: yes") return true;
                }
            }
            return false;
        }

        /// <summary>A folder whose .meta was deleted remotely goes too once it's empty; otherwise Unity would give it a fresh .meta.</summary>
        static void DeleteEmptyFolder(string dir)
        {
            if (!Directory.Exists(dir)) return;
            foreach (var sub in Directory.GetDirectories(dir)) DeleteEmptyFolder(sub);
            if (!Directory.EnumerateFileSystemEntries(dir).Any()) Directory.Delete(dir);
        }

        static string ConflictPath(string path)
        {
            var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
            var ext = Path.GetExtension(path);
            var withoutExt = path.Substring(0, path.Length - ext.Length);
            return Path.Combine(conflictsDir, (withoutExt + "." + stamp + ext).Replace('/', Path.DirectorySeparatorChar));
        }

        static void DeleteQuietly(string file)
        {
            if (file == null) return;
            try { File.Delete(file); } catch (IOException) { }
        }

        // ---- Status ----

        static void AddProgress(long bytes)
        {
            lock (gate) bytesDone += bytes;
        }

        static void SetPhase(string text)
        {
            lock (gate) phase = text;
        }

        static void Log(string text, bool warning = false)
        {
            lock (gate) LogLocked(text, warning);
        }

        static void LogLocked(string text, bool warning)
        {
            RecentActivity.Add(DateTime.Now.ToString("HH:mm ") + text);
            if (RecentActivity.Count > 50) RecentActivity.RemoveAt(0);
            mainThread.Enqueue(() =>
            {
                if (warning) Debug.LogWarning("CoSync: " + text);
                else if (SceneSync.Verbose) Debug.Log("CoSync: " + text);
                CoSyncClient.NotifyChanged();
            });
        }

        public static List<string> Activity()
        {
            lock (gate) return RecentActivity.ToList();
        }
    }
}
