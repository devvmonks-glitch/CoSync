using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Threading.Channels;
using CoSync.Protocol;

namespace CoSync.Server;

/// <summary>
/// One room per server: tracks connected Editors, relays presence, chat and pings, owns object locks,
/// orders scene ops into a per-scene log that late joiners replay, and owns file locks and file commits.
/// The server stamps the sender's id/name on everything it relays, so clients can't impersonate each other.
/// </summary>
public sealed class Hub : IDisposable
{
    readonly TokenAuthenticator auth;
    readonly FileStore files;
    readonly ILogger<Hub> log;
    readonly Timer sweepTimer;

    static readonly uint[] Palette =
    {
        0xE6194B, 0x3CB44B, 0x4363D8, 0xF58231, 0x911EB4,
        0x42D4F4, 0xF032E6, 0xBFEF45, 0xFFE119, 0x469990,
    };

    const int ChatHistory = 50;
    static readonly TimeSpan HelloTimeout = TimeSpan.FromSeconds(10);
    const long PresenceIntervalMs = 30;
    const long ChatIntervalMs = 250;
    const long PingIntervalMs = 300;

    // File locks are owned by a user (not a session), so they survive a reconnect after a domain reload.
    // They're released when their owner has been offline this long, or hasn't touched them for FileLockIdle.
    internal static readonly TimeSpan FileLockGrace = TimeSpan.FromSeconds(90);
    internal static readonly TimeSpan FileLockIdle = TimeSpan.FromHours(4);
    const int MaxBroadcastBytes = 900 * 1024;

    readonly ConcurrentDictionary<int, Session> sessions = new();
    readonly object gate = new(); // guards join/leave, colors, chat history, locks, scene logs and subscriptions
    readonly List<Chat> chatHistory = new();
    readonly Dictionary<string, int> lockOwners = new();
    readonly Dictionary<string, List<LogEntry>> sceneLogs = new();
    readonly Dictionary<string, FileLock> fileLocks = new(FilePaths.Comparer);
    readonly Dictionary<string, long> offlineSinceMs = new();
    int nextUserId;

    // Starts from wall-clock time so sequence numbers keep increasing across server restarts;
    // clients' saved cursors then never point past ops issued by a fresh server.
    long nextSeq = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1000;

    readonly record struct LogEntry(long Seq, byte[] Data);

    sealed class FileLock(string owner, long nowMs)
    {
        public readonly string Owner = owner;
        public long ActiveMs = nowMs;
    }

