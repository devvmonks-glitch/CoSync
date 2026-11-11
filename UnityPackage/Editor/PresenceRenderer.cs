using System.Collections.Generic;
using CoSync.Protocol;
using UnityEditor;
using UnityEditor.ShortcutManagement;
using UnityEngine;

namespace CoSync.Editor
{
    /// <summary>
    /// Draws teammates in the Scene view as colored camera gizmos with name tags, draws pings,
    /// and drives Follow / Jump. Shift+G over the Scene view drops a ping.
    /// </summary>
    [InitializeOnLoad]
    internal static class PresenceRenderer
    {
        const float PingLifetime = 5f;
        const float Smoothing = 12f;

        /// <summary>User whose camera we're glued to, or 0.</summary>
        public static int FollowUserId;

        sealed class PingMarker
        {
            public string Name;
            public Color Color;
            public string SceneGuid;
            public Vector3 Position;
            public Vector3 Normal;
            public double StartTime;
        }

        static readonly List<PingMarker> pings = new List<PingMarker>();
        static double lastUpdate;
        static int followAppliedVersion = -1;
        static GUIStyle tagStyle;
        static bool pingRequested;
        static Vector2 lastMousePosition;
        static SceneView lastMouseView;

        // Camera gizmo in local space: lens frame in front, body box behind. Scaled to a constant screen size.
        static readonly Vector3 Apex = new Vector3(0f, 0f, -0.05f);
        static readonly Vector3[] Lens =
        {
            new Vector3(-0.5f, -0.32f, 0.6f), new Vector3(0.5f, -0.32f, 0.6f),
            new Vector3(0.5f, 0.32f, 0.6f), new Vector3(-0.5f, 0.32f, 0.6f),
        };
        static readonly Vector3[] UpMarker =
        {
            new Vector3(-0.15f, 0.38f, 0.6f), new Vector3(0.15f, 0.38f, 0.6f), new Vector3(0f, 0.55f, 0.6f),
        };

        static PresenceRenderer()
        {
            SceneView.duringSceneGui += OnSceneGUI;
            EditorApplication.update += Update;
            CoSyncClient.PingReceived += OnPingReceived;
        }

        public static void JumpTo(RemoteUser user)
        {
            var view = SceneView.lastActiveSceneView;
            if (view == null || !user.HasPose) return;
            view.LookAt(user.Pivot, user.TargetRotation, user.Size, user.Orthographic, false);
            view.Focus();
        }

        public static void ToggleFollow(int userId)
        {
            FollowUserId = FollowUserId == userId ? 0 : userId;
            followAppliedVersion = -1;
        }

        static void Update()
        {
            double now = EditorApplication.timeSinceStartup;
            float dt = Mathf.Min(0.1f, (float)(now - lastUpdate));
            lastUpdate = now;
            float t = 1f - Mathf.Exp(-dt * Smoothing);

            bool repaint = false;
            foreach (var user in CoSyncClient.Users.Values)
            {
                if (!user.HasPose) continue;
                if ((user.DisplayPosition - user.TargetPosition).sqrMagnitude > 1e-8f
                    || Quaternion.Angle(user.DisplayRotation, user.TargetRotation) > 0.01f)
                {
                    user.DisplayPosition = Vector3.Lerp(user.DisplayPosition, user.TargetPosition, t);
                    user.DisplayRotation = Quaternion.Slerp(user.DisplayRotation, user.TargetRotation, t);
                    repaint = true;
                }
            }

            if (FollowUserId != 0 && CoSyncClient.Users.TryGetValue(FollowUserId, out var followed)
                && followed.HasPose && followed.PoseVersion != followAppliedVersion
                && followed.SceneGuid == PresenceSender.CurrentSceneGuid)
            {
                var view = SceneView.lastActiveSceneView;
                if (view != null)
                {
                    view.LookAt(followed.Pivot, followed.TargetRotation, followed.Size, followed.Orthographic, true);
                    followAppliedVersion = followed.PoseVersion;
                }
            }

            int before = pings.Count;
            pings.RemoveAll(p => now - p.StartTime > PingLifetime);
            if (pings.Count > 0 || pings.Count != before) repaint = true;

            if (repaint) SceneView.RepaintAll();
        }

