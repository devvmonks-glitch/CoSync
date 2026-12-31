using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
#if UNITY_6000_5_OR_NEWER
using ObjectId = UnityEngine.EntityId;
#else
using ObjectId = System.Int32;
#endif

namespace CoSync.Editor
{
    /// <summary>
    /// Maps GameObjects to ids that are identical on every machine:
    /// 1. A <see cref="SyncIdentity"/> component's guid (objects created while live).
    /// 2. Objects inside a prefab instance: hash of the instance root's id + the object's file id in the prefab asset.
    /// 3. Anything else in a saved scene: hash of its GlobalObjectId (scene guid + file id), which every copy of the
    ///    same scene file shares.
    /// </summary>
    internal static class SyncIds
    {
        static readonly Dictionary<string, GameObject> byGuid = new Dictionary<string, GameObject>();
        static readonly Dictionary<ObjectId, string> byInstance = new Dictionary<ObjectId, string>();

        public static string SceneGuid(Scene scene)
        {
            if (!scene.IsValid() || string.IsNullOrEmpty(scene.path) || EditorSceneManager.IsPreviewScene(scene)) return "";
            return AssetDatabase.AssetPathToGUID(scene.path);
        }

        public static bool IsSyncable(GameObject go) =>
            go != null && (go.hideFlags & HideFlags.DontSaveInEditor) == 0 && SceneGuid(go.scene).Length > 0;

        /// <summary>Id of a live object, computing and caching it if needed.</summary>
        public static string Get(GameObject go)
        {
            ObjectId instanceId = go.Id();
            if (byInstance.TryGetValue(instanceId, out var cached) && byGuid.TryGetValue(cached, out var owner) && owner == go)
                return cached;
            var guid = Compute(go);
            Register(go, guid);
            return guid;
        }

        /// <summary>Id previously seen for an instance id — works after the object is destroyed.</summary>
        public static bool TryPeek(ObjectId instanceId, out string guid) => byInstance.TryGetValue(instanceId, out guid);

        public static GameObject Find(string guid)
        {
            if (string.IsNullOrEmpty(guid) || !byGuid.TryGetValue(guid, out var go)) return null;
            if (go != null) return go;
            // The indexed object was destroyed: usually the whole scene was reloaded (leaving Play Mode, reverting),
            // which gives every object a new instance. Re-index once and retry.
            Rebuild();
            return byGuid.TryGetValue(guid, out go) && go != null ? go : null;
        }

        public static void Register(GameObject go, string guid)
        {
            byGuid[guid] = go;
            byInstance[go.Id()] = guid;
        }

        public static void Forget(ObjectId instanceId)
        {
            if (!byInstance.TryGetValue(instanceId, out var guid)) return;
            byInstance.Remove(instanceId);
            if (byGuid.TryGetValue(guid, out var go) && (go == null || go.Id() == instanceId)) byGuid.Remove(guid);
        }

        /// <summary>Gives a freshly created object its own SyncIdentity, replacing one copied by Duplicate.</summary>
        public static string AssignNew(GameObject go)
        {
            var identity = go.GetComponent<SyncIdentity>();
            if (identity == null)
            {
                identity = go.AddComponent<SyncIdentity>();
                identity.hideFlags = HideFlags.HideInInspector;
            }
            if (string.IsNullOrEmpty(identity.Guid) || (Find(identity.Guid) is GameObject other && other != go))
                identity.Guid = System.Guid.NewGuid().ToString("N");
            Register(go, identity.Guid);
            return identity.Guid;
        }

        /// <summary>Gives an object created from a remote op the id it has on the sender's machine.</summary>
        public static void Assign(GameObject go, string guid)
        {
            var identity = go.GetComponent<SyncIdentity>();
            if (identity == null)
            {
                identity = go.AddComponent<SyncIdentity>();
                identity.hideFlags = HideFlags.HideInInspector;
            }
            identity.Guid = guid;
            Register(go, guid);
        }

        /// <summary>True for objects whose id derives from their prefab instance root (they never get a SyncIdentity).</summary>
        public static bool IsPrefabChild(GameObject go) =>
            PrefabUtility.IsPartOfPrefabInstance(go) && PrefabUtility.GetOutermostPrefabInstanceRoot(go) != go;

        /// <summary>Re-indexes every object in the open, saved scenes.</summary>
        public static void Rebuild()
        {
            byGuid.Clear();
            byInstance.Clear();
            for (int i = 0; i < SceneManager.sceneCount; i++)
            {
                var scene = SceneManager.GetSceneAt(i);
                if (!scene.isLoaded || SceneGuid(scene).Length == 0) continue;
                foreach (var root in scene.GetRootGameObjects()) RegisterHierarchy(root);
            }
        }

        public static void RegisterHierarchy(GameObject root)
        {
            // Pre-order, so prefab instance roots are known before their children derive ids from them.
            Get(root);
            foreach (Transform child in root.transform) RegisterHierarchy(child.gameObject);
        }

        static string Compute(GameObject go)
        {
            var identity = go.GetComponent<SyncIdentity>();
            if (identity != null && !string.IsNullOrEmpty(identity.Guid)) return identity.Guid;

            if (IsPrefabChild(go))
            {
                var root = PrefabUtility.GetOutermostPrefabInstanceRoot(go);
                var source = PrefabUtility.GetCorrespondingObjectFromSource(go);
                if (source != null && AssetDatabase.TryGetGUIDAndLocalFileIdentifier(source, out string _, out long fileId))
                    return Hash(Get(root) + "/" + fileId);
            }

            var globalId = GlobalObjectId.GetGlobalObjectIdSlow(go);
            if (globalId.identifierType == 2 && globalId.targetObjectId != 0) return Hash(globalId.ToString());

            // Not saved yet and never seen by CoSync: give it a permanent id now.
            return AssignNew(go);
        }

        /// <summary>Diagnostics: writes every object's id and how it was derived to Temp/CoSyncIds.txt.</summary>
        [MenuItem("Window/CoSync Diagnostics/Dump Object Ids")]
        static void DumpIds()
        {
            Rebuild();
            var sb = new StringBuilder();
            for (int i = 0; i < SceneManager.sceneCount; i++)
            {
                var scene = SceneManager.GetSceneAt(i);
                sb.AppendLine($"# {scene.path} {SceneGuid(scene)}");
                foreach (var root in scene.GetRootGameObjects()) Dump(root, 0);
            }
            System.IO.File.WriteAllText("Temp/CoSyncIds.txt", sb.ToString());
            Debug.Log("CoSync: wrote Temp/CoSyncIds.txt");

            void Dump(GameObject go, int depth)
            {
                var identity = go.GetComponent<SyncIdentity>();
                var how = identity != null ? "identity" : IsPrefabChild(go) ? "prefab-child" : "global:" + GlobalObjectId.GetGlobalObjectIdSlow(go);
                sb.AppendLine($"{new string(' ', depth * 2)}{go.name}\t{Get(go)}\t{how}\tinstance {go.Id()}");
                foreach (Transform child in go.transform) Dump(child.gameObject, depth + 1);
            }
        }

        static string Hash(string text)
        {
            using (var md5 = MD5.Create())
            {
                var bytes = md5.ComputeHash(Encoding.UTF8.GetBytes(text));
                var sb = new StringBuilder(32);
                foreach (var b in bytes) sb.Append(b.ToString("x2"));
                return sb.ToString();
            }
        }
    }
}
