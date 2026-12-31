using Microsoft.Extensions.DependencyInjection;
using System.Net.WebSockets;
using CoSync.Protocol;
using CoSync.Server;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

namespace CoSync.Server.Tests;

public sealed class ServerFixture : IDisposable
{
    public const string AliceToken = "alice-test-token";
    public const string BobToken = "bob-test-token";

    readonly string dataDir = Path.Combine(Path.GetTempPath(), "cosync-tests-" + Guid.NewGuid().ToString("N"));
    public WebApplicationFactory<Program> Factory { get; }

    public ServerFixture()
    {
        Directory.CreateDirectory(dataDir);
        File.WriteAllText(Path.Combine(dataDir, "users.json"), $$"""
            { "CoSync": { "Users": [
              { "Name": "Alice", "TokenSha256": "{{TokenAuthenticator.Hash(AliceToken)}}" },
              { "Name": "Bob",   "TokenSha256": "{{TokenAuthenticator.Hash(BobToken)}}" }
            ] } }
            """);
        Factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b => b.UseSetting("COSYNC_DATA", dataDir));
    }

    public async Task<TestClient> ConnectAsync(string token, uint color = 0, int version = ProtocolInfo.Version)
    {
        var ws = await Factory.Server.CreateWebSocketClient().ConnectAsync(new Uri("ws://localhost/ws"), CancellationToken.None);
        var client = new TestClient(ws);
        await client.SendAsync(new Hello { ProtocolVersion = version, Token = token, PreferredColor = color });
        return client;
    }

    public void Dispose()
    {
        Factory.Dispose();
        try { Directory.Delete(dataDir, true); } catch (IOException) { }
    }
}

public sealed class TestClient(WebSocket ws) : IAsyncDisposable
{
    readonly byte[] buffer = new byte[ProtocolInfo.MaxMessageBytes];

    public Task SendAsync(Message message) =>
        ws.SendAsync(Wire.Encode(message), WebSocketMessageType.Binary, true, CancellationToken.None);

    /// <returns>The next message, or null if the server closed the connection.</returns>
    public async Task<Message?> ReceiveAsync(int timeoutMs = 5000)
    {
        using var cts = new CancellationTokenSource(timeoutMs);
        return await Hub.ReceiveAsync(ws, buffer, cts.Token);
    }

    public async Task<T> ReceiveAsync<T>(int timeoutMs = 5000) where T : Message
    {
        var message = await ReceiveAsync(timeoutMs);
        return Assert.IsType<T>(message);
    }

    /// <summary>Skips unrelated messages (e.g. other tests' users leaving) until a matching one arrives.</summary>
    public async Task<T> ReceiveUntilAsync<T>(Func<T, bool>? match = null, int timeoutMs = 5000) where T : Message
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (true)
        {
            var remaining = (int)(deadline - DateTime.UtcNow).TotalMilliseconds;
            if (remaining <= 0) throw new TimeoutException($"No {typeof(T).Name} received");
            var message = await ReceiveAsync(remaining);
            if (message == null) throw new InvalidOperationException($"Connection closed while waiting for {typeof(T).Name}");
            if (message is T t && (match == null || match(t))) return t;
        }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (ws.State == WebSocketState.Open)
                await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", new CancellationTokenSource(2000).Token);
        }
        catch (Exception e) when (e is WebSocketException or OperationCanceledException or IOException) { }
        ws.Dispose();
    }
}

