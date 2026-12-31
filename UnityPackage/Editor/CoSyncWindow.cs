using System.Linq;
using UnityEditor;
using UnityEditor.UIElements;
using UnityEngine;
using UnityEngine.UIElements;

namespace CoSync.Editor
{
    /// <summary>Window ▸ CoSync: connection settings, who's online (Jump / Follow), and team chat.</summary>
    internal sealed class CoSyncWindow : EditorWindow
    {
        static readonly Color Muted = new Color(0.6f, 0.6f, 0.6f);

        TextField urlField;
        TextField fingerprintField;
        TextField tokenField;
        ColorField colorField;
        Toggle autoConnectToggle;
        Button connectButton;
        Label statusLabel;
        Label warningLabel;
        VisualElement usersList;
        Label filesStatus;
        ProgressBar filesProgress;
        Button pauseButton;
        VisualElement locksList;
        Label activityLabel;
        ScrollView chatLog;
        TextField chatInput;
        int renderedChatCount = -1;

        [MenuItem("Window/CoSync")]
        static void Open()
        {
            var window = GetWindow<CoSyncWindow>();
            window.titleContent = new GUIContent("CoSync");
            window.minSize = new Vector2(280, 320);
            // A brand-new floating window can open collapsed to its title bar; give it a usable size.
            if (window.position.height < window.minSize.y)
                window.position = new Rect(window.position.x, Mathf.Max(window.position.y, 80f), 380f, 520f);
        }

        void CreateGUI()
        {
            var settings = CoSyncSettings.Instance;
            var root = rootVisualElement;
            root.style.paddingLeft = root.style.paddingRight = 6;
            root.style.paddingTop = root.style.paddingBottom = 6;

            var connection = new Foldout { text = "Connection", value = string.IsNullOrEmpty(settings.token) };
            urlField = new TextField("Server") { value = settings.serverUrl };
            urlField.RegisterValueChangedCallback(e => { settings.serverUrl = e.newValue.Trim(); settings.Save(); Refresh(); });
            fingerprintField = new TextField("Fingerprint") { value = settings.serverFingerprint, tooltip = "The SHA-256 fingerprint the server prints when it starts. Needed for a self-hosted (port-forwarded) server; leave empty for Tailscale." };
            fingerprintField.RegisterValueChangedCallback(e => { settings.serverFingerprint = e.newValue.Trim(); settings.Save(); Refresh(); });
            tokenField = new TextField("Access token") { value = settings.token, isPasswordField = true };
            tokenField.RegisterValueChangedCallback(e => { settings.token = e.newValue.Trim(); settings.Save(); });
            colorField = new ColorField("Color") { value = settings.color, showAlpha = false, tooltip = "Applies on next connect. The server picks another color if someone already has this one." };
            colorField.RegisterValueChangedCallback(e => { settings.color = e.newValue; settings.Save(); });
            autoConnectToggle = new Toggle("Connect on startup") { value = settings.autoConnect };
            autoConnectToggle.RegisterValueChangedCallback(e => { settings.autoConnect = e.newValue; settings.Save(); });
            connection.Add(urlField);
            connection.Add(fingerprintField);
            connection.Add(tokenField);
            connection.Add(colorField);
            connection.Add(autoConnectToggle);
            root.Add(connection);

            warningLabel = new Label("Plain ws:// to another machine is unencrypted. Use wss:// (your server address or the Tailscale one).");
            warningLabel.style.color = new Color(1f, 0.7f, 0.2f);
            warningLabel.style.whiteSpace = WhiteSpace.Normal;
            root.Add(warningLabel);

            var statusRow = Row();
            statusRow.style.marginTop = 4;
            connectButton = new Button(ToggleConnection);
            connectButton.style.width = 90;
            statusLabel = new Label();
            statusLabel.style.whiteSpace = WhiteSpace.Normal;
            statusLabel.style.flexShrink = 1;
            statusLabel.style.unityTextAlign = TextAnchor.MiddleLeft;
            statusRow.Add(connectButton);
            statusRow.Add(statusLabel);
            root.Add(statusRow);

            root.Add(Header("Online"));
            usersList = new VisualElement();
            usersList.style.flexShrink = 0;
            root.Add(usersList);

            root.Add(Header("Files"));
            var filesRow = Row();
            filesRow.style.alignItems = Align.Center;
            filesStatus = new Label { enableRichText = false };
            filesStatus.style.flexGrow = 1;
            filesStatus.style.flexShrink = 1;
            filesStatus.style.whiteSpace = WhiteSpace.Normal;
            pauseButton = new Button(() => FileSync.SetPaused(!FileSync.Paused)) { tooltip = "Pause or resume file transfers. Downloads resume where they stopped." };
            filesRow.Add(filesStatus);
            filesRow.Add(pauseButton);
            filesRow.style.flexShrink = 0;
            root.Add(filesRow);
            filesProgress = new ProgressBar();
            filesProgress.style.flexShrink = 0;
            root.Add(filesProgress);
            locksList = new VisualElement();
            locksList.style.flexShrink = 0;
            root.Add(locksList);
            activityLabel = new Label { enableRichText = false };
            activityLabel.style.color = Muted;
            activityLabel.style.fontSize = 10;
            activityLabel.style.whiteSpace = WhiteSpace.NoWrap;
            activityLabel.style.overflow = Overflow.Hidden;
            activityLabel.style.textOverflow = TextOverflow.Ellipsis;
            activityLabel.style.flexShrink = 0;
            root.Add(activityLabel);
            root.schedule.Execute(RefreshFiles).Every(500);

            root.Add(Header("Chat"));
            chatLog = new ScrollView(ScrollViewMode.Vertical);
            chatLog.style.flexGrow = 1;
            chatLog.style.minHeight = 80;
            root.Add(chatLog);

            var inputRow = Row();
            chatInput = new TextField { maxLength = Protocol.ProtocolInfo.MaxChatChars };
            chatInput.style.flexGrow = 1;
            chatInput.style.flexShrink = 1;
            chatInput.RegisterCallback<KeyDownEvent>(e =>
            {
                if (e.keyCode != KeyCode.Return && e.keyCode != KeyCode.KeypadEnter) return;
                SendChat();
                e.StopPropagation();
            }, TrickleDown.TrickleDown);
            inputRow.Add(chatInput);
            inputRow.Add(new Button(SendChat) { text = "Send" });
            root.Add(inputRow);

            var hint = new Label("Tip: Shift+G in the Scene view drops a ping.");
            hint.style.color = Muted;
            hint.style.fontSize = 10;
            hint.style.marginTop = 2;
            root.Add(hint);

            CoSyncClient.Changed += Refresh;
            Refresh();
        }

