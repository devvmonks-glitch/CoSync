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
                foreach (var name in Load(usersFile).Select(u => u!["Name"]?.GetValue<string>())) Console.WriteLine(name);
                return true;
            case "add-user" or "remove-user":
                Console.Error.WriteLine($"Usage: {args[0]} NAME");
                Environment.ExitCode = 2;
                return true;
            default:
                return false;
        }
    }

    static void AddUser(string usersFile, string name)
    {
        name = name.Trim();
        if (name.Length == 0 || name.Length > ProtocolInfo.MaxNameChars)
        {
            Console.Error.WriteLine($"Name must be 1-{ProtocolInfo.MaxNameChars} characters.");
            Environment.ExitCode = 2;
            return;
        }

        var users = Load(usersFile);
        if (users.Any(u => string.Equals(u!["Name"]?.GetValue<string>(), name, StringComparison.OrdinalIgnoreCase)))
        {
            Console.Error.WriteLine($"User '{name}' already exists. Remove it first to issue a new token.");
            Environment.ExitCode = 1;
            return;
        }

        var token = TokenAuthenticator.NewToken();
        users.Add(new JsonObject { ["Name"] = name, ["TokenSha256"] = TokenAuthenticator.Hash(token) });
        Save(usersFile, users);

        Console.WriteLine($"Added '{name}'. Give them this access token (it is shown only once):");
        Console.WriteLine();
        Console.WriteLine("  " + token);
        Console.WriteLine();
    }

    static void RemoveUser(string usersFile, string name)
    {
        var users = Load(usersFile);
        var match = users.FirstOrDefault(u => string.Equals(u!["Name"]?.GetValue<string>(), name, StringComparison.OrdinalIgnoreCase));
        if (match == null)
        {
            Console.Error.WriteLine($"No user named '{name}'.");
            Environment.ExitCode = 1;
            return;
        }
        users.Remove(match);
        Save(usersFile, users);
        Console.WriteLine($"Removed '{name}'. Their token stops working for new connections immediately.");
    }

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
