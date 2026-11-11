#nullable disable
// Shared between the Unity package and the server (linked into CoSync.Server.csproj).
// Scene sync: idempotent operations on objects identified by stable GUIDs, plus object locks.
using System.Collections.Generic;
using System.IO;

namespace CoSync.Protocol
{
    public enum PropKind : byte
    {
        Int = 1,     // ints, bools, enums, layer masks, array sizes, chars
        Float = 2,
        String = 3,
        Floats = 4,  // vectors, quaternions, colors, rects, bounds
        Ints = 5,    // Vector2Int/3Int, RectInt, BoundsInt
        ObjRef = 6,
    }

    public enum RefKind : byte
    {
        None = 0,
        Asset = 1,        // AssetGuid + FileId
        SceneObject = 2,  // ObjectGuid + ComponentKey ("" = the GameObject itself)
    }

    /// <summary>One serialized property leaf, addressed by Unity's propertyPath.</summary>
    public sealed class PropEntry
    {
        public string Path = "";
        public PropKind Kind;
        public long Int;
        public double Float;
        public string Str = "";
        public float[] Floats;
        public int[] Ints;
        public RefKind RefKind;
        public string RefGuid = "";   // asset GUID or object GUID
        public long RefFileId;
        public string RefComponent = "";

        internal void Write(BinaryWriter w)
        {
            w.Write(Path);
            w.Write((byte)Kind);
            switch (Kind)
            {
                case PropKind.Int: w.Write(Int); break;
                case PropKind.Float: w.Write(Float); break;
                case PropKind.String: w.Write(Str); break;
                case PropKind.Floats:
                    w.Write((byte)Floats.Length);
                    foreach (var f in Floats) w.Write(f);
                    break;
                case PropKind.Ints:
                    w.Write((byte)Ints.Length);
                    foreach (var i in Ints) w.Write(i);
                    break;
                case PropKind.ObjRef:
                    w.Write((byte)RefKind);
                    w.Write(RefGuid);
                    w.Write(RefFileId);
                    w.Write(RefComponent);
                    break;
            }
        }

        internal static PropEntry Read(BinaryReader r)
        {
            var e = new PropEntry { Path = Wire.ReadString(r, 1024), Kind = (PropKind)r.ReadByte() };
            switch (e.Kind)
            {
                case PropKind.Int: e.Int = r.ReadInt64(); break;
                case PropKind.Float: e.Float = r.ReadDouble(); break;
                case PropKind.String: e.Str = Wire.ReadString(r, 256 * 1024); break;
                case PropKind.Floats:
                    e.Floats = new float[Wire.ReadSmallCount(r, 16)];
                    for (int i = 0; i < e.Floats.Length; i++) e.Floats[i] = r.ReadSingle();
                    break;
                case PropKind.Ints:
                    e.Ints = new int[Wire.ReadSmallCount(r, 16)];
                    for (int i = 0; i < e.Ints.Length; i++) e.Ints[i] = r.ReadInt32();
                    break;
                case PropKind.ObjRef:
                    e.RefKind = (RefKind)r.ReadByte();
                    if (e.RefKind > RefKind.SceneObject) throw new InvalidDataException("Bad reference kind");
                    e.RefGuid = Wire.ReadString(r, ProtocolInfo.MaxGuidChars);
                    e.RefFileId = r.ReadInt64();
                    e.RefComponent = Wire.ReadString(r, 512);
                    break;
                default:
                    throw new InvalidDataException("Bad property kind " + (byte)e.Kind);
            }
            return e;
        }

        internal static void WriteList(BinaryWriter w, List<PropEntry> list)
        {
            w.Write(list.Count);
            foreach (var p in list) p.Write(w);
        }

        internal static List<PropEntry> ReadList(BinaryReader r)
        {
            int n = Wire.ReadCount(r, 100000);
            var list = new List<PropEntry>(n);
            for (int i = 0; i < n; i++) list.Add(Read(r));
            return list;
        }
    }

    public sealed class ComponentState
    {
        /// <summary>"Namespace.Type#index" (index among components of that type), or "GameObject".</summary>
        public string Key = "";
        /// <summary>"Namespace.Type, Assembly"; empty for the GameObject entry.</summary>
        public string TypeName = "";
        public List<PropEntry> Props = new List<PropEntry>();
    }

