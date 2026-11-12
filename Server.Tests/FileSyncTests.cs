using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using CoSync.Protocol;
using Microsoft.Extensions.DependencyInjection;

namespace CoSync.Server.Tests;

public sealed class FileSyncTests(ServerFixture server) : IClassFixture<ServerFixture>
{
    static string NewPath(string ext = ".txt") => $"Assets/Test/{Guid.NewGuid():N}{ext}";

    HttpClient Http(string token = ServerFixture.AliceToken)
    {
        var http = server.Factory.CreateClient();
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return http;
    }

    /// <summary>Uploads content as chunks and returns a Put op for it.</summary>
    async Task<FileOp> UploadAsync(string path, byte[] content, string baseHash = "")
    {
        var http = Http();
        var op = new FileOp
        {
            Kind = FileOpKind.Put,
            Path = path,
            BaseHash = baseHash,
            Hash = FileWire.Hex(SHA256.HashData(content)),
            Size = content.Length,
        };
        for (int offset = 0; offset < content.Length; offset += FileLimits.ChunkSize)
        {
            var chunk = content.AsSpan(offset, Math.Min(FileLimits.ChunkSize, content.Length - offset)).ToArray();
            var hash = SHA256.HashData(chunk);
            op.Chunks.Add(hash);
            var response = await http.PutAsync($"/files/blobs/{FileWire.Hex(hash)}", new ByteArrayContent(chunk));
            Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        }
        return op;
    }

    async Task<(TestClient alice, TestClient bob)> ConnectBothAsync()
    {
        var alice = await server.ConnectAsync(ServerFixture.AliceToken);
        await alice.ReceiveAsync<Welcome>();
        var bob = await server.ConnectAsync(ServerFixture.BobToken);
        await bob.ReceiveAsync<Welcome>();
        return (alice, bob);
    }

    static async Task<FileOpResult> CommitAsync(TestClient client, FileOp op)
    {
        int id = Random.Shared.Next();
        await client.SendAsync(new FileCommit { RequestId = id, Ops = { op } });
        return (await client.ReceiveUntilAsync<FileCommitResult>(r => r.RequestId == id)).Results.Single();
    }

    async Task<List<FileEntry>> ManifestAsync(long since = 0)
    {
        var response = await Http().GetAsync($"/files/manifest?since={since}");
        response.EnsureSuccessStatusCode();
        Assert.True(response.Headers.Contains("X-CoSync-Store"));
        return FileWire.DecodeManifest(await response.Content.ReadAsStreamAsync(), out _);
    }

    [Fact]
    public async Task Committed_file_is_broadcast_listed_and_downloadable()
    {
        var (alice, bob) = await ConnectBothAsync();
        await using var _a = alice;
        await using var _b = bob;

        // Two chunks, so chunking and reassembly are both exercised.
        var content = new byte[FileLimits.ChunkSize + 123];
        Random.Shared.NextBytes(content);
        var path = NewPath(".png");
        var op = await UploadAsync(path, content);

        var result = await CommitAsync(alice, op);
        Assert.True(result.Ok, result.Text);

        var changed = await bob.ReceiveUntilAsync<FilesChanged>(c => c.Entries.Any(e => e.Path == path));
        var entry = changed.Entries.Single(e => e.Path == path);
        Assert.Equal("Alice", entry.Author);
        Assert.Equal(op.Hash, entry.Hash);
        Assert.Equal(2, entry.Chunks.Count);

        Assert.Contains(await ManifestAsync(), e => e.Path == path && e.Hash == op.Hash);
        Assert.Contains(await ManifestAsync(entry.Seq - 1), e => e.Path == path);
        Assert.DoesNotContain(await ManifestAsync(entry.Seq), e => e.Path == path);

        var downloaded = new List<byte>();
        foreach (var chunk in entry.Chunks)
            downloaded.AddRange(await Http(ServerFixture.BobToken).GetByteArrayAsync($"/files/blobs/{FileWire.Hex(chunk)}"));
        Assert.Equal(content, downloaded.ToArray());
    }

