# PurrNet Host Migration

PurrNet Host Migration is a small orchestration layer for choosing a replacement host and preparing the active transport before PurrNet promotes or transfers a client.

The package does not own game state replication. It decides who should become the new host, asks the configured transport adapter to prepare that route, then calls PurrNet's built-in host migration APIs.

## Basic setup

1. Add `HostMigrationOrchestrator` to the same GameObject as your `NetworkManager`, or assign the `NetworkManager` field manually.
2. Leave `Strategy` empty to select the connected client with the lowest player ID, or assign a custom `HostMigrationStrategy`.
3. Usually leave `Transport Adapter` empty. PurrTransport and peer-addressed transports are
   detected automatically; assign an adapter only for custom coordination work.
4. Keep `Migrate Automatically On Disconnect` enabled if clients should start migration when the current host is lost.
5. Keep `Ignore Client Requested Disconnects` enabled if user-initiated disconnects should not start migration.
6. Optionally set `Handoff Compatibility Id` to a deterministic application contract that changes when
   migration-relevant content/configuration becomes incompatible. Empty means protocol-only, best-effort compatibility.

For the common PurrTransport setup, no adapter asset is required. The orchestrator creates the relay adapter
automatically when its `NetworkManager` uses `PurrTransport`. SteamTransport P2P is also zero-config: it exposes
PurrNet's transport-neutral peer endpoint contract and HostMigration snapshots each player's opaque route while the
old host is healthy. Code-driven setup is one call:

```csharp
var migration = HostMigrationOrchestrator.EnsureConfigured(networkManager);
```

This package requires PurrNet `1.23.0-beta.3` or newer.

The orchestrator keeps a local snapshot of the connected players while the client is healthy. When migration starts, it builds a `HostMigrationPlan`:

- If the local player is selected, it prepares promotion and awaits `NetworkManager.PromoteToServerAsync(options, ...)`.
- If another player is selected, it prepares transfer and awaits `NetworkManager.TransferToNewServerAsync(options, ...)`.
- If no valid player or transport route can be selected, it raises `migrationFailed`.

The options bind reconciliation to the resolved `HostMigrationTarget.sessionId`, authoritative host term, and the
plan's immutable `expectedPlayers` snapshot. The original listen host generates one opaque session ID and promoted
hosts preserve it, so direct, Steam, and already-configured custom transports receive reconciliation scope without
extra setup. An authoritative relay incarnation replaces that fallback when available. If old peers do not provide a
session ID, migration still proceeds best effort without scoped reconciliation.

The active listen host reliably publishes its authoritative player ID, migration term, generated session ID, and any
non-secret PlayerID-to-transport routes to clients, including late joiners. Unclean migration requires the host state
and never guesses the host from player ID ordering. Missing route data does not abort plan construction: adapters use
the last healthy snapshot when present and otherwise preserve transport/application routing for a best-effort attempt.

## State continuity and candidate eligibility

Scoped migration reconciles retained state in place. A compatible loaded Unity scene remains the same physical
scene instance; matching network roots and initialized modules remain alive; normal scene-load, player-join, and
spawn lifecycles are not replayed. PurrNet applies an exact session/term manifest, refreshes connection-scoped
ownership, transform, RPC, delta, Addressables, and tick state, prunes objects that the promoted authority declares
absent, and waits for package reconciliation before admitting ordinary clients. A genuinely missing target—including
the logical Single base—is staged Additive so existing scenes survive until the complete manifest commits. A stable
same-ID scene remains loaded even when its immutable local-physics world differs; PurrNet reports the local physical
mode, logs the degraded mismatch, and continues authoritative object reconciliation. Matching network roots survive,
while only roots whose authoritative topology changed are retired and materialized again. A bootstrap/DDOL scene
absent from the authority can remain physically loaded after its network roots and registration are retired. Ambiguous
scene identity, a live SceneID re-key, malformed topology, or unavailable scene/prefab content still fails because there
is no deterministic state to reconcile. The manifest also preserves Unity's active scene explicitly, because retaining
a physical Single scene must not depend on replaying Unity's Single-load side effects.

