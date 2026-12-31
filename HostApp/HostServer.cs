using System.Collections.Concurrent;
using System.IO;
using System.Text.Json;
using CoSync.Protocol;
using CoSync.Server;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace CoSync.Host;

/// <summary>What the app remembers between runs, in DATA_DIR/host.json.</summary>
public sealed class HostSettings
{
    public int Port { get; set; } = 27460;
    /// <summary>The address teammates use, as a bare IP or name. Empty until one is picked.</summary>
    public string Address { get; set; } = "";
}

/// <summary>Runs the server in this process and manages its users. No UI in here.</summary>
public sealed class HostServer
{
    readonly SemaphoreSlim gate = new(1, 1);
    ServerHost.Instance? running;

    public string DataDir { get; }
    public HostSettings Settings { get; }
    public ConcurrentQueue<string> Activity { get; } = new();
    public bool IsRunning => running != null;

    string UsersFile => Path.Combine(DataDir, "users.json");
    string SettingsFile => Path.Combine(DataDir, "host.json");

    public HostServer(string dataDir)
    {
        DataDir = dataDir;
        Directory.CreateDirectory(dataDir);
        Settings = LoadSettings();
    }

    /// <summary>COSYNC_DATA if set, else a "data" folder next to the app (the command-line server's place), else the user's profile.</summary>
    public static string DefaultDataDir()
    {
        var env = Environment.GetEnvironmentVariable("COSYNC_DATA");
        if (!string.IsNullOrWhiteSpace(env)) return Path.GetFullPath(env);
        var beside = Path.Combine(AppContext.BaseDirectory, "data");
        if (File.Exists(Path.Combine(beside, "users.json"))) return beside;
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CoSync", "data");
    }

    HostSettings LoadSettings()
    {
        try
        {
            if (File.Exists(SettingsFile)) return JsonSerializer.Deserialize<HostSettings>(File.ReadAllText(SettingsFile)) ?? new();
        }
        catch (JsonException) { }
        return new();
    }

    public void SaveSettings() => File.WriteAllText(SettingsFile, JsonSerializer.Serialize(Settings, new JsonSerializerOptions { WriteIndented = true }));

    public async Task StartAsync()
    {
        await gate.WaitAsync();
        try
        {
            if (running != null) return;
            var instance = ServerHost.Build(["--urls", $"https://*:{Settings.Port}"], DataDir, b =>
            {
                b.Logging.ClearProviders();
                b.Logging.AddProvider(new ActivityLog(Activity));
                b.Logging.AddFilter("Microsoft", LogLevel.Warning);
            });
            try { await instance.App.StartAsync(); }
            catch
            {
                await instance.App.DisposeAsync();
                throw;
            }
            running = instance;
        }
        finally { gate.Release(); }
    }

    public async Task StopAsync()
    {
        await gate.WaitAsync();
        try
        {
            if (running == null) return;
            var app = running.App;
            running = null;
            // Open connections would otherwise hold the stop for the full default 30 seconds.
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            try { await app.StopAsync(timeout.Token); } catch (OperationCanceledException) { }
            await app.DisposeAsync();
        }
        finally { gate.Release(); }
    }

    public string Fingerprint
    {
        get
        {
            using var certificate = ServerTls.LoadOrCreate(DataDir, out _);
            return ServerTls.Fingerprint(certificate);
        }
    }

    public List<string> Users() => UserAdmin.List(UsersFile);

    public Dictionary<string, string> Online()
    {
        var hub = running?.App.Services.GetRequiredService<Hub>();
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (hub != null) foreach (var (name, scene) in hub.Online()) result[name] = scene;
        return result;
    }

    /// <returns>The new user's invite. It can't be shown again, because only a hash of the token is kept.</returns>
    public Invite AddUser(string name, bool thisPc)
    {
        var token = UserAdmin.Add(UsersFile, name);
        ApplyUsers();
        return MakeInvite(token, thisPc);
    }

    public Invite RenewInvite(string name, bool thisPc)
    {
        var token = UserAdmin.Renew(UsersFile, name);
        ApplyUsers();
        running?.App.Services.GetRequiredService<Hub>().Kick(name, "The host made you a new invite. Paste it to connect again.");
        return MakeInvite(token, thisPc);
    }

    public void RemoveUser(string name)
    {
        UserAdmin.Remove(UsersFile, name);
        ApplyUsers();
        running?.App.Services.GetRequiredService<Hub>().Kick(name, "The host removed your access.");
    }

    /// <summary>Applies users.json now instead of when the file watcher notices, so a removed user can't slip back in.</summary>
    void ApplyUsers()
    {
        if (running?.App.Configuration is IConfigurationRoot root) root.Reload();
    }

    Invite MakeInvite(string token, bool thisPc) => new()
    {
        Url = UrlFor(thisPc ? "127.0.0.1" : Settings.Address),
        Fingerprint = Fingerprint,
        Token = token,
    };

    public string UrlFor(string address)
    {
        var host = address.Contains(':') && !address.StartsWith('[') ? $"[{address}]" : address;
        return $"wss://{host}:{Settings.Port}/ws";
    }
}

/// <summary>Turns server log lines into the app's activity list.</summary>
sealed class ActivityLog(ConcurrentQueue<string> lines) : ILoggerProvider, ILogger
{
    public ILogger CreateLogger(string categoryName) => this;
    public void Dispose() { }
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel level) => level >= LogLevel.Information;

    public void Log<TState>(LogLevel level, EventId id, TState state, Exception? e, Func<TState, Exception?, string> format)
    {
        var text = format(state, e);
        // Setup hints meant for the command line; the app shows these as controls.
        if (text.StartsWith("No users configured") || text.Contains("TLS certificate")) return;
        if (e != null) text += " (" + e.Message + ")";
        lines.Enqueue($"{DateTime.Now:HH:mm}  {(level >= LogLevel.Warning ? "⚠ " : "")}{text}");
        while (lines.Count > 200) lines.TryDequeue(out _);
    }
}
