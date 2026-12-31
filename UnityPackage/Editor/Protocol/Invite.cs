#nullable disable
using System;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace CoSync.Protocol
{
    /// <summary>
    /// Everything a teammate needs to connect (server address, certificate fingerprint, access token) as one string to
    /// paste. It contains the token, so it is as secret as a password.
    /// </summary>
    public sealed class Invite
    {
        public const string Prefix = "COSYNC1-";
        const int ChecksumBytes = 4;

        public string Url = "";
        /// <summary>64 lowercase hex digits, or empty for a server with a certificate-authority certificate.</summary>
        public string Fingerprint = "";
        public string Token = "";

        public string Encode()
        {
            var body = Encoding.UTF8.GetBytes(Url + "\n" + Fingerprint + "\n" + Token);
            var data = new byte[body.Length + ChecksumBytes];
            Buffer.BlockCopy(body, 0, data, 0, body.Length);
            Buffer.BlockCopy(Checksum(body, body.Length), 0, data, body.Length, ChecksumBytes);
            return Prefix + Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        }

        /// <summary>Finds an invite anywhere in the text, so pasting the whole message it came in works too.</summary>
        public static bool TryParse(string text, out Invite invite)
        {
            invite = null;
            var match = Regex.Match(text ?? "", Prefix + "([A-Za-z0-9_-]{16,4096})");
            if (!match.Success) return false;

            var s = match.Groups[1].Value.Replace('-', '+').Replace('_', '/');
            byte[] data;
            try { data = Convert.FromBase64String(s.PadRight((s.Length + 3) / 4 * 4, '=')); }
            catch (FormatException) { return false; }

            int length = data.Length - ChecksumBytes;
            if (length <= 0) return false;
            var checksum = Checksum(data, length);
            for (int i = 0; i < ChecksumBytes; i++)
            {
                if (data[length + i] != checksum[i]) return false;
            }

            var parts = Encoding.UTF8.GetString(data, 0, length).Split('\n');
            if (parts.Length != 3 || parts[2].Length == 0) return false;
            if (!Uri.TryCreate(parts[0], UriKind.Absolute, out var uri) || (uri.Scheme != "wss" && uri.Scheme != "ws")) return false;
            if (parts[1].Length != 0 && !Regex.IsMatch(parts[1], "^[0-9a-f]{64}$")) return false;
            invite = new Invite { Url = parts[0], Fingerprint = parts[1], Token = parts[2] };
            return true;
        }

        /// <summary>Catches a code that was cut off or mistyped. It is not a security check.</summary>
        static byte[] Checksum(byte[] data, int length)
        {
            using (var sha = SHA256.Create()) return sha.ComputeHash(data, 0, length);
        }
    }
}
