using CoSync.Protocol;
using CoSync.Server;

namespace CoSync.Server.Tests;

public class InviteTests
{
    static Invite Sample() => new() { Url = "wss://26.1.2.3:27460/ws", Fingerprint = new string('a', 64), Token = TokenAuthenticator.NewToken() };

    [Fact]
    public void Survives_being_pasted_with_the_message_around_it()
    {
        var invite = Sample();
        Assert.True(Invite.TryParse($"Join me!\r\n1. Do this\r\n\r\n  {invite.Encode()} \r\nthanks", out var parsed));
        Assert.Equal((invite.Url, invite.Fingerprint, invite.Token), (parsed.Url, parsed.Fingerprint, parsed.Token));
    }

    [Fact]
    public void Rejects_cut_off_or_changed_codes()
    {
        var code = Sample().Encode();
        Assert.False(Invite.TryParse(code[..^3], out _));
        Assert.False(Invite.TryParse(code[..20] + (code[20] == 'A' ? 'B' : 'A') + code[21..], out _));
        Assert.False(Invite.TryParse("hello", out _));
        Assert.False(Invite.TryParse(null, out _));
    }

    [Theory]
    [InlineData("http://evil", "", "t")]
    [InlineData("wss://ok/ws", "abc", "t")]
    [InlineData("wss://ok/ws", "", "")]
    public void Rejects_bad_contents(string url, string fingerprint, string token)
    {
        Assert.False(Invite.TryParse(new Invite { Url = url, Fingerprint = fingerprint, Token = token }.Encode(), out _));
    }
}

public class UserAdminTests
{
    [Fact]
    public void Add_renew_and_remove()
    {
        var file = Path.Combine(Path.GetTempPath(), "cosync-users-" + Guid.NewGuid().ToString("N"), "users.json");
        try
        {
            var first = UserAdmin.Add(file, " Alice ");
            Assert.Throws<UserAdmin.UserException>(() => UserAdmin.Add(file, "alice"));
            Assert.Contains(TokenAuthenticator.Hash(first), File.ReadAllText(file));

            var second = UserAdmin.Renew(file, "ALICE");
            Assert.DoesNotContain(TokenAuthenticator.Hash(first), File.ReadAllText(file));
            Assert.Contains(TokenAuthenticator.Hash(second), File.ReadAllText(file));
            Assert.Equal(["Alice"], UserAdmin.List(file));

            UserAdmin.Remove(file, "Alice");
            Assert.Empty(UserAdmin.List(file));
            Assert.Throws<UserAdmin.UserException>(() => UserAdmin.Remove(file, "Alice"));
        }
        finally { Directory.Delete(Path.GetDirectoryName(file)!, true); }
    }
}
