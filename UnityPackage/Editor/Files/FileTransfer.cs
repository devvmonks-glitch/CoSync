using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using CoSync.Protocol;

namespace CoSync.Editor
{
    /// <summary>The HTTP half of file sync: manifest pages and content-addressed chunks. Safe to use from any thread.</summary>
    internal sealed class FileTransfer : IDisposable
    {
        public const int Parallelism = 4;

        readonly HttpClient http;

        public FileTransfer(Uri baseUri, string token, string pin)
        {
            http = new HttpClient(CertPinning.CreateHandler(pin)) { BaseAddress = baseUri, Timeout = TimeSpan.FromMinutes(5) };
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        /// <summary>ws://host:port/ws → http://host:port/ (and wss → https).</summary>
        public static Uri BaseUriFor(string webSocketUrl)
        {
            var b = new UriBuilder(webSocketUrl);
            b.Scheme = b.Scheme == "wss" ? "https" : "http";
            if (b.Port == 443 && b.Scheme == "https" || b.Port == 80 && b.Scheme == "http") b.Port = -1;
            var path = b.Path.TrimEnd('/');
            if (path.EndsWith("/ws", StringComparison.Ordinal)) path = path.Substring(0, path.Length - 3);
            b.Path = path + "/";
            return b.Uri;
        }

        public async Task<(List<FileEntry> entries, long seq, string storeId)> GetManifestAsync(long since, CancellationToken ct)
        {
            using (var response = await http.GetAsync("files/manifest?since=" + since, HttpCompletionOption.ResponseHeadersRead, ct))
            {
                EnsureOk(response);
                var storeId = response.Headers.TryGetValues("X-CoSync-Store", out var values) ? values.FirstOrDefault() ?? "" : "";
                using (var body = await response.Content.ReadAsStreamAsync())
                using (var buffered = new BufferedStream(body, 1 << 16))
                {
                    var entries = FileWire.DecodeManifest(buffered, out long seq);
                    return (entries, seq, storeId);
                }
            }
        }

        /// <returns>The subset of <paramref name="hashes"/> the server doesn't have.</returns>
        public async Task<HashSet<string>> MissingAsync(IEnumerable<byte[]> hashes, CancellationToken ct)
        {
            var missing = new HashSet<string>();
            var all = hashes.Select(FileWire.Hex).Distinct().ToList();
            for (int start = 0; start < all.Count; start += 50_000)
            {
                var body = new MemoryStream();
                foreach (var hex in all.Skip(start).Take(50_000))
                {
                    FileWire.TryParseHash(hex, out var bytes);
                    body.Write(bytes, 0, bytes.Length);
                }
                using (var response = await http.PostAsync("files/missing", new ByteArrayContent(body.ToArray()), ct))
                {
                    EnsureOk(response);
                    var result = await response.Content.ReadAsByteArrayAsync();
                    for (int i = 0; i + FileLimits.HashBytes <= result.Length; i += FileLimits.HashBytes)
                    {
                        var hash = new byte[FileLimits.HashBytes];
                        Array.Copy(result, i, hash, 0, hash.Length);
                        missing.Add(FileWire.Hex(hash));
                    }
                }
            }
            return missing;
        }

        public async Task PutChunkAsync(byte[] hash, byte[] data, int count, CancellationToken ct)
        {
            using (var content = new ByteArrayContent(data, 0, count))
            using (var response = await http.PutAsync("files/blobs/" + FileWire.Hex(hash), content, ct))
            {
                EnsureOk(response);
            }
        }

        /// <summary>Downloads a chunk into the cache unless it's already there, checking its hash.</summary>
        public async Task<long> FetchChunkAsync(byte[] hash, string cacheDir, CancellationToken ct)
        {
            var hex = FileWire.Hex(hash);
            var target = Path.Combine(cacheDir, hex);
            if (File.Exists(target)) return 0;
            byte[] data;
            using (var response = await http.GetAsync("files/blobs/" + hex, ct))
            {
                EnsureOk(response);
                data = await response.Content.ReadAsByteArrayAsync();
            }
            using (var sha = SHA256.Create())
            {
                if (FileWire.Hex(sha.ComputeHash(data)) != hex) throw new IOException("Downloaded chunk doesn't match its hash.");
            }
            // Short suffix: the cache sits deep in Library/ and Windows paths stop at 260 characters.
            var temp = target + "." + Guid.NewGuid().ToString("N").Substring(0, 6);
            File.WriteAllBytes(temp, data);
            if (File.Exists(target)) File.Delete(temp);
            else File.Move(temp, target);
            return data.Length;
        }

        static void EnsureOk(HttpResponseMessage response)
        {
            if (response.IsSuccessStatusCode) return;
            if ((int)response.StatusCode == 401) throw new UnauthorizedAccessException("The server rejected the access token.");
            throw new IOException($"Server answered {(int)response.StatusCode} {response.ReasonPhrase}");
        }

        public void Dispose() => http.Dispose();
    }
}
