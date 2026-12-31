# CoSync

Real-time collaboration for the Unity 6 Editor: 2-5 people in the same project at once, seeing each other in the Scene view, with objects, scripts, assets and settings syncing live through a server you host yourself.

> **Early version.** Keep a backup or a Git commit of your project before connecting it. CoSync has no rollback yet.

## Quick start

**One person hosts the server. Everyone, host included, installs the Unity package.**

### 1. Host: run the server (Windows)

1. Download `CoSync-Server-win-x64.zip` from the [latest release](https://github.com/devvmonks-glitch/CoSync/releases/latest) and unzip it somewhere permanent. Nothing else needs installing.
2. Open PowerShell in that folder and add each teammate. Each command prints a token once; send it to that person privately.
   ```powershell
   .\CoSync.Server.exe add-user Alice
   ```
3. Start the server and leave it running:
   ```powershell
   .\CoSync.Server.exe
   ```
   It prints a **fingerprint** (`AB:12:...`). Send that to everyone. `.\CoSync.Server.exe fingerprint` prints it again.
4. If Windows Firewall asks, allow it. Otherwise, run this in PowerShell as administrator:
   ```powershell
   New-NetFirewallRule -DisplayName "CoSync" -Direction Inbound -Protocol TCP -LocalPort 27460 -Action Allow
   ```

Always start it from the same folder: users, the certificate and the synced files are in its `data` folder. Keep that folder private and back it up.

### 2. Make the server reachable (pick one)

| How | What to do | Teammates' server address |
|---|---|---|
| **Radmin VPN** (or a similar VPN) | Everyone joins the same Radmin network. No port forwarding. | `wss://<host's Radmin IP>:27460/ws` |
| **Port forwarding** | Forward **TCP** 27460 on the host's router to the host's PC. UDP isn't used. | `wss://<host's public IP>:27460/ws` |
| **Same network** | Nothing. | `wss://<host's local IP>:27460/ws` |
| **Tailscale + Docker** | See [Docker](#docker). | `wss://cosync.<your-tailnet>.ts.net/ws` |

The host connects to `wss://127.0.0.1:27460/ws`. A VPN is the safer choice, because a forwarded port can be reached by anyone on the internet.

### 3. Everyone: install the Unity package

You need Unity 6 (6000.0 or newer) and [Git](https://git-scm.com/downloads). Everyone should use the same Unity version.

1. In Unity, open **Window > Package Manager > + > Install package from git URL** and paste:
   ```
   https://github.com/devvmonks-glitch/CoSync.git?path=/UnityPackage#v0.3.0
   ```
2. Open **Window > CoSync**, then enter the server address, the fingerprint and your token.
3. Click **Connect**. **The host connects first**, from the real project, which uploads it. Teammates then create a new Unity project, delete everything inside its `Assets` folder, connect, and download everything.

Don't connect an unrelated project: its files would be uploaded and mixed in with the team's.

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
- The server makes its own TLS certificate on first start, and the Unity package accepts it only if it matches the fingerprint you entered. Get the fingerprint from the host directly. The certificate's private key is in `data/tls`.
- The server refuses to listen on plain `http://` except on the local machine, and the window warns when you use plain `ws://` to another one.
- Tokens are kept in plain text in `UserSettings/CoSync.json` on the dev's machine. GitHub/Google sign-in replaces tokens in milestone 5.
- File transfers (`/files/...`) need the same access token as a Bearer header. The server checks every uploaded chunk against its hash.
- Both sides accept only relative paths under `Assets/`, `ProjectSettings/` and `Packages/`: no `..`, drive letters, backslashes or reserved Windows names. A broken or malicious peer can't write outside the project.
- Project files are stored unencrypted on the server and on each machine. The encrypted cache and remote wipe arrive in milestone 5.
