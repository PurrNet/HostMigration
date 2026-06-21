using System;
using PurrNet.Packing;

namespace PurrNet.HostMigration
{
    [Serializable]
    public struct HostMigrationHandoffRequest : IPackedAuto
    {
        public uint requestId;
        public PlayerID leavingHostPlayer;
        public PlayerID promotedPlayer;

        public HostMigrationHandoffRequest(PlayerID leavingHostPlayer, PlayerID promotedPlayer)
            : this(0, leavingHostPlayer, promotedPlayer)
        {
        }

        public HostMigrationHandoffRequest(uint requestId, PlayerID leavingHostPlayer, PlayerID promotedPlayer)
        {
            this.requestId = requestId;
            this.leavingHostPlayer = leavingHostPlayer;
            this.promotedPlayer = promotedPlayer;
        }
    }
}
