using System.Collections.Generic;
using System.Linq;
using CoSync.Protocol;
using UnityEditor;
using UnityEngine;
#if UNITY_6000_5_OR_NEWER
using ObjectId = UnityEngine.EntityId;
#else
using ObjectId = System.Int32;
#endif

namespace CoSync.Editor
{
    /// <summary>
    /// Selecting objects locks them (the server decides who wins). Objects others hold are outlined in their color in
    /// the Scene view and tinted in the Hierarchy, and local edits to them are reverted.
    /// </summary>
    [InitializeOnLoad]
    internal static class LockManager
    {
        static readonly Dictionary<string, int> owners = new Dictionary<string, int>();
        static readonly HashSet<string> requested = new HashSet<string>();

        static LockManager()
        {
            Selection.selectionChanged += RequestForSelection;
#if UNITY_6000_5_OR_NEWER
            EditorApplication.hierarchyWindowItemByEntityIdOnGUI += OnHierarchyItemGUI;
#else
            EditorApplication.hierarchyWindowItemOnGUI += OnHierarchyItemGUI;
#endif
            SceneView.duringSceneGui += OnSceneGUI;
        }

        public static bool LockedByOther(string guid, out RemoteUser owner)
        {
            owner = null;
            return owners.TryGetValue(guid, out var userId) && userId != CoSyncClient.MyUserId
                   && CoSyncClient.Users.TryGetValue(userId, out owner);
        }

        public static void OnConnected() => RequestForSelection();

        public static void Clear()
        {
            owners.Clear();
            requested.Clear();
            EditorApplication.RepaintHierarchyWindow();
        }

        public static void RequestForSelection()
        {
            if (CoSyncClient.State != ConnectionState.Connected) return;

            var guids = new List<string>();
            foreach (var go in Selection.gameObjects)
            {
                if (!SyncIds.IsSyncable(go)) continue;
                var guid = SyncIds.Get(go);
                guids.Add(guid);
                // Diff future edits against the state right before we started editing.
                SceneSync.Snapshot(go);
                if (LockedByOther(guid, out var owner))
                    SceneView.lastActiveSceneView?.ShowNotification(new GUIContent($"{owner.Name} is editing {go.name}"), 1.5);
            }

            if (requested.SetEquals(guids)) return;
            requested.Clear();
            requested.UnionWith(guids);
            CoSyncClient.Send(new LockRequest { ObjectGuids = guids });
        }

        public static void OnLocksChanged(LocksChanged message)
        {
            foreach (var guid in owners.Where(p => p.Value == message.UserId).Select(p => p.Key).ToList())
                owners.Remove(guid);
            foreach (var guid in message.ObjectGuids) owners[guid] = message.UserId;

            if (message.UserId != CoSyncClient.MyUserId)
            {
                // Remember the state they start from, so we can revert accidental local edits.
                foreach (var guid in message.ObjectGuids)
                {
                    var go = SyncIds.Find(guid);
                    if (go != null) SceneSync.Snapshot(go);
                }
            }

            EditorApplication.RepaintHierarchyWindow();
            SceneView.RepaintAll();
        }

        static void OnHierarchyItemGUI(ObjectId instanceId, Rect row)
        {
            if (owners.Count == 0 || !SyncIds.TryPeek(instanceId, out var guid) || !LockedByOther(guid, out var owner)) return;

            var tint = owner.Color;
            tint.a = 0.18f;
            EditorGUI.DrawRect(row, tint);

            var label = new GUIContent(owner.Name);
            var style = EditorStyles.miniBoldLabel;
            float width = style.CalcSize(label).x + 8f;
            var tag = new Rect(row.xMax - width - 2f, row.y + 1f, width, row.height - 2f);
            EditorGUI.DrawRect(tag, owner.Color);
            var previous = style.normal.textColor;
            style.normal.textColor = ColorUtil.ReadableTextOn(owner.Color);
            GUI.Label(tag, label, new GUIStyle(style) { alignment = TextAnchor.MiddleCenter });
            style.normal.textColor = previous;
        }

        static void OnSceneGUI(SceneView view)
        {
            if (owners.Count == 0 || Event.current.type != EventType.Repaint) return;

            foreach (var pair in owners)
            {
                if (pair.Value == CoSyncClient.MyUserId || !CoSyncClient.Users.TryGetValue(pair.Value, out var owner)) continue;
                var go = SyncIds.Find(pair.Key);
                if (go == null || !go.activeInHierarchy) continue;

                var bounds = WorldBounds(go);
                Handles.color = owner.Color;
                Handles.DrawWireCube(bounds.center, bounds.size);
                Handles.DrawWireCube(bounds.center, bounds.size * 1.02f);
            }
        }

        static Bounds WorldBounds(GameObject go)
        {
            var renderers = go.GetComponentsInChildren<Renderer>();
            if (renderers.Length == 0)
            {
                float s = HandleUtility.GetHandleSize(go.transform.position) * 0.3f;
                return new Bounds(go.transform.position, Vector3.one * s);
            }
            var bounds = renderers[0].bounds;
            for (int i = 1; i < renderers.Length; i++) bounds.Encapsulate(renderers[i].bounds);
            return bounds;
        }
    }
}