    public Hub(TokenAuthenticator auth, FileStore files, ILogger<Hub> log)
    {
        this.auth = auth;
        this.files = files;
        this.log = log;
        sweepTimer = new Timer(_ => SweepFileLocks(Environment.TickCount64), null, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5));
    }

    public void Dispose() => sweepTimer.Dispose();

    public int SessionCount => sessions.Count;

    public async Task RunSessionAsync(WebSocket ws, CancellationToken requestAborted)
    {
        var buffer = new byte[ProtocolInfo.MaxMessageBytes];

        Hello? hello;
        using (var helloCts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted))
        {
            helloCts.CancelAfter(HelloTimeout);
            try { hello = await ReceiveAsync(ws, buffer, helloCts.Token) as Hello; }
            catch (Exception e) when (IsConnectionError(e)) { hello = null; }
        }

        if (hello == null)
        {
            await CloseWithErrorAsync(ws, "bad_hello", "Expected a Hello message.");
            return;
        }
        if (hello.ProtocolVersion != ProtocolInfo.Version)
        {
            await CloseWithErrorAsync(ws, "version_mismatch",
                $"Server speaks protocol v{ProtocolInfo.Version}, your CoSync package speaks v{hello.ProtocolVersion}. Update the package.");
            return;
        }
        var name = auth.Authenticate(hello.Token);
        if (name == null)
        {
            log.LogWarning("Rejected connection with an invalid token");
            await CloseWithErrorAsync(ws, "unauthorized", "Invalid access token.");
            return;
        }

        var session = Join(ws, name, hello.PreferredColor);
        log.LogInformation("{Name} joined as user {UserId} ({Count} online)", name, session.UserId, sessions.Count);

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(requestAborted, session.Cts.Token);
        var writer = WriteLoopAsync(session, linked.Token);
        Error? closeError = null;
        try
        {
            await ReadLoopAsync(session, buffer, linked.Token);
        }
        catch (ProtocolViolationException e)
        {
            log.LogWarning("{Name}: protocol violation: {Message}", name, e.Message);
            closeError = new Error { Code = "protocol", Text = e.Message };
        }
        catch (InvalidDataException e)
        {
            log.LogWarning("{Name}: malformed message: {Message}", name, e.Message);
            closeError = new Error { Code = "protocol", Text = e.Message };
        }
        catch (Exception e) when (IsConnectionError(e))
        {
            // Disconnected, kicked or server shutting down.
        }
        finally
        {
            Leave(session);
            session.Outbox.Writer.TryComplete();
            await linked.CancelAsync();
            try { await writer; } catch (Exception e) when (IsConnectionError(e)) { }
        }

        closeError ??= session.KickReason;
        if (closeError != null) await CloseWithErrorAsync(ws, closeError.Code, closeError.Text);
        else await CloseQuietlyAsync(ws);
        log.LogInformation("{Name} (user {UserId}) left ({Count} online)", name, session.UserId, sessions.Count);
    }

    Session Join(WebSocket ws, string name, uint preferredColor)
    {
        lock (gate)
        {
            // One live session per user: a reconnect (e.g. after a Unity domain reload) replaces the old one.
            foreach (var old in sessions.Values.Where(s => s.Name == name).ToList())
            {
                RemoveLocked(old);
                old.Kick(new Error { Code = "replaced", Text = "You connected from another Editor." });
            }

            var session = new Session(++nextUserId, name, PickColorLocked(preferredColor), ws);
            var welcome = new Welcome
            {
                YourUserId = session.UserId,
                YourName = session.Name,
                YourColor = session.Color,
                Users = sessions.Values.Select(s => s.ToInfo()).ToList(),
                RecentChat = chatHistory.ToList(),
            };
            session.Send(Wire.Encode(welcome));
            foreach (var other in sessions.Values)
            {
                if (other.LastPresence is { } presence) session.Send(presence);
            }

            foreach (var other in sessions.Values)
            {
                if (other.Locks.Count > 0) session.Send(Wire.Encode(new LocksChanged { UserId = other.UserId, ObjectGuids = other.Locks.ToList() }));
            }

            offlineSinceMs.Remove(name);
            session.Send(Wire.Encode(new FileLocksChanged
            {
                Full = true,
                Locked = fileLocks.Select(kv => new FileLockInfo { Path = kv.Key, Owner = kv.Value.Owner }).ToList(),
            }));

            var joined = Wire.Encode(new UserJoined { User = session.ToInfo() });
            foreach (var other in sessions.Values) other.Send(joined);
            sessions[session.UserId] = session;
            return session;
        }
    }

    void Leave(Session session)
    {
        lock (gate) RemoveLocked(session);
    }

    void RemoveLocked(Session session)
    {
        if (!sessions.TryRemove(session.UserId, out _)) return;
        if (session.Locks.Count > 0)
        {
            foreach (var guid in session.Locks) lockOwners.Remove(guid);
            session.Locks.Clear();
            var released = Wire.Encode(new LocksChanged { UserId = session.UserId });
            foreach (var other in sessions.Values) other.Send(released);
        }
        if (!sessions.Values.Any(s => s.Name == session.Name)) offlineSinceMs[session.Name] = Environment.TickCount64;
        var left = Wire.Encode(new UserLeft { UserId = session.UserId });
        foreach (var other in sessions.Values) other.Send(left);
    }

    uint PickColorLocked(uint preferred)
    {
        preferred &= 0xFFFFFF;
        var taken = sessions.Values.Select(s => s.Color).ToHashSet();
        if (preferred != 0 && !taken.Contains(preferred)) return preferred;
        foreach (var c in Palette)
        {
            if (!taken.Contains(c)) return c;
        }
        return Palette[nextUserId % Palette.Length];
    }

    async Task ReadLoopAsync(Session session, byte[] buffer, CancellationToken ct)
    {
        while (true)
        {
            var message = await ReceiveAsync(session.Socket, buffer, ct);
            if (message == null) return;

            switch (message)
            {
                case UserStatus status:
                    status.UserId = session.UserId;
                    lock (gate)
                    {
                        session.SceneGuid = status.SceneGuid;
                        session.SceneName = status.SceneName;
                    }
                    Broadcast(Wire.Encode(status), except: session);
                    break;

                case Presence presence:
                    if (!presence.IsFinite) throw new ProtocolViolationException("Non-finite camera pose.");
                    if (!RateLimit(ref session.LastPresenceMs, PresenceIntervalMs)) break;
                    presence.UserId = session.UserId;
                    var encoded = Wire.Encode(presence);
                    session.LastPresence = encoded;
                    Broadcast(encoded, except: session);
                    break;

                case Chat chat:
                    var text = chat.Text.Trim();
                    if (text.Length == 0 || !RateLimit(ref session.LastChatMs, ChatIntervalMs)) break;
                    if (text.Length > ProtocolInfo.MaxChatChars) text = text[..ProtocolInfo.MaxChatChars];
                    var line = new Chat
                    {
                        UserId = session.UserId,
                        Name = session.Name,
                        Color = session.Color,
                        TimestampMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                        Text = text,
                    };
                    lock (gate)
                    {
                        chatHistory.Add(line);
                        if (chatHistory.Count > ChatHistory) chatHistory.RemoveAt(0);
                    }
                    Broadcast(Wire.Encode(line), except: null);
                    break;

                case Ping ping:
                    if (!ping.Position.IsFinite || !ping.Normal.IsFinite) throw new ProtocolViolationException("Non-finite ping.");
                    if (!RateLimit(ref session.LastPingMs, PingIntervalMs)) break;
                    ping.UserId = session.UserId;
                    Broadcast(Wire.Encode(ping), except: session);
                    break;

                case SceneSubscribe subscribe:
                    HandleSubscribe(session, subscribe);
                    break;

                case LockRequest request:
                    HandleLockRequest(session, request);
                    break;

                case SceneOps ops:
                    HandleSceneOps(session, ops);
                    break;

                case FileLockRequest request:
                    HandleFileLockRequest(session, request);
                    break;

                case FileCommit commit:
                    HandleFileCommit(session, commit);
                    break;

                default:
                    throw new ProtocolViolationException($"Clients may not send {message.Type}.");
            }
        }
    }

    void HandleSubscribe(Session session, SceneSubscribe subscribe)
    {
        var wanted = subscribe.Scenes
            .Where(s => s.SceneGuid.Length > 0)
            .GroupBy(s => s.SceneGuid)
            .Select(g => g.First())
            .ToList();

        lock (gate)
        {
            session.Subscribed.RemoveWhere(guid => wanted.All(w => w.SceneGuid != guid));
            foreach (var cursor in wanted)
            {
                if (!session.Subscribed.Add(cursor.SceneGuid)) continue; // already live; nothing to catch up on

                long latest = 0;
                if (sceneLogs.TryGetValue(cursor.SceneGuid, out var sceneLog) && sceneLog.Count > 0)
                {
                    foreach (var entry in sceneLog)
                    {
                        if (entry.Seq > cursor.FromSeq) session.Send(entry.Data);
                    }
                    latest = sceneLog[^1].Seq;
                }
                session.Send(Wire.Encode(new SceneSynced { SceneGuid = cursor.SceneGuid, Seq = latest }));
            }
        }
    }

    void HandleLockRequest(Session session, LockRequest request)
    {
        var requested = request.ObjectGuids.Where(g => g.Length > 0).ToHashSet();
        lock (gate)
        {
            foreach (var guid in session.Locks)
            {
                if (!requested.Contains(guid)) lockOwners.Remove(guid);
            }
            session.Locks.Clear();
            foreach (var guid in requested)
            {
                if (lockOwners.TryGetValue(guid, out var owner) && owner != session.UserId) continue;
                lockOwners[guid] = session.UserId;
                session.Locks.Add(guid);
            }
            // Everyone, including the requester, learns which of its requests were granted.
            Broadcast(Wire.Encode(new LocksChanged { UserId = session.UserId, ObjectGuids = session.Locks.ToList() }), except: null);
        }
    }

    void HandleSceneOps(Session session, SceneOps ops)
    {
        if (ops.SceneGuid.Length == 0 || ops.Ops.Count == 0) return;

        lock (gate)
        {
            var blocked = ops.Ops
                .Select(op => op.ObjectGuid)
                .Distinct()
                .Where(guid => lockOwners.TryGetValue(guid, out var owner) && owner != session.UserId)
                .ToList();
            if (blocked.Count > 0)
            {
                session.Send(Wire.Encode(new OpRejected
                {
                    SceneGuid = ops.SceneGuid,
                    ObjectGuids = blocked,
                    Text = "Someone else is editing that object.",
                }));
                return;
            }

            ops.Seq = ++nextSeq;
            ops.UserId = session.UserId;
            if (log.IsEnabled(LogLevel.Debug))
                log.LogDebug("{Name}: seq {Seq}, {Ops}", session.Name, ops.Seq,
                    string.Join(", ", ops.Ops.Select(o => $"{o.Kind} {o.ObjectGuid[..Math.Min(8, o.ObjectGuid.Length)]}")));
            var data = Wire.Encode(ops);
            if (!sceneLogs.TryGetValue(ops.SceneGuid, out var sceneLog)) sceneLogs[ops.SceneGuid] = sceneLog = new List<LogEntry>();
            sceneLog.Add(new LogEntry(ops.Seq, data));
            if (sceneLog.Count % 50_000 == 0)
                log.LogWarning("Scene {Scene} op log has {Count} entries; compaction arrives with snapshots (milestone 4)", ops.SceneGuid, sceneLog.Count);

            foreach (var other in sessions.Values)
            {
                if (other != session && other.Subscribed.Contains(ops.SceneGuid)) other.Send(data);
            }
        }
    }

    void HandleFileLockRequest(Session session, FileLockRequest request)
    {
        long now = Environment.TickCount64;
        var change = new FileLocksChanged();
        lock (gate)
        {
            foreach (var path in request.Release.Select(FilePaths.LockKey).Distinct(FilePaths.Comparer))
            {
                if (fileLocks.TryGetValue(path, out var held) && held.Owner == session.Name)
                {
                    fileLocks.Remove(path);
                    change.Released.Add(path);
                }
            }

            int mine = fileLocks.Values.Count(l => l.Owner == session.Name);
            foreach (var path in request.Claim.Select(FilePaths.LockKey).Distinct(FilePaths.Comparer))
            {
                // Scenes are edited together through scene ops, so they're never locked as files.
                if (!FilePaths.IsValid(path) || FilePaths.IsScene(path)) continue;
                if (fileLocks.TryGetValue(path, out var held))
                {
                    if (held.Owner == session.Name) held.ActiveMs = now;
                    continue;
                }
                if (mine >= FileLimits.MaxLockPaths) break;
                fileLocks[path] = new FileLock(session.Name, now);
                change.Locked.Add(new FileLockInfo { Path = path, Owner = session.Name });
                mine++;
            }

            if (change.Locked.Count > 0 || change.Released.Count > 0) Broadcast(Wire.Encode(change), except: null);
        }
    }

    void HandleFileCommit(Session session, FileCommit commit)
    {
        long now = Environment.TickCount64;
        var result = new FileCommitResult { RequestId = commit.RequestId };
        var changed = new List<FileEntry>();
        lock (gate)
        {
            foreach (var op in commit.Ops)
            {
                var (code, text) = CheckFileOp(session, op);
                result.Results.Add(new FileOpResult { Path = op.Path, Ok = code == null, Code = code ?? "", Text = text ?? "" });
                if (code != null) continue;

                if (fileLocks.TryGetValue(FilePaths.LockKey(op.Path), out var held)) held.ActiveMs = now;
                var current = files.CurrentHash(op.Path);
                if (op.Kind == FileOpKind.Put && current != op.Hash) changed.Add(files.ApplyPut(op, session.Name));
                else if (op.Kind == FileOpKind.Delete && current.Length > 0) changed.Add(files.ApplyDelete(op.Path, session.Name));
            }

            if (log.IsEnabled(LogLevel.Debug))
                log.LogDebug("{Name}: file commit {Id}: {Ops}", session.Name, commit.RequestId,
                    string.Join(", ", result.Results.Select(r => r.Ok ? r.Path : $"{r.Path} ({r.Code})")));

            // The committer hears the outcome first, then everyone (committer included) gets the new entries.
            session.Send(Wire.Encode(result));
            var batch = new FilesChanged();
            int bytes = 0;
            foreach (var entry in changed)
            {
                int size = entry.Path.Length * 3 + entry.Author.Length * 3 + 128 + entry.Chunks.Count * FileLimits.HashBytes;
                if (batch.Entries.Count > 0 && (bytes + size > MaxBroadcastBytes || batch.Entries.Count == FileLimits.MaxOpsPerCommit))
                {
                    Broadcast(Wire.Encode(batch), except: null);
                    batch = new FilesChanged();
                    bytes = 0;
                }
                batch.Entries.Add(entry);
                bytes += size;
            }
            if (batch.Entries.Count > 0) Broadcast(Wire.Encode(batch), except: null);
        }
    }

    /// <returns>(null, null) if the op may be applied, otherwise a rejection code and message.</returns>
    (string? code, string? text) CheckFileOp(Session session, FileOp op)
    {
        if (!FilePaths.IsValid(op.Path)) return ("invalid", "Not a syncable project path.");
        if (fileLocks.TryGetValue(FilePaths.LockKey(op.Path), out var held) && held.Owner != session.Name)
            return ("locked", $"{held.Owner} has this file locked.");

        // Already in the requested state (e.g. two Editors uploading the same file): nothing to apply, nothing to conflict with.
        var current = files.CurrentHash(op.Path);
        if (op.Kind == FileOpKind.Delete && current.Length == 0) return (null, null);
        if (op.Kind == FileOpKind.Put && current == op.Hash && current.Length > 0) return (null, null);

        // Scenes change through live scene ops, so whoever saves last wins; everything else must be based on the latest version.
        if (!FilePaths.IsScene(op.Path) && op.BaseHash != current)
            return ("conflict", "Someone else changed this file first.");

        if (op.Kind != FileOpKind.Put) return (null, null);
        if (!FileWire.IsHash(op.Hash) || op.Size < 0) return ("invalid", "Bad hash or size.");
        long expectedChunks = (op.Size + FileLimits.ChunkSize - 1) / FileLimits.ChunkSize;
        if (op.Chunks.Count != expectedChunks) return ("invalid", "Chunk count doesn't match the file size.");
        long total = 0;
        foreach (var chunk in op.Chunks)
        {
            long size = files.BlobSize(chunk);
            if (size < 0) return ("missing_chunks", "Upload the file's chunks before committing it.");
            total += size;
        }
        if (total != op.Size) return ("invalid", "Chunk sizes don't add up to the file size.");
        return (null, null);
    }

    /// <summary>Releases file locks whose owner has been gone longer than the grace period, or that sat idle too long.</summary>
    internal void SweepFileLocks(long nowMs)
    {
        lock (gate)
        {
            var released = fileLocks
                .Where(kv =>
                    (offlineSinceMs.TryGetValue(kv.Value.Owner, out var since) && nowMs - since >= FileLockGrace.TotalMilliseconds) ||
                    nowMs - kv.Value.ActiveMs >= FileLockIdle.TotalMilliseconds)
                .Select(kv => kv.Key)
                .ToList();
            if (released.Count == 0) return;
            foreach (var path in released) fileLocks.Remove(path);
            Broadcast(Wire.Encode(new FileLocksChanged { Released = released }), except: null);
            log.LogInformation("Released {Count} stale file locks", released.Count);
        }
    }

    public bool IsOnline(string name) => sessions.Values.Any(s => s.Name == name);

    /// <summary>Who is connected and the scene each one is in ("" for none).</summary>
    public IReadOnlyList<(string Name, string Scene)> Online() => sessions.Values.Select(s => (s.Name, s.SceneName)).ToList();

    /// <summary>Ends a user's open session, for when their access was removed. Their client doesn't retry.</summary>
    public void Kick(string name, string reason)
    {
        foreach (var s in sessions.Values.Where(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase)))
            s.Kick(new Error { Code = "unauthorized", Text = reason });
    }

    /// <summary>Test hook: which user holds a file lock (null = nobody).</summary>
    internal string? FileLockOwner(string path)
    {
        lock (gate) return fileLocks.TryGetValue(FilePaths.LockKey(path), out var l) ? l.Owner : null;
    }

    /// <summary>Test hook: who holds a lock on this object (0 = nobody).</summary>
    internal int LockOwner(string guid)
    {
        lock (gate) return lockOwners.TryGetValue(guid, out var owner) ? owner : 0;
    }

    static bool RateLimit(ref long lastMs, long intervalMs)
    {
        long now = Environment.TickCount64;
        if (now - lastMs < intervalMs) return false;
        lastMs = now;
        return true;
    }

    void Broadcast(byte[] data, Session? except)
    {
        foreach (var s in sessions.Values)
        {
            if (s != except) s.Send(data);
        }
    }

    static async Task WriteLoopAsync(Session session, CancellationToken ct)
    {
        await foreach (var data in session.Outbox.Reader.ReadAllAsync(ct))
        {
            await session.Socket.SendAsync(data, WebSocketMessageType.Binary, true, ct);
        }
    }

    /// <returns>The next message, or null when the peer closed the connection.</returns>
    internal static async Task<Message?> ReceiveAsync(WebSocket ws, byte[] buffer, CancellationToken ct)
    {
        int count = 0;
        while (true)
        {
            if (count == buffer.Length) throw new InvalidDataException("Message too large.");
            var result = await ws.ReceiveAsync(new ArraySegment<byte>(buffer, count, buffer.Length - count), ct);
            if (result.MessageType == WebSocketMessageType.Close) return null;
            if (result.MessageType != WebSocketMessageType.Binary) throw new InvalidDataException("Only binary messages are supported.");
            count += result.Count;
            if (result.EndOfMessage) return Wire.Decode(buffer, count);
        }
    }

    static async Task CloseWithErrorAsync(WebSocket ws, string code, string text)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            if (ws.State == WebSocketState.Open)
            {
                await ws.SendAsync(Wire.Encode(new Error { Code = code, Text = text }), WebSocketMessageType.Binary, true, cts.Token);
            }
            await CloseQuietlyAsync(ws, WebSocketCloseStatus.PolicyViolation, code);
        }
        catch (Exception e) when (IsConnectionError(e)) { }
    }

    static async Task CloseQuietlyAsync(WebSocket ws, WebSocketCloseStatus status = WebSocketCloseStatus.NormalClosure, string description = "bye")
    {
        try
        {
            if (ws.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await ws.CloseOutputAsync(status, description, cts.Token);
            }
        }
        catch (Exception e) when (IsConnectionError(e)) { }
    }

    static bool IsConnectionError(Exception e) =>
        e is OperationCanceledException or WebSocketException or IOException or ObjectDisposedException
            or InvalidDataException or ChannelClosedException;

    sealed class Session(int userId, string name, uint color, WebSocket socket)
    {
        public readonly int UserId = userId;
        public readonly string Name = name;
        public readonly uint Color = color;
        public readonly WebSocket Socket = socket;
        public readonly CancellationTokenSource Cts = new();

        // A client that can't keep up gets disconnected rather than buffering without bound.
        // Large enough to hold a scene backlog sent on subscribe.
        public readonly Channel<byte[]> Outbox = Channel.CreateBounded<byte[]>(
            new BoundedChannelOptions(100_000) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });

        // Guarded by the hub's gate.
        public readonly HashSet<string> Subscribed = new();
        public readonly HashSet<string> Locks = new();

        public string SceneGuid = "";
        public string SceneName = "";
        public volatile byte[]? LastPresence;
        public long LastPresenceMs, LastChatMs, LastPingMs;
        public Error? KickReason;

        public UserInfo ToInfo() => new() { UserId = UserId, Name = Name, Color = Color, SceneGuid = SceneGuid, SceneName = SceneName };

        public void Send(byte[] data)
        {
            if (!Outbox.Writer.TryWrite(data)) Kick(new Error { Code = "too_slow", Text = "Connection too slow; disconnected." });
        }

        public void Kick(Error reason)
        {
            KickReason ??= reason;
            Cts.Cancel();
        }
    }
}

public sealed class ProtocolViolationException(string message) : Exception(message);