    /// <summary>Full state of one GameObject, used to create or reconcile it.</summary>
    public sealed class ObjectState
    {
        public string Guid = "";
        public string ParentGuid = "";   // "" = scene root
        public int SiblingIndex;
        /// <summary>Set when this object is the outermost root of a prefab instance.</summary>
        public string PrefabAssetGuid = "";
        public long PrefabFileId;
        public List<ComponentState> Components = new List<ComponentState>();
    }

    public enum OpKind : byte
    {
        Upsert = 1,        // State
        Destroy = 2,       // ObjectGuid
        SetParent = 3,     // ObjectGuid, ParentGuid, SiblingIndex
        SetProperties = 4, // ObjectGuid, ComponentKey, Props
        SetComponents = 5, // ObjectGuid, ComponentKeys + TypeNames (complete, in order)
    }

    public sealed class SceneOp
    {
        public OpKind Kind;
        public string ObjectGuid = "";
        public ObjectState State;
        public string ParentGuid = "";
        public int SiblingIndex;
        public string ComponentKey = "";
        public List<PropEntry> Props = new List<PropEntry>();
        public List<string> ComponentKeys = new List<string>();
        public List<string> TypeNames = new List<string>();

        internal void Write(BinaryWriter w)
        {
            w.Write((byte)Kind);
            w.Write(ObjectGuid);
            switch (Kind)
            {
                case OpKind.Upsert:
                    w.Write(State.ParentGuid);
                    w.Write(State.SiblingIndex);
                    w.Write(State.PrefabAssetGuid);
                    w.Write(State.PrefabFileId);
                    w.Write(State.Components.Count);
                    foreach (var c in State.Components)
                    {
                        w.Write(c.Key);
                        w.Write(c.TypeName);
                        PropEntry.WriteList(w, c.Props);
                    }
                    break;
                case OpKind.Destroy:
                    break;
                case OpKind.SetParent:
                    w.Write(ParentGuid);
                    w.Write(SiblingIndex);
                    break;
                case OpKind.SetProperties:
                    w.Write(ComponentKey);
                    PropEntry.WriteList(w, Props);
                    break;
                case OpKind.SetComponents:
                    w.Write(ComponentKeys.Count);
                    for (int i = 0; i < ComponentKeys.Count; i++)
                    {
                        w.Write(ComponentKeys[i]);
                        w.Write(TypeNames[i]);
                    }
                    break;
            }
        }

        internal static SceneOp Read(BinaryReader r)
        {
            var op = new SceneOp { Kind = (OpKind)r.ReadByte(), ObjectGuid = Wire.ReadString(r, ProtocolInfo.MaxGuidChars) };
            switch (op.Kind)
            {
                case OpKind.Upsert:
                    var s = new ObjectState
                    {
                        Guid = op.ObjectGuid,
                        ParentGuid = Wire.ReadString(r, ProtocolInfo.MaxGuidChars),
                        SiblingIndex = r.ReadInt32(),
                        PrefabAssetGuid = Wire.ReadString(r, ProtocolInfo.MaxGuidChars),
                        PrefabFileId = r.ReadInt64(),
                    };
                    int n = Wire.ReadCount(r, 512);
                    for (int i = 0; i < n; i++)
                    {
                        s.Components.Add(new ComponentState
                        {
                            Key = Wire.ReadString(r, 512),
                            TypeName = Wire.ReadString(r, 512),
                            Props = PropEntry.ReadList(r),
                        });
                    }
                    op.State = s;
                    break;
                case OpKind.Destroy:
                    break;
                case OpKind.SetParent:
                    op.ParentGuid = Wire.ReadString(r, ProtocolInfo.MaxGuidChars);
                    op.SiblingIndex = r.ReadInt32();
                    break;
                case OpKind.SetProperties:
                    op.ComponentKey = Wire.ReadString(r, 512);
                    op.Props = PropEntry.ReadList(r);
                    break;
                case OpKind.SetComponents:
                    int c = Wire.ReadCount(r, 512);
                    for (int i = 0; i < c; i++)
                    {
                        op.ComponentKeys.Add(Wire.ReadString(r, 512));
                        op.TypeNames.Add(Wire.ReadString(r, 512));
                    }
                    break;
                default:
                    throw new InvalidDataException("Bad op kind " + (byte)op.Kind);
            }
            if (op.ObjectGuid.Length == 0) throw new InvalidDataException("Op without object id");
            return op;
        }
    }

    /// <summary>
    /// Client → server: a batch of ops for one scene. Server → client: the same, stamped with Seq and UserId.
    /// Seq is global and increasing; clients remember the last one they've seen per scene.
    /// </summary>
    public sealed class SceneOps : Message
    {
        public override MsgType Type => MsgType.SceneOps;
        public long Seq;
        public int UserId;
        public string SceneGuid = "";
        public List<SceneOp> Ops = new List<SceneOp>();

