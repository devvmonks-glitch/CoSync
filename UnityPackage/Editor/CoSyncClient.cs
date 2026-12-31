using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net.WebSockets;
using System.Threading;
using System.Threading.Tasks;
using CoSync.Protocol;
using UnityEditor;
using UnityEngine;

namespace CoSync.Editor
{
    internal enum ConnectionState { Disconnected, Connecting, Connected }

    internal sealed class RemoteUser
    {
        public readonly int Id;
        public string Name;
        public Color Color;
        public string SceneGuid = "";
        public string SceneName = "";

        public bool HasPose;
        public int PoseVersion;
        public Vector3 TargetPosition, DisplayPosition;
        public Quaternion TargetRotation = Quaternion.identity, DisplayRotation = Quaternion.identity;
        public Vector3 Pivot;
        public float Size = 10f;
        public bool Orthographic;

        public RemoteUser(UserInfo info)
        {
            Id = info.UserId;
            Name = info.Name;
            Color = ColorUtil.FromRgb(info.Color);
            SceneGuid = info.SceneGuid;
            SceneName = info.SceneName;
        }

        public void SetPose(Presence p)
        {
            TargetPosition = new Vector3(p.CameraPosition.X, p.CameraPosition.Y, p.CameraPosition.Z);
            TargetRotation = new Quaternion(p.CameraRotation.X, p.CameraRotation.Y, p.CameraRotation.Z, p.CameraRotation.W).normalized;
            Pivot = new Vector3(p.Pivot.X, p.Pivot.Y, p.Pivot.Z);
            Size = p.Size;
            Orthographic = p.Orthographic;
            if (!HasPose)
            {
                DisplayPosition = TargetPosition;
                DisplayRotation = TargetRotation;
                HasPose = true;
            }
            PoseVersion++;
        }
    }

    internal sealed class ChatLine
    {
        public string Name;
        public Color Color;
        public DateTime Time;
        public string Text;
    }

    /// <summary>
    /// The Editor's connection to the CoSync server. All public state is read and written on the main thread;
    /// network I/O runs on the thread pool and hands messages over through a queue.
    /// Survives domain reloads by reconnecting (Unity tears down every socket when scripts recompile).
    /// </summary>
    [InitializeOnLoad]
    internal static class CoSyncClient
    {
        const string WantsConnectionKey = "CoSync.WantsConnection";
        const string StartedKey = "CoSync.EditorStarted";
        const int MaxChatLines = 200;

        public static ConnectionState State { get; private set; }
        public static string Status { get; private set; } = "Not connected";
        public static bool WantsConnection { get; private set; }
        public static int MyUserId { get; private set; }
        public static string MyName { get; private set; } = "";
        public static Color MyColor { get; private set; } = Color.white;
        public static readonly Dictionary<int, RemoteUser> Users = new Dictionary<int, RemoteUser>();
        public static readonly List<ChatLine> Chat = new List<ChatLine>();

        /// <summary>Raised on the main thread when users, chat or connection state change (not for camera moves).</summary>
        public static event Action Changed;
        public static event Action<Protocol.Ping> PingReceived;

        sealed class Connection
        {
            public volatile WebSocket Socket; // Null until connected.
            public readonly CancellationTokenSource Cts = new CancellationTokenSource();
            public readonly ConcurrentQueue<byte[]> Outbox = new ConcurrentQueue<byte[]>();
            public readonly SemaphoreSlim OutboxSignal = new SemaphoreSlim(0);
            public string FatalError;
        }

        static Connection current;
        static int retryAttempt;
        static double retryAt;
        static readonly ConcurrentQueue<Action> mainThread = new ConcurrentQueue<Action>();

        static CoSyncClient()
        {
            EditorApplication.update += Update;
            AssemblyReloadEvents.beforeAssemblyReload += () => Teardown();
            EditorApplication.quitting += () => Teardown();

            bool firstLoad = !SessionState.GetBool(StartedKey, false);
            SessionState.SetBool(StartedKey, true);
            bool resume = SessionState.GetBool(WantsConnectionKey, false) || (firstLoad && CoSyncSettings.Instance.autoConnect);
            if (resume) EditorApplication.delayCall += Connect;
        }

        public static void Connect()
        {
            if (current != null) return;
            WantsConnection = true;
            SessionState.SetBool(WantsConnectionKey, true);
            retryAttempt = 0;
            StartConnection();
        }

        public static void Disconnect()
        {
            WantsConnection = false;
            SessionState.SetBool(WantsConnectionKey, false);
            retryAt = 0;
            Teardown();
            SetStatus("Disconnected");
        }

        public static void Send(Message message)
        {
            var c = current;
            if (c == null || State != ConnectionState.Connected) return;
            c.Outbox.Enqueue(Wire.Encode(message));
            c.OutboxSignal.Release();
        }

