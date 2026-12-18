using System;
using PurrNet.Packing;

namespace PurrNet.HostMigration
{
    /// <summary>
    /// Sent by a player to the host when it cannot host (or can again). A browser cannot accept connections, so it
    /// can host only through a relay.
    /// </summary>
    [Serializable]
    internal struct HostMigrationHostingSupport : IPackedAuto
    {
        public bool canHost;

        public HostMigrationHostingSupport(bool canHost)
        {
            this.canHost = canHost;
        }
    }

    /// <summary>
    /// Sent by the host to every player: who cannot host. Every player elects from the same list after the host is
    /// lost.
    /// </summary>
    [Serializable]
    internal struct HostMigrationHostingSupportSnapshot : IPackedAuto
    {
        public PlayerID[] playersThatCannotHost;

        public HostMigrationHostingSupportSnapshot(PlayerID[] playersThatCannotHost)
        {
            this.playersThatCannotHost = playersThatCannotHost ?? Array.Empty<PlayerID>();
        }
    }
}
