using CoSync.Server;

// Users (name + token hash) live in DATA_DIR/users.json and files in DATA_DIR/files, so both survive container rebuilds.
if (UserAdmin.TryRun(args, Path.Combine(Path.GetFullPath(Environment.GetEnvironmentVariable("COSYNC_DATA") ?? "data"), "users.json"))) return;

var builder = WebApplication.CreateBuilder(args);
// Read through configuration (environment variables included) so tests can give each server its own folder.
var dataDir = Path.GetFullPath(builder.Configuration["COSYNC_DATA"] ?? "data");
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
