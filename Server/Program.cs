using CoSync.Server;

// Users (name + token hash) live in DATA_DIR/users.json and files in DATA_DIR/files, so both survive container rebuilds.
var cliDataDir = Path.GetFullPath(Environment.GetEnvironmentVariable("COSYNC_DATA") ?? "data");
if (UserAdmin.TryRun(args, Path.Combine(cliDataDir, "users.json"))) return;
if (args is ["fingerprint"])
{
    using var cert = ServerTls.LoadOrCreate(cliDataDir, out _);
    Console.WriteLine(ServerTls.Pretty(ServerTls.Fingerprint(cert)));
    return;
}

try
{
    ServerHost.Build(args).App.Run();
}
catch (ServerHost.InsecureUrlException e)
{
    Console.Error.WriteLine(e.Message);
    Environment.ExitCode = 1;
}

public partial class Program;
