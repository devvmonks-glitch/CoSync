using System;
using System.Collections.Generic;
using CoSync.Protocol;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace CoSync.Editor
{
    /// <summary>
    /// Reads every serialized property leaf of a GameObject or Component into <see cref="PropEntry"/>s and writes them
    /// back, translating object references to ids that mean the same thing on every machine.
    /// </summary>
    internal static class PropertyCodec
    {
        public const string GameObjectKey = "GameObject";

        // Engine bookkeeping that is either per-machine or managed through other ops (parenting, components).
        static readonly HashSet<string> SkippedRoots = new HashSet<string>
        {
            "m_ObjectHideFlags", "m_CorrespondingSourceObject", "m_PrefabInstance", "m_PrefabAsset",
            "m_GameObject", "m_Script", "m_EditorHideFlags", "m_EditorClassIdentifier",
            "m_Father", "m_Children", "m_Component",
        };

        static readonly Dictionary<string, Type> typeCache = new Dictionary<string, Type>();
        static readonly Dictionary<(string, long), Object> assetCache = new Dictionary<(string, long), Object>();
        static readonly HashSet<string> warnedTypes = new HashSet<string>();

        // ---------- Component addressing ----------

        public static bool IsSynced(Component c) => c != null && !(c is SyncIdentity);

        public static string ComponentKey(Component c)
        {
            var type = c.GetType();
            int index = 0;
            foreach (var other in c.GetComponents<Component>())
            {
                if (other == c) break;
                if (other != null && other.GetType() == type) index++;
            }
            return type.FullName + "#" + index;
        }

        public static string TypeName(Type t) => t.FullName + ", " + t.Assembly.GetName().Name;

        public static List<Component> SyncedComponents(GameObject go)
        {
            var list = new List<Component>();
            foreach (var c in go.GetComponents<Component>())
            {
                if (IsSynced(c)) list.Add(c);
            }
            return list;
        }

        public static Object Target(GameObject go, string key)
        {
            if (key == GameObjectKey) return go;
            int hash = key.LastIndexOf('#');
            if (hash < 0 || !int.TryParse(key.Substring(hash + 1), out int index)) return null;
            var fullName = key.Substring(0, hash);
            foreach (var c in go.GetComponents<Component>())
            {
                if (c != null && c.GetType().FullName == fullName && index-- == 0) return c;
            }
            return null;
        }

        public static Type ResolveType(string typeName)
        {
            if (typeCache.TryGetValue(typeName, out var cached)) return cached;
            var type = Type.GetType(typeName);
            if (type == null)
            {
                var fullName = typeName.Split(',')[0].Trim();
                foreach (var t in TypeCache.GetTypesDerivedFrom<Component>())
                {
                    if (t.FullName == fullName) { type = t; break; }
                }
            }
            typeCache[typeName] = type;
            return type;
        }

        // ---------- Reading ----------

        public static List<PropEntry> ReadAll(Object target)
        {
            var list = new List<PropEntry>();
            using (var so = new SerializedObject(target))
            {
                var it = so.GetIterator();
                bool enterChildren = true;
                while (it.Next(enterChildren))
                {
                    enterChildren = false;
                    if (it.depth == 0 && SkippedRoots.Contains(it.name)) continue;

                    var entry = Encode(it, out bool descend);
                    if (entry != null) list.Add(entry);
                    enterChildren = descend;
                }
            }
            return list;
        }

        /// <param name="descend">Whether the iterator should visit this property's children.</param>
        static PropEntry Encode(SerializedProperty p, out bool descend)
        {
            descend = false;
            var e = new PropEntry { Path = p.propertyPath };
            switch (p.propertyType)
            {
                case SerializedPropertyType.Integer:
                    e.Kind = PropKind.Int; e.Int = p.longValue; return e;
                case SerializedPropertyType.Boolean:
                    e.Kind = PropKind.Int; e.Int = p.boolValue ? 1 : 0; return e;
                case SerializedPropertyType.Enum:
                case SerializedPropertyType.LayerMask:
                case SerializedPropertyType.ArraySize:
                case SerializedPropertyType.Character:
                    e.Kind = PropKind.Int; e.Int = p.intValue; return e;
                case SerializedPropertyType.Float:
                    e.Kind = PropKind.Float; e.Float = p.doubleValue; return e;
                case SerializedPropertyType.String:
                    e.Kind = PropKind.String; e.Str = p.stringValue ?? ""; return e;
                case SerializedPropertyType.Hash128:
                    e.Kind = PropKind.String; e.Str = p.hash128Value.ToString(); return e;
                case SerializedPropertyType.Color:
                    var c = p.colorValue; return Floats(e, c.r, c.g, c.b, c.a);
                case SerializedPropertyType.Vector2:
                    var v2 = p.vector2Value; return Floats(e, v2.x, v2.y);
                case SerializedPropertyType.Vector3:
                    var v3 = p.vector3Value; return Floats(e, v3.x, v3.y, v3.z);
                case SerializedPropertyType.Vector4:
                    var v4 = p.vector4Value; return Floats(e, v4.x, v4.y, v4.z, v4.w);
                case SerializedPropertyType.Quaternion:
                    var q = p.quaternionValue; return Floats(e, q.x, q.y, q.z, q.w);
                case SerializedPropertyType.Rect:
                    var r = p.rectValue; return Floats(e, r.x, r.y, r.width, r.height);
                case SerializedPropertyType.Bounds:
                    var b = p.boundsValue; return Floats(e, b.center.x, b.center.y, b.center.z, b.size.x, b.size.y, b.size.z);
                case SerializedPropertyType.Vector2Int:
                    var i2 = p.vector2IntValue; return Ints(e, i2.x, i2.y);
                case SerializedPropertyType.Vector3Int:
                    var i3 = p.vector3IntValue; return Ints(e, i3.x, i3.y, i3.z);
                case SerializedPropertyType.RectInt:
                    var ri = p.rectIntValue; return Ints(e, ri.x, ri.y, ri.width, ri.height);
                case SerializedPropertyType.BoundsInt:
                    var bi = p.boundsIntValue; return Ints(e, bi.position.x, bi.position.y, bi.position.z, bi.size.x, bi.size.y, bi.size.z);
                case SerializedPropertyType.ObjectReference:
                    return EncodeReference(e, p.objectReferenceValue);
                case SerializedPropertyType.Generic:
                    descend = p.hasChildren;
                    return null;
                default:
                    // AnimationCurve, Gradient, managed references, exposed references, fixed buffers: not synced yet.
                    if (warnedTypes.Add(p.propertyType.ToString()))
                        Debug.LogWarning($"CoSync: {p.propertyType} properties (e.g. {p.serializedObject.targetObject.GetType().Name}.{p.propertyPath}) are not synced yet.");
                    return null;
            }
        }

        static PropEntry Floats(PropEntry e, params float[] values)
        {
            e.Kind = PropKind.Floats;
            e.Floats = values;
            return e;
        }

        static PropEntry Ints(PropEntry e, params int[] values)
        {
            e.Kind = PropKind.Ints;
            e.Ints = values;
            return e;
        }

        static PropEntry EncodeReference(PropEntry e, Object o)
        {
            e.Kind = PropKind.ObjRef;
            if (o == null)
            {
                e.RefKind = RefKind.None;
                return e;
            }
            if (EditorUtility.IsPersistent(o) && AssetDatabase.TryGetGUIDAndLocalFileIdentifier(o, out string assetGuid, out long fileId))
            {
                e.RefKind = RefKind.Asset;
                e.RefGuid = assetGuid;
                e.RefFileId = fileId;
                return e;
            }
            if (o is GameObject go && SyncIds.IsSyncable(go))
            {
                e.RefKind = RefKind.SceneObject;
                e.RefGuid = SyncIds.Get(go);
                e.RefComponent = GameObjectKey;
                return e;
            }
            if (o is Component comp && SyncIds.IsSyncable(comp.gameObject))
            {
                e.RefKind = RefKind.SceneObject;
                e.RefGuid = SyncIds.Get(comp.gameObject);
                e.RefComponent = ComponentKey(comp);
                return e;
            }
            return null; // e.g. a mesh generated in memory: nothing another machine could resolve
        }

        // ---------- Writing ----------

        public static void ApplyAll(Object target, List<PropEntry> entries)
        {
            using (var so = new SerializedObject(target))
            {
                foreach (var e in entries)
                {
                    var p = so.FindProperty(e.Path);
                    if (p == null) continue;
                    try { Decode(p, e); }
                    catch (Exception ex) { Debug.LogWarning($"CoSync: could not set {target.GetType().Name}.{e.Path}: {ex.Message}"); }
                }
                so.ApplyModifiedPropertiesWithoutUndo();
            }
        }

        static void Decode(SerializedProperty p, PropEntry e)
        {
            var f = e.Floats;
            var i = e.Ints;
            switch (p.propertyType)
            {
                case SerializedPropertyType.Integer: p.longValue = e.Int; break;
                case SerializedPropertyType.Boolean: p.boolValue = e.Int != 0; break;
                case SerializedPropertyType.Enum:
                case SerializedPropertyType.LayerMask:
                case SerializedPropertyType.ArraySize:
                case SerializedPropertyType.Character:
                    p.intValue = (int)e.Int; break;
                case SerializedPropertyType.Float: p.doubleValue = e.Float; break;
                case SerializedPropertyType.String: p.stringValue = e.Str; break;
                case SerializedPropertyType.Hash128: p.hash128Value = Hash128.Parse(e.Str); break;
                case SerializedPropertyType.Color: p.colorValue = new Color(f[0], f[1], f[2], f[3]); break;
                case SerializedPropertyType.Vector2: p.vector2Value = new Vector2(f[0], f[1]); break;
                case SerializedPropertyType.Vector3: p.vector3Value = new Vector3(f[0], f[1], f[2]); break;
                case SerializedPropertyType.Vector4: p.vector4Value = new Vector4(f[0], f[1], f[2], f[3]); break;
                case SerializedPropertyType.Quaternion: p.quaternionValue = new Quaternion(f[0], f[1], f[2], f[3]); break;
                case SerializedPropertyType.Rect: p.rectValue = new Rect(f[0], f[1], f[2], f[3]); break;
                case SerializedPropertyType.Bounds: p.boundsValue = new Bounds(new Vector3(f[0], f[1], f[2]), new Vector3(f[3], f[4], f[5])); break;
                case SerializedPropertyType.Vector2Int: p.vector2IntValue = new Vector2Int(i[0], i[1]); break;
                case SerializedPropertyType.Vector3Int: p.vector3IntValue = new Vector3Int(i[0], i[1], i[2]); break;
                case SerializedPropertyType.RectInt: p.rectIntValue = new RectInt(i[0], i[1], i[2], i[3]); break;
                case SerializedPropertyType.BoundsInt: p.boundsIntValue = new BoundsInt(new Vector3Int(i[0], i[1], i[2]), new Vector3Int(i[3], i[4], i[5])); break;
                case SerializedPropertyType.ObjectReference:
                    if (TryResolve(e, out var obj)) p.objectReferenceValue = obj;
                    break;
            }
        }

        static bool TryResolve(PropEntry e, out Object obj)
        {
            obj = null;
            switch (e.RefKind)
            {
                case RefKind.None:
                    return true;
                case RefKind.Asset:
                    obj = LoadAsset(e.RefGuid, e.RefFileId);
                    return obj != null;
                case RefKind.SceneObject:
                    var go = SyncIds.Find(e.RefGuid);
                    if (go == null) return false;
                    obj = Target(go, e.RefComponent);
                    return obj != null;
                default:
                    return false;
            }
        }

        public static Object LoadAsset(string guid, long fileId)
        {
            if (assetCache.TryGetValue((guid, fileId), out var cached) && cached != null) return cached;
            var path = AssetDatabase.GUIDToAssetPath(guid);
            if (string.IsNullOrEmpty(path)) return null;

            Object found = null;
            var main = AssetDatabase.LoadMainAssetAtPath(path);
            if (main != null && AssetDatabase.TryGetGUIDAndLocalFileIdentifier(main, out string _, out long mainId) && mainId == fileId)
            {
                found = main;
            }
            else
            {
                foreach (var o in AssetDatabase.LoadAllAssetsAtPath(path))
                {
                    if (o != null && AssetDatabase.TryGetGUIDAndLocalFileIdentifier(o, out string _, out long id) && id == fileId)
                    {
                        found = o;
                        break;
                    }
                }
            }
            if (found != null) assetCache[(guid, fileId)] = found;
            return found;
        }

        // ---------- Comparing ----------

        public static bool Same(PropEntry a, PropEntry b)
        {
            if (a.Kind != b.Kind) return false;
            switch (a.Kind)
            {
                case PropKind.Int: return a.Int == b.Int;
                case PropKind.Float: return a.Float.Equals(b.Float);
                case PropKind.String: return a.Str == b.Str;
                case PropKind.Floats: return SameArray(a.Floats, b.Floats);
                case PropKind.Ints: return SameArray(a.Ints, b.Ints);
                case PropKind.ObjRef:
                    return a.RefKind == b.RefKind && a.RefGuid == b.RefGuid && a.RefFileId == b.RefFileId && a.RefComponent == b.RefComponent;
                default: return false;
            }
        }

        static bool SameArray<T>(T[] a, T[] b)
        {
            if (a.Length != b.Length) return false;
            var cmp = EqualityComparer<T>.Default;
            for (int i = 0; i < a.Length; i++)
            {
                if (!cmp.Equals(a[i], b[i])) return false;
            }
            return true;
        }
    }
}
