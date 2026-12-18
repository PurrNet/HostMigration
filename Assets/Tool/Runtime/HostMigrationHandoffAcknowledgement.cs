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
        public uint protocolVersion;
        public string compatibilityFingerprint;

        public HostMigrationHandoffAcknowledgement(uint requestId, PlayerID leavingHostPlayer,
            PlayerID promotedPlayer)
            : this(requestId, leavingHostPlayer, promotedPlayer,
                HostMigrationCompatibility.ProtocolVersion,
                HostMigrationCompatibility.CreateFingerprint(null))
        {
        }

        public HostMigrationHandoffAcknowledgement(uint requestId, PlayerID leavingHostPlayer,
            PlayerID promotedPlayer, uint protocolVersion, string compatibilityFingerprint)
        {
            this.requestId = requestId;
            this.leavingHostPlayer = leavingHostPlayer;
            this.promotedPlayer = promotedPlayer;
            this.protocolVersion = protocolVersion;
            this.compatibilityFingerprint = compatibilityFingerprint ?? string.Empty;
        }

        public bool Matches(HostMigrationHandoffRequest request)
        {
            return requestId == request.requestId &&
                   leavingHostPlayer == request.leavingHostPlayer &&
                   promotedPlayer == request.promotedPlayer &&
                   protocolVersion == request.protocolVersion &&
                   string.Equals(compatibilityFingerprint,
                       request.compatibilityFingerprint, StringComparison.Ordinal);
        }
    }
}