A build scene that was already loaded but never registered with this network role is adopted when it is the one unique
path match and its scene identities have no prior runtime lifetime. Adoption keeps the same Unity scene and serialized
object graph, publishes no public load lifecycle, and rolls back only the staged network registration. A bare loaded
Addressable scene is not adopted because its Unity `Scene` does not prove the GUID or owned operation handle.

Packages with retained manual hierarchies or simulation state participate through PurrNet's host-migration
reconciliation interfaces. PurrDiction 1.3.4-beta.1 implements those interfaces without an extra checkpoint protocol:
client transfer drops superseded manual roles and waits for the first complete frame from the new authority, while
promotion adopts the candidate's complete locally observable current roots as authoritative and sends a fresh full
baseline. State the candidate does not have remains absent.

The elected client can only preserve state it possessed. Private scenes, owner-only objects, visibility-filtered
objects, and package state never replicated to that candidate cannot be reconstructed by PurrNet, PurrLay, or this
orchestrator. Production games must therefore either restrict election to full-state replicas or provide a complete,
authoritative checkpoint/handoff source. Do not make every client observe hidden state as an implicit workaround;
choose that replication/security/bandwidth policy explicitly in the game architecture.

For graceful handoff, the built-in selector considers only authenticated players that finished loading every scene
assigned to them. Public scenes must include every candidate; private scenes unrelated to that candidate are skipped.
The condition is rechecked immediately before COMMIT. The default selector skips a lower-ID player that is still
loading, and a custom strategy cannot bypass the gate. A room host can nominate an exact player with
`TryBeginHostHandoff(player)` and query the same gate with
`TryGetHostHandoffCandidateReadiness(player, out failure)`. This proves a live authenticated server connection and assigned scene-load
completion only; application/package readiness remains part of the host's nomination policy.

## PurrTransport relay setup

Use `PurrTransportRelayHostMigrationAdapter` for PurrTransport rooms hosted through PurrLay.

Create the adapter from:

`Assets > Create > PurrNet > Host Migration > PurrTransport Relay Adapter`

Then assign it to the orchestrator's `Transport Adapter` field.

Requirements:

- `NetworkManager.transport` must be a `PurrTransport`.
- `PurrTransport.masterServer` must be an absolute HTTP or HTTPS URL pointing at a PurrLay deployment with the migration API.
  Query strings and fragments are not accepted because migration paths are appended to this base URL.
- `PurrTransport.roomName` must be set.
- The PurrNet package must include the beta.3 host-migration transition and activation APIs.

Promotion flow:

1. The selected replacement reads its existing room client credential from PurrTransport and authenticates
   `GET /migration/current`. The response contains state only and never returns a credential.
2. It claims the exact room incarnation and generation through empty-body `POST /migration/claim`, using one stable
   `migration_claim_id`. A successful claim creates a fixed, provisional activation lease; it does not publish a
   partially ready host.
3. The adapter validates the complete pending fence (room, incarnation, next generation, claim ID, promoted player,
   fencing token, and activation lease), then passes the new host credential and activation descriptor to
   `PurrTransport.PrepareHostMigration(...)`.
4. The adapter replaces the reusable room-name target with the exact relay `incarnation`. Then
   `NetworkManager.PromoteToServerAsync(options, ...)` finishes PurrNet server, module, listen-client, and local-player
   readiness before PurrTransport calls `/migration/activate` as the last fallible step.
5. Only exact activation changes the relay phase to `active`, releases retained traffic to the ready host, and lets
   the orchestrator publish the new authoritative host player and term.

Transfer flow:

1. Non-promoted clients poll authenticated `/migration/current` with their existing client credential.
2. A `pending` winner is never treated as transferable. Clients wait until the relay reports `active`, then adopt
   that authoritative player and generation even when their pre-loss snapshots differed.
3. If a fixed activation lease becomes `expired` or `vacant`, eligible survivors use generation-fenced CAS claims.
   Losers observe and transfer to the relay winner; a failed candidate is excluded from immediately reclaiming
   the same reservation. If that generation later becomes authoritatively `expired` or `vacant` and no other local
   candidate remains, a sole survivor may advance the next fenced generation instead of being excluded forever.
   If exclusion or a divergent snapshot leaves no local election candidate, the relay adapter still performs an
   observation-only `/migration/current` pass so a later active winner remains reachable.
4. When the relay still reports the cached authoritative host as active after an ordinary client-only disconnect,
   the adapter reconnects without creating a new generation or host term.