        internal override void Write(BinaryWriter w)
        {
            w.Write(Seq);
            w.Write(UserId);
            w.Write(SceneGuid);
            w.Write(Ops.Count);
            foreach (var op in Ops) op.Write(w);
        }

        internal override void Read(BinaryReader r)
        {
            Seq = r.ReadInt64();
            UserId = r.ReadInt32();
            SceneGuid = Wire.ReadString(r, ProtocolInfo.MaxGuidChars);
            int n = Wire.ReadCount(r, 100000);
            Ops = new List<SceneOp>(n);
            for (int i = 0; i < n; i++) Ops.Add(SceneOp.Read(r));
        }
    }

    public sealed class SceneCursor
    {
        public string SceneGuid = "";
        /// <summary>Send me ops with Seq greater than this.</summary>
        public long FromSeq;
    }

    /// <summary>Client → server: the complete set of scenes this Editor has open.</summary>
    public sealed class SceneSubscribe : Message
    {
        public override MsgType Type => MsgType.SceneSubscribe;
        public List<SceneCursor> Scenes = new List<SceneCursor>();

        internal override void Write(BinaryWriter w)
        {
            w.Write(Scenes.Count);
            foreach (var s in Scenes)
            {
                w.Write(s.SceneGuid);
                w.Write(s.FromSeq);
            }
        }

        internal override void Read(BinaryReader r)
        {
            int n = Wire.ReadCount(r, 256);
            Scenes = new List<SceneCursor>(n);
            for (int i = 0; i < n; i++)
                Scenes.Add(new SceneCursor { SceneGuid = Wire.ReadString(r, ProtocolInfo.MaxGuidChars), FromSeq = r.ReadInt64() });
        }
    }

    /// <summary>Server → client: the backlog for a newly subscribed scene has been sent; Seq is the latest op.</summary>
    public sealed class SceneSynced : Message
    {
        public override MsgType Type => MsgType.SceneSynced;
        public string SceneGuid = "";
        public long Seq;

        internal override void Write(BinaryWriter w)
        {
            w.Write(SceneGuid);
            w.Write(Seq);
        }

        internal override void Read(BinaryReader r)
        {
            SceneGuid = Wire.ReadString(r, ProtocolInfo.MaxGuidChars);
            Seq = r.ReadInt64();
        }
    }

    /// <summary>Server → client: a SceneOps batch was refused because it touched objects locked by someone else.</summary>
    public sealed class OpRejected : Message
    {
        public override MsgType Type => MsgType.OpRejected;
        public string SceneGuid = "";
        public List<string> ObjectGuids = new List<string>();
        public string Text = "";

        internal override void Write(BinaryWriter w)
        {
            w.Write(SceneGuid);
            Wire.WriteStrings(w, ObjectGuids);
            w.Write(Text);
        }

        internal override void Read(BinaryReader r)
        {
            SceneGuid = Wire.ReadString(r, ProtocolInfo.MaxGuidChars);
            ObjectGuids = Wire.ReadStrings(r, ProtocolInfo.MaxLocks, ProtocolInfo.MaxGuidChars);
            Text = Wire.ReadString(r, 512);
        }
    }

    /// <summary>Client → server: the complete set of objects this Editor wants locked (its selection).</summary>
    public sealed class LockRequest : Message
    {
        public override MsgType Type => MsgType.LockRequest;
        public List<string> ObjectGuids = new List<string>();

        internal override void Write(BinaryWriter w) => Wire.WriteStrings(w, ObjectGuids);
        internal override void Read(BinaryReader r) => ObjectGuids = Wire.ReadStrings(r, ProtocolInfo.MaxLocks, ProtocolInfo.MaxGuidChars);
    }

    /// <summary>Server → everyone: the complete set of objects a user now holds locked.</summary>
    public sealed class LocksChanged : Message
    {
        public override MsgType Type => MsgType.LocksChanged;
        public int UserId;
        public List<string> ObjectGuids = new List<string>();

        internal override void Write(BinaryWriter w)
        {
            w.Write(UserId);
            Wire.WriteStrings(w, ObjectGuids);
        }

        internal override void Read(BinaryReader r)
        {
            UserId = r.ReadInt32();
            ObjectGuids = Wire.ReadStrings(r, ProtocolInfo.MaxLocks, ProtocolInfo.MaxGuidChars);
        }
    }
}
