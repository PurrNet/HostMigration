# [1.1.0-preview.1](https://github.com/PurrNet/HostMigration/compare/v1.0.0...v1.1.0-preview.1) (2026-12-18)


### Features

* never elect players that cannot host, such as browser players without the relay ([455dfe5](https://github.com/PurrNet/HostMigration/commit/455dfe588f53658fe73b817ba5b8cacc70482a6f))

# 1.0.0 (2026-12-18)


### Bug Fixes

* a handoff that starts while a client returns to its host is still answered ([61f8874](https://github.com/PurrNet/HostMigration/commit/61f88749466c7a9e85bd21d17a371aca28e9d520))
* a kicked client leaves instead of starting a host migration ([3979866](https://github.com/PurrNet/HostMigration/commit/39798669b22bcb81406195c510f57d467663a828))
* a player that loses its connection before COMMIT tries the host first ([f69858e](https://github.com/PurrNet/HostMigration/commit/f69858e089a9c6e0bb768187a205a4d44e6f2fa1))
* a recovery after COMMIT backs off and ends at its own timeout ([7ec00ce](https://github.com/PurrNet/HostMigration/commit/7ec00ce09dad05605b901f7b1719fcb0e2b0cfaa))
* a transfer that reaches a server of another match fails instead of joining it ([894d365](https://github.com/PurrNet/HostMigration/commit/894d36572d87fc0fa3561bd817d3ada6294587d0))
* abandoned relay migrations no longer leave an entry behind ([8c0c379](https://github.com/PurrNet/HostMigration/commit/8c0c379803d9073d753743116f5cae6a238c7284))
* build against PurrNet dev and use its host migration, roster, peer route and relay claim APIs ([51a992f](https://github.com/PurrNet/HostMigration/commit/51a992f4920b6eb0cbccf60382b2d7dcf2ebb57a))
* clear the cached host, term and roster when a new session starts so a former host migrates on a later host loss ([4f713ea](https://github.com/PurrNet/HostMigration/commit/4f713eab26472a2e68b544bcef1d7d43d6024484))
* depend on PurrNet 1.26.0-beta.6 ([b3caefd](https://github.com/PurrNet/HostMigration/commit/b3caefdc4a9d4d25235581ba79944571b7847ed0))
* first attempt at the orchestration ([6bd4edf](https://github.com/PurrNet/HostMigration/commit/6bd4edfb9d42f7f2d2e1e8282082114d16407bc5))
* follow runtime transport swaps, keep reconnecting peers on the promoted roster, stop a leaving peer-route host at commit, and ignore a host's own disconnect ([e938cda](https://github.com/PurrNet/HostMigration/commit/e938cda90c6d2b8ef06d5ebd8be8ea3d1cf81670))
* leaving from a migration callback ends it once, and warn when player cookies are not shared ([d738c21](https://github.com/PurrNet/HostMigration/commit/d738c2150c308fdc9d171045188acb15540bb836))
* leaving or being kicked ends a running migration, and an elected player that cannot host makes way for the next ([8df3621](https://github.com/PurrNet/HostMigration/commit/8df3621a7cc7ded5be6f1db5bd61eddc3bf620a9))
* migrations recover when the elected player, the plan or the relay claim turns out wrong ([87b72ae](https://github.com/PurrNet/HostMigration/commit/87b72aee2b647862e245eaec16fd54c59527f82d))
* relay migrations follow only players of the match, survive a failed refresh, and a stalled host follows the winner ([ddc0217](https://github.com/PurrNet/HostMigration/commit/ddc02170f2dd190f549a6a3baf695a8bc0504ccd))
* relay migrations survive refused authorizations, failed room reads and slow direct connections ([7bc0d65](https://github.com/PurrNet/HostMigration/commit/7bc0d65d4ba7d1241951c614ae4139c6430bbebc))
* require PurrNet 1.26.0, the first stable version that reports kicks ([3d1a116](https://github.com/PurrNet/HostMigration/commit/3d1a1168c289955af884fadae8613483ec6e4f5a))
* require PurrNet 1.27.0-beta.10 ([0aa618d](https://github.com/PurrNet/HostMigration/commit/0aa618dcbaac073661942ee9a058d40cc5898569))
* require PurrNet 1.27.0-beta.14 ([916343e](https://github.com/PurrNet/HostMigration/commit/916343e68c4cff4f21cc3329c134da4fbf87a0ee))
* require PurrNet 1.27.0-beta.5, where a second handoff over the relay works ([1d031a1](https://github.com/PurrNet/HostMigration/commit/1d031a1c63615464b661cb0e0866107a7a912513))
* UDP and Steam players return to a host that is still there, and elect the next player when one never comes up ([07f1c6f](https://github.com/PurrNet/HostMigration/commit/07f1c6fe9354b4f950128c44f54080bd7f633cad))
* valentin is an idiot ([7caf679](https://github.com/PurrNet/HostMigration/commit/7caf679774717b4a29bac1d120d2943ac839aa47))


### Features

* warn when cookies live with the connection and add migrationHostReady for a promoted host that is back as host ([a3c4b1d](https://github.com/PurrNet/HostMigration/commit/a3c4b1d08a3c0fb48a98fdc5f31d7230634f656e))

# [1.0.0-preview.13](https://github.com/PurrNet/HostMigration/compare/v1.0.0-preview.12...v1.0.0-preview.13) (2026-12-18)


### Bug Fixes

* a handoff that starts while a client returns to its host is still answered ([61f8874](https://github.com/PurrNet/HostMigration/commit/61f88749466c7a9e85bd21d17a371aca28e9d520))
* a player that loses its connection before COMMIT tries the host first ([f69858e](https://github.com/PurrNet/HostMigration/commit/f69858e089a9c6e0bb768187a205a4d44e6f2fa1))
* a recovery after COMMIT backs off and ends at its own timeout ([7ec00ce](https://github.com/PurrNet/HostMigration/commit/7ec00ce09dad05605b901f7b1719fcb0e2b0cfaa))
* a transfer that reaches a server of another match fails instead of joining it ([894d365](https://github.com/PurrNet/HostMigration/commit/894d36572d87fc0fa3561bd817d3ada6294587d0))
* leaving from a migration callback ends it once, and warn when player cookies are not shared ([d738c21](https://github.com/PurrNet/HostMigration/commit/d738c2150c308fdc9d171045188acb15540bb836))
* relay migrations follow only players of the match, survive a failed refresh, and a stalled host follows the winner ([ddc0217](https://github.com/PurrNet/HostMigration/commit/ddc02170f2dd190f549a6a3baf695a8bc0504ccd))
* require PurrNet 1.27.0-beta.14 ([916343e](https://github.com/PurrNet/HostMigration/commit/916343e68c4cff4f21cc3329c134da4fbf87a0ee))

# [1.0.0-preview.12](https://github.com/PurrNet/HostMigration/compare/v1.0.0-preview.11...v1.0.0-preview.12) (2026-12-17)


### Bug Fixes

* leaving or being kicked ends a running migration, and an elected player that cannot host makes way for the next ([8df3621](https://github.com/PurrNet/HostMigration/commit/8df3621a7cc7ded5be6f1db5bd61eddc3bf620a9))
* relay migrations survive refused authorizations, failed room reads and slow direct connections ([7bc0d65](https://github.com/PurrNet/HostMigration/commit/7bc0d65d4ba7d1241951c614ae4139c6430bbebc))
* require PurrNet 1.27.0-beta.10 ([0aa618d](https://github.com/PurrNet/HostMigration/commit/0aa618dcbaac073661942ee9a058d40cc5898569))

# [1.0.0-preview.11](https://github.com/PurrNet/HostMigration/compare/v1.0.0-preview.10...v1.0.0-preview.11) (2026-12-17)


### Bug Fixes

* abandoned relay migrations no longer leave an entry behind ([8c0c379](https://github.com/PurrNet/HostMigration/commit/8c0c379803d9073d753743116f5cae6a238c7284))
* UDP and Steam players return to a host that is still there, and elect the next player when one never comes up ([07f1c6f](https://github.com/PurrNet/HostMigration/commit/07f1c6fe9354b4f950128c44f54080bd7f633cad))

# [1.0.0-preview.10](https://github.com/PurrNet/HostMigration/compare/v1.0.0-preview.9...v1.0.0-preview.10) (2026-12-17)


### Bug Fixes

* migrations recover when the elected player, the plan or the relay claim turns out wrong ([87b72ae](https://github.com/PurrNet/HostMigration/commit/87b72aee2b647862e245eaec16fd54c59527f82d))

# [1.0.0-preview.9](https://github.com/PurrNet/HostMigration/compare/v1.0.0-preview.8...v1.0.0-preview.9) (2026-12-17)


### Bug Fixes

* require PurrNet 1.27.0-beta.5, where a second handoff over the relay works ([1d031a1](https://github.com/PurrNet/HostMigration/commit/1d031a1c63615464b661cb0e0866107a7a912513))

# [1.0.0-preview.8](https://github.com/PurrNet/HostMigration/compare/v1.0.0-preview.7...v1.0.0-preview.8) (2026-12-17)


### Bug Fixes

* a kicked client leaves instead of starting a host migration ([3979866](https://github.com/PurrNet/HostMigration/commit/39798669b22bcb81406195c510f57d467663a828))
* require PurrNet 1.26.0, the first stable version that reports kicks ([3d1a116](https://github.com/PurrNet/HostMigration/commit/3d1a1168c289955af884fadae8613483ec6e4f5a))

# [1.0.0-preview.7](https://github.com/PurrNet/HostMigration/compare/v1.0.0-preview.6...v1.0.0-preview.7) (2026-11-06)


### Features

* warn when cookies live with the connection and add migrationHostReady for a promoted host that is back as host ([a3c4b1d](https://github.com/PurrNet/HostMigration/commit/a3c4b1d08a3c0fb48a98fdc5f31d7230634f656e))

# [1.0.0-preview.6](https://github.com/PurrNet/HostMigration/compare/v1.0.0-preview.5...v1.0.0-preview.6) (2026-11-06)


### Bug Fixes

* clear the cached host, term and roster when a new session starts so a former host migrates on a later host loss ([4f713ea](https://github.com/PurrNet/HostMigration/commit/4f713eab26472a2e68b544bcef1d7d43d6024484))

# [1.0.0-preview.5](https://github.com/PurrNet/HostMigration/compare/v1.0.0-preview.4...v1.0.0-preview.5) (2026-11-04)


### Bug Fixes

* follow runtime transport swaps, keep reconnecting peers on the promoted roster, stop a leaving peer-route host at commit, and ignore a host's own disconnect ([e938cda](https://github.com/PurrNet/HostMigration/commit/e938cda90c6d2b8ef06d5ebd8be8ea3d1cf81670))

# [1.0.0-preview.4](https://github.com/PurrNet/HostMigration/compare/v1.0.0-preview.3...v1.0.0-preview.4) (2026-11-04)


### Bug Fixes

* depend on PurrNet 1.26.0-beta.6 ([b3caefd](https://github.com/PurrNet/HostMigration/commit/b3caefdc4a9d4d25235581ba79944571b7847ed0))

# [1.0.0-preview.3](https://github.com/PurrNet/HostMigration/compare/v1.0.0-preview.2...v1.0.0-preview.3) (2026-11-04)


### Bug Fixes

* build against PurrNet dev and use its host migration, roster, peer route and relay claim APIs ([51a992f](https://github.com/PurrNet/HostMigration/commit/51a992f4920b6eb0cbccf60382b2d7dcf2ebb57a))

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

# [1.0.0-preview.2](https://github.com/PurrNet/HostMigration/compare/v1.0.0-preview.1...v1.0.0-preview.2) (2026-10-15)


### Bug Fixes

* add a README ([7caf679](https://github.com/PurrNet/HostMigration/commit/7caf679774717b4a29bac1d120d2943ac839aa47))

# 1.0.0-preview.1 (2026-06-20)


### Bug Fixes

* first attempt at the orchestration ([6bd4edf](https://github.com/PurrNet/HostMigration/commit/6bd4edfb9d42f7f2d2e1e8282082114d16407bc5))