        void OnDisable()
        {
            CoSyncClient.Changed -= Refresh;
        }

        void ToggleConnection()
        {
            if (CoSyncClient.WantsConnection) CoSyncClient.Disconnect();
            else CoSyncClient.Connect();
        }

        void SendChat()
        {
            var text = chatInput.value.Trim();
            if (text.Length == 0 || CoSyncClient.State != ConnectionState.Connected) return;
            CoSyncClient.Send(new Protocol.Chat { Text = text });
            chatInput.value = "";
            chatInput.schedule.Execute(() => chatInput.Focus());
        }

        void Refresh()
        {
            if (connectButton == null) return;

            bool active = CoSyncClient.WantsConnection;
            bool connected = CoSyncClient.State == ConnectionState.Connected;
            connectButton.text = active ? "Disconnect" : "Connect";
            statusLabel.text = CoSyncClient.Status;
            urlField.SetEnabled(!active);
            tokenField.SetEnabled(!active);
            warningLabel.style.display = CoSyncClient.IsInsecureRemote(urlField.value) ? DisplayStyle.Flex : DisplayStyle.None;
            chatInput.SetEnabled(connected);

            usersList.Clear();
            if (connected)
            {
                usersList.Add(UserRow(null));
                foreach (var user in CoSyncClient.Users.Values.OrderBy(u => u.Name))
                    usersList.Add(UserRow(user));
            }
            else
            {
                usersList.Add(MutedLabel("Not connected."));
            }

            RefreshLocks(connected);
            RefreshFiles();

            if (CoSyncClient.Chat.Count != renderedChatCount || CoSyncClient.Chat.Count == 0)
            {
                renderedChatCount = CoSyncClient.Chat.Count;
                chatLog.Clear();
                foreach (var line in CoSyncClient.Chat) chatLog.Add(ChatRow(line));
                chatLog.schedule.Execute(() => chatLog.scrollOffset = new Vector2(0, float.MaxValue));
            }
        }

        void RefreshFiles()
        {
            if (filesStatus == null) return;
            bool connected = CoSyncClient.State == ConnectionState.Connected;
            var (phase, up, down, done, total) = FileSync.Progress;
            pauseButton.text = FileSync.Paused ? "Resume" : "Pause";
            filesStatus.text = !connected ? "Not connected."
                : FileSync.Paused ? "Paused."
                : phase.Length > 0 ? phase
                : "Up to date.";
            bool busy = connected && total > 0;
            filesProgress.style.display = busy ? DisplayStyle.Flex : DisplayStyle.None;
            if (busy)
            {
                filesProgress.value = 100f * done / total;
                filesProgress.title = $"{Bytes(done)} / {Bytes(total)}" + (up > 0 ? $" · {up} up" : "") + (down > 0 ? $" · {down} down" : "");
            }
            var activity = FileSync.Activity();
            activityLabel.text = string.Join("\n", activity.Skip(Mathf.Max(0, activity.Count - 3)));
            activityLabel.style.display = activity.Count > 0 ? DisplayStyle.Flex : DisplayStyle.None;
        }

