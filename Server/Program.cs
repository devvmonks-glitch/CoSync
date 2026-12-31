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

var builder = WebApplication.CreateBuilder(args);
// Read through configuration (environment variables included) so tests can give each server its own folder.
var dataDir = Path.GetFullPath(builder.Configuration["COSYNC_DATA"] ?? "data");

var urls = builder.Configuration["urls"];
var insecure = ServerTls.InsecurePublicUrls(urls).ToList();
if (insecure.Count > 0 && !builder.Configuration.GetValue<bool>("CoSync:AllowInsecureHttp"))
{
    Console.Error.WriteLine($"Refusing to listen on {string.Join(", ", insecure)}: plain http:// on a public interface sends tokens and project files unencrypted.");
    Console.Error.WriteLine("Use https:// (CoSync makes its own certificate), bind http:// to 127.0.0.1 behind Tailscale, or set CoSync__AllowInsecureHttp=true if you really mean it.");
    Environment.ExitCode = 1;
    return;
}

string? tlsFingerprint = null;
bool tlsCreated = false;
// A certificate configured the standard ASP.NET Core way (Kestrel:Certificates:Default) wins over the self-signed one.
if (ServerTls.UsesHttps(urls) && builder.Configuration.GetSection("Kestrel:Certificates:Default").GetChildren().Any() == false)
{
    var certificate = ServerTls.LoadOrCreate(dataDir, out tlsCreated);
    tlsFingerprint = ServerTls.Fingerprint(certificate);
    builder.WebHost.ConfigureKestrel(k => k.ConfigureHttpsDefaults(h => h.ServerCertificate = certificate));
}
var usersFile = Path.Combine(dataDir, "users.json");
builder.Configuration.AddJsonFile(usersFile, optional: true, reloadOnChange: true);
builder.Services.Configure<CoSyncOptions>(builder.Configuration.GetSection(CoSyncOptions.Section));
builder.Services.AddSingleton<TokenAuthenticator>();
builder.Services.AddSingleton(sp => new FileStore(dataDir, sp.GetRequiredService<ILogger<FileStore>>()));
builder.Services.AddSingleton<Hub>();

var app = builder.Build();

if (app.Configuration.GetSection($"{CoSyncOptions.Section}:Users").GetChildren().Any() == false)
{
    app.Logger.LogWarning("No users configured in {UsersFile}. Run 'add-user NAME' to create one.", usersFile);
}
if (tlsFingerprint != null)
{
    app.Logger.LogInformation("{What} TLS certificate {Path}. Paste this fingerprint into each teammate's CoSync window: {Fingerprint}",
        tlsCreated ? "Created" : "Using", ServerTls.CertificatePath(dataDir), ServerTls.Pretty(tlsFingerprint));
}

app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(15) });

app.MapGet("/health", (Hub hub) => Results.Ok(new { status = "ok", online = hub.SessionCount }));

app.MapFileEndpoints();

app.Map("/ws", async (HttpContext context, Hub hub) =>
{
    if (!context.WebSockets.IsWebSocketRequest)
    {
        context.Response.StatusCode = StatusCodes.Status400BadRequest;
        return;
    }
    using var ws = await context.WebSockets.AcceptWebSocketAsync();
    await hub.RunSessionAsync(ws, context.RequestAborted);
});

app.Run();

public partial class Program;
