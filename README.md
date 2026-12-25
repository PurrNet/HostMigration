# Host Migration for PurrNet Lion

Keeps a [PurrNet Lion](https://github.com/PurrNet/PurrNet) match going when the host leaves. Another player becomes the host and everyone else reconnects.

- Works with PurrTransport, UDP and Steam peer-to-peer
- Free and open source (MIT)
- Not needed with [PurrNet Cheetah](https://purrnet.dev/docs/cheetah), which has host migration built in

## Install

In Unity, open **Window → Package Manager → + → Install package from git URL**. Add these one at a time:

1. PurrNet Lion `1.27.0`

   ```text
   https://github.com/PurrNet/PurrNet.git?path=/Assets/PurrNet#v1.27.0
   ```

2. Host Migration `1.0.1`

   ```text
   https://github.com/PurrNet/HostMigration.git?path=/Assets/Tool#v1.0.1
   ```

## Setup

1. Add `HostMigrationOrchestrator` to your `NetworkManager` object.
2. In your Network Rules, under **Host Migration Rules**, turn on **Migrate As Host** and **Share Player Cookies With Peers**.

Migration now starts by itself when the host crashes or disconnects. If the host wants to leave, hand over first:

```csharp
orchestrator.BeginHostHandoff();
```

## Good to know

- The new host only keeps what it already had. Anything hidden from that player is lost.
- `StopClient()` leaves for good and ends a running migration.
- Kicked players don't migrate.
- **UDP and Steam:** a player whose internet drops for a few seconds can end up hosting an empty match. The relay prevents this.
- **UDP:** players can see each other's IP addresses, and the new host needs an open port.
- **1.1 preview:** browser (WebGL) players can only host through the relay. Turn off **Allow Hosting** on a player's orchestrator to stop them from hosting.

## Links

[Docs](https://purrnet.dev/docs/systems-and-modules/host-migration) · [1.0.1 guide](https://github.com/PurrNet/HostMigration/blob/v1.0.1/Assets/Tool/README.md) · [Discord](https://discord.gg/HnNKdkq9ta) · [MIT license](LICENSE)
