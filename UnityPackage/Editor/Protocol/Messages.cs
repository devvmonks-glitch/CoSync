#nullable disable
// Shared between the Unity package and the server (linked into CoSync.Server.csproj).
// Keep this file free of UnityEngine/UnityEditor references and within C# 9.
using System.Collections.Generic;
using System.IO;

namespace CoSync.Protocol
{
    public static class ProtocolInfo
    {
        public const int Version = 3;
        public const int MaxMessageBytes = 1024 * 1024;
        public const int MaxLocks = 4096;
        public const int MaxChatChars = 500;
        public const int MaxNameChars = 64;
        public const int MaxSceneNameChars = 128;
        public const int MaxGuidChars = 64;
    }

    public enum MsgType : byte
    {
        Hello = 1,
        Welcome = 2,
        Error = 3,
        UserJoined = 4,
        UserLeft = 5,
        UserStatus = 6,
        Presence = 7,
        Chat = 8,
        Ping = 9,
        SceneOps = 10,
        SceneSubscribe = 11,
        SceneSynced = 12,
        OpRejected = 13,
        LockRequest = 14,
        LocksChanged = 15,
        FileLockRequest = 16,
        FileLocksChanged = 17,
        FileCommit = 18,
        FileCommitResult = 19,
        FilesChanged = 20,
    }

    public struct Vec3
    {
        public float X, Y, Z;
        public Vec3(float x, float y, float z) { X = x; Y = y; Z = z; }
        public bool IsFinite => Wire.IsFinite(X) && Wire.IsFinite(Y) && Wire.IsFinite(Z);
    }

    public struct Quat
    {
        public float X, Y, Z, W;
        public Quat(float x, float y, float z, float w) { X = x; Y = y; Z = z; W = w; }
        public bool IsFinite => Wire.IsFinite(X) && Wire.IsFinite(Y) && Wire.IsFinite(Z) && Wire.IsFinite(W);
    }

    public abstract class Message
    {
        public abstract MsgType Type { get; }
        internal abstract void Write(BinaryWriter w);
        internal abstract void Read(BinaryReader r);
    }

    public sealed class UserInfo
    {
        public int UserId;
        public string Name = "";
        public uint Color;
        public string SceneGuid = "";
        public string SceneName = "";

        internal void Write(BinaryWriter w)
        {
            w.Write(UserId);
            w.Write(Name);
            w.Write(Color);
            w.Write(SceneGuid);
            w.Write(SceneName);
        }

        internal static UserInfo Read(BinaryReader r)
        {
            return new UserInfo
            {
                UserId = r.ReadInt32(),
                Name = Wire.ReadString(r, ProtocolInfo.MaxNameChars),
                Color = r.ReadUInt32(),
                SceneGuid = Wire.ReadString(r, ProtocolInfo.MaxGuidChars),
                SceneName = Wire.ReadString(r, ProtocolInfo.MaxSceneNameChars),
            };
        }
    }

    /// <summary>Client → server, first message on a connection.</summary>
    public sealed class Hello : Message
    {
        public override MsgType Type => MsgType.Hello;
        public int ProtocolVersion;
        public string Token = "";
        public uint PreferredColor;

        internal override void Write(BinaryWriter w)
        {
            w.Write(ProtocolVersion);
            w.Write(Token);
            w.Write(PreferredColor);
        }

        internal override void Read(BinaryReader r)
        {
            ProtocolVersion = r.ReadInt32();
            Token = Wire.ReadString(r, 256);
            PreferredColor = r.ReadUInt32();
        }
    }

    /// <summary>Server → client after a successful Hello. Users excludes the receiver.</summary>
    public sealed class Welcome : Message
    {
        public override MsgType Type => MsgType.Welcome;
        public int YourUserId;
        public string YourName = "";
        public uint YourColor;
        public List<UserInfo> Users = new List<UserInfo>();
        public List<Chat> RecentChat = new List<Chat>();

        internal override void Write(BinaryWriter w)
        {
            w.Write(YourUserId);
            w.Write(YourName);
            w.Write(YourColor);
            w.Write(Users.Count);
            foreach (var u in Users) u.Write(w);
            w.Write(RecentChat.Count);
            foreach (var c in RecentChat) c.Write(w);
        }

        internal override void Read(BinaryReader r)
        {
            YourUserId = r.ReadInt32();
            YourName = Wire.ReadString(r, ProtocolInfo.MaxNameChars);
            YourColor = r.ReadUInt32();
            int users = Wire.ReadCount(r, 256);
            Users = new List<UserInfo>(users);
            for (int i = 0; i < users; i++) Users.Add(UserInfo.Read(r));
            int chats = Wire.ReadCount(r, 256);
            RecentChat = new List<Chat>(chats);
            for (int i = 0; i < chats; i++)
            {
                var c = new Chat();
                c.Read(r);
                RecentChat.Add(c);
            }
        }
    }

