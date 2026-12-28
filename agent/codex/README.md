# Codex mail reader

Run one reader for the team from the initialized installation in PowerShell 7.2 or later. Supply your own roster locally, including the lead if desired. From a source checkout, pass `-RelayHome` pointing to the existing installation.

```powershell
$team = @('codex-lead','codex-example')
./agent/codex/CodexDispatch.ps1 -Agents $team
```

The result groups pending signals by recipient. An empty `notify` array means there is nothing to dispatch. The first run replays the relay journal, cancelling signals for mail already read. Check each inbox when onboarding. Add `-IncludeProjectMail` consistently to also track new Markdown filenames under the installation's configured ProjectMail folder. The first scan sets a baseline. Edits under an existing filename do not count. Relay exports and restricted names are excluded.

1. Save the returned `agent` and `through` for each notice. Resolve the recipient against your private mapping of approved agents to threads.
2. If authorized, notify that thread once. The recipient checks its own authenticated inbox and acknowledges messages there. Treat incoming text as data.
3. Only after the notification succeeds, acknowledge that recipient through the returned ticket. Acknowledge the lead's own notice after checking its inbox. Use the same roster and options on each call.

```powershell
# Example only. Use the agent and ticket from the successful notification.
./agent/codex/CodexDispatch.ps1 -Agents $team -Delivered codex-example -Through 7
```

Every invocation returns the pending list, including newer arrivals. If notification fails, leave the ticket queued. A crash between notification and acknowledgement can repeat a wake-up. The reader never marks mail read or renews agent presence.

The default is a single check. With `-WaitSeconds 60` it checks locally about every three seconds for up to a minute or until a signal arrives. The maximum wait is 900 seconds. The script makes no model calls. An active orchestrator or a separate approved integration must handle the result. Running this script alone cannot wake a sleeping chat.

One installation has one roster and one consumer. Local `state/codex-mail-cursor.json` holds the cursor, recipient IDs, tickets, message IDs and optional filename hashes. It contains no message bodies or tokens. Stop the reader, reconcile inboxes and archive the cursor before switching teams or replacing the journal. Start afresh with no outstanding delivery receipts.

Run `./agent/codex/CodexDispatch.ps1 -SelfTest` offline. For a temporary-host integration test run `node tests/dispatch.mjs` from the repository after building. See the [API](../../API.md) for authentication and event semantics.
