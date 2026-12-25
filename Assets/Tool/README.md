# Host Migration for PurrNet Lion

This package is a small orchestration layer on top of PurrNet Lion's built-in host migration. It decides which
player becomes the new host, gives a transport adapter a chance to prepare the route, then drives
`NetworkManager.PromoteToServer()` on the elected peer and `NetworkManager.TransferToNewServer()` on everyone else.

The package does not replicate game state. What survives a migration is what PurrNet and your packages keep on the
promoted peer.

Needs PurrNet Lion `1.27.0` or newer.

## Basic setup

1. Add `HostMigrationOrchestrator` to the same GameObject as your `NetworkManager`, or assign the `NetworkManager`
   field manually. Code-driven setup is one call: `HostMigrationOrchestrator.EnsureConfigured(networkManager)`.
2. Leave `Strategy` empty to select the connected client with the lowest player ID that can host, or assign a
   custom `HostMigrationStrategy` (see [Players that cannot host](#players-that-cannot-host)).
3. Usually leave `Transport Adapter` empty. `PurrTransport` (relay rooms) and transports that implement
   `IHostMigrationPeerEndpointTransport` (`UDPTransport`, `SteamTransport` in peer-to-peer mode) are adapted
   automatically. Assign an adapter only for other transports or custom coordination.
4. Keep `Migrate Automatically On Disconnect` enabled if clients should start migration when the host is lost.
5. Keep `Ignore Client Requested Disconnects` enabled so that a local disconnect does not start a migration.
6. Optionally set `Handoff Compatibility Id` to a deterministic application contract that changes when
   migration-relevant content or configuration becomes incompatible. Empty means protocol-only compatibility.

PurrNet settings that matter:

- `NetworkRules > Host Migration Rules > Migrate As Host`: the promoted peer also starts its client, so it keeps
  playing as server plus client.
- `NetworkRules > Host Migration Rules > Share Player Cookies With Peers`: the host includes a hash of each
  player's reconnect cookie in the player snapshots, so the promoted host recognises returning players and their
  `PlayerID`s survive the move. Without it, players reconnect as new players.

## What happens during a migration

While the host is healthy, the orchestrator caches the player list, and the host reliably publishes its
authoritative player ID, a migration term, a generated session ID and any non-secret per-player transport routes
that its adapter advertises. Late joiners receive the same state. Unclean migration requires that host state and
never guesses the host from player ID ordering.

When migration starts, the orchestrator builds a `HostMigrationPlan` from the cached snapshot:

- If the local player is selected, it prepares promotion and calls `PromoteToServer()`. Success means the local
  server reached `Connected`.
- If another player is selected, it prepares transfer and calls `TransferToNewServer()`. Success means the client
  is `Connected` again with a ready local player. `migrationCompleted` then names the host that server reported, which
  can differ from the plan. `isAuthoritativeHostReconnect` is true if the old host turned out to still be there.
- If no valid player or route can be selected, it raises `migrationFailed`.

PurrNet's promotion and transfer are fire-and-forget and retry on their own. The orchestrator sets
`NetworkManager.hostMigrationTimeout` to the remaining migration time, waits until `isPromotingToServer` or
`isTranferingToNewServer` clears, and cancels through `NetworkManager.CancelHostMigration()` when the orchestrator
is disabled or the migration is abandoned. During each attempt it also sets `keepClientStateOnFailedHostMigration`,
so a failed attempt stops both roles but keeps the client world; an adapter that asks for a retry starts again from
that same world. When the orchestrator gives up it calls `ReleaseClientStateForHostMigration()` and raises
`migrationFailed`.

Before calling PurrNet, the orchestrator calls `NetworkManager.PreserveClientStateForHostMigration()` as soon as the
host is lost, so client-side modules and spawned objects stay alive while the plan and the transport are prepared.
`ReleaseClientStateForHostMigration()` is called when the migration does not go ahead.

## Promoted host roster

After a promotion, PurrNet remembers which players of the old session have not reconnected yet. The orchestrator
forwards that roster:

- `pendingHostMigrationPlayers` / `isHostMigrationRosterPending`: who the promoted host is still waiting for.
- `migrationPlayerReady(PlayerID)`: a player from the old session reconnected.
- `migrationPlayerDeparted(PlayerID)`: a player is no longer waited for.
- `migrationRosterCompleted()`: everyone returned or departed (also right after a promotion with nobody else).
- `ConfirmHostMigrationPlayerDeparture(player)`: stop waiting for a player early, for example when the lobby says
  they left.

Players get `Migration Timeout Seconds` to come back (the orchestrator sets PurrNet's `hostMigrationRejoinTimeout`
to it before promoting). A graceful handoff cannot start while the roster is still pending.

## State continuity

The elected client can only keep state it had. On promotion, PurrNet turns the promoted peer's current world into
the authoritative one; transferred clients reconnect and receive it as normal joining clients. Private scenes,
owner-only objects, visibility-filtered objects and package state that never reached the candidate are not
reconstructed. Games that need them must restrict election to full-state replicas or provide their own checkpoint.

PurrDiction supports promotion by adopting the promoted client's current world as authoritative; transferred
clients re-sync with a full frame.

For graceful handoff, the built-in selector considers only authenticated players that finished loading every scene
assigned to them (all public scenes, plus private scenes they were added to). The check runs again right before
COMMIT, and a custom strategy cannot bypass it. A host can nominate a player with `TryBeginHostHandoff(player)` and
query the same check with `TryGetHostHandoffCandidateReadiness(player, out failure)`. This proves a live
authenticated connection and scene loading only; application readiness is part of your nomination policy.

## Players that cannot host

A browser (WebGL) player cannot accept connections, so it can host only through the Purr relay (`PurrTransport`),
where the host connects out to the relay. On any other transport, browser players are never elected; they transfer to
the new host like everyone else. Nothing to set up: each player tells the host when it cannot host, and the host
shares the list with every player, so all of them leave the same players out after a host loss.

To keep other players from hosting (weak devices, for example), untick `Allow Hosting` on their orchestrator or set
`orchestrator.allowHosting = false`. `orchestrator.canHost` says whether this player can host right now.

- The built-in selection, graceful handoff and `TryGetHostHandoffCandidateReadiness` skip these players.
  `TryBeginHostHandoff(player)` with one of them fails.
- A custom strategy gets the list in `context.playersThatCannotHost` and `context.CanHost(player)`, and
  `HostMigrationStrategy.TrySelectLowestClientPlayer` already skips them. A strategy that picks one of them fails the
  migration with `migrationFailed`.
- If no remaining player can host, the migration fails with `migrationFailed`, saying who cannot host and why.
- An adapter declares relay-style hosting with `canHostFromBrowser`. Only the relay adapter returns true.

## Graceful host handoff

`BeginHostHandoff()` / `TryBeginHostHandoff()` on the current host selects a replacement (excluding the leaving
host), broadcasts PREPARE, and waits for READY from every eligible human peer. `Host Handoff Timeout Seconds` bounds
that wait. If an adapter asks for it, the host then obtains a private authorization and sends it only to the
selected player. It then sends COMMIT and stops its own client and server roles.

- Before COMMIT, any failure (preparation, authorization, missing READY, the candidate leaving) sends a correlated
  ABORT. The host stays active and ready clients restore it and raise `migrationAborted`.
- After COMMIT, the leaving host does not come back. `migrationCompleted` is raised on it once both local roles are
  `Disconnected`.
- PREPARE carries the wire protocol version and, when configured, a SHA-256 fingerprint of
  `Handoff Compatibility Id`. Peers reject a mismatch before sending READY.
- PREPARE also carries the leaving host's player roster, which becomes the expected-player list of the plan.
- If the host disappears between READY and COMMIT, or a selected peer has COMMIT but no authorization, clients fall
  back to ordinary unclean migration. They keep the selected player if it is still there.
- A player who leaves or is kicked before COMMIT drops out of the handoff and raises `migrationAborted`.

## Inspector buttons

- `Begin Host Handoff (Host)`: run on the current host when it wants to leave but the session should continue.
- `Simulate Lost Host (Client)`: run on a client-only process to take the same path a client takes after losing the
  host. Do not press it on a host, which is already a server.

Use at least two clients to see both sides: one promotes, the other transfers.

## Transport adapters

Something has to point the transport at the new host before `TransferToNewServer()` runs and, if needed, prepare
the listener or relay room before `PromoteToServer()`. That is the job of a `HostMigrationTransportAdapter`, or of
your own code in the `beforePromote` / `beforeTransfer` events.

### PurrTransport relay rooms (automatic)

When the `NetworkManager` uses `PurrTransport`, the orchestrator creates `PurrTransportRelayHostMigrationAdapter`
by itself (or create one from `Assets > Create > PurrNet > Host Migration > PurrTransport Relay Adapter`).

Lost host:

1. PurrTransport remembers the room's claim generation from the join details (`migrationGeneration`).
2. When the host is lost, the elected peer calls `PurrTransport.ClaimHostMigrationAsync(player, generation)`. The
   relay accepts it once it has noticed the old host is gone, rotates every room secret, and the next
   `PromoteToServer()` hosts the room. Until then the relay refuses with `host_connected` and the adapter
   retries. If the host is still connected after about 5 seconds, only this peer lost its connection, and it
   reconnects to the host.
3. If another peer claimed first, the relay refuses with `generation_mismatch` or `invalid_secret`. The adapter reads
   the relay's winner (`GetHostMigrationStateAsync()`) and this peer transfers to it instead.
4. Transferring peers need no relay work: `TransferToNewServer()` keeps reconnecting and PurrTransport fetches the
   new room secret on each attempt, so it gets in once the winner is hosting.
5. If the elected player does not come up within about 12 seconds, the next player is elected and claims the room.

Graceful handoff:

1. After every peer is READY, the leaving host calls `PurrTransport.AuthorizeHostMigrationAsync(nominee)`. The
   one-use authorization (valid about a minute) goes only to the nominee, in the handoff's private authorization
   message.
2. The nominee claims with it while the old host is still connected, then promotes. Everyone else transfers.
3. If the claim is refused with `host_connected` or `invalid_secret` (the authorization is missing, used or expired),
   the nominee drops it and continues as a lost-host claim; the old host is leaving after COMMIT anyway.
   `invalid_host_secret` on
   the host ends the handoff before COMMIT and the host stays.

Lost-host relay migration also works against older migration-capable PurrLay relays: when the join details carry
no generation, the adapter reads it from `/migration/current` right before claiming (this fences peers claiming at
the same moment, but not one that already claimed), and refusals are recognised by their message. Relay handoffs
need a PurrLay relay with `/migration/authorize`; on an older relay the handoff aborts and the host stays.

### UDP and Steam peer routes (automatic)

Transports that implement `IHostMigrationPeerEndpointTransport` with `supportsPeerHostMigration` get
`PeerEndpointHostMigrationTransportAdapter` automatically. `UDPTransport` reports each client's IP plus the
configured server port; `SteamTransport` in peer-to-peer mode reports the SteamID. The healthy host publishes a
PlayerID-to-route directory to every client, including late joiners, and the selected route is applied with
`TryPreparePeerMigrationEndpoint` before PurrNet transfers (or promotes, which listens on its own route). The
transport keeps the meaning of the address; the package only maps players to routes.

When the connection times out, each player first tries the old host again for 5 seconds. If it answers, they rejoin and
nothing migrates. Otherwise they elect a new host, and if that player doesn't answer within 8 seconds, the next one.
When the old host said it was stopping, the first wait can take up to 18 seconds, because that message may not have
reached everyone.

Nothing settles who hosts on these transports, so a player who stays offline longer than that can still end up hosting
an empty match. On UDP the new host must be reachable on the server port, and every player learns the others' IP
addresses.

### Direct endpoint adapter

Use `DirectEndpointHostMigrationTransportAdapter` for transports where the new host is reachable at a known address
and port. Create the assets from:

- `Assets > Create > PurrNet > Host Migration > Direct Endpoint Transport Adapter`
- `Assets > Create > PurrNet > Host Migration > Endpoint Table Provider`

The endpoint table maps promoted player IDs to endpoints, with an optional fallback endpoint. The adapter puts the
endpoint in the plan (`plan.endpoint`) and advertises it in the host's route directory so clients still know it after
an unclean host loss. It does not apply the endpoint to the transport; do that in `beforeTransfer`.

`HostMigrationEndpointProvider.TryGetMigrationSessionId(...)` can replace the generated session ID when an external
coordinator has a stronger match identity.

### Custom adapters

Implement `HostMigrationTransportAdapter` when the transport needs more work:

1. `CanHandle(context)` confirms the NetworkManager and transport match the adapter.
2. `TryCreatePromotionTarget(...)` and `TryCreateTransferTarget(...)` return a `HostMigrationTarget` for the plan.
3. `PreparePromotion(...)` and `PrepareTransfer(...)` run coroutine work before PurrNet is called, such as binding
   a port, claiming a room or waiting for the promoted host's route. They can also report a different winner
   through `HostMigrationPreparationResult.SucceedWithResolvedPromotedPlayer(...)`.
4. Optional hooks: `TryGetAdvertisedTransportTarget` (routes the healthy host replicates), `PrepareHostHandoff` / `PrepareHostHandoffAuthorization` (graceful
   handoff preflight and private grant), `CancelPreparation`, and the retry policies
   `ShouldRetryAfterPreparationFailure` / `ShouldRetryAfterTransitionFailure`.

## Disconnect and timeout behavior

Automatic migration starts on a client-only peer when `NetworkManager.onClientDisconnected` reports a lost
connection, after it had been connected with a cached local player and a known host. When
`ClientDisconnectInfo.wasLocalRequest` is true (`StopClient`, or the stops PurrNet's own promotion and transfer
make) and `Ignore Client Requested Disconnects` is enabled, nothing happens. Nothing happens either when
`ClientDisconnectInfo.wasKicked` is true: the server kicked this player or refused its login, so the session ends.
Otherwise, after `Migration Delay Seconds`, the orchestrator builds a plan and attempts the migration.

To leave for good, call `StopClient()`. During a migration it ends that migration and raises `migrationAborted`.

Migration can still fail if the local player or host state was not received before the disconnect, no replacement
can be selected, the adapter cannot prepare a route, or PurrNet cannot promote or reconnect within
`Migration Timeout Seconds`. Listen to `migrationFailed` to surface this to gameplay code or UI.

After a graceful COMMIT, clients keep the migration running past that timeout, because the old host is gone either
way and giving up early would strand them. `Committed Recovery Timeout Seconds` (60 by default) still ends it with
`migrationFailed`, for example when this player's internet is down; 0 keeps trying until the player leaves. Retries
wait a little longer each time, up to a second.

## Limits

- Graceful handoff needs READY from every client. One that is too slow (or a modified client that never answers)
  fails the handoff for everyone. The host can kick it and retry, or just leave, which migrates the unclean way.
- The host sees every player's reconnect cookie when they log in, as in any PurrNet game. Peers only ever get a hash
  of it, but a player who hosted once keeps the cookies it saw, and could later reuse one to come back as that
  player. If players must not trust each other, use an authenticator instead of plain cookies.
- On the relay, once the host is gone, anyone who can join the room can claim it. Players only follow a winner from
  their own roster, so an outsider who wins the claim cannot take the match over, but the migration then fails with
  `migrationFailed`.
- On UDP and Steam, a migration points the transport at the new host. After the match, set the address and port
  again before a fresh `StartClient()`; the transport does not go back to the inspector values.
- `CompositeTransport` is not supported: no adapter recognises it, and the first host loss fails. Use the relay, UDP
  or Steam transport directly.
- A dedicated server has no host player to migrate from. Leave the orchestrator out of dedicated-server builds, or
  every disconnect reports `migrationFailed`.

## Runtime events

- `planSelected`: after adapter preparation resolves the player and term.
- `beforePromote` / `beforeTransfer`: after preparation succeeds, right before PurrNet is called.
- `migrationCompleted`: after promotion or transfer succeeds, or on a leaving host once it has fully stopped.
- `migrationHostReady`: the new host's own player is back. Wait for this before using `isHost` or `localPlayer`.
- `migrationPlayerReady`, `migrationPlayerDeparted`, `migrationRosterCompleted`: the promoted host's roster (see
  above).
- `migrationFailed`: with the reason when a migration ends unsuccessfully.
- `migrationAborted`: on ready clients when the leaving host cancels a handoff before COMMIT, or when this player
  leaves or is kicked during a migration.

`isMigrating`, `isOutgoingHostHandoff`, `currentHostPlayer`, `currentHostTerm` and `currentSessionId` expose the
current state. `TryBeginHostHandoff()` returns whether a handoff started; `BeginHostHandoff()` is the
inspector-friendly wrapper.

## Automated tests

EditMode tests live outside the shipped package under `Assets/Tests/EditMode`:

```powershell
& 'C:\Program Files\Unity\Hub\Editor\6000.3.8f1\Editor\Unity.exe' -batchmode -nographics -projectPath <project> -runTests -testPlatform EditMode -testResults <abs path>\editmode.xml -logFile <abs path>\editmode.log
```

The standalone process harness lives under `Assets/Tests/PlayMode`. It builds a small player, launches a host and
clients as real OS processes, and runs either host handoffs or an unclean host loss (`-hostMigrationProcessScenario
lost-host`, which kills the host process, and with `-hostMigrationProcessKillElected` the first elected player too). It
uses UDP on localhost; add `-hostMigrationProcessTransport relay` to run the same scenarios through a PurrTransport
relay room, or `peer` for the built-in UDP adapter (`lost-host`, and `drop`, where one client loses its connection).
`-hostMigrationProcessBrowsers <n>` makes the first n clients behave as browser (WebGL) builds: without the relay
they must never host, and over the relay one of them must have hosted.

```powershell
& 'C:\Program Files\Unity\Hub\Editor\6000.3.8f1\Editor\Unity.exe' -batchmode -nographics -projectPath <project> -executeMethod PurrNet.HostMigration.Tests.PlayMode.Editor.HostMigrationPlayModeProcessTestCommand.Run -hostMigrationProcessResults <abs path> -hostMigrationProcessTimeout 180 -logFile <abs path>\playmode.log
```
