using System;
using PurrNet.Packing;

namespace PurrNet.HostMigration
{
    [Serializable]
    public struct HostMigrationHandoffAcknowledgement : IPackedAuto
    {
        public uint requestId;
        public PlayerID leavingHostPlayer;
        public PlayerID promotedPlayer;

        public HostMigrationHandoffAcknowledgement(uint requestId, PlayerID leavingHostPlayer,
            PlayerID promotedPlayer)
        {
            this.requestId = requestId;
            this.leavingHostPlayer = leavingHostPlayer;
            this.promotedPlayer = promotedPlayer;
        }
    }
}
