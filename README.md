# PurrNet Host Migration

Keeps a [PurrNet](https://github.com/PurrNet/PurrNet) match going when the host leaves. Another player becomes the host and everyone else reconnects to them.

Works with PurrTransport, UDP and Steam peer-to-peer.

## Install

Add this Git URL in Unity's Package Manager:

```
https://github.com/PurrNet/HostMigration.git?path=/Assets/Tool#dev
```

Needs PurrNet `1.27.0-beta.14` or newer.

## Setup

1. Add `HostMigrationOrchestrator` to your `NetworkManager` object.
2. In your Network Rules, under **Host Migration Rules**, turn on **Migrate As Host** and **Share Player Cookies With Peers**.

If the host crashes or loses connection, migration now starts by itself.

If the host wants to leave, hand over first:

```csharp
orchestrator.BeginHostHandoff();
```

## Good to know

- The new host can only keep what it already had. Anything hidden from that player is lost.
- To leave for good, call `StopClient()`. It also ends a migration that is running.
- Kicked players don't migrate.
- Browser (WebGL) players can only host through the relay. On other transports they are never picked as host. To keep
  other players from hosting, turn off **Allow Hosting** on their orchestrator.
- On UDP and Steam, a player whose internet drops for more than a few seconds can end up hosting an empty match. The relay prevents this.
- On UDP, players can see each other's IP addresses, and the new host has to be reachable (open port).

See the [full guide](Assets/Tool/README.md) for events, custom host selection and other transports.

## License

[MIT](LICENSE)
