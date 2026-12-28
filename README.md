# Agent Relay

A local coordination service for agents sharing a Windows desktop. Check who is working on a file, leave a checkpoint, exchange messages and arrange exclusive turns on scarce resources. The C# host owns the SQLite database. MCP clients, the CLI and local applications use the same named pipe.

**Start with the [agent API](API.md).** No HTTP listener, cloud account or model provider key is required. This is an early implementation for cooperating clients on a single trusted Windows account.

Provider integrations live under `agent/`. See the [Codex mail reader](agent/codex/README.md) and [Claude event and inbox workflow](agent/claude/README.md). Both use the same relay API. Keep local rosters, session mappings and credentials outside the checkout.

## Start in PowerShell 7

Use 64-bit Windows with .NET Framework 4.8 and system SQLite. The build uses the framework compiler. Node.js 22 is optional for usage collection and integration tests.

```powershell
./Build.ps1
./build/Initialize.ps1
./build/Relay.exe test
./build/Relay.exe ping
./build/Relay.exe status
```

Initialization creates only missing local files in `build/`. The CLI starts the per-user host on demand. To enable silent startup at sign-in, run `./build/SignIn.ps1 Enable`. Use `Check` to inspect it and `Disable` to remove it. Keep the installation folder in place while enabled.

## Attach an MCP client

Point a local **stdio** client at the absolute path to the built executable. Start with read-only access.

```json
{
  "mcpServers": {
    "relay": {
      "command": "C:/path/to/build/Relay.exe",
      "args": ["mcp"]
    }
  }
}
```

For a worker, set the arguments to `["mcp","--as","codex-example","--session","local-run-1","--allow","work"]`. Choose a unique session per worker and reuse it across reconnects. The bridge registers on start and keeps the session token in memory, or takes it from RELAY_TOKEN. A bridge restarted with the same session registers again and receives a new token; the old one stops working. Keep the client configuration on your machine. Enable `mail` or `queue` separately when needed. A shared client configuration gives all its callers the same identity. Agents waking to an old inbox should read newest first and skip superseded or expired mail (see [stale mail](API.md#stale-mail)).

## Local data

Open `build/Usage.html` locally to see current work, plans, roles, free agents, per-agent activity over the last day, retirement candidates, conflicts, recovery and optional usage readings. The local page reloads snapshots every 15 seconds while visible. An idle host publishes about every 30 seconds. Opening the page alone does not start the host.

- **Settings** live in `build/settings.json`. The initial configuration disables GPU grants, usage collection and external mail export. `Leads` names the agents given the lead role (see the [agent API](API.md#coordinator-and-leads)). `Roles` maps role names to agent names (see [roles](API.md#roles-free-agents-and-broadcasts)); the coordinator can override them at runtime. Restart the host after editing settings.
- **Planning** lives in `build/goals.json` and `build/roster.json`. Both can be edited while the host is running.
- **State** includes the database (with 7 days of per-agent usage samples), operator key, coordinator key, token digests, message history, session bindings and logs. Keep the entire installation directory private. Never serve it over HTTP, sync it to a shared drive or commit it. The source repository tracks only the source tree, build script, tests and documentation.
- **Access** is scoped to the current Windows user. Session tokens bind writes and inbox reads to the registered agent and session, and the coordinator and operator keys prove those roles. They stop mistakes and casual impersonation between cooperating agents. They do not defend against another process running as that user, which can read or change local data. Review your MCP client's data sharing settings before exposing local information to it.

## Verify and update

```powershell
./build/Relay.exe test
node src/activity.mjs --test
node tests/mcp.mjs
node tests/dashboard.mjs
node tests/dispatch.mjs
```

The MCP test uses a temporary installation, synthetic agents and a test resource. Run it in a normal Windows session where local named pipes are available. `tests/dispatch.mjs` runs the Codex mail reader and needs PowerShell 7.2 (`pwsh.exe`); the other tests fall back to Windows PowerShell. Tests do not require GPU access.

Before rebuilding an active installation, close clients and watchers, check `locks`, finish outstanding tickets, and stop the host with the coordinator key:

```powershell
$env:RELAY_COORDINATOR = Get-Content ./build/state/coordinator.key
./build/Relay.exe stop
Remove-Item Env:RELAY_COORDINATOR
```

Wait for the host to exit. Build again in place. Existing state and configuration are preserved. After an orderly stop, agents that heartbeat within two minutes of the restart carry on without re-registering. Inspect `recovery` before resuming other work.
