#nullable disable
// Shared between the Unity package and the server (linked into CoSync.Server.csproj).
using System;
using System.IO;
using System.Text;

namespace CoSync.Protocol
{
    /// <summary>Binary encoding: one type byte followed by the message's fields.</summary>
    public static class Wire
    {
        public static byte[] Encode(Message message)
        {
            using (var ms = new MemoryStream(64))
            using (var w = new BinaryWriter(ms, Encoding.UTF8))
            {
                w.Write((byte)message.Type);
                message.Write(w);
                w.Flush();
                return ms.ToArray();
            }
        }

        /// <exception cref="InvalidDataException">Malformed, unknown or oversized message.</exception>
        public static Message Decode(byte[] buffer, int count)
        {
            if (count < 1) throw new InvalidDataException("Empty message");
            if (count > ProtocolInfo.MaxMessageBytes) throw new InvalidDataException("Message too large");

            using (var ms = new MemoryStream(buffer, 0, count, false))
            using (var r = new BinaryReader(ms, Encoding.UTF8))
            {
                var message = Create((MsgType)r.ReadByte());
                try
                {
                    message.Read(r);
                }
                catch (EndOfStreamException)
                {
                    throw new InvalidDataException("Truncated " + message.Type);
                }
                if (ms.Position != count) throw new InvalidDataException("Trailing bytes after " + message.Type);
                return message;
            }
        }

        static Message Create(MsgType type)
        {
            switch (type)
            {
                case MsgType.Hello: return new Hello();
                case MsgType.Welcome: return new Welcome();
                case MsgType.Error: return new Error();
                case MsgType.UserJoined: return new UserJoined();
                case MsgType.UserLeft: return new UserLeft();
                case MsgType.UserStatus: return new UserStatus();
                case MsgType.Presence: return new Presence();
                case MsgType.Chat: return new Chat();
                case MsgType.Ping: return new Ping();
                default: throw new InvalidDataException("Unknown message type " + (byte)type);
            }
        }

        public static bool IsFinite(float f) => !float.IsNaN(f) && !float.IsInfinity(f);

        internal static string ReadString(BinaryReader r, int maxChars)
        {
            string s = r.ReadString();
            if (s.Length > maxChars) throw new InvalidDataException("String too long");
            return s;
        }

        internal static int ReadCount(BinaryReader r, int max)
        {
            int n = r.ReadInt32();
            if (n < 0 || n > max) throw new InvalidDataException("Bad element count " + n);
            return n;
        }

        internal static void Write(BinaryWriter w, Vec3 v)
        {
            w.Write(v.X);
            w.Write(v.Y);
            w.Write(v.Z);
        }

        internal static void Write(BinaryWriter w, Quat q)
        {
            w.Write(q.X);
            w.Write(q.Y);
            w.Write(q.Z);
            w.Write(q.W);
        }

        internal static Vec3 ReadVec3(BinaryReader r) => new Vec3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());

        internal static Quat ReadQuat(BinaryReader r) => new Quat(r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
    }
}
