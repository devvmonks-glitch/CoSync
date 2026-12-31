using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using CoSync.Protocol;
using UnityEditor;
using UnityEditor.Callbacks;
using UnityEditor.SceneManagement;
using UnityEngine;
#if UNITY_6000_5_OR_NEWER
using ObjectId = UnityEngine.EntityId;
#else
using ObjectId = System.Int32;
#endif

namespace CoSync.Editor
{
    /// <summary>
    /// File locks: opening a script (or other text asset) from Unity, or a prefab in Prefab Mode, locks it for you.
    /// Files someone else holds are read-only on disk (so your IDE warns before you edit them), greyed out in the
    /// Inspector, refused on save, and tagged with the owner's name in the Project window.
    /// Locks are released from the Assets ▸ CoSync menu or the CoSync window, when you leave Prefab Mode,
    /// or by the server once you've been offline for a while.
    /// </summary>
    [InitializeOnLoad]
    internal static class FileLocks
    {
        const string ReadOnlyKey = "CoSync.ReadOnlyFiles";

        static readonly string[] TextExtensions =
        {
            ".cs", ".shader", ".hlsl", ".cginc", ".compute", ".uss", ".uxml", ".tss", ".json", ".txt", ".xml", ".asmdef", ".asmref", ".md", ".yaml",
        };

        static readonly Dictionary<string, string> owners = new Dictionary<string, string>(FilePaths.Comparer);
        static readonly HashSet<string> readOnlyByUs = new HashSet<string>(FilePaths.Comparer);
        static readonly string recoveryFile;

        static FileLocks()
        {
            recoveryFile = Path.Combine(FileSync.ProjectRoot, "Library", "CoSync", "readonly.txt");

            // Undo read-only flags left behind by a previous session (crash, reload): the server re-sends current locks.
            var stale = SessionState.GetString(ReadOnlyKey, "").Split('\n').ToList();
            if (File.Exists(recoveryFile)) stale.AddRange(File.ReadAllLines(recoveryFile));
            foreach (var path in stale.Where(p => p.Length > 0)) SetReadOnly(path, false);
            readOnlyByUs.Clear();
            SaveReadOnlyList();

            EditorApplication.projectWindowItemOnGUI += OnProjectItemGUI;
            PrefabStage.prefabStageOpened += stage => Claim(stage.assetPath);
            PrefabStage.prefabStageClosing += stage => Release(stage.assetPath);
            EditorApplication.quitting += Clear;
        }

        public static IEnumerable<string> MyLocks => owners.Where(kv => kv.Value == CoSyncClient.MyName).Select(kv => kv.Key).OrderBy(p => p);

        public static bool LockedByOther(string path, out string owner)
        {
            owner = null;
            if (string.IsNullOrEmpty(path) || CoSyncClient.State != ConnectionState.Connected) return false;
            return owners.TryGetValue(FilePaths.LockKey(path.Replace('\\', '/')), out owner) && owner != CoSyncClient.MyName;
        }

        public static bool IsMine(string path) =>
            owners.TryGetValue(FilePaths.LockKey(path), out var owner) && owner == CoSyncClient.MyName;

        public static void Claim(params string[] paths) => Request(paths, claim: true);

        public static void Release(params string[] paths) => Request(paths, claim: false);

        static void Request(string[] paths, bool claim)
        {
            var list = paths.Where(p => !string.IsNullOrEmpty(p)).Select(p => FilePaths.LockKey(p.Replace('\\', '/')))
                .Where(p => FilePaths.IsValid(p) && !FilePaths.IsScene(p)).Distinct(FilePaths.Comparer).ToList();
            if (list.Count == 0 || CoSyncClient.State != ConnectionState.Connected) return;
            CoSyncClient.Send(claim ? new FileLockRequest { Claim = list } : new FileLockRequest { Release = list });
        }

        public static void OnLocksChanged(FileLocksChanged message)
        {
            var touched = new HashSet<string>(FilePaths.Comparer);
            if (message.Full)
            {
                touched.UnionWith(owners.Keys);
                owners.Clear();
            }
            foreach (var path in message.Released)
            {
                owners.Remove(path);
                touched.Add(path);
            }
            foreach (var l in message.Locked)
            {
                owners[l.Path] = l.Owner;
                touched.Add(l.Path);
            }
            foreach (var path in touched) RefreshReadOnly(path);
            SaveReadOnlyList();
            EditorApplication.RepaintProjectWindow();
            CoSyncClient.NotifyChanged();
        }

        /// <summary>Disconnected: nobody's locks are known any more, so nothing stays read-only.</summary>
        public static void Clear()
        {
            owners.Clear();
            foreach (var path in readOnlyByUs.ToList()) SetReadOnly(path, false);
            readOnlyByUs.Clear();
            SaveReadOnlyList();
            EditorApplication.RepaintProjectWindow();
        }

        /// <summary>Before CoSync itself writes a file.</summary>
        public static void MakeWritable(string path)
        {
            var key = FilePaths.LockKey(path);
            if (readOnlyByUs.Remove(key)) SetReadOnly(key, false);
        }

        /// <summary>Makes the file read-only exactly when someone else holds its lock.</summary>
        public static void RefreshReadOnly(string path)
        {
            var key = FilePaths.LockKey(path);
            bool lockedByOther = LockedByOther(key, out _);
            if (lockedByOther && File.Exists(Full(key)))
            {
                if (readOnlyByUs.Add(key)) SetReadOnly(key, true);
            }
            else if (readOnlyByUs.Remove(key))
            {
                SetReadOnly(key, false);
            }
        }

