namespace CoSync.Server;

/// <summary>Builds the server. Used by the command-line server (Program.cs) and by the CoSync Host app.</summary>
public static class ServerHost
{
    public sealed record Instance(WebApplication App, string DataDir, string? Fingerprint);

    /// <summary>The configured addresses would send tokens and project files unencrypted.</summary>
    public sealed class InsecureUrlException(string message) : Exception(message);

    /// <param name="dataDir">Overrides the COSYNC_DATA setting.</param>
    public static Instance Build(string[] args, string? dataDir = null, Action<WebApplicationBuilder>? configure = null)
    {
        var builder = WebApplication.CreateBuilder(args);
        configure?.Invoke(builder);
        // Read through configuration (environment variables included) so tests can give each server its own folder.
        dataDir = Path.GetFullPath(dataDir ?? builder.Configuration["COSYNC_DATA"] ?? "data");
        Directory.CreateDirectory(dataDir);

        var urls = builder.Configuration["urls"];
        var insecure = ServerTls.InsecurePublicUrls(urls).ToList();
        if (insecure.Count > 0 && !builder.Configuration.GetValue<bool>("CoSync:AllowInsecureHttp"))
        {
            throw new InsecureUrlException(
                $"Refusing to listen on {string.Join(", ", insecure)}: plain http:// on a public interface sends tokens and project files unencrypted.\n" +
                "Use https:// (CoSync makes its own certificate), bind http:// to 127.0.0.1 behind Tailscale, or set CoSync__AllowInsecureHttp=true if you really mean it.");
        }

        string? fingerprint = null;
        bool created = false;
        // A certificate configured the standard ASP.NET Core way (Kestrel:Certificates:Default) wins over the self-signed one.
        if (ServerTls.UsesHttps(urls) && !builder.Configuration.GetSection("Kestrel:Certificates:Default").GetChildren().Any())
        {
            var certificate = ServerTls.LoadOrCreate(dataDir, out created);
            fingerprint = ServerTls.Fingerprint(certificate);
            builder.WebHost.ConfigureKestrel(k => k.ConfigureHttpsDefaults(h => h.ServerCertificate = certificate));
        }

        var usersFile = Path.Combine(dataDir, "users.json");
        builder.Configuration.AddJsonFile(usersFile, optional: true, reloadOnChange: true);
        builder.Services.Configure<CoSyncOptions>(builder.Configuration.GetSection(CoSyncOptions.Section));
        builder.Services.AddSingleton<TokenAuthenticator>();
        builder.Services.AddSingleton(sp => new FileStore(dataDir, sp.GetRequiredService<ILogger<FileStore>>()));
        builder.Services.AddSingleton<Hub>();

        var app = builder.Build();

        if (!app.Configuration.GetSection($"{CoSyncOptions.Section}:Users").GetChildren().Any())
        {
            app.Logger.LogWarning("No users configured in {UsersFile}. Run 'add-user NAME' to create one.", usersFile);
        }
        if (fingerprint != null)
        {
            app.Logger.LogInformation("{What} TLS certificate {Path}. Paste this fingerprint into each teammate's CoSync window: {Fingerprint}",
                created ? "Created" : "Using", ServerTls.CertificatePath(dataDir), ServerTls.Pretty(fingerprint));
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

        return new Instance(app, dataDir, fingerprint);
    }
}