        static void OnSceneGUI(SceneView view)
        {
            var e = Event.current;

            if (FollowUserId != 0 && IsNavigationInput(e))
            {
                FollowUserId = 0;
                view.ShowNotification(new GUIContent("Stopped following"), 1.0);
                CoSyncClient.NotifyChanged();
            }

            if (e.type == EventType.MouseMove || e.type == EventType.MouseDrag)
            {
                lastMousePosition = e.mousePosition;
                lastMouseView = view;
            }

            // The shortcut fires outside GUI code; place the ping during the next Layout pass of the view under the mouse.
            if (pingRequested && e.type == EventType.Layout && view == (lastMouseView != null ? lastMouseView : SceneView.lastActiveSceneView))
            {
                pingRequested = false;
                DropPing(view, view == lastMouseView ? lastMousePosition : view.position.size * 0.5f);
            }

            if (e.type != EventType.Repaint) return;

            string scene = PresenceSender.CurrentSceneGuid;
            if (string.IsNullOrEmpty(scene)) return;

            foreach (var user in CoSyncClient.Users.Values)
            {
                if (!user.HasPose || user.SceneGuid != scene || user.Id == FollowUserId) continue;
                DrawCamera(view, user);
            }

            double now = EditorApplication.timeSinceStartup;
            foreach (var ping in pings)
            {
                if (ping.SceneGuid == scene) DrawPing(view, ping, (float)(now - ping.StartTime));
            }
        }

        // Shift+G by default; rebind under Edit > Shortcuts > CoSync. (Alt+letter would open Unity's menus on Windows.)
        [Shortcut("CoSync/Drop Ping", typeof(SceneView), KeyCode.G, ShortcutModifiers.Shift)]
        static void DropPingShortcut()
        {
            pingRequested = true;
            var view = lastMouseView != null ? lastMouseView : SceneView.lastActiveSceneView;
            if (view != null) view.Repaint();
        }

        static bool IsNavigationInput(Event e)
        {
            if (e.type == EventType.ScrollWheel) return true;
            if (e.type == EventType.MouseDrag && (e.button == 1 || e.button == 2 || (e.button == 0 && e.alt))) return true;
            return false;
        }

        static void DrawCamera(SceneView view, RemoteUser user)
        {
            var pos = user.DisplayPosition;
            var rot = user.DisplayRotation;
            float s = HandleUtility.GetHandleSize(pos) * 0.45f;

            using (new Handles.DrawingScope(user.Color, Matrix4x4.TRS(pos, rot, Vector3.one * s)))
            {
                Handles.DrawWireCube(new Vector3(0f, 0f, -0.45f), new Vector3(0.6f, 0.45f, 0.8f));
                for (int i = 0; i < 4; i++)
                {
                    Handles.DrawLine(Apex, Lens[i], 2f);
                    Handles.DrawLine(Lens[i], Lens[(i + 1) % 4], 2f);
                }
                var fill = user.Color;
                fill.a = 0.25f;
                Handles.color = fill;
                Handles.DrawAAConvexPolygon(Lens);
                Handles.color = user.Color;
                Handles.DrawAAConvexPolygon(UpMarker);
            }

            DrawNameTag(view, pos + rot * Vector3.up * (s * 0.75f), user.Name, user.Color);
        }