        static void SetReadOnly(string path, bool readOnly)
        {
            try
            {
                var full = Full(path);
                if (!File.Exists(full)) return;
                var attributes = File.GetAttributes(full);
                File.SetAttributes(full, readOnly ? attributes | FileAttributes.ReadOnly : attributes & ~FileAttributes.ReadOnly);
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { }
        }

        static void SaveReadOnlyList()
        {
            SessionState.SetString(ReadOnlyKey, string.Join("\n", readOnlyByUs));
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(recoveryFile));
                File.WriteAllLines(recoveryFile, readOnlyByUs);
            }
            catch (IOException) { }
        }

        static string Full(string path) => Path.Combine(FileSync.ProjectRoot, path.Replace('/', Path.DirectorySeparatorChar));

        public static Color OwnerColor(string owner)
        {
            var user = CoSyncClient.Users.Values.FirstOrDefault(u => u.Name == owner);
            return user?.Color ?? new Color(0.6f, 0.6f, 0.6f);
        }

        // ---- Unity hooks ----

        [OnOpenAsset(0)]
        static bool OnOpenAsset(ObjectId instanceId, int line)
        {
            var path = AssetDatabase.GetAssetPath(instanceId);
            if (string.IsNullOrEmpty(path) || !TextExtensions.Contains(Path.GetExtension(path).ToLowerInvariant())) return false;
            if (LockedByOther(path, out var owner))
            {
                var text = $"{owner} is editing {Path.GetFileName(path)}. It's read-only until they release it.";
                EditorUtility.DisplayDialog("CoSync", text, "OK");
            }
            else
            {
                Claim(path);
            }
            return false; // let Unity open it as usual
        }

        static void OnProjectItemGUI(string guid, Rect rect)
        {
            if (owners.Count == 0 || Event.current.type != EventType.Repaint) return;
            var path = AssetDatabase.GUIDToAssetPath(guid);
            if (string.IsNullOrEmpty(path) || !owners.TryGetValue(path, out var owner)) return;

            bool mine = owner == CoSyncClient.MyName;
            var color = mine ? CoSyncClient.MyColor : OwnerColor(owner);
            var label = new GUIContent(mine ? "you" : owner, mine ? "You have this file locked" : $"{owner} has this file locked");
            var style = EditorStyles.miniLabel;
            float width = Mathf.Min(style.CalcSize(label).x + 8, rect.width * 0.5f);
            var tag = rect.height > 20
                ? new Rect(rect.x, rect.y, rect.width, 12)                      // icon (grid) view
                : new Rect(rect.xMax - width, rect.y + 1, width, rect.height - 2); // list view
            EditorGUI.DrawRect(tag, new Color(color.r, color.g, color.b, 0.85f));
            var old = GUI.contentColor;
            GUI.contentColor = color.grayscale > 0.6f ? Color.black : Color.white;
            GUI.Label(tag, label, style);
            GUI.contentColor = old;
        }

        // ---- Menus ----

        static string[] SelectedPaths() =>
            Selection.assetGUIDs.Select(AssetDatabase.GUIDToAssetPath).Where(p => !string.IsNullOrEmpty(p) && !AssetDatabase.IsValidFolder(p)).ToArray();

        [MenuItem("Assets/CoSync/Lock", false, 2000)]
        static void LockSelected() => Claim(SelectedPaths());

        [MenuItem("Assets/CoSync/Lock", true)]
        static bool CanLockSelected() =>
            CoSyncClient.State == ConnectionState.Connected && SelectedPaths().Any(p => !FilePaths.IsScene(p) && !owners.ContainsKey(p));

        [MenuItem("Assets/CoSync/Release Lock", false, 2001)]
        static void ReleaseSelected() => Release(SelectedPaths());

        [MenuItem("Assets/CoSync/Release Lock", true)]
        static bool CanReleaseSelected() => CoSyncClient.State == ConnectionState.Connected && SelectedPaths().Any(IsMine);
    }

    /// <summary>Stops edits and saves to assets someone else has locked.</summary>
    internal sealed class FileLockGuard : AssetModificationProcessor
    {
        static bool IsOpenForEdit(string assetPath, out string message)
        {
            if (FileLocks.LockedByOther(assetPath, out var owner))
            {
                message = $"Locked by {owner} (CoSync)";
                return false;
            }
            message = "";
            return true;
        }

        static string[] OnWillSaveAssets(string[] paths)
        {
            var blocked = paths.Where(p => FileLocks.LockedByOther(p, out _)).ToList();
            if (blocked.Count == 0) return paths;
            FileLocks.LockedByOther(blocked[0], out var owner);
            Debug.LogWarning($"CoSync: not saving {string.Join(", ", blocked)} — {owner} has {(blocked.Count == 1 ? "it" : "them")} locked.");
            return paths.Except(blocked).ToArray();
        }
    }

    /// <summary>Feeds every import, delete and move Unity notices into file sync.</summary>
    internal sealed class FileSyncPostprocessor : AssetPostprocessor
    {
        static void OnPostprocessAllAssets(string[] imported, string[] deleted, string[] moved, string[] movedFrom)
        {
            foreach (var p in imported) FileSync.MarkDirty(p);
            foreach (var p in deleted) FileSync.MarkDirty(p);
            foreach (var p in moved) FileSync.MarkDirty(p);
            foreach (var p in movedFrom) FileSync.MarkDirty(p);
        }
    }
}
