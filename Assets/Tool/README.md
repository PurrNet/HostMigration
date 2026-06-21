# PurrNet Host Migration

PurrNet Host Migration is a small orchestration layer for choosing a replacement host and preparing the active transport before PurrNet promotes or transfers a client.

The package does not own game state replication. It decides who should become the new host, asks the configured transport adapter to prepare that route, then calls PurrNet's built-in host migration APIs.

## Basic setup

1. Add `HostMigrationOrchestrator` to the same GameObject as your `NetworkManager`, or assign the `NetworkManager` field manually.
2. Leave `Strategy` empty to select the connected client with the lowest player ID, or assign a custom `HostMigrationStrategy`.
3. Assign a `HostMigrationTransportAdapter` that matches your transport.
4. Keep `Migrate Automatically On Disconnect` enabled if clients should start migration when the current host is lost.
5. Keep `Ignore Client Requested Disconnects` enabled if user-initiated disconnects should not start migration.

The orchestrator keeps a local snapshot of the connected players while the client is healthy. When migration starts, it builds a `HostMigrationPlan`:

- If the local player is selected, it prepares promotion and calls `NetworkManager.PromoteToServer()`.
- If another player is selected, it prepares transfer and calls `NetworkManager.TransferToNewServer()`.
- If no valid player or transport route can be selected, it raises `migrationFailed`.

## PurrTransport relay setup

Use `PurrTransportRelayHostMigrationAdapter` for PurrTransport rooms hosted through PurrLay.

Create the adapter from:

`Assets > Create > PurrNet > Host Migration > PurrTransport Relay Adapter`

Then assign it to the orchestrator's `Transport Adapter` field.

Requirements:

- `NetworkManager.transport` must be a `PurrTransport`.
- `PurrTransport.masterServer` must point at a PurrLay deployment with the migration API.
- `PurrTransport.roomName` must be set.
- The PurrNet package must include `PurrTransport.PrepareHostMigration(...)`.

Promotion flow:

1. The selected replacement host asks PurrLay for `/migration/current`.
2. It claims the room through `/migration/claim` using the current migration secret and expected generation.
3. PurrLay rotates the room secret and releases the old relay host.
4. The adapter passes the claimed relay host secret to `PurrTransport.PrepareHostMigration(...)`.
5. The orchestrator calls `NetworkManager.PromoteToServer()`.

Transfer flow:

1. Non-promoted clients poll `/migration/current`.
2. They wait until the relay reports a migration generation claimed by the selected promoted player.
3. The adapter keeps the current room name on `PurrTransport`.
4. The orchestrator calls `NetworkManager.TransferToNewServer()`.

The adapter exposes two retry fields:

- `Request Retry Count`: how many times transfer clients poll for a relay claim.
- `Request Retry Delay Seconds`: delay between polls.

If the promoted host cannot claim the room, or transfer clients never observe the claim, migration fails through `migrationFailed`.

## Testing and Host Handoff

The `HostMigrationOrchestrator` inspector has two play-mode buttons:

- `Begin Host Handoff (Host)`: use this on the current host when the host wants to leave but the game should continue.
- `Simulate Lost Host (Client)`: use this on a client-only process to run the same migration path the client would run after losing the host.

`Begin Host Handoff` selects a replacement player while excluding the leaving host's local player. It broadcasts that selection to the connected clients, waits for the clients to acknowledge that they accepted and prepared the handoff request, then stops the leaving host's client and server. `Host Handoff Timeout Seconds` is the maximum wait before the host leaves anyway. Receiving clients force the same promoted player selection and start migration as soon as they are ready.

For PurrTransport relay testing:

1. Assign a `PurrTransportRelayHostMigrationAdapter` to the orchestrator.
2. Run one host process and at least one client process with the same PurrTransport room.
3. On the host process, press `Begin Host Handoff (Host)`.
4. The selected client should claim the relay room and promote.
5. Any other clients should transfer to the promoted host.

Use at least two clients when you want to visibly confirm both sides: one client promotes, the other transfers. With only one client, that client can promote, but there is no remaining client to watch transfer.

`Simulate Lost Host (Client)` is a local debug shortcut. Press it only on a client-only process. A host is already server plus client, so pressing a lost-host simulation on the host would try to promote an instance that is already a server. For a full multi-client test without killing the host process, prefer `Begin Host Handoff (Host)` on the host.

## Automated tests

EditMode tests live outside the shipped package under `Assets/Tests/EditMode`.

Run the fast compile check with:

```powershell
dotnet build PurrNet.HostMigration.Tests.EditMode.csproj --no-restore
```

Run the Unity EditMode command with:

```powershell
& 'C:\Program Files\Unity\Hub\Editor\6000.3.8f1\Editor\Unity.exe' -batchmode -nographics -projectPath 'C:\wkspaces\unity\HostMigration' -executeMethod PurrNet.HostMigration.Tests.HostMigrationEditModeTestCommand.Run -testResults 'C:\wkspaces\unity\HostMigration\Temp\hostmigration-editmode-results.xml' -logFile 'C:\wkspaces\unity\HostMigration\Temp\hostmigration-editmode.log'
```