        static void DrawPing(SceneView view, PingMarker ping, float age)
        {
            float s = HandleUtility.GetHandleSize(ping.Position);
            float fade = Mathf.Clamp01((PingLifetime - age) / 1f);
            for (int i = 0; i < 3; i++)
            {
                float phase = Mathf.Repeat(age * 0.8f + i / 3f, 1f);
                var c = ping.Color;
                c.a = (1f - phase) * fade;
                Handles.color = c;
                Handles.DrawWireDisc(ping.Position, ping.Normal, s * (0.1f + phase * 0.6f), 3f);
            }
            var line = ping.Color;
            line.a = fade;
            Handles.color = line;
            Handles.DrawLine(ping.Position, ping.Position + ping.Normal * (s * 0.8f), 3f);
            DrawNameTag(view, ping.Position + ping.Normal * (s * 0.8f), ping.Name, line);
        }

        static void DrawNameTag(SceneView view, Vector3 worldPos, string text, Color color)
        {
            var cam = view.camera;
            if (cam == null || Vector3.Dot(worldPos - cam.transform.position, cam.transform.forward) <= 0f) return;

            if (tagStyle == null)
            {
                tagStyle = new GUIStyle(EditorStyles.miniBoldLabel)
                {
                    alignment = TextAnchor.MiddleCenter,
                    padding = new RectOffset(5, 5, 1, 2),
                };
            }

            var content = new GUIContent(text);
            Vector2 size = tagStyle.CalcSize(content);
            Vector2 gui = HandleUtility.WorldToGUIPoint(worldPos);
            var rect = new Rect(gui.x - size.x * 0.5f, gui.y - size.y - 2f, size.x, size.y);

            Handles.BeginGUI();
            EditorGUI.DrawRect(rect, color);
            tagStyle.normal.textColor = ColorUtil.ReadableTextOn(color);
            GUI.Label(rect, content, tagStyle);
            Handles.EndGUI();
        }

        static void DropPing(SceneView view, Vector2 guiPosition)
        {
            if (CoSyncClient.State != ConnectionState.Connected)
            {
                view.ShowNotification(new GUIContent("Connect to CoSync to ping teammates"), 1.5);
                return;
            }
            string scene = PresenceSender.CurrentSceneGuid;
            if (string.IsNullOrEmpty(scene))
            {
                view.ShowNotification(new GUIContent("Save the scene to ping teammates"), 1.5);
                return;
            }

            if (!HandleUtility.PlaceObject(guiPosition, out var position, out var normal))
            {
                var ray = HandleUtility.GUIPointToWorldRay(guiPosition);
                if (new Plane(Vector3.up, Vector3.zero).Raycast(ray, out float distance) && distance < 1000f)
                    position = ray.GetPoint(distance);
                else
                    position = ray.GetPoint(10f);
                normal = Vector3.up;
            }

            AddPing(CoSyncClient.MyName, CoSyncClient.MyColor, scene, position, normal);
            CoSyncClient.Send(new Protocol.Ping
            {
                SceneGuid = scene,
                Position = new Vec3(position.x, position.y, position.z),
                Normal = new Vec3(normal.x, normal.y, normal.z),
            });
        }

        static void OnPingReceived(Protocol.Ping ping)
        {
            if (!ping.Position.IsFinite || !ping.Normal.IsFinite) return;
            if (!CoSyncClient.Users.TryGetValue(ping.UserId, out var user)) return;
            var normal = new Vector3(ping.Normal.X, ping.Normal.Y, ping.Normal.Z);
            AddPing(user.Name, user.Color, ping.SceneGuid, new Vector3(ping.Position.X, ping.Position.Y, ping.Position.Z),
                normal.sqrMagnitude > 1e-6f ? normal.normalized : Vector3.up);
        }

        static void AddPing(string name, Color color, string sceneGuid, Vector3 position, Vector3 normal)
        {
            pings.Add(new PingMarker
            {
                Name = name,
                Color = color,
                SceneGuid = sceneGuid,
                Position = position,
                Normal = normal,
                StartTime = EditorApplication.timeSinceStartup,
            });
            if (pings.Count > 32) pings.RemoveAt(0);
            SceneView.RepaintAll();
        }
    }
}
