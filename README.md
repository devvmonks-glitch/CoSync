# CoSync

Real-time collaboration for the Unity 6 Editor: 2-5 people in the same project at once, seeing each other in the Scene view, with objects, scripts, assets and settings syncing live through a server you host yourself.

> **Early version.** Keep a backup or a Git commit of your project before connecting it. CoSync has no rollback yet.

## Quick start

**One person hosts the server. Everyone, host included, installs the Unity package.**

### 1. Host: open CoSync Host

1. Download `CoSync-Host.exe` from the [latest release](https://github.com/devvmonks-glitch/CoSync/releases/latest) and open it. There's nothing to install, and the server starts by itself.
2. If it says Windows Firewall may be blocking teammates, click **Allow**.
3. Check **How do teammates reach you?** It finds Radmin VPN, Tailscale and your local network by itself. A VPN such as Radmin is easiest and safest. For port forwarding, forward **TCP** 27460 on your router to this PC and click **Use my public IP**.
4. Type your own name, leave **This is me** ticked and click **Add**. Your invite is copied.
5. In Unity, [install the package](#2-everyone-install-the-unity-package) in the real project, then open **Window > CoSync** and click **Paste invite**. You connect first, because that uploads the project. Make a backup before you do.
6. Add each teammate. Each time, a ready-to-send message with their invite is copied. Send it privately: an invite works like a password.

Keep the window open while your team works. Lost an invite? Click **New invite** next to the name.

### 2. Everyone: install the Unity package

You need Unity 6 and [Git](https://git-scm.com/downloads). Everyone should use the same Unity version.

In Unity, open **Window > Package Manager > + > Install package from git URL** and paste:

```
https://github.com/devvmonks-glitch/CoSync.git?path=/UnityPackage#v0.4.0
```

### 3. Teammates: join

1. Make a new Unity project, delete everything inside its `Assets` folder, and install the package.
2. Copy the whole message the host sent you.
3. Open **Window > CoSync** and click **Paste invite**. The project downloads.

Don't connect an unrelated project: its files would be uploaded and mixed in with the team's.

### Without the app

`CoSync-Server-win-x64.zip` in the release is the same server for the command line, and [Docker](#docker) works on Linux. Both print a fingerprint and tokens instead of invites. Enter them in Unity under **Window > CoSync > Settings > Advanced**, with `wss://<address>:27460/ws` as the server.

```powershell
.\CoSync.Server.exe add-user Alice
```
```powershell
.\CoSync.Server.exe
```

The app uses the command-line server's `data` folder if it's next to the exe. Otherwise it keeps its data in `%LOCALAPPDATA%\CoSync\data`.
## What it does

**Presence:**
- Teammates appear in your Scene view as colored camera gizmos with name tags (only when you're in the same saved scene).
- **Window ▸ CoSync** shows who is online and which scene they're in. Use **Jump** to move to someone's view, or **Follow** to stay glued to their camera (orbit or scroll to stop).
- Team chat.
- **Shift+G** over the Scene view drops a ping marker that everyone in that scene sees for 5 seconds. You can rebind it under Edit ▸ Shortcuts ▸ CoSync.

**Live scene sync:**

- **What syncs:** creating, deleting, renaming, moving and reparenting objects, adding and removing components, and any serialized field. References to assets and to other scene objects are included.
- **Locks:** selecting an object locks it. Others see it outlined in your color in the Scene view and tagged in the Hierarchy.
  - A property edit someone else makes to your locked object snaps back.
  - A structural edit (add, remove, reparent) to a locked object isn't shared, and the person who made it is told to press Ctrl+Z.
  - The server rejects any change to a locked object that slips through.
- **Play Mode:** changes teammates make while you're in Play Mode are applied when you return to Edit Mode.
- **Late joiners:** the server keeps an op log per scene. Opening a scene replays everything since your last save of it, and every op is safe to replay.

**File sync:**

- **What syncs:** everything under `Assets/` and `ProjectSettings/`, `Packages/manifest.json` and `packages-lock.json`, and packages embedded in the project's `Packages/` folder, `.meta` files included.
  - Packages referenced from elsewhere (registry, git, `file:`) aren't synced. Their entry in the manifest is.
  - Skipped: hidden files, folders ending in `~` (which Unity ignores too), and anything listed in an optional `.cosyncignore` at the project root. Each line there is a path prefix (`Assets/Raw/`) or an extension (`*.psd`), and `#` starts a comment.
- **How it moves:**
  - Files are cut into 4 MB chunks named by their SHA-256. Only chunks the server doesn't already have are uploaded, so renames, copies and re-saves cost almost nothing.
  - Downloads land in `Library/CoSync/chunks` first, so an interrupted download resumes where it stopped: after a crash, a disconnect, or **Pause** in the CoSync window.
  - Each finished file is checked against its hash and swapped into place in one step. Unity then refreshes once per batch.
- **First connect:** the first Editor to connect uploads its project. Everyone else downloads what they're missing, and files that are already identical aren't transferred.
- **Conflicts:** an asset that you and a teammate changed at the same time takes their version, and yours is kept under `CoSyncConflicts/` at the project root, outside `Assets/` so Unity doesn't import it. Scenes are the exception: their content is already shared live, so the last save wins. A scene you have open is never overwritten under you; the newer file is applied when you close it.
- **File locks:**
  - Opening a script or other text asset from Unity, or opening a prefab in Prefab Mode, locks it for you. You can also use **Assets ▸ CoSync ▸ Lock / Release Lock**.
  - On everyone else's machine a locked file is set read-only, so their IDE warns before editing it. It's also greyed out in the Inspector, refused on save, and tagged with your name in the Project window.
  - The server rejects any upload to a file someone else has locked.
  - Locks belong to the user, not the connection, so they survive the reconnect after every script recompile. They're released when you release them, when you leave Prefab Mode, when you've been offline for 90 seconds, or after 4 hours without use.
  - The CoSync window lists your locks with **Release** buttons.
- **Server storage:** chunks are stored in `DATA_DIR/files/blobs`. The file list is an append-only journal in `DATA_DIR/files/manifest.journal`, replayed and compacted on startup, so it survives restarts (unlike the scene op log).

### Known limitations: file sync

- **Project settings** are written to disk, but Unity doesn't reload every settings file while running. Restart Unity after a teammate changes them (the CoSync window says so). If you change the same setting before restarting, Unity's in-memory copy can overwrite theirs.
- **Deleted files can come back:** a teammate who joins with an old copy of the project re-uploads files that were deleted while they were away.
- **Long paths:** keep projects out of deeply nested folders. Unity's file APIs still stop at Windows' 260-character path limit.

### Known limitations: scene sync

- **Background Editors:** a Unity Editor in the background barely updates, so teammates' changes appear when you switch back to it.
- **Not synced yet:** AnimationCurve, Gradient and `[SerializeReference]` fields. A warning is logged once per type.
- **In-memory log:** the server's op log lives in memory and isn't compacted. Restarting the server forgets it; snapshots and history arrive in milestone 4.
- **Diagnostics:** Window ▸ CoSync Diagnostics has **Dump Object Ids** and **Verbose Logging**. To log every op on the server, start it with `Logging__LogLevel__CoSync.Server=Debug`.

## Layout

| Path | What |
|---|---|
| `UnityPackage/` | The Editor package `com.cosync.editor` (Editor-only). `Editor/Protocol/` is the wire protocol, shared with the server. |
| `Server/` | ASP.NET Core (.NET 10) WebSocket server. It compiles the protocol files from `UnityPackage/Editor/Protocol/`. |
| `HostApp/` | The CoSync Host window for Windows (WPF). Runs the server from `Server/` inside the app. |
| `Server.Tests/` | xUnit tests for the hub, file store, locks and wire format (`dotnet test`). |
| `docker/` | Dockerfile + compose files: behind a Tailscale sidecar, or on a published port. |

## Docker

### With Tailscale (reachable only inside your tailnet)

1. In the Tailscale admin console, create an auth key and enable HTTPS certificates for your tailnet (DNS ▸ HTTPS Certificates).
2. Set up the key and start the containers:
   ```bash
   cd docker
   cp .env.example .env
   ```
   Paste the key into `docker/.env`, then:
   ```bash
   docker compose up -d --build
   ```
3. Create a user for each teammate, and send each one their token privately:
   ```bash
   docker compose run --rm cosync add-user Alice
   ```
   `remove-user NAME` revokes a token and `list-users` lists accounts. Removing a user blocks their next connection. It does not kick a session that is already open.
4. Teammates connect to `wss://cosync.<your-tailnet>.ts.net/ws`.

The server has no published ports. It listens on `127.0.0.1:27460` inside the Tailscale container's network, and Tailscale Serve provides HTTPS. Restrict who can reach it with your tailnet ACLs.

Leave **Fingerprint** empty in this setup: Tailscale provides a real certificate.

### On a published port

```bash
cd docker
docker compose -f compose.public.yaml up -d --build
```
```bash
docker compose -f compose.public.yaml run --rm cosync add-user Alice
```
```bash
docker compose -f compose.public.yaml run --rm cosync fingerprint
```

## Run from source

Needs the .NET 10 SDK.
```bash
dotnet run --project Server -- add-user Alice
```
```bash
dotnet run --project Server
```

The server listens on `https://*:27460`, and users are stored in `Server/data/users.json` (token hashes only).

To work on the package itself, clone the repo and point a project's `Packages/manifest.json` at it:

```json
"com.cosync.editor": "file:C:/path/to/CoSync/UnityPackage"
```

CoSync settings are saved per project in `UserSettings/CoSync.json`, which isn't shared.

### Trying it alone on one PC

1. Create two users (for example `Alice` and `Bob`).
2. Make two copies of a test project, each referencing the package, and open both in Unity.
3. Connect copy A with Alice's token and copy B with Bob's.
4. Open the same saved scene in both and orbit the camera in one of them.

## Security notes

- Access tokens are 256-bit random values. The server stores only their SHA-256 hashes and compares them in constant time.
- The server stamps every relayed message with the sender's identity, so clients can't impersonate each other. Messages are size-limited and rate-limited.
- An invite code holds the server address, the certificate fingerprint and that person's access token. It isn't encrypted, so treat it like a password.
- The server makes its own TLS certificate on first start, and the Unity package accepts it only if it matches the fingerprint you entered. Get the fingerprint from the host directly. The certificate's private key is in `data/tls`.
- The server refuses to listen on plain `http://` except on the local machine, and the window warns when you use plain `ws://` to another one.
- Tokens are kept in plain text in `UserSettings/CoSync.json` on the dev's machine. GitHub/Google sign-in replaces tokens in milestone 5.
- File transfers (`/files/...`) need the same access token as a Bearer header. The server checks every uploaded chunk against its hash.
- Both sides accept only relative paths under `Assets/`, `ProjectSettings/` and `Packages/`: no `..`, drive letters, backslashes or reserved Windows names. A broken or malicious peer can't write outside the project.
- Project files are stored unencrypted on the server and on each machine. The encrypted cache and remote wipe arrive in milestone 5.
