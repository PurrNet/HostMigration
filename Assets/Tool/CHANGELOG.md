# Unreleased

### Breaking Changes

* require PurrNet `dev` after `1.26.0-beta.5`; the unmerged PurrNet host-migration branch APIs are no longer used
* drive PurrNet's `PromoteToServer()` / `TransferToNewServer()` through an awaitable wrapper bounded by
  `hostMigrationTimeout` and cancelled through `CancelHostMigration()`; success is a connected server (promotion) or a
  connected client with a ready local player (transfer)
* `HostMigrationTransportAdapter.ShouldRetryAfterTransitionFailure` now receives a `HostMigrationTransitionOutcome`
* remove session/term-scoped reconciliation (`ConfigureHostMigrationSession`, transition options) and the
  session/term overloads of `ConfirmHostMigrationPlayerDeparture` and `FinalizeHostMigrationRoster`
* `migrationPlayerReady` is now `Action<PlayerID>` and `migrationRosterCompleted` is now `Action`, forwarded from
  PurrNet's promoted-host roster
* rewrite `PurrTransportRelayHostMigrationAdapter` on `PurrTransport.ClaimHostMigrationAsync` /
  `AuthorizeHostMigrationAsync`: activation leases, claim IDs and indeterminate-activation reconciliation are gone;
  the bundled adapter asset is removed (the adapter is created automatically)

### Features

* keep the client world across failed promotion or transfer attempts (`keepClientStateOnFailedHostMigration`) so
  adapter retries start from it, and release it when the migration gives up
* forward the promoted host's roster: `pendingHostMigrationPlayers`, `isHostMigrationRosterPending`,
  `ConfirmHostMigrationPlayerDeparture(PlayerID)`, `migrationPlayerReady`, `migrationPlayerDeparted`,
  `migrationRosterCompleted`; the rejoin grace follows `Migration Timeout Seconds`
* use `NetworkManager.onClientDisconnected` and its `wasLocalRequest` to tell local disconnects from host loss
* PurrTransport relay rooms: lost-host claims fence on the generation PurrTransport got from the join details
  (read from `/migration/current` only on older relays), retry briefly while the relay still sees the old host
  (`host_connected`), and transfer to the relay's winner after a lost race (`generation_mismatch`)
* relay graceful handoff: the leaving host gets a one-use authorization from `/migration/authorize` and sends it
  privately to the nominee, who claims while the old host is still connected; needs a PurrLay relay with
  `/migration/authorize`
* classify relay refusals by `RelayMigrationRejectedException.code`, with message checks kept for older relays
* automatic peer routes for `UDPTransport` and peer-to-peer `SteamTransport` through
  `IHostMigrationPeerEndpointTransport`
* add `HostMigrationContext.authoritativeHostTerm`

# 1.0.0-preview.2 (2026-08-23)

### Bug Fixes

* use PurrNet's correlated disconnect and bounded transition APIs
* track and replicate the authoritative host player across repeated migrations
* add READY/COMMIT/ABORT graceful handoff with private post-READY authorization
* reject graceful PREPARE/READY across mismatched host-migration protocols or application/package/content contracts
* gate graceful host nominees on the authenticated roster and complete registered-scene loading, with a final pre-COMMIT recheck
* ignore unassigned private scenes when checking a nominee while still requiring every public and assigned scene
* authenticate relay state, fence idempotent claims, and activate only after full PurrNet readiness
* converge divergent clients on active relay generations with expired-lease CAS recovery
* preserve and reconcile indeterminate distributed activation instead of tearing down a possible host
* recover partial COMMIT, expired-grant, empty-snapshot, and post-claim readiness failures through relay authority
* fence stale repeated PREPARE terms and use POST for relay authorization/claim mutations
* reject relay claims that omit the complete host connection capability or return invalid ports
* validate relay migration base URLs without imposing a transport policy on trusted co-op deployments
* keep relay activation descriptors on PurrTransport instead of leaking provider DTOs through PurrNet's generic contract
* bind authenticated relay state and claim responses to the originally requested room
* exclude bots from election/readiness and publish host terms only after successful activation
* bound relay and adapter work, await transition rollback, and guarantee correlated cleanup
* add automatic PurrTransport configuration plus completion, failure, and abort integration events
* scope scene reconciliation by relay incarnation plus authoritative host term
* retain compatible Unity scenes in place and carry their authoritative active-scene selection
* reconcile scene manifests availability-first by staging missing Single bases Additive, retaining
  the local physical world, and replacing only incompatible network roots
* transactionally adopt a unique pristine preloaded build scene without replaying public scene lifecycle
* carry the leaving host's player roster through graceful PREPARE as best-effort continuity input
* generate and preserve a transport-neutral session ID so direct/custom migrations reconcile without adapter ceremony
* replicate an opaque PlayerID-to-peer-endpoint directory and auto-adapt Steam/custom peer transports
* make graceful application compatibility explicit and optional instead of inferring build/package versions
* treat the promoted peer's retained roster as reality, admit unrelated joins, and automatically reconcile peers that remain absent after one migration-timeout grace period
* abort graceful COMMIT when private authorization no longer matches the preflight incarnation and host term

# 1.0.0-preview.1 (2026-06-20)


### Bug Fixes

* first attempt at the orchestration ([6bd4edf](https://github.com/PurrNet/HostMigration/commit/6bd4edfb9d42f7f2d2e1e8282082114d16407bc5))