5. The orchestrator awaits `NetworkManager.TransferToNewServerAsync(options, ...)` and commits exactly the relay-derived
   term (`generation + 1`).

The adapter exposes three retry fields:

- `Request Retry Count`: how many times transfer clients poll for a relay claim.
- `Request Retry Delay Seconds`: delay between polls.
- `Request Timeout Seconds`: timeout for each relay HTTP request.

Promotion claim retries carry one stable `migration_claim_id`. PurrLay treats that value as an idempotency key and
replays the original claim response, including the new host credential, if a response is lost. Replays do not renew
an expired activation lease; after `expired` or `vacant`, a new generation-fenced claim uses a new ID.

Graceful handoff adds a private authorization phase after readiness. The host first performs a credential preflight,
broadcasts PREPARE, and waits for READY from every eligible human peer. READY means that the correlated plan was
accepted; it does not mean the relay was claimed or prepared. Bots are never candidates and are never READY-gated.
PREPARE also carries the fixed host-migration wire protocol version and, when configured, a SHA-256 fingerprint of
`Handoff Compatibility Id`. Empty IDs intentionally add no implicit application, package, or build-version fence.
A peer rejects the request before READY when the protocol or explicit ID differs. READY echoes both values, and the
source accepts the acknowledgement only when they exactly match the active PREPARE before COMMIT.

PREPARE carries the leaving host's human-player roster at the migration cut as continuity information. Promotion is
best effort: the candidate keeps the players and reconnect proofs it actually retained, accepts its available state
as reality, and does not abort because a remote roster entry is missing locally. A transferring peer likewise accepts
the promoted host's first snapshot as authoritative as long as its own stable PlayerID is present.

On the promoted server, `pendingHostMigrationPlayers` exposes PurrNet's retained pending set.
`migrationPlayerReady` reports exact-scoped progress and `migrationRosterCompleted` fires once after that set becomes
empty. Readiness is observational only. Remaining peers receive one `Migration Timeout Seconds` grace period after
promotion; peers that still have not returned are automatically reconciled through the normal player-departure path.
When a coordinator has earlier authoritative membership evidence, call
`ConfirmHostMigrationPlayerDeparture(player, sessionId, hostTerm)` for one departure or
`FinalizeHostMigrationRoster(sessionId, hostTerm, activePlayers)` for a final active roster. Both operations are
fenced by the migration session and host term, and stale calls are ignored.

Only after all READY messages arrive does the host call empty-body `POST /migration/authorize`. The one-time grant and claim ID are
bound to the exact incarnation, generation, and promoted player, and are sent only to that selected player. The host
requires authorization to repeat the exact preflight incarnation and authoritative host term, then sends correlated
COMMIT. An incarnation change during READY aborts before COMMIT. No grant is exposed on a missing-READY abort. COMMIT is the point of no return: clients
start relay preparation, the old host shuts down, and ABORT is no longer valid. Unclean loss uses no grant because
PurrLay verifies that the old relay host is gone.

COMMIT is a proposal, not authoritative host publication. The activated replacement publishes the host state only
after PurrNet readiness and the exact relay activation both succeed. If COMMIT reaches a selected peer but its private
authorization does not, or that grant expires, the peer discards the graceful capability and continues fenced
unclean recovery rather than restoring the leaving host.

If `/activate` was dispatched but its result is unknown, PurrNet preserves the fully ready roles and exact descriptor.
The orchestrator replays idempotent activation without cancelling those roles until the relay proves exact active
success or a terminal fence. A terminal fence rolls back before the same attempt re-elects; an active result publishes
the authoritative host state.

## Testing and Host Handoff

The `HostMigrationOrchestrator` inspector has two play-mode buttons:

- `Begin Host Handoff (Host)`: use this on the current host when the host wants to leave but the game should continue.
- `Simulate Lost Host (Client)`: use this on a client-only process to run the same migration path the client would run after losing the host.

