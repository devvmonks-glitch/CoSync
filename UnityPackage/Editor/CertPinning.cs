using System;
using System.IO;
using System.Net.Http;
using System.Net.Security;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace CoSync.Editor
{
    /// <summary>
    /// Trusts a self-hosted server's self-signed certificate by its SHA-256 fingerprint (printed by the server on start).
    /// With no fingerprint set, only certificates a certificate authority vouches for are accepted (e.g. Tailscale Serve).
    /// </summary>
    internal static class CertPinning
    {
        /// <summary>Keeps only hex digits, lowercased, so "AB:12 cd" and "ab12cd" compare equal.</summary>
        public static string Normalize(string fingerprint)
        {
            var sb = new StringBuilder(64);
            foreach (var ch in fingerprint ?? "")
            {
                if (Uri.IsHexDigit(ch)) sb.Append(char.ToLowerInvariant(ch));
            }
            return sb.ToString();
        }

        public static bool IsValidPin(string fingerprint) => Normalize(fingerprint).Length == 64;

        public static string Fingerprint(X509Certificate certificate)
        {
            using (var sha = SHA256.Create())
            {
                var hash = sha.ComputeHash(certificate.GetRawCertData());
                var sb = new StringBuilder(64);
                foreach (var b in hash) sb.Append(b.ToString("x2"));
                return sb.ToString();
            }
        }

        public static bool Check(X509Certificate certificate, SslPolicyErrors errors, string pin)
        {
            pin = Normalize(pin);
            if (pin.Length == 64) return certificate != null && Fingerprint(certificate) == pin;
            return errors == SslPolicyErrors.None;
        }

        public static HttpClientHandler CreateHandler(string pin)
        {
            var handler = new HttpClientHandler();
            if (IsValidPin(pin)) handler.ServerCertificateCustomValidationCallback = (request, cert, chain, errors) => Check(cert, errors, pin);
            return handler;
        }

        /// <summary>
        /// Opens the live connection. Unity's Mono ignores both certificate callbacks for ClientWebSocket (seen in 6000.5
        /// and 6000.6), so a pinned server gets its TLS connection and WebSocket upgrade done here instead.
        /// </summary>
        public static async Task<WebSocket> ConnectAsync(Uri uri, string pin, CancellationToken ct)
        {
            if (uri.Scheme == "wss" && IsValidPin(pin)) return await ConnectPinnedAsync(uri, pin, ct);

            var socket = new ClientWebSocket();
            try
            {
                socket.Options.KeepAliveInterval = KeepAlive;
                await socket.ConnectAsync(uri, ct);
                return socket;
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }

        static readonly TimeSpan KeepAlive = TimeSpan.FromSeconds(15);

        static async Task<WebSocket> ConnectPinnedAsync(Uri uri, string pin, CancellationToken ct)
        {
            var tcp = new TcpClient();
            try
            {
                // Closing the socket is the only way to interrupt these calls on every runtime.
                using (ct.Register(tcp.Close))
                {
                    await tcp.ConnectAsync(uri.DnsSafeHost, uri.Port);
                    tcp.NoDelay = true;
                    var tls = new SslStream(tcp.GetStream(), false, (sender, cert, chain, errors) => Check(cert, errors, pin));
                    await tls.AuthenticateAsClientAsync(uri.DnsSafeHost);
                    await UpgradeAsync(tls, uri);
                    ct.ThrowIfCancellationRequested();
                    return WebSocket.CreateClientWebSocket(tls, null, BufferBytes, BufferBytes, KeepAlive, false,
                        WebSocket.CreateClientBuffer(BufferBytes, BufferBytes));
                }
            }
            catch (Exception)
            {
                tcp.Close();
                ct.ThrowIfCancellationRequested();
                throw;
            }
        }

        const int BufferBytes = 16 * 1024;
        const int MaxResponseHeaderBytes = 16 * 1024;

        /// <summary>The HTTP/1.1 upgrade request of RFC 6455, section 4.1.</summary>
        static async Task UpgradeAsync(Stream stream, Uri uri)
        {
            var nonce = new byte[16];
            using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(nonce);
            var key = Convert.ToBase64String(nonce);
            var request = Encoding.ASCII.GetBytes(
                "GET " + uri.PathAndQuery + " HTTP/1.1\r\nHost: " + uri.Authority +
                "\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Version: 13\r\nSec-WebSocket-Key: " + key + "\r\n\r\n");
            await stream.WriteAsync(request, 0, request.Length);
            await stream.FlushAsync();

            // One byte at a time, so nothing after the headers (the first WebSocket frame) is swallowed.
            var header = new StringBuilder();
            var one = new byte[1];
            while (header.Length < 4 || header.ToString(header.Length - 4, 4) != "\r\n\r\n")
            {
                if (header.Length >= MaxResponseHeaderBytes) throw new IOException("The server's reply was too long.");
                if (await stream.ReadAsync(one, 0, 1) == 0) throw new IOException("The server closed the connection.");
                header.Append((char)one[0]);
            }

            var lines = header.ToString().Split(new[] { "\r\n" }, StringSplitOptions.RemoveEmptyEntries);
            if (!lines[0].StartsWith("HTTP/1.1 101", StringComparison.Ordinal))
                throw new IOException("The server didn't accept the connection (" + lines[0] + "). Check that the address ends in /ws.");

            string accept = null;
            foreach (var line in lines)
            {
                if (line.StartsWith("Sec-WebSocket-Accept:", StringComparison.OrdinalIgnoreCase)) accept = line.Substring(21).Trim();
            }
            using (var sha = SHA1.Create())
            {
                var expected = Convert.ToBase64String(sha.ComputeHash(Encoding.ASCII.GetBytes(key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
                if (accept != expected) throw new IOException("The server's reply isn't a valid WebSocket handshake.");
            }
        }
    }
}
