using System;
using PurrNet.Packing;

namespace PurrNet.HostMigration
{
    [Serializable]
    public struct HostMigrationHandoffRequest : IPackedAuto
    {
        public PlayerID leavingHostPlayer;
        public PlayerID promotedPlayer;

        public HostMigrationHandoffRequest(PlayerID leavingHostPlayer, PlayerID promotedPlayer)
        {
            this.leavingHostPlayer = leavingHostPlayer;
            this.promotedPlayer = promotedPlayer;
        }
    }
}