        /// <summary>Plain ws:// is only acceptable to this machine; anything else must be wss://.</summary>
        public static bool IsInsecureRemote(string url) =>
            Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == "ws" && !uri.IsLoopback;

        static void StartConnection()
        {
            var settings = CoSyncSettings.Instance;
            if (!Uri.TryCreate(settings.serverUrl, UriKind.Absolute, out var uri) || (uri.Scheme != "ws" && uri.Scheme != "wss"))
            {
                Fail("Server URL must start with ws:// or wss://");
                return;
            }
            if (string.IsNullOrWhiteSpace(settings.token))
            {
                Fail("Enter your access token.");
                return;
            }

            var c = new Connection();
            current = c;
            State = ConnectionState.Connecting;
            SetStatus($"Connecting to {uri.Host}…");

            var hello = Wire.Encode(new Hello
            {
                ProtocolVersion = ProtocolInfo.Version,
                Token = settings.token.Trim(),
                PreferredColor = ColorUtil.ToRgb(settings.color),
            });
            var pin = settings.serverFingerprint;
            Task.Run(() => RunAsync(c, uri, pin, hello));
        }

        static async Task RunAsync(Connection c, Uri uri, string pin, byte[] hello)
        {
            string error = null;
            var ct = c.Cts.Token;
            try
            {
                using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    timeout.CancelAfter(TimeSpan.FromSeconds(10));
                    c.Socket = await CertPinning.ConnectAsync(uri, pin, timeout.Token);
                }
                if (ct.IsCancellationRequested) // Torn down before Teardown could see the socket.
                {
                    c.Socket.Dispose();
                    return;
                }
                await c.Socket.SendAsync(new ArraySegment<byte>(hello), WebSocketMessageType.Binary, true, ct);
                _ = SendLoopAsync(c);

                var buffer = new byte[ProtocolInfo.MaxMessageBytes];
                while (true)
                {
                    var message = await ReceiveAsync(c.Socket, buffer, ct);
                    if (message == null)
                    {
                        error = string.IsNullOrEmpty(c.Socket.CloseStatusDescription) ? "server closed the connection" : c.Socket.CloseStatusDescription;
                        break;
                    }
                    mainThread.Enqueue(() => { if (c == current) Handle(c, message); });
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return; // We tore this connection down on purpose.
            }
            catch (Exception e)
            {
                error = e is OperationCanceledException ? "timed out" : IsCertificateError(e) ? "the server's certificate is not trusted. Paste the fingerprint the server prints on start into Fingerprint." : (e.InnerException ?? e).Message;
            }
            mainThread.Enqueue(() => { if (c == current) OnConnectionLost(c, error); });
        }

        static bool IsCertificateError(Exception e)
        {
            for (; e != null; e = e.InnerException)
            {
                if (e is System.Security.Authentication.AuthenticationException) return true;
                if (e.Message.IndexOf("certificate", StringComparison.OrdinalIgnoreCase) >= 0 || e.Message.Contains("X509VERIFY")) return true;
            }
            return false;
        }

        static async Task SendLoopAsync(Connection c)
        {
            var ct = c.Cts.Token;
            try
            {
                while (true)
                {
                    await c.OutboxSignal.WaitAsync(ct);
                    while (c.Outbox.TryDequeue(out var data))
                    {
                        await c.Socket.SendAsync(new ArraySegment<byte>(data), WebSocketMessageType.Binary, true, ct);
                    }
                }
            }
            catch (Exception)
            {
                // The receive loop notices the broken socket and reports it.
            }
        }

        static async Task<Message> ReceiveAsync(WebSocket ws, byte[] buffer, CancellationToken ct)
        {
            int count = 0;
            while (true)
            {
                if (count == buffer.Length) throw new InvalidDataException("Message too large.");
                var result = await ws.ReceiveAsync(new ArraySegment<byte>(buffer, count, buffer.Length - count), ct);
                if (result.MessageType == WebSocketMessageType.Close) return null;
                count += result.Count;
                if (result.EndOfMessage) return Wire.Decode(buffer, count);
            }
        }

