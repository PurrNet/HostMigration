using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using PurrNet.Packing;

namespace PurrNet.HostMigration
{
    internal static class HostMigrationCompatibility
    {
        internal const uint ProtocolVersion = 1;
        internal const int FingerprintLength = 64;

        internal static string CreateFingerprint(string applicationCompatibilityId)
        {
            if (string.IsNullOrWhiteSpace(applicationCompatibilityId))
                return string.Empty;

            using (var sha256 = SHA256.Create())
            {
                var bytes = sha256.ComputeHash(
                    Encoding.UTF8.GetBytes(applicationCompatibilityId.Trim()));
                var fingerprint = new StringBuilder(bytes.Length * 2);
                for (int i = 0; i < bytes.Length; i++)
                    fingerprint.Append(bytes[i].ToString("x2"));
                return fingerprint.ToString();
            }
        }

        internal static bool IsValidFingerprint(string fingerprint)
        {
            if (string.IsNullOrEmpty(fingerprint))
                return true;

            if (fingerprint == null || fingerprint.Length != FingerprintLength)
                return false;

            for (int i = 0; i < fingerprint.Length; i++)
            {
                var value = fingerprint[i];
                if ((value < '0' || value > '9') && (value < 'a' || value > 'f'))
                    return false;
            }

            return true;
        }
    }

    [Serializable]
    public struct HostMigrationHandoffRequest : IPackedAuto
    {
        public uint requestId;
        public PlayerID leavingHostPlayer;
        public PlayerID promotedPlayer;
        public uint nextHostTerm;
        public bool requiresAuthorization;
        public PlayerID[] expectedPlayers;
        public uint protocolVersion;
        public string compatibilityFingerprint;

        public HostMigrationHandoffRequest(PlayerID leavingHostPlayer, PlayerID promotedPlayer)
            : this(0, leavingHostPlayer, promotedPlayer)
        {
        }

        public HostMigrationHandoffRequest(uint requestId, PlayerID leavingHostPlayer, PlayerID promotedPlayer)
            : this(requestId, leavingHostPlayer, promotedPlayer, 0, false)
        {
        }

        public HostMigrationHandoffRequest(uint requestId, PlayerID leavingHostPlayer, PlayerID promotedPlayer,
            uint nextHostTerm, bool requiresAuthorization,
            IReadOnlyList<PlayerID> expectedPlayers = null)
            : this(requestId, leavingHostPlayer, promotedPlayer, nextHostTerm,
                requiresAuthorization, expectedPlayers,
                HostMigrationCompatibility.ProtocolVersion,
                HostMigrationCompatibility.CreateFingerprint(null))
        {
        }

        public HostMigrationHandoffRequest(uint requestId, PlayerID leavingHostPlayer,
            PlayerID promotedPlayer, uint nextHostTerm, bool requiresAuthorization,
            IReadOnlyList<PlayerID> expectedPlayers, uint protocolVersion,
            string compatibilityFingerprint)
        {
            this.requestId = requestId;
            this.leavingHostPlayer = leavingHostPlayer;
            this.promotedPlayer = promotedPlayer;
            this.nextHostTerm = nextHostTerm;
            this.requiresAuthorization = requiresAuthorization;
            this.expectedPlayers = HostMigrationRoster.Normalize(expectedPlayers,
                true, leavingHostPlayer);
            this.protocolVersion = protocolVersion;
            this.compatibilityFingerprint = compatibilityFingerprint ?? string.Empty;
        }
    }

    [Serializable]
    public struct HostMigrationHandoffAuthorization : IPackedAuto
    {
        public uint requestId;
        public string provider;
        public string payload;

        public HostMigrationHandoffAuthorization(uint requestId, string provider, string payload)
        {
            this.requestId = requestId;
            this.provider = provider ?? string.Empty;
            this.payload = payload ?? string.Empty;
        }

        public bool isValid => requestId != 0 && !string.IsNullOrWhiteSpace(provider) &&
                               !string.IsNullOrWhiteSpace(payload);
    }

    [Serializable]
    public struct HostMigrationHostState : IPackedAuto
    {
        public PlayerID hostPlayer;
        public uint term;
        public string sessionId;

        public HostMigrationHostState(PlayerID hostPlayer, uint term)
            : this(hostPlayer, term, null)
        {
        }

        public HostMigrationHostState(PlayerID hostPlayer, uint term, string sessionId)
        {
            this.hostPlayer = hostPlayer;
            this.term = term;
            this.sessionId = sessionId ?? string.Empty;
        }
    }

    [Serializable]
    public struct HostMigrationHandoffAbort : IPackedAuto
    {
        public uint requestId;
        public PlayerID leavingHostPlayer;
        public PlayerID promotedPlayer;
        public string reason;

        public HostMigrationHandoffAbort(uint requestId, PlayerID leavingHostPlayer,
            PlayerID promotedPlayer, string reason)
        {
            this.requestId = requestId;
            this.leavingHostPlayer = leavingHostPlayer;
            this.promotedPlayer = promotedPlayer;
            this.reason = reason ?? string.Empty;
        }

        public bool Matches(HostMigrationHandoffRequest request)
        {
            return requestId == request.requestId &&
                   leavingHostPlayer == request.leavingHostPlayer &&
                   promotedPlayer == request.promotedPlayer;
        }
    }

    [Serializable]
    public struct HostMigrationHandoffCommit : IPackedAuto
    {
        public uint requestId;
        public PlayerID leavingHostPlayer;
        public PlayerID promotedPlayer;
        public uint nextHostTerm;

        public HostMigrationHandoffCommit(uint requestId, PlayerID leavingHostPlayer,
            PlayerID promotedPlayer, uint nextHostTerm)
        {
            this.requestId = requestId;
            this.leavingHostPlayer = leavingHostPlayer;
            this.promotedPlayer = promotedPlayer;
            this.nextHostTerm = nextHostTerm;
        }

        public bool Matches(HostMigrationHandoffRequest request)
        {
            return requestId == request.requestId &&
                   leavingHostPlayer == request.leavingHostPlayer &&
                   promotedPlayer == request.promotedPlayer &&
                   nextHostTerm == request.nextHostTerm;
        }
    }
}
