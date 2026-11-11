using System;
using System.Collections.Generic;
using System.IO;
using CoSync.Protocol;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace CoSync.Editor
{
    /// <summary>
    /// Live scene sync. Local edits arrive as ObjectChangeEvents; every 50 ms the touched objects are diffed against
    /// the last state we synced ("snapshots") and only the differences are sent. Remote ops are applied without undo,
    /// then snapshotted, so the change events they cause diff to nothing and never echo back.
    /// All ops are idempotent (upsert / set / destroy by id), so replaying a scene's log is always safe.
    /// </summary>
    [InitializeOnLoad]
    internal static class SceneSync
    {
        const double FlushInterval = 0.05;
        const int MaxBatchBytes = 768 * 1024;
        const string CursorsSessionKey = "CoSync.SceneCursors";
        const string SavedCursorsFile = "UserSettings/CoSyncScenes.json";

        sealed class PropSnapshot
        {
            public List<PropEntry> List;
            public Dictionary<string, PropEntry> ByPath;
        }

        sealed class StructSnapshot
        {
            public string ParentGuid;
            public int SiblingIndex;
            public List<string> ComponentKeys;
        }

        // Local changes waiting for the next flush (instance ids).
        static readonly HashSet<int> dirtyProps = new HashSet<int>();
        static readonly HashSet<int> dirtyStructure = new HashSet<int>();
        static readonly HashSet<int> dirtyParent = new HashSet<int>();
        static readonly HashSet<int> createdRoots = new HashSet<int>();
        static readonly HashSet<int> changedHierarchies = new HashSet<int>();
        static readonly Dictionary<int, (string guid, string scene)> destroyed = new Dictionary<int, (string, string)>();

        // Last synced state, keyed by instance id of the GameObject or Component.
        static readonly Dictionary<int, PropSnapshot> propSnapshots = new Dictionary<int, PropSnapshot>();
        static readonly Dictionary<int, StructSnapshot> structSnapshots = new Dictionary<int, StructSnapshot>();

        // Objects we created while applying remote ops; their creation events must not be sent back.
        // (Snapshots can't tell us this: selecting a brand-new object snapshots it before it's ever sent.)
        static readonly HashSet<int> remoteCreated = new HashSet<int>();

        // Highest server seq applied per open scene, and the seq baked into each scene file at its last save.
        static Dictionary<string, long> cursors = new Dictionary<string, long>();
        static Dictionary<string, long> savedCursors;

        static readonly List<SceneOps> playModeQueue = new List<SceneOps>();
        static double nextFlush;

        static bool Active => CoSyncClient.State == ConnectionState.Connected && !EditorApplication.isPlayingOrWillChangePlaymode;

        const string VerboseKey = "CoSync.Verbose";
        const string VerboseMenu = "Window/CoSync Diagnostics/Verbose Logging";
        static bool Verbose => SessionState.GetBool(VerboseKey, false);

        [MenuItem(VerboseMenu)]
        static void ToggleVerbose() => SessionState.SetBool(VerboseKey, !Verbose);

        [MenuItem(VerboseMenu, true)]
        static bool ToggleVerboseValidate()
        {
            Menu.SetChecked(VerboseMenu, Verbose);
            return true;
        }

        static void Trace(string message)
        {
            if (Verbose) Debug.Log("CoSync: " + message);
        }

        static SceneSync()
        {
            ObjectChangeEvents.changesPublished += OnChangesPublished;
            EditorApplication.update += Update;
            EditorSceneManager.sceneOpened += (scene, mode) => OnScenesChanged(opened: scene);
            EditorSceneManager.sceneClosed += scene => OnScenesChanged();
            EditorSceneManager.sceneSaved += OnSceneSaved;
            EditorApplication.playModeStateChanged += OnPlayModeChanged;

            cursors = LoadCursors(SessionState.GetString(CursorsSessionKey, ""));
            EditorApplication.delayCall += RebuildIndex;
        }

        // ---------------- Connection lifecycle ----------------

        public static void OnConnected() => Subscribe();

        public static void OnDisconnected()
        {
            dirtyProps.Clear();
            dirtyStructure.Clear();
            dirtyParent.Clear();
            createdRoots.Clear();
            changedHierarchies.Clear();
            destroyed.Clear();
        }

        /// <summary>
        /// Re-indexes ids and records every object's parent, index and component list (cheap; no property reads),
        /// so structural edits right after a scene load or domain reload still have a baseline to diff against.
        /// </summary>
        static void RebuildIndex()
        {
            SyncIds.Rebuild();
            for (int i = 0; i < SceneManager.sceneCount; i++)
            {
                var scene = SceneManager.GetSceneAt(i);
                if (!scene.isLoaded || SyncIds.SceneGuid(scene).Length == 0) continue;
                foreach (var root in scene.GetRootGameObjects())
                {
                    foreach (var t in root.GetComponentsInChildren<Transform>(true))
                    {
                        var go = t.gameObject;
                        if (structSnapshots.ContainsKey(go.GetInstanceID())) continue;
                        structSnapshots[go.GetInstanceID()] = new StructSnapshot
                        {
                            ParentGuid = ParentGuid(go),
                            SiblingIndex = t.GetSiblingIndex(),
                            ComponentKeys = ComponentKeys(go),
                        };
                    }
                }
            }
        }

        static void OnScenesChanged(Scene opened = default)
        {
            RebuildIndex();
            if (opened.IsValid())
            {
                // Freshly loaded from disk: it contains exactly what was synced at its last save.
                var guid = SyncIds.SceneGuid(opened);
                if (guid.Length > 0) cursors[guid] = SavedCursors.TryGetValue(guid, out var saved) ? saved : 0;
            }
            if (CoSyncClient.State == ConnectionState.Connected) Subscribe();
        }

        static void Subscribe()
        {
            var message = new SceneSubscribe();
            var open = new Dictionary<string, long>();
            for (int i = 0; i < SceneManager.sceneCount; i++)
            {
                var guid = SyncIds.SceneGuid(SceneManager.GetSceneAt(i));
                if (guid.Length == 0 || open.ContainsKey(guid)) continue;
                if (!cursors.TryGetValue(guid, out var cursor)) cursor = SavedCursors.TryGetValue(guid, out var saved) ? saved : 0;
                open[guid] = cursor;
                message.Scenes.Add(new SceneCursor { SceneGuid = guid, FromSeq = cursor });
            }
            cursors = open;
            SaveSessionCursors();
            CoSyncClient.Send(message);
        }

        static void OnSceneSaved(Scene scene)
        {
            var guid = SyncIds.SceneGuid(scene);
            if (guid.Length == 0 || !cursors.TryGetValue(guid, out var cursor)) return;
            SavedCursors[guid] = cursor;
            SaveSavedCursors();
        }

        static void OnPlayModeChanged(PlayModeStateChange change)
        {
            if (change != PlayModeStateChange.EnteredEditMode) return;
            // Leaving Play Mode reloads the scene, so every object is a new instance: re-index before applying.
            RebuildIndex();
            if (playModeQueue.Count == 0) return;
            var queued = playModeQueue.ToArray();
            playModeQueue.Clear();
            foreach (var batch in queued) OnRemoteOps(batch);
            Debug.Log($"CoSync: applied {queued.Length} scene change(s) teammates made while you were in Play Mode.");
        }

        // ---------------- Capturing local changes ----------------

        static void OnChangesPublished(ref ObjectChangeEventStream stream)
        {
            if (!Active)
            {
                Trace($"ignored {stream.length} change event(s): not connected or in Play Mode");
                return;
            }
            for (int i = 0; i < stream.length; i++)
            {
                Trace("event " + stream.GetEventType(i));
                switch (stream.GetEventType(i))
                {
                    case ObjectChangeKind.ChangeGameObjectOrComponentProperties:
                        stream.GetChangeGameObjectOrComponentPropertiesEvent(i, out var props);
                        dirtyProps.Add(props.instanceId);
                        break;
                    case ObjectChangeKind.CreateGameObjectHierarchy:
                        stream.GetCreateGameObjectHierarchyEvent(i, out var create);
                        createdRoots.Add(create.instanceId);
                        break;
                    case ObjectChangeKind.ChangeGameObjectStructureHierarchy:
                        stream.GetChangeGameObjectStructureHierarchyEvent(i, out var hierarchy);
                        changedHierarchies.Add(hierarchy.instanceId);
                        break;
                    case ObjectChangeKind.ChangeGameObjectStructure:
                        stream.GetChangeGameObjectStructureEvent(i, out var structure);
                        dirtyStructure.Add(structure.instanceId);
                        break;
                    case ObjectChangeKind.ChangeGameObjectParent:
                        stream.GetChangeGameObjectParentEvent(i, out var parent);
                        dirtyParent.Add(parent.instanceId);
                        break;
                    case ObjectChangeKind.ChangeChildrenOrder:
                        stream.GetChangeChildrenOrderEvent(i, out var children);
                        if (EditorUtility.InstanceIDToObject(children.instanceId) is GameObject p)
                            foreach (Transform child in p.transform) dirtyParent.Add(child.gameObject.GetInstanceID());
                        break;
                    case ObjectChangeKind.ChangeRootOrder:
                        stream.GetChangeRootOrderEvent(i, out var roots);
                        if (roots.scene.IsValid() && roots.scene.isLoaded)
                            foreach (var root in roots.scene.GetRootGameObjects()) dirtyParent.Add(root.GetInstanceID());
                        break;
                    case ObjectChangeKind.DestroyGameObjectHierarchy:
                        stream.GetDestroyGameObjectHierarchyEvent(i, out var destroy);
                        if (SyncIds.TryPeek(destroy.instanceId, out var guid))
                            destroyed[destroy.instanceId] = (guid, SyncIds.SceneGuid(destroy.scene));
                        break;
                }
            }
        }

        static void Update()
        {
            double now = EditorApplication.timeSinceStartup;
            if (now < nextFlush) return;
            nextFlush = now + FlushInterval;
            if (!Active) return;
            if (dirtyProps.Count + dirtyStructure.Count + dirtyParent.Count + createdRoots.Count + changedHierarchies.Count + destroyed.Count == 0) return;

            try { Flush(); }
            catch (Exception e) { Debug.LogException(e); }
        }

        static void Flush()
        {
            var batches = new Dictionary<string, List<SceneOp>>();
            List<SceneOp> OpsFor(GameObject go)
            {
                var scene = SyncIds.SceneGuid(go.scene);
                if (!batches.TryGetValue(scene, out var list)) batches[scene] = list = new List<SceneOp>();
                return list;
            }

            // New and restructured hierarchies first, so later ops can refer to their objects.
            bool anyCreated = createdRoots.Count > 0;
            foreach (var id in Take(createdRoots)) SyncHierarchy(GameObjectFor(id), isNew: true, OpsFor);
            foreach (var id in Take(changedHierarchies)) SyncHierarchy(GameObjectFor(id), isNew: false, OpsFor);
            // New objects only now got their permanent ids; re-lock the selection under them.
            if (anyCreated) LockManager.RequestForSelection();

            // Events only say "maybe changed" (a root reorder marks every root); the diffs decide, and only
            // a real change to an object someone else holds is refused.
            foreach (var id in Take(dirtyStructure))
            {
                var go = GameObjectFor(id);
                if (SyncIds.IsSyncable(go)) DiffStructure(go, OpsFor(go));
            }
            foreach (var id in Take(dirtyParent))
            {
                var go = GameObjectFor(id);
                if (SyncIds.IsSyncable(go)) DiffParent(go, OpsFor(go));
            }
            foreach (var id in Take(dirtyProps))
            {
                var target = EditorUtility.InstanceIDToObject(id);
                if (target is SyncIdentity) continue;
                var go = target as GameObject ?? (target as Component)?.gameObject;
                if (SyncIds.IsSyncable(go)) DiffProperties(go, target, OpsFor(go));
            }

            foreach (var pair in destroyed)
            {
                var (guid, scene) = pair.Value;
                SyncIds.Forget(pair.Key);
                structSnapshots.Remove(pair.Key);
                if (scene.Length == 0) continue;
                if (LockManager.LockedByOther(guid, out var owner))
                {
                    NotifyNotShared(owner, "that object");
                    continue;
                }
                if (!batches.TryGetValue(scene, out var list)) batches[scene] = list = new List<SceneOp>();
                list.Add(new SceneOp { Kind = OpKind.Destroy, ObjectGuid = guid });
            }
            destroyed.Clear();

            foreach (var pair in batches)
            {
                if (pair.Key.Length == 0 || pair.Value.Count == 0) continue;
                Trace($"sending {pair.Value.Count} op(s): {string.Join(", ", pair.Value.ConvertAll(o => o.Kind.ToString()))}");
                SendBatched(pair.Key, pair.Value);
            }
        }

        /// <summary>
        /// Called once a real local change is known. Returns true (and doesn't let it be sent) if someone else holds
        /// the object. Property edits snap back to the last synced values; structural edits are left for the user to
        /// undo, because undoing on their behalf could roll back unrelated work.
        /// </summary>
        static bool BlockedByLock(GameObject go, bool canRevert)
        {
            if (!LockManager.LockedByOther(SyncIds.Get(go), out var owner)) return false;
            if (canRevert)
            {
                RevertProperties(go);
                SceneView.lastActiveSceneView?.ShowNotification(new GUIContent($"{owner.Name} is editing {go.name}"), 1.5);
            }
            else
            {
                NotifyNotShared(owner, go.name);
            }
            return true;
        }

        static void NotifyNotShared(RemoteUser owner, string what)
        {
            var text = $"{owner.Name} is editing {what} — your change wasn't shared. Press Ctrl+Z to undo it.";
            SceneView.lastActiveSceneView?.ShowNotification(new GUIContent(text), 2.5);
            Debug.LogWarning("CoSync: " + text);
        }

        static void SyncHierarchy(GameObject root, bool isNew, Func<GameObject, List<SceneOp>> opsFor)
        {
            if (!SyncIds.IsSyncable(root)) return;
            if (!isNew && LockManager.LockedByOther(SyncIds.Get(root), out var owner))
            {
                NotifyNotShared(owner, root.name);
                return;
            }
            var ops = opsFor(root);
            Visit(root);

            void Visit(GameObject go)
            {
                int id = go.GetInstanceID();
                bool fresh = isNew ? !remoteCreated.Remove(id) : !structSnapshots.ContainsKey(id);
                if (!fresh)
                {
                    // Already synced (e.g. this event is the echo of a remote op): send only real differences.
                    DiffStructure(go, ops);
                    DiffParent(go, ops);
                    DiffProperties(go, go, ops);
                    foreach (var c in PropertyCodec.SyncedComponents(go)) DiffProperties(go, c, ops);
                }
                else
                {
                    if (isNew && !SyncIds.IsPrefabChild(go)) SyncIds.AssignNew(go);
                    ops.Add(new SceneOp { Kind = OpKind.Upsert, ObjectGuid = SyncIds.Get(go), State = CaptureState(go) });
                    Snapshot(go);
                }
                foreach (Transform child in go.transform) Visit(child.gameObject);
            }
        }

        static ObjectState CaptureState(GameObject go)
        {
            var state = new ObjectState
            {
                Guid = SyncIds.Get(go),
                ParentGuid = ParentGuid(go),
                SiblingIndex = go.transform.GetSiblingIndex(),
            };
            if (PrefabUtility.IsOutermostPrefabInstanceRoot(go))
            {
                var source = PrefabUtility.GetCorrespondingObjectFromSource(go);
                if (source != null && AssetDatabase.TryGetGUIDAndLocalFileIdentifier(source, out string assetGuid, out long fileId))
                {
                    state.PrefabAssetGuid = assetGuid;
                    state.PrefabFileId = fileId;
                }
            }
            state.Components.Add(new ComponentState { Key = PropertyCodec.GameObjectKey, Props = PropertyCodec.ReadAll(go) });
            foreach (var c in PropertyCodec.SyncedComponents(go))
            {
                state.Components.Add(new ComponentState
                {
                    Key = PropertyCodec.ComponentKey(c),
                    TypeName = PropertyCodec.TypeName(c.GetType()),
                    Props = PropertyCodec.ReadAll(c),
                });
            }
            return state;
        }

        static void DiffStructure(GameObject go, List<SceneOp> ops)
        {
            int id = go.GetInstanceID();
            var components = PropertyCodec.SyncedComponents(go);
            var keys = new List<string>();
            foreach (var c in components) keys.Add(PropertyCodec.ComponentKey(c));

            if (!structSnapshots.TryGetValue(id, out var snap))
            {
                // Never synced: we can't tell what changed, so just start tracking from here.
                structSnapshots[id] = new StructSnapshot { ParentGuid = ParentGuid(go), SiblingIndex = go.transform.GetSiblingIndex(), ComponentKeys = keys };
                return;
            }
            if (SameList(snap.ComponentKeys, keys) || BlockedByLock(go, canRevert: false)) return;

            var op = new SceneOp { Kind = OpKind.SetComponents, ObjectGuid = SyncIds.Get(go) };
            foreach (var c in components)
            {
                op.ComponentKeys.Add(PropertyCodec.ComponentKey(c));
                op.TypeNames.Add(PropertyCodec.TypeName(c.GetType()));
            }
            ops.Add(op);

            foreach (var c in components)
            {
                if (!snap.ComponentKeys.Contains(PropertyCodec.ComponentKey(c))) DiffProperties(go, c, ops);
            }
            snap.ComponentKeys = keys;
        }

        static void DiffParent(GameObject go, List<SceneOp> ops)
        {
            int id = go.GetInstanceID();
            var parent = ParentGuid(go);
            int sibling = go.transform.GetSiblingIndex();
            if (!structSnapshots.TryGetValue(id, out var snap))
            {
                Trace($"{go.name}: parent/index has no snapshot; tracking from now");
                // Never synced. Usually a sibling that merely shifted index because something else moved;
                // the receiver's hierarchy shifts the same way. Start tracking from here.
                structSnapshots[id] = new StructSnapshot { ParentGuid = parent, SiblingIndex = sibling, ComponentKeys = ComponentKeys(go) };
                return;
            }
            if (snap.ParentGuid == parent && snap.SiblingIndex == sibling) return;
            if (snap.ParentGuid == parent && !Selection.Contains(go))
            {
                Trace($"{go.name}: index shifted {snap.SiblingIndex} -> {sibling} (not selected); not sent");
                // Index shifted because a sibling was added, removed or moved: not a change to this object
                // (users reorder what they've selected), and receivers' siblings shift the same way.
                snap.SiblingIndex = sibling;
                return;
            }
            if (BlockedByLock(go, canRevert: false)) return;

            Trace($"{go.name}: parent {snap.ParentGuid} -> {parent}, index {snap.SiblingIndex} -> {sibling}");
            ops.Add(new SceneOp { Kind = OpKind.SetParent, ObjectGuid = SyncIds.Get(go), ParentGuid = parent, SiblingIndex = sibling });
            // Reparenting keeps the world position by rewriting the local transform, without a property-change
            // event. Receivers reparent keeping local values, so send the new local values right after.
            if (snap.ParentGuid != parent) DiffProperties(go, go.transform, ops);
            snap.ParentGuid = parent;
            snap.SiblingIndex = sibling;
        }

        static void DiffProperties(GameObject go, Object target, List<SceneOp> ops)
        {
            var current = PropertyCodec.ReadAll(target);
            int id = target.GetInstanceID();
            List<PropEntry> changed;
            if (propSnapshots.TryGetValue(id, out var snap))
            {
                changed = new List<PropEntry>();
                foreach (var e in current)
                {
                    if (!snap.ByPath.TryGetValue(e.Path, out var old) || !PropertyCodec.Same(old, e)) changed.Add(e);
                }
            }
            else
            {
                changed = current; // never synced: send everything
            }
            if (changed.Count > 0 && BlockedByLock(go, canRevert: snap != null)) return; // keep the old snapshot
            propSnapshots[id] = ToSnapshot(current);
            if (changed.Count == 0) return;

            ops.Add(new SceneOp
            {
                Kind = OpKind.SetProperties,
                ObjectGuid = SyncIds.Get(go),
                ComponentKey = target is GameObject ? PropertyCodec.GameObjectKey : PropertyCodec.ComponentKey((Component)target),
                Props = changed,
            });
        }

        static void SendBatched(string scene, List<SceneOp> ops)
        {
            var message = new SceneOps { SceneGuid = scene, Ops = ops };
            if (ops.Count == 1 || Wire.Encode(message).Length <= MaxBatchBytes)
            {
                CoSyncClient.Send(message);
                return;
            }
            int half = ops.Count / 2;
            SendBatched(scene, ops.GetRange(0, half));
            SendBatched(scene, ops.GetRange(half, ops.Count - half));
        }

        // ---------------- Applying remote changes ----------------

        public static void OnRemoteOps(SceneOps batch)
        {
            if (EditorApplication.isPlayingOrWillChangePlaymode)
            {
                playModeQueue.Add(batch);
                return;
            }
            if (!cursors.ContainsKey(batch.SceneGuid)) return; // not open here (any more)
            var scene = FindScene(batch.SceneGuid);
            if (!scene.IsValid()) return;

            var touched = new HashSet<GameObject>();

            // Pass 1: make sure every upserted object exists with the right parent and components,
            // so property references between objects in this batch resolve in pass 2.
            foreach (var op in batch.Ops)
            {
                if (op.Kind != OpKind.Upsert) continue;
                Try(op, () =>
                {
                    var go = EnsureObject(op.State, scene, out bool created);
                    if (go == null) return;
                    if (created)
                    {
                        foreach (var t in go.GetComponentsInChildren<Transform>(true))
                        {
                            touched.Add(t.gameObject);
                            remoteCreated.Add(t.gameObject.GetInstanceID());
                        }
                    }
                    ApplyParent(go, op.State.ParentGuid, op.State.SiblingIndex, scene);
                    ReconcileComponents(go, op.State.Components.ConvertAll(c => c.Key), op.State.Components.ConvertAll(c => c.TypeName));
                    touched.Add(go);
                });
            }

            foreach (var op in batch.Ops)
            {
                Try(op, () =>
                {
                    var go = SyncIds.Find(op.ObjectGuid);
                    switch (op.Kind)
                    {
                        case OpKind.Upsert:
                            if (go == null) return;
                            foreach (var c in op.State.Components)
                            {
                                var target = PropertyCodec.Target(go, c.Key);
                                if (target != null) PropertyCodec.ApplyAll(target, c.Props);
                            }
                            break;
                        case OpKind.Destroy:
                            if (go == null) return;
                            touched.Remove(go);
                            SyncIds.Forget(go.GetInstanceID());
                            Object.DestroyImmediate(go);
                            break;
                        case OpKind.SetParent:
                            if (go == null) return;
                            ApplyParent(go, op.ParentGuid, op.SiblingIndex, scene);
                            touched.Add(go);
                            break;
                        case OpKind.SetComponents:
                            if (go == null) return;
                            ReconcileComponents(go, op.ComponentKeys, op.TypeNames);
                            touched.Add(go);
                            break;
                        case OpKind.SetProperties:
                            if (go == null) return;
                            var t = PropertyCodec.Target(go, op.ComponentKey);
                            if (t != null) PropertyCodec.ApplyAll(t, op.Props);
                            touched.Add(go);
                            break;
                    }
                });
            }

            foreach (var go in touched)
            {
                if (go != null) Snapshot(go);
            }

            if (batch.Seq > (cursors.TryGetValue(batch.SceneGuid, out var cur) ? cur : 0))
            {
                cursors[batch.SceneGuid] = batch.Seq;
                SaveSessionCursors();
            }
            EditorSceneManager.MarkSceneDirty(scene);
            SceneView.RepaintAll();
            EditorApplication.RepaintHierarchyWindow(); // names and new rows don't redraw on their own
        }

        public static void OnSynced(SceneSynced synced)
        {
            if (!cursors.TryGetValue(synced.SceneGuid, out var cur) || synced.Seq <= cur) return;
            cursors[synced.SceneGuid] = synced.Seq;
            SaveSessionCursors();
        }

        public static void OnRejected(OpRejected rejected)
        {
            var who = "Someone";
            foreach (var guid in rejected.ObjectGuids)
            {
                if (LockManager.LockedByOther(guid, out var owner)) { who = owner.Name; break; }
            }
            SceneView.lastActiveSceneView?.ShowNotification(new GUIContent($"{who} is editing that object — your change wasn't shared."), 2.0);
            Debug.LogWarning($"CoSync: {rejected.Text} ({rejected.ObjectGuids.Count} object(s)). Undo your change to stay in sync.");
        }

        static GameObject EnsureObject(ObjectState state, Scene scene, out bool created)
        {
            created = false;
            var go = SyncIds.Find(state.Guid);
            if (go != null) return go;
            created = true;

            if (state.PrefabAssetGuid.Length > 0 && PropertyCodec.LoadAsset(state.PrefabAssetGuid, state.PrefabFileId) is GameObject prefab)
                go = PrefabUtility.InstantiatePrefab(prefab, scene) as GameObject;

            if (go == null)
            {
                go = new GameObject();
                if (go.scene != scene) SceneManager.MoveGameObjectToScene(go, scene);
            }

            SyncIds.Assign(go, state.Guid);
            // A new prefab instance brings children whose ids derive from this root.
            foreach (Transform child in go.transform) SyncIds.RegisterHierarchy(child.gameObject);
            return go;
        }

        static void ApplyParent(GameObject go, string parentGuid, int siblingIndex, Scene scene)
        {
            Transform parent = null;
            if (parentGuid.Length > 0)
            {
                var parentGo = SyncIds.Find(parentGuid);
                if (parentGo == null) return; // parent unknown here; leave it where it is
                parent = parentGo.transform;
            }
            if (go.transform.parent != parent)
            {
                if (SyncIds.IsPrefabChild(go)) return; // Unity forbids reparenting inside a prefab instance
                go.transform.SetParent(parent, false);
            }
            if (parent == null && go.scene != scene) SceneManager.MoveGameObjectToScene(go, scene);
            if (go.transform.GetSiblingIndex() != siblingIndex) go.transform.SetSiblingIndex(siblingIndex);
        }

        static void ReconcileComponents(GameObject go, List<string> keys, List<string> typeNames)
        {
            var wanted = new HashSet<string>(keys);
            // Remove extras, last first so earlier same-type indices stay valid.
            var existing = PropertyCodec.SyncedComponents(go);
            for (int i = existing.Count - 1; i >= 0; i--)
            {
                var c = existing[i];
                if (c is Transform || wanted.Contains(PropertyCodec.ComponentKey(c))) continue;
                Object.DestroyImmediate(c);
            }
            for (int i = 0; i < keys.Count; i++)
            {
                if (keys[i] == PropertyCodec.GameObjectKey || PropertyCodec.Target(go, keys[i]) != null) continue;
                var type = PropertyCodec.ResolveType(typeNames[i]);
                if (type == null)
                {
                    Debug.LogWarning($"CoSync: component type '{typeNames[i]}' doesn't exist in this project (is a script missing?).");
                    continue;
                }
                if (type == typeof(Transform)) continue;
                go.AddComponent(type);
            }
        }

        static void Try(SceneOp op, Action action)
        {
            try { action(); }
            catch (Exception e) { Debug.LogWarning($"CoSync: could not apply {op.Kind} to {op.ObjectGuid}: {e.Message}"); }
        }

        // ---------------- Snapshots and reverts ----------------

        /// <summary>Records an object's current state as synced, so only later edits are sent.</summary>
        public static void Snapshot(GameObject go)
        {
            structSnapshots[go.GetInstanceID()] = new StructSnapshot
            {
                ParentGuid = ParentGuid(go),
                SiblingIndex = go.transform.GetSiblingIndex(),
                ComponentKeys = ComponentKeys(go),
            };
            propSnapshots[go.GetInstanceID()] = ToSnapshot(PropertyCodec.ReadAll(go));
            foreach (var c in PropertyCodec.SyncedComponents(go))
                propSnapshots[c.GetInstanceID()] = ToSnapshot(PropertyCodec.ReadAll(c));
        }

        static void RevertProperties(GameObject go)
        {
            if (propSnapshots.TryGetValue(go.GetInstanceID(), out var goSnap)) PropertyCodec.ApplyAll(go, goSnap.List);
            foreach (var c in PropertyCodec.SyncedComponents(go))
            {
                if (propSnapshots.TryGetValue(c.GetInstanceID(), out var snap)) PropertyCodec.ApplyAll(c, snap.List);
            }
        }


        // ---------------- Helpers ----------------

        static GameObject GameObjectFor(int instanceId)
        {
            var o = EditorUtility.InstanceIDToObject(instanceId);
            return o as GameObject ?? (o as Component)?.gameObject;
        }

        static string ParentGuid(GameObject go) => go.transform.parent != null ? SyncIds.Get(go.transform.parent.gameObject) : "";

        static List<string> ComponentKeys(GameObject go) => PropertyCodec.SyncedComponents(go).ConvertAll(PropertyCodec.ComponentKey);

        static PropSnapshot ToSnapshot(List<PropEntry> entries)
        {
            var byPath = new Dictionary<string, PropEntry>(entries.Count);
            foreach (var e in entries) byPath[e.Path] = e;
            return new PropSnapshot { List = entries, ByPath = byPath };
        }

        static List<int> Take(HashSet<int> set)
        {
            var list = new List<int>(set);
            set.Clear();
            return list;
        }

        static bool SameList(List<string> a, List<string> b)
        {
            if (a.Count != b.Count) return false;
            for (int i = 0; i < a.Count; i++)
            {
                if (a[i] != b[i]) return false;
            }
            return true;
        }

        static Scene FindScene(string guid)
        {
            for (int i = 0; i < SceneManager.sceneCount; i++)
            {
                var scene = SceneManager.GetSceneAt(i);
                if (scene.isLoaded && SyncIds.SceneGuid(scene) == guid) return scene;
            }
            return default;
        }

        // ---------------- Cursor persistence ----------------

        [Serializable]
        sealed class CursorList
        {
            public List<string> scenes = new List<string>();
            public List<long> seqs = new List<long>();
        }

        static Dictionary<string, long> SavedCursors => savedCursors ??= LoadCursors(File.Exists(SavedCursorsFile) ? File.ReadAllText(SavedCursorsFile) : "");

        static Dictionary<string, long> LoadCursors(string json)
        {
            var result = new Dictionary<string, long>();
            if (string.IsNullOrEmpty(json)) return result;
            try
            {
                var list = JsonUtility.FromJson<CursorList>(json);
                for (int i = 0; i < list.scenes.Count && i < list.seqs.Count; i++) result[list.scenes[i]] = list.seqs[i];
            }
            catch (Exception e)
            {
                Debug.LogWarning($"CoSync: ignoring unreadable scene cursors: {e.Message}");
            }
            return result;
        }

        static string ToJson(Dictionary<string, long> cursorMap)
        {
            var list = new CursorList();
            foreach (var pair in cursorMap)
            {
                list.scenes.Add(pair.Key);
                list.seqs.Add(pair.Value);
            }
            return JsonUtility.ToJson(list);
        }

        static void SaveSessionCursors() => SessionState.SetString(CursorsSessionKey, ToJson(cursors));

        static void SaveSavedCursors()
        {
            Directory.CreateDirectory(Path.GetDirectoryName(SavedCursorsFile));
            File.WriteAllText(SavedCursorsFile, ToJson(SavedCursors));
        }
    }
}