    /// <summary>Server → client. Codes: unauthorized, version_mismatch, bad_hello, protocol, replaced, too_slow.</summary>
    public sealed class Error : Message
    {
        public override MsgType Type => MsgType.Error;
        public string Code = "";
        public string Text = "";

        internal override void Write(BinaryWriter w)
        {
            w.Write(Code);
            w.Write(Text);
        }

        internal override void Read(BinaryReader r)
        {
            Code = Wire.ReadString(r, 64);
            Text = Wire.ReadString(r, 512);
        }
    }

    public sealed class UserJoined : Message
    {
        public override MsgType Type => MsgType.UserJoined;
        public UserInfo User = new UserInfo();

        internal override void Write(BinaryWriter w) => User.Write(w);
        internal override void Read(BinaryReader r) => User = UserInfo.Read(r);
    }

    public sealed class UserLeft : Message
    {
        public override MsgType Type => MsgType.UserLeft;
        public int UserId;

        internal override void Write(BinaryWriter w) => w.Write(UserId);
        internal override void Read(BinaryReader r) => UserId = r.ReadInt32();
    }

    /// <summary>Which scene a user is in. UserId is stamped by the server.</summary>
    public sealed class UserStatus : Message
    {
        public override MsgType Type => MsgType.UserStatus;
        public int UserId;
        public string SceneGuid = "";
        public string SceneName = "";

        internal override void Write(BinaryWriter w)
        {
            w.Write(UserId);
            w.Write(SceneGuid);
            w.Write(SceneName);
        }

        internal override void Read(BinaryReader r)
        {
            UserId = r.ReadInt32();
            SceneGuid = Wire.ReadString(r, ProtocolInfo.MaxGuidChars);
            SceneName = Wire.ReadString(r, ProtocolInfo.MaxSceneNameChars);
        }
    }

    /// <summary>Scene view camera pose. UserId is stamped by the server.</summary>
    public sealed class Presence : Message
    {
        public override MsgType Type => MsgType.Presence;
        public int UserId;
        public Vec3 CameraPosition;
        public Quat CameraRotation;
        public Vec3 Pivot;
        public float Size;
        public bool Orthographic;

        public bool IsFinite => CameraPosition.IsFinite && CameraRotation.IsFinite && Pivot.IsFinite && Wire.IsFinite(Size);

        internal override void Write(BinaryWriter w)
        {
            w.Write(UserId);
            Wire.Write(w, CameraPosition);
            Wire.Write(w, CameraRotation);
            Wire.Write(w, Pivot);
            w.Write(Size);
            w.Write(Orthographic);
        }

        internal override void Read(BinaryReader r)
        {
            UserId = r.ReadInt32();
            CameraPosition = Wire.ReadVec3(r);
            CameraRotation = Wire.ReadQuat(r);
            Pivot = Wire.ReadVec3(r);
            Size = r.ReadSingle();
            Orthographic = r.ReadBoolean();
        }
    }

    /// <summary>Chat line. UserId, Name, Color and TimestampMs are stamped by the server.</summary>
    public sealed class Chat : Message
    {
        public override MsgType Type => MsgType.Chat;
        public int UserId;
        public string Name = "";
        public uint Color;
        public long TimestampMs;
        public string Text = "";

        internal override void Write(BinaryWriter w)
        {
            w.Write(UserId);
            w.Write(Name);
            w.Write(Color);
            w.Write(TimestampMs);
            w.Write(Text);
        }

        internal override void Read(BinaryReader r)
        {
            UserId = r.ReadInt32();
            Name = Wire.ReadString(r, ProtocolInfo.MaxNameChars);
            Color = r.ReadUInt32();
            TimestampMs = r.ReadInt64();
            Text = Wire.ReadString(r, ProtocolInfo.MaxChatChars * 4);
        }
    }

    /// <summary>A ping marker dropped in a scene. UserId is stamped by the server.</summary>
    public sealed class Ping : Message
    {
        public override MsgType Type => MsgType.Ping;
        public int UserId;
        public string SceneGuid = "";
        public Vec3 Position;
        public Vec3 Normal;

        internal override void Write(BinaryWriter w)
        {
            w.Write(UserId);
            w.Write(SceneGuid);
            Wire.Write(w, Position);
            Wire.Write(w, Normal);
        }

        internal override void Read(BinaryReader r)
        {
            UserId = r.ReadInt32();
            SceneGuid = Wire.ReadString(r, ProtocolInfo.MaxGuidChars);
            Position = Wire.ReadVec3(r);
            Normal = Wire.ReadVec3(r);
        }
    }
}
