using System.Text.Json;
using System.Text.Json.Nodes;
using CoSync.Protocol;

namespace CoSync.Server;

/// <summary>Command-line user management: <c>add-user NAME</c>, <c>remove-user NAME</c>, <c>list-users</c>.</summary>
public static class UserAdmin
{
    public static bool TryRun(string[] args, string usersFile)
    {
        if (args.Length == 0) return false;
        switch (args[0])
        {
            case "add-user" when args.Length == 2:
                AddUser(usersFile, args[1]);
                return true;
            case "remove-user" when args.Length == 2:
                RemoveUser(usersFile, args[1]);
                return true;
            case "list-users":
                foreach (var name in List(usersFile)) Console.WriteLine(name);
                return true;
            case "add-user" or "remove-user":
                Console.Error.WriteLine($"Usage: {args[0]} NAME");
                Environment.ExitCode = 2;
                return true;
            default:
                return false;
        }
    }

    /// <summary>A problem worth showing to the person managing users, such as a name that is taken.</summary>
    public sealed class UserException(string message, int exitCode = 1) : Exception(message)
    {
        public int ExitCode => exitCode;
    }

    /// <returns>The new user's access token. Only its hash is stored, so it can't be shown again.</returns>
    public static string Add(string usersFile, string name)
    {
        name = name.Trim();
        if (name.Length == 0 || name.Length > ProtocolInfo.MaxNameChars)
            throw new UserException($"Name must be 1-{ProtocolInfo.MaxNameChars} characters.", 2);

        var users = Load(usersFile);
        if (Find(users, name) != null)
            throw new UserException($"User '{name}' already exists. Remove it first to issue a new token.");

        var token = TokenAuthenticator.NewToken();
        users.Add(new JsonObject { ["Name"] = name, ["TokenSha256"] = TokenAuthenticator.Hash(token) });
        Save(usersFile, users);
        return token;
    }

    /// <summary>Gives an existing user a new token. The old one stops working.</summary>
    public static string Renew(string usersFile, string name)
    {
        var users = Load(usersFile);
        var user = Find(users, name) ?? throw new UserException($"No user named '{name}'.");
        var token = TokenAuthenticator.NewToken();
        user["TokenSha256"] = TokenAuthenticator.Hash(token);
        Save(usersFile, users);
        return token;
    }

    public static void Remove(string usersFile, string name)
    {
        var users = Load(usersFile);
        users.Remove(Find(users, name) ?? throw new UserException($"No user named '{name}'."));
        Save(usersFile, users);
    }

    public static List<string> List(string usersFile) =>
        Load(usersFile).Select(u => u!["Name"]?.GetValue<string>() ?? "").Where(n => n.Length > 0).ToList();

    static JsonNode? Find(JsonArray users, string name) =>
        users.FirstOrDefault(u => string.Equals(u!["Name"]?.GetValue<string>(), name.Trim(), StringComparison.OrdinalIgnoreCase));

    static void Run(Action action)
    {
        try { action(); }
        catch (UserException e)
        {
            Console.Error.WriteLine(e.Message);
            Environment.ExitCode = e.ExitCode;
        }
    }

    static void AddUser(string usersFile, string name) => Run(() =>
    {
        var token = Add(usersFile, name);
        Console.WriteLine($"Added '{name.Trim()}'. Give them this access token (it is shown only once):");
        Console.WriteLine();
        Console.WriteLine("  " + token);
        Console.WriteLine();
    });

    static void RemoveUser(string usersFile, string name) => Run(() =>
    {
        Remove(usersFile, name);
        Console.WriteLine($"Removed '{name}'. Their token stops working for new connections immediately.");
    });

    static JsonArray Load(string usersFile)
    {
        if (!File.Exists(usersFile)) return new JsonArray();
        var root = JsonNode.Parse(File.ReadAllText(usersFile));
        return root?[CoSyncOptions.Section]?["Users"]?.AsArray() is { } arr
            ? (JsonArray)arr.DeepClone()
            : new JsonArray();
    }

    static void Save(string usersFile, JsonArray users)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(usersFile))!);
        var root = new JsonObject { [CoSyncOptions.Section] = new JsonObject { ["Users"] = users } };
        var tmp = usersFile + ".tmp";
        File.WriteAllText(tmp, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        File.Move(tmp, usersFile, overwrite: true);
    }
}
