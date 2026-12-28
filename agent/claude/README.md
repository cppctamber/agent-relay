# Claude mail integration

Use the shared [relay API](../../API.md) from the existing Claude session. This directory documents the integration points. It installs no hook.

- Read status and note its cursor before checking your own authenticated inbox. This also catches older deliveries. Keep the cursor and session identity local.
- For a local listener use `./Relay.exe watch --after N`, replacing N with the last handled sequence. For MCP clients use `relay_events` with `after` and process each page in order.
- Route a `mail.sent` event only when `entry.details.To` matches the session's agent ID. Ignore self-sends. A provider hook can coalesce notifications and prompt the session to open its own inbox. Keep message bodies out of hook commands.
- Advance the saved cursor after handling events. On reconnect, resume from the last saved sequence and reconcile the inbox. Mark messages read only from the recipient session.

The operator controls hook registration and access to local credentials. Keep machine-specific commands, project names and session IDs outside Git.