`Begin Host Handoff` selects a replacement player while excluding the leaving host's local player, broadcasts
PREPARE, waits for READY, freshly authorizes the selected peer, then sends COMMIT and stops the leaving host's roles.
`Host Handoff Timeout Seconds` bounds the pre-COMMIT READY wait. If preflight, authorization, or READY fails, the host
sends correlated ABORT and stays active; ready clients immediately restore the old host and raise `migrationAborted`.
After COMMIT, shutdown is irreversible and `migrationCompleted` is raised on the leaving host only after both local
roles report `Disconnected`. If normal teardown exceeds its grace period, the leaving host remains in a terminal
draining state and keeps making idempotent stop requests; it never returns to an abortable active-host state.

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

The default process harness uses three clients and two handoffs. The final active host stays alive until the other process result files are written, so transfer clients can complete migration readiness before the host process exits.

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

The generated host-migration session scopes reconciliation even when the provider supplies only an endpoint. Override
`HostMigrationEndpointProvider.TryGetMigrationSessionId(...)` only when an external coordinator has a stronger
authoritative match/incarnation; that value replaces the generated fallback.

## Custom transport adapters

Implement `HostMigrationTransportAdapter` when a transport has setup work beyond a direct endpoint.

For ordinary peer-addressed transports, the smaller zero-config seam is usually enough: implement
`IHostMigrationPeerEndpointTransport` on the raw PurrNet transport. The healthy server is asked to extract an opaque
address/port for each authenticated connection, and the selected route is passed back before promotion/transfer.
HostMigration owns PlayerID mapping and directory replication; no Steamworks, lobby, or relay DTO enters its API.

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

PurrNet supplies one correlated `ClientDisconnectInfo` after disconnect classification. If `wasLocalRequest` is true
and `Ignore Client Requested Disconnects` is enabled, migration is skipped. This does not depend on transport event
ordering or on transports overloading `ClientRequest` for remote disconnects.

Unclean host loss, including a timeout, is not treated as a client request. As long as PurrNet reports the disconnected client state, the orchestrator waits `Migration Delay Seconds`, builds a plan from the cached player snapshot, and attempts migration.

A timeout does not guarantee migration succeeds. Migration can still fail if:

- The local player ID or player snapshot was not cached before disconnect.
- No valid replacement player can be selected.
- The transport adapter cannot prepare the route.
- The relay rejects a deterministic credential, fence, or protocol mismatch.
- A custom adapter cannot provide a valid route or throws a deterministic application error.

Listen to `migrationFailed` to surface this state to gameplay code or UI.

`Migration Timeout Seconds` bounds ordinary transport preparation and PurrNet role transitions. Each relay HTTP
request is bounded separately. Before graceful COMMIT, timeout sends ABORT and leaves the host connected. After COMMIT,
or after `/migration/activate` may have escaped, rollback safety takes priority: the orchestrator retains ownership and
may continue authoritative relay reconciliation beyond the configured timeout until it can prove active success or a
terminal fence. It never tears down a possibly active host based on a client wall clock or an ambiguous HTTP outcome.

Outside that distributed point of no return, failure, cancellation, timeout, and adapter/event exceptions cancel
prepared transport state, await PurrNet rollback, release preserved client state, and raise `migrationFailed`.

## Runtime events

`HostMigrationOrchestrator` exposes C# events:

- `planSelected`: raised after adapter preparation resolves the authoritative player and term, so consumers never see
  a stale pre-relay winner.
- `beforePromote`: raised after transport preparation succeeds and before `PromoteToServerAsync(...)`.
- `beforeTransfer`: raised after transport preparation succeeds and before `TransferToNewServerAsync(...)`.
- `migrationCompleted`: raised with the completed plan after promotion/transfer succeeds, or after a leaving host has
  fully stopped following an acknowledged handoff.
- `migrationPlayerReady`: raised on the promoted server for each exact-scoped PurrNet readiness acknowledgement.
- `migrationRosterCompleted`: raised once per session incarnation and host term when no expected player remains pending.
- `migrationFailed`: raised with the failure reason when a migration ends unsuccessfully.
- `migrationAborted`: raised on ready clients when the leaving host cancels a correlated pre-COMMIT handoff and stays
  connected.

These events are the right place to pause gameplay, persist state, show status, or log diagnostics.

Integration code can read `migrateAutomaticallyOnDisconnect` instead of inferring automatic-recovery ownership from
whether the component is merely enabled. `TryBeginHostHandoff()` returns whether a handoff actually started;
`BeginHostHandoff()` remains as the inspector-friendly wrapper.