The standalone process harness lives under `Assets/Tests/PlayMode`. It builds a small player, launches a host and three clients as real OS processes, performs two host handoffs, and validates that the final promoted host is running while the transfer clients finish.

Run it with:

```powershell
& 'C:\Program Files\Unity\Hub\Editor\6000.3.8f1\Editor\Unity.exe' -batchmode -nographics -projectPath 'C:\wkspaces\unity\HostMigration' -executeMethod PurrNet.HostMigration.Tests.PlayMode.Editor.HostMigrationPlayModeProcessTestCommand.Run -hostMigrationProcessResults 'C:\wkspaces\unity\HostMigration\Build\hostmigration-playmode-process' -hostMigrationProcessTimeout 180 -logFile 'C:\wkspaces\unity\HostMigration\Temp\hostmigration-playmode-process.log'
```

The default process harness uses three clients and two handoffs. The final active host stays alive until the other process result files are written, so transfer clients can finish settling before the host process exits.

The process harness can also simulate an unclean host loss by killing the original host process after every peer has a local player ID and a full player snapshot:

```powershell
& 'C:\Program Files\Unity\Hub\Editor\6000.3.8f1\Editor\Unity.exe' -batchmode -nographics -projectPath 'C:\wkspaces\unity\HostMigration' -executeMethod PurrNet.HostMigration.Tests.PlayMode.Editor.HostMigrationPlayModeProcessTestCommand.Run -hostMigrationProcessResults 'C:\wkspaces\unity\HostMigration\Build\hostmigration-playmode-lost-host' -hostMigrationProcessScenario lost-host -hostMigrationProcessClientCount 3 -hostMigrationProcessTimeout 180 -logFile 'C:\wkspaces\unity\HostMigration\Temp\hostmigration-playmode-lost-host.log'
```

This lost-host mode verifies that clients migrate from their cached snapshot without receiving a handoff request.

## Direct endpoint setup

Use `DirectEndpointHostMigrationTransportAdapter` for transports where a new host can be reached by a known address and port.

Create assets from:

- `Assets > Create > PurrNet > Host Migration > Direct Endpoint Transport Adapter`
- `Assets > Create > PurrNet > Host Migration > Endpoint Table Provider`

The endpoint table maps promoted player IDs to endpoints. A fallback endpoint can be enabled for simple local or fixed-address setups.

The direct adapter only selects and exposes the target endpoint in the migration plan. If your transport needs to bind a port, advertise a session, start an external process, or update connection data before PurrNet promotes/transfers, create a custom `HostMigrationTransportAdapter` and implement the preparation hooks.

## Custom transport adapters

Implement `HostMigrationTransportAdapter` when a transport has setup work beyond a direct endpoint.

The adapter is responsible for three things:

1. `CanHandle(HostMigrationContext context)` confirms the current NetworkManager and transport match the adapter.
2. `TryCreatePromotionTarget(...)` and `TryCreateTransferTarget(...)` return a `HostMigrationTarget` for diagnostics, events, and adapter-specific payload.
3. `PreparePromotion(...)` and `PrepareTransfer(...)` do any async work needed before PurrNet is called.

Typical adapter responsibilities:

- Start or reserve a new server route.
- Claim or rotate relay credentials.
- Publish connection info for other clients.
- Configure the local transport before promotion.
- Wait for the promoted host route before transferring.

Prefer the coroutine preparation hooks for network calls. The older synchronous `TryPreparePromotion(...)` and `TryPrepareTransfer(...)` hooks remain useful for simple validation.

## Disconnect and timeout behavior

Automatic migration starts when the orchestrator sees the client connection transition to `Disconnected` after it had previously been connected and had a cached local player.

If the transport reports `DisconnectReason.ClientRequest` and `Ignore Client Requested Disconnects` is enabled, migration is skipped. This covers clean user-initiated disconnects.

Unclean host loss, including a timeout, is not treated as a client request. As long as PurrNet reports the disconnected client state, the orchestrator waits `Migration Delay Seconds`, builds a plan from the cached player snapshot, and attempts migration.

A timeout does not guarantee migration succeeds. Migration can still fail if:

- The local player ID or player snapshot was not cached before disconnect.
- No valid replacement player can be selected.
- The transport adapter cannot prepare the route.
- The relay claim fails, races another claim, or returns invalid connection data.
- Transfer clients do not observe the promoted host claim before retry attempts are exhausted.

Listen to `migrationFailed` to surface this state to gameplay code or UI.

## Runtime events

`HostMigrationOrchestrator` exposes C# events:

- `planSelected`: raised after a plan is selected.
- `beforePromote`: raised after transport preparation succeeds and before `PromoteToServer()`.
- `beforeTransfer`: raised after transport preparation succeeds and before `TransferToNewServer()`.
- `migrationFailed`: raised with the failure reason when selection or preparation fails.

These events are the right place to pause gameplay, persist state, show status, or log diagnostics.