    [Fact]
    public async Task Missing_reports_only_unknown_chunks()
    {
        var known = await UploadAsync(NewPath(), Encoding.UTF8.GetBytes("known " + Guid.NewGuid()));
        var unknown = SHA256.HashData(Guid.NewGuid().ToByteArray());
        var body = known.Chunks[0].Concat(unknown).ToArray();

        var response = await Http().PostAsync("/files/missing", new ByteArrayContent(body));
        response.EnsureSuccessStatusCode();
        Assert.Equal(unknown, await response.Content.ReadAsByteArrayAsync());
    }

    [Fact]
    public async Task Blob_endpoints_require_a_valid_token_and_matching_content()
    {
        var anonymous = server.Factory.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/files/manifest")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Http("wrong-token").GetAsync("/files/manifest")).StatusCode);

        var lie = FileWire.Hex(SHA256.HashData(new byte[] { 1 }));
        var response = await Http().PutAsync($"/files/blobs/{lie}", new ByteArrayContent(new byte[] { 2 }));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Http().GetAsync($"/files/blobs/{lie}")).StatusCode);
    }

    [Fact]
    public async Task Commit_without_uploaded_chunks_or_with_a_bad_path_is_rejected()
    {
        await using var alice = await server.ConnectAsync(ServerFixture.AliceToken);
        await alice.ReceiveAsync<Welcome>();

        var content = Encoding.UTF8.GetBytes("never uploaded " + Guid.NewGuid());
        var op = new FileOp
        {
            Kind = FileOpKind.Put,
            Path = NewPath(),
            Hash = FileWire.Hex(SHA256.HashData(content)),
            Size = content.Length,
            Chunks = { SHA256.HashData(content) },
        };
        Assert.Equal("missing_chunks", (await CommitAsync(alice, op)).Code);

        foreach (var bad in new[] { "Assets/../secret.txt", "C:/Windows/x.dll", "Library/x.asset", "Assets\\x.cs", "Assets/NUL.txt", "Assets/" })
        {
            var badOp = await UploadAsync(NewPath(), Encoding.UTF8.GetBytes("x"));
            badOp.Path = bad;
            Assert.Equal("invalid", (await CommitAsync(alice, badOp)).Code);
        }
    }

    [Fact]
    public async Task Stale_base_is_a_conflict_except_for_scenes()
    {
        await using var alice = await server.ConnectAsync(ServerFixture.AliceToken);
        await alice.ReceiveAsync<Welcome>();

        var path = NewPath(".cs");
        var v1 = await UploadAsync(path, Encoding.UTF8.GetBytes("class A {}"));
        Assert.True((await CommitAsync(alice, v1)).Ok);

        var v2 = await UploadAsync(path, Encoding.UTF8.GetBytes("class A { int x; }"), baseHash: v1.Hash);
        Assert.True((await CommitAsync(alice, v2)).Ok);

        // Based on v1, but the server is at v2.
        var stale = await UploadAsync(path, Encoding.UTF8.GetBytes("class A { int y; }"), baseHash: v1.Hash);
        Assert.Equal("conflict", (await CommitAsync(alice, stale)).Code);

        var delete = new FileOp { Kind = FileOpKind.Delete, Path = path, BaseHash = v2.Hash };
        Assert.True((await CommitAsync(alice, delete)).Ok);
        var tombstone = (await ManifestAsync(1)).Single(e => e.Path == path);
        Assert.True(tombstone.Deleted);
        Assert.DoesNotContain(await ManifestAsync(), e => e.Path == path);

        var scene = NewPath(".unity");
        Assert.True((await CommitAsync(alice, await UploadAsync(scene, Encoding.UTF8.GetBytes("scene v1")))).Ok);
        Assert.True((await CommitAsync(alice, await UploadAsync(scene, Encoding.UTF8.GetBytes("scene v2"), baseHash: "whatever"))).Ok);
    }

    [Fact]
    public async Task File_locks_block_other_users_and_cover_meta_files()
    {
        var (alice, bob) = await ConnectBothAsync();
        await using var _a = alice;
        await using var _b = bob;
        var path = NewPath(".cs");

        await alice.SendAsync(new FileLockRequest { Claim = { path, NewPath(".unity") } });
        var locked = await bob.ReceiveUntilAsync<FileLocksChanged>(c => c.Locked.Any(l => l.Path == path));
        Assert.Equal("Alice", locked.Locked.Single().Owner); // the scene claim was ignored

        // Bob can neither take the lock nor commit the file or its .meta.
        await bob.SendAsync(new FileLockRequest { Claim = { path } });
        Assert.Equal("locked", (await CommitAsync(bob, new FileOp { Kind = FileOpKind.Delete, Path = path })).Code);
        Assert.Equal("locked", (await CommitAsync(bob, new FileOp { Kind = FileOpKind.Delete, Path = path + ".meta" })).Code);
        Assert.Equal("Alice", server.Factory.Services.GetRequiredService<Hub>().FileLockOwner(path));

        // A late joiner gets the full lock table.
        await using (var bob2 = await server.ConnectAsync(ServerFixture.BobToken))
        {
            await bob2.ReceiveAsync<Welcome>();
            var full = await bob2.ReceiveUntilAsync<FileLocksChanged>(c => c.Full);
            Assert.Contains(full.Locked, l => l.Path == path && l.Owner == "Alice");
        }

        await alice.SendAsync(new FileLockRequest { Release = { path } });
        await alice.ReceiveUntilAsync<FileLocksChanged>(c => c.Released.Contains(path));
        Assert.Null(server.Factory.Services.GetRequiredService<Hub>().FileLockOwner(path));
    }

    [Fact]
    public async Task File_locks_survive_a_reconnect_but_not_a_long_absence()
    {
        var hub = server.Factory.Services.GetRequiredService<Hub>();
        var path = NewPath(".cs");

        var alice = await server.ConnectAsync(ServerFixture.AliceToken);
        await alice.ReceiveAsync<Welcome>();
        await alice.SendAsync(new FileLockRequest { Claim = { path } });
        await alice.ReceiveUntilAsync<FileLocksChanged>(c => c.Locked.Any(l => l.Path == path));
        await alice.DisposeAsync();

        await WaitUntil(() => !hub.IsOnline("Alice"));
        hub.SweepFileLocks(Environment.TickCount64 + 1000);
        Assert.Equal("Alice", hub.FileLockOwner(path)); // still inside the grace period

        hub.SweepFileLocks(Environment.TickCount64 + (long)Hub.FileLockGrace.TotalMilliseconds + 1000);
        Assert.Null(hub.FileLockOwner(path));
    }

    static async Task WaitUntil(Func<bool> condition)
    {
        for (int i = 0; i < 100 && !condition(); i++) await Task.Delay(20);
        Assert.True(condition());
    }

    [Theory]
    [InlineData("Assets/Scripts/Player.cs", true)]
    [InlineData("Assets/Scripts/Player.cs.meta", true)]
    [InlineData("ProjectSettings/TagManager.asset", true)]
    [InlineData("Packages/manifest.json", true)]
    [InlineData("Assets", false)]
    [InlineData("Library/ArtifactDB", false)]
    [InlineData("/Assets/x.cs", false)]
    [InlineData("Assets//x.cs", false)]
    [InlineData("Assets/./x.cs", false)]
    [InlineData("Assets/a/../../x.cs", false)]
    [InlineData("Assets/con.txt", false)]
    [InlineData("Assets/trailing.", false)]
    [InlineData("assets/x.cs", false)]
    public void Path_validation(string path, bool valid) => Assert.Equal(valid, FilePaths.IsValid(path));
}
