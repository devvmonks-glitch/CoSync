# CoSync

Real-time collaboration for the Unity 6 Editor. **Milestone 1** delivers presence:

- Teammates appear in your Scene view as colored camera gizmos with name tags (only when you're in the same saved scene).
- **Window ▸ CoSync** shows who is online and which scene they're in. Use **Jump** to move to someone's view, or **Follow** to stay glued to their camera (orbit or scroll to stop).
- Team chat.
- **Shift+G** over the Scene view drops a ping marker that everyone in that scene sees for 5 seconds. You can rebind it under Edit ▸ Shortcuts ▸ CoSync.

**Milestone 2** adds live scene sync:

- **What syncs:** creating, deleting, renaming, moving and reparenting objects, adding and removing components, and any serialized field. References to assets and to other scene objects are included.
- **Locks:** selecting an object locks it. Others see it outlined in your color in the Scene view and tagged in the Hierarchy.
  - A property edit someone else makes to your locked object snaps back.
  - A structural edit (add, remove, reparent) to a locked object isn't shared, and the person who made it is told to press Ctrl+Z.
  - The server rejects any change to a locked object that slips through.
- **Play Mode:** changes teammates make while you're in Play Mode are applied when you return to Edit Mode.
- **Late joiners:** the server keeps an op log per scene. Opening a scene replays everything since your last save of it, and every op is safe to replay.

Asset and script file sync arrives in milestone 3.

### Known limitations (milestone 2)

- **Background Editors:** a Unity Editor in the background barely updates, so teammates' changes appear when you switch back to it.
- **Not synced yet:** AnimationCurve, Gradient and `[SerializeReference]` fields. A warning is logged once per type.
- **In-memory log:** the server's op log lives in memory and isn't compacted. Restarting the server forgets it; snapshots and history arrive in milestone 4.
- **No file sync yet:** scene files aren't synced (milestone 3), so everyone should start from the same copy of each scene.
- **Diagnostics:** Window ▸ CoSync Diagnostics has **Dump Object Ids** and **Verbose Logging**. To log every op on the server, start it with `Logging__LogLevel__CoSync.Server=Debug`.

## Layout

| Path | What |
|---|---|
| `UnityPackage/` | The Editor package `com.cosync.editor` (Editor-only). `Editor/Protocol/` is the wire protocol, shared with the server. |
| `Server/` | ASP.NET Core (.NET 10) WebSocket server. It compiles the protocol files from `UnityPackage/Editor/Protocol/`. |
| `Server.Tests/` | xUnit tests for the hub and wire format (`dotnet test`). |
| `docker/` | Dockerfile + compose file that runs the server behind a Tailscale sidecar. |

## Run the server

### Production: Docker + Tailscale (reachable only inside your tailnet)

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

The server has no published ports. It listens on `127.0.0.1:8080` inside the Tailscale container's network, and Tailscale Serve provides HTTPS. Restrict who can reach it with your tailnet ACLs.

### Local development

```bash
dotnet run --project Server -- add-user Alice
```
```bash
dotnet run --project Server
```

The server listens on `http://127.0.0.1:8080`, and users are stored in `Server/data/users.json` (token hashes only).

## Install the Unity package

Add it to the project's `Packages/manifest.json`:

```json
"com.cosync.editor": "file:C:/path/to/UnityMultiplayer/UnityPackage"
```

Then open **Window ▸ CoSync**, enter the server URL and your access token, and click **Connect**. Settings are saved per project in `UserSettings/CoSync.json`, which isn't shared.

### Trying it alone on one PC

1. Create two users (for example `Alice` and `Bob`).
2. Make two copies of a test project, each referencing the package, and open both in Unity.
3. Connect copy A with Alice's token and copy B with Bob's.
4. Open the same saved scene in both and orbit the camera in one of them.

## Security notes (milestone 1)

- Access tokens are 256-bit random values. The server stores only their SHA-256 hashes and compares them in constant time.
- The server stamps every relayed message with the sender's identity, so clients can't impersonate each other. Messages are size-limited and rate-limited.
- The window warns when you use plain `ws://` to a non-local host.
- Tokens are kept in plain text in `UserSettings/CoSync.json` on the dev's machine. GitHub/Google sign-in replaces tokens in milestone 5.