        void RefreshLocks(bool connected)
        {
            locksList.Clear();
            var mine = connected ? FileLocks.MyLocks.ToList() : new System.Collections.Generic.List<string>();
            if (mine.Count == 0) return;
            var header = Row();
            header.style.alignItems = Align.Center;
            var title = MutedLabel($"Your file locks ({mine.Count})");
            title.style.flexGrow = 1;
            header.Add(title);
            header.Add(new Button(() => FileLocks.Release(mine.ToArray())) { text = "Release all" });
            locksList.Add(header);
            foreach (var path in mine.Take(8))
            {
                var row = Row();
                row.style.alignItems = Align.Center;
                var label = new Label(path) { enableRichText = false, tooltip = path };
                label.style.flexGrow = 1;
                label.style.flexShrink = 1;
                label.style.overflow = Overflow.Hidden;
                row.Add(label);
                row.Add(new Button(() => FileLocks.Release(path)) { text = "Release" });
                locksList.Add(row);
            }
            if (mine.Count > 8) locksList.Add(MutedLabel($"…and {mine.Count - 8} more"));
        }

        static string Bytes(long n) =>
            n >= 1L << 30 ? $"{n / (double)(1L << 30):0.0} GB" : n >= 1 << 20 ? $"{n / (double)(1 << 20):0.0} MB" : $"{n / 1024.0:0} KB";

        /// <param name="user">null for the local user.</param>
        VisualElement UserRow(RemoteUser user)
        {
            var row = Row();
            row.style.alignItems = Align.Center;
            row.style.minHeight = 20;

            var swatch = new VisualElement();
            swatch.style.width = swatch.style.height = 10;
            swatch.style.marginRight = 6;
            swatch.style.borderTopLeftRadius = swatch.style.borderTopRightRadius =
                swatch.style.borderBottomLeftRadius = swatch.style.borderBottomRightRadius = 5;
            swatch.style.backgroundColor = user?.Color ?? CoSyncClient.MyColor;
            row.Add(swatch);

            var name = new Label(user == null ? CoSyncClient.MyName + " (you)" : user.Name) { enableRichText = false };
            name.style.unityFontStyleAndWeight = FontStyle.Bold;
            row.Add(name);

            if (user == null) return row;

            bool sameScene = !string.IsNullOrEmpty(user.SceneGuid) && user.SceneGuid == PresenceSender.CurrentSceneGuid;
            var scene = new Label(string.IsNullOrEmpty(user.SceneGuid) ? "  unsaved scene" : "  " + user.SceneName + (sameScene ? "" : " (other scene)"))
            {
                enableRichText = false,
            };
            scene.style.color = Muted;
            scene.style.flexGrow = 1;
            scene.style.flexShrink = 1;
            scene.style.overflow = Overflow.Hidden;
            row.Add(scene);

            var jump = new Button(() => PresenceRenderer.JumpTo(user)) { text = "Jump", tooltip = "Move your Scene view to their camera" };
            jump.SetEnabled(sameScene && user.HasPose);
            row.Add(jump);

            bool following = PresenceRenderer.FollowUserId == user.Id;
            var follow = new Button(() => { PresenceRenderer.ToggleFollow(user.Id); Refresh(); })
            {
                text = following ? "Unfollow" : "Follow",
                tooltip = "Keep your Scene view glued to their camera. Orbit or scroll to stop.",
            };
            follow.SetEnabled(sameScene || following);
            if (following) follow.style.backgroundColor = new Color(user.Color.r, user.Color.g, user.Color.b, 0.5f);
            row.Add(follow);
            return row;
        }

        static VisualElement ChatRow(ChatLine line)
        {
            var row = Row();
            row.style.flexWrap = Wrap.Wrap;
            var time = new Label(line.Time.ToString("HH:mm") + " ");
            time.style.color = Muted;
            var name = new Label(line.Name + ": ") { enableRichText = false };
            name.style.color = line.Color;
            name.style.unityFontStyleAndWeight = FontStyle.Bold;
            var text = new Label(line.Text) { enableRichText = false };
            text.style.whiteSpace = WhiteSpace.Normal;
            text.style.flexShrink = 1;
            row.Add(time);
            row.Add(name);
            row.Add(text);
            return row;
        }

        static VisualElement Row()
        {
            var row = new VisualElement();
            row.style.flexDirection = FlexDirection.Row;
            return row;
        }

        static Label Header(string text)
        {
            var label = new Label(text);
            label.style.unityFontStyleAndWeight = FontStyle.Bold;
            label.style.marginTop = 8;
            label.style.marginBottom = 2;
            return label;
        }

        static Label MutedLabel(string text)
        {
            var label = new Label(text);
            label.style.color = Muted;
            return label;
        }
    }
}
