namespace CoSync.Server;

public sealed class CoSyncOptions
{
    public const string Section = "CoSync";

    public List<UserEntry> Users { get; set; } = new();
}

public sealed class UserEntry
{
    public string Name { get; set; } = "";

    /// <summary>Lowercase hex SHA-256 of the user's access token. The token itself is never stored.</summary>
    public string TokenSha256 { get; set; } = "";
}