public sealed class HubTests(ServerFixture server) : IClassFixture<ServerFixture>
{
    [Fact]
    public async Task Health_endpoint_responds()
    {
        var response = await server.Factory.CreateClient().GetAsync("/health");
        response.EnsureSuccessStatusCode();
        Assert.Contains("\"ok\"", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Invalid_token_is_rejected_and_closed()
    {
        await using var client = await server.ConnectAsync("not-a-real-token");
        var error = await client.ReceiveAsync<Error>();
        Assert.Equal("unauthorized", error.Code);
        Assert.Null(await client.ReceiveAsync());
    }

    [Fact]
    public async Task Kick_ends_the_session_with_a_reason_the_client_will_not_retry()
    {
        await using var bob = await server.ConnectAsync(ServerFixture.BobToken);
        await bob.ReceiveAsync<Welcome>();
        server.Factory.Services.GetRequiredService<Hub>().Kick("bob", "Removed.");
        Assert.Equal("Removed.", (await bob.ReceiveUntilAsync<Error>(e => e.Code == "unauthorized")).Text);
        Assert.Null(await bob.ReceiveAsync());
    }

    [Fact]
    public async Task Protocol_version_mismatch_is_rejected()
    {
        await using var client = await server.ConnectAsync(ServerFixture.AliceToken, version: 999);
        Assert.Equal("version_mismatch", (await client.ReceiveAsync<Error>()).Code);
    }

    [Fact]
    public async Task Welcome_uses_name_from_token_and_lists_others()
    {
        await using var alice = await server.ConnectAsync(ServerFixture.AliceToken);
        var aliceWelcome = await alice.ReceiveAsync<Welcome>();
        Assert.Equal("Alice", aliceWelcome.YourName);

        await using var bob = await server.ConnectAsync(ServerFixture.BobToken);
        var bobWelcome = await bob.ReceiveAsync<Welcome>();
        Assert.Equal("Bob", bobWelcome.YourName);
        Assert.Contains(bobWelcome.Users, u => u.UserId == aliceWelcome.YourUserId && u.Name == "Alice");

        var joined = await alice.ReceiveUntilAsync<UserJoined>();
        Assert.Equal(bobWelcome.YourUserId, joined.User.UserId);
    }

    [Fact]
    public async Task Relayed_messages_carry_the_real_sender_id()
    {
        await using var alice = await server.ConnectAsync(ServerFixture.AliceToken);
        var aliceId = (await alice.ReceiveAsync<Welcome>()).YourUserId;
        await using var bob = await server.ConnectAsync(ServerFixture.BobToken);
        await bob.ReceiveAsync<Welcome>();
        await alice.ReceiveUntilAsync<UserJoined>();

        await alice.SendAsync(new Presence { UserId = 12345, CameraRotation = new Quat(0, 0, 0, 1), Size = 10 });
        var presence = await bob.ReceiveUntilAsync<Presence>();
        Assert.Equal(aliceId, presence.UserId);

        await alice.SendAsync(new UserStatus { UserId = 12345, SceneGuid = "abc", SceneName = "Level1" });
        var status = await bob.ReceiveUntilAsync<UserStatus>();
        Assert.Equal(aliceId, status.UserId);
        Assert.Equal("Level1", status.SceneName);
    }

    [Fact]
    public async Task Chat_goes_to_everyone_including_sender_with_server_stamped_name()
    {
        await using var alice = await server.ConnectAsync(ServerFixture.AliceToken);
        await alice.ReceiveAsync<Welcome>();
        await using var bob = await server.ConnectAsync(ServerFixture.BobToken);
        await bob.ReceiveAsync<Welcome>();

        await bob.SendAsync(new Chat { Name = "Alice", Text = "  hello team  " });
        var atAlice = await alice.ReceiveUntilAsync<Chat>();
        var atBob = await bob.ReceiveUntilAsync<Chat>();
        Assert.Equal("Bob", atAlice.Name);
        Assert.Equal("hello team", atAlice.Text);
        Assert.Equal(atAlice.TimestampMs, atBob.TimestampMs);
    }

    [Fact]
    public async Task Pings_are_not_echoed_to_the_sender()
    {
        await using var alice = await server.ConnectAsync(ServerFixture.AliceToken);
        await alice.ReceiveAsync<Welcome>();
        await using var bob = await server.ConnectAsync(ServerFixture.BobToken);
        await bob.ReceiveAsync<Welcome>();

        await bob.SendAsync(new Ping { SceneGuid = "abc", Normal = new Vec3(0, 1, 0) });
        await alice.ReceiveUntilAsync<Ping>();

        // Bob's next message must be his own chat line, not his ping coming back.
        await bob.SendAsync(new Chat { Text = "marker" });
        Message? next;
        do next = await bob.ReceiveAsync(); while (next is FileLocksChanged);
        Assert.IsType<Chat>(next);
    }

    [Fact]
    public async Task Late_joiner_gets_existing_camera_poses()
    {
        await using var alice = await server.ConnectAsync(ServerFixture.AliceToken);
        var aliceId = (await alice.ReceiveAsync<Welcome>()).YourUserId;
        await alice.SendAsync(new Presence { CameraPosition = new Vec3(1, 2, 3), CameraRotation = new Quat(0, 0, 0, 1), Size = 5 });
        await Task.Delay(100); // let the server process it

        await using var bob = await server.ConnectAsync(ServerFixture.BobToken);
        await bob.ReceiveAsync<Welcome>();
        var presence = await bob.ReceiveUntilAsync<Presence>(p => p.UserId == aliceId);
        Assert.Equal(2f, presence.CameraPosition.Y);
    }

    [Fact]
    public async Task Reconnecting_replaces_the_old_session()
    {
        await using var first = await server.ConnectAsync(ServerFixture.AliceToken);
        await first.ReceiveAsync<Welcome>();
        await using var second = await server.ConnectAsync(ServerFixture.AliceToken);
        await second.ReceiveAsync<Welcome>();

        var error = await first.ReceiveUntilAsync<Error>();
        Assert.Equal("replaced", error.Code);
    }

    [Fact]
    public async Task Users_get_distinct_colors_even_when_preferring_the_same_one()
    {
        await using var alice = await server.ConnectAsync(ServerFixture.AliceToken, color: 0x123456);
        var a = await alice.ReceiveAsync<Welcome>();
        await using var bob = await server.ConnectAsync(ServerFixture.BobToken, color: 0x123456);
        var b = await bob.ReceiveAsync<Welcome>();

        Assert.Equal(0x123456u, a.YourColor);
        Assert.NotEqual(a.YourColor, b.YourColor);
    }

    [Fact]
    public async Task Server_only_messages_from_a_client_are_a_protocol_violation()
    {
        await using var alice = await server.ConnectAsync(ServerFixture.AliceToken);
        await alice.ReceiveAsync<Welcome>();
        await alice.SendAsync(new UserLeft { UserId = 1 });
        Assert.Equal("protocol", (await alice.ReceiveUntilAsync<Error>()).Code);
    }

    [Fact]
    public async Task Non_finite_camera_pose_is_rejected()
    {
        await using var alice = await server.ConnectAsync(ServerFixture.AliceToken);
        await alice.ReceiveAsync<Welcome>();
        await alice.SendAsync(new Presence { CameraPosition = new Vec3(float.NaN, 0, 0), CameraRotation = new Quat(0, 0, 0, 1) });
        Assert.Equal("protocol", (await alice.ReceiveUntilAsync<Error>()).Code);
    }
}

public sealed class WireTests
{
    [Fact]
    public void Round_trips_a_welcome_with_users_and_chat()
    {
        var original = new Welcome
        {
            YourUserId = 7,
            YourName = "Zoë",
            YourColor = 0xABCDEF,
            Users = { new UserInfo { UserId = 1, Name = "Bob", Color = 1, SceneGuid = "g", SceneName = "Main" } },
            RecentChat = { new Chat { UserId = 1, Name = "Bob", Text = "hi ✋", TimestampMs = 42 } },
        };
        var bytes = Wire.Encode(original);
        var decoded = Assert.IsType<Welcome>(Wire.Decode(bytes, bytes.Length));
        Assert.Equal("Zoë", decoded.YourName);
        Assert.Equal("Main", decoded.Users.Single().SceneName);
        Assert.Equal("hi ✋", decoded.RecentChat.Single().Text);
    }

    [Fact]
    public void Rejects_truncated_and_trailing_data()
    {
        var bytes = Wire.Encode(new Presence { Size = 1 });
        Assert.Throws<InvalidDataException>(() => Wire.Decode(bytes, bytes.Length - 1));
        var padded = bytes.Append((byte)0).ToArray();
        Assert.Throws<InvalidDataException>(() => Wire.Decode(padded, padded.Length));
        Assert.Throws<InvalidDataException>(() => Wire.Decode(new byte[] { 200 }, 1));
    }
}