        static void Handle(Connection c, Message message)
        {
            switch (message)
            {
                case Welcome w:
                    State = ConnectionState.Connected;
                    retryAttempt = 0;
                    MyUserId = w.YourUserId;
                    MyName = w.YourName;
                    MyColor = ColorUtil.FromRgb(w.YourColor);
                    Users.Clear();
                    foreach (var info in w.Users) Users[info.UserId] = new RemoteUser(info);
                    Chat.Clear();
                    foreach (var line in w.RecentChat) AddChat(line);
                    SetStatus($"Connected as {MyName}");
                    PresenceSender.ResendAll();
                    SceneSync.OnConnected();
                    LockManager.OnConnected();
                    FileSync.OnConnected();
                    break;

                case UserJoined joined:
                    Users[joined.User.UserId] = new RemoteUser(joined.User);
                    break;

                case UserLeft left:
                    Users.Remove(left.UserId);
                    if (PresenceRenderer.FollowUserId == left.UserId) PresenceRenderer.FollowUserId = 0;
                    break;

                case UserStatus status:
                    if (Users.TryGetValue(status.UserId, out var su))
                    {
                        su.SceneGuid = status.SceneGuid;
                        su.SceneName = status.SceneName;
                    }
                    break;

                case Presence presence:
                    if (!presence.IsFinite || !Users.TryGetValue(presence.UserId, out var pu)) return;
                    bool first = !pu.HasPose;
                    pu.SetPose(presence);
                    SceneView.RepaintAll();
                    if (!first) return; // Camera moves are too frequent for Changed.
                    break;

                case Protocol.Chat chat:
                    AddChat(chat);
                    break;

                case Protocol.Ping ping:
                    PingReceived?.Invoke(ping);
                    return;

                case SceneOps ops:
                    SceneSync.OnRemoteOps(ops);
                    return;

                case SceneSynced synced:
                    SceneSync.OnSynced(synced);
                    return;

                case OpRejected rejected:
                    SceneSync.OnRejected(rejected);
                    return;

                case LocksChanged locks:
                    LockManager.OnLocksChanged(locks);
                    return;

                case FileLocksChanged fileLocks:
                    FileLocks.OnLocksChanged(fileLocks);
                    return;

                case FilesChanged files:
                    FileSync.OnFilesChanged(files);
                    return;

                case FileCommitResult result:
                    FileSync.OnCommitResult(result);
                    return;

                case Protocol.Error error:
                    // Followed by the server closing the socket. Bad credentials or versions won't fix themselves.
                    if (error.Code == "unauthorized" || error.Code == "version_mismatch" || error.Code == "replaced")
                        c.FatalError = error.Text;
                    else
                        SetStatus(error.Text);
                    return;
            }
            Changed?.Invoke();
        }

        static void AddChat(Protocol.Chat chat)
        {
            Chat.Add(new ChatLine
            {
                Name = chat.Name,
                Color = ColorUtil.FromRgb(chat.Color),
                Time = DateTimeOffset.FromUnixTimeMilliseconds(chat.TimestampMs).LocalDateTime,
                Text = chat.Text,
            });
            if (Chat.Count > MaxChatLines) Chat.RemoveRange(0, Chat.Count - MaxChatLines);
        }

        static void OnConnectionLost(Connection c, string error)
        {
            bool wasConnected = State == ConnectionState.Connected;
            Teardown();

            if (c.FatalError != null)
            {
                WantsConnection = false;
                SessionState.SetBool(WantsConnectionKey, false);
                SetStatus(c.FatalError);
                return;
            }
            if (!WantsConnection)
            {
                SetStatus("Disconnected");
                return;
            }

            if (wasConnected) retryAttempt = 0;
            int delay = Math.Min(30, 1 << Math.Min(retryAttempt, 5));
            retryAttempt++;
            retryAt = EditorApplication.timeSinceStartup + delay;
            SetStatus($"Connection lost ({error}). Retrying in {delay}s…");
        }

        /// <summary>Drops the current connection without changing whether the user wants to be connected.</summary>
        static void Teardown()
        {
            var c = current;
            current = null;
            if (c != null)
            {
                try { c.Cts.Cancel(); } catch (ObjectDisposedException) { }
                try { c.Socket?.Abort(); } catch (Exception) { }
                c.Socket?.Dispose();
            }
            bool changed = State != ConnectionState.Disconnected || Users.Count > 0;
            State = ConnectionState.Disconnected;
            Users.Clear();
            PresenceRenderer.FollowUserId = 0;
            SceneSync.OnDisconnected();
            LockManager.Clear();
            FileSync.OnDisconnected();
            FileLocks.Clear();
            if (changed) Changed?.Invoke();
        }

        static void Fail(string status)
        {
            WantsConnection = false;
            SessionState.SetBool(WantsConnectionKey, false);
            SetStatus(status);
        }

        public static void NotifyChanged() => Changed?.Invoke();

        static void SetStatus(string status)
        {
            Status = status;
            Changed?.Invoke();
        }

        static void Update()
        {
            while (mainThread.TryDequeue(out var action))
            {
                try { action(); }
                catch (Exception e) { Debug.LogException(e); }
            }

            if (current == null && WantsConnection && retryAt > 0 && EditorApplication.timeSinceStartup >= retryAt)
            {
                retryAt = 0;
                StartConnection();
            }
        }
    }
}
