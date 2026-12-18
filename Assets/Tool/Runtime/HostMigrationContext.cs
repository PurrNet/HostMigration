using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using PurrNet.Transports;

[assembly: InternalsVisibleTo("PurrNet.HostMigration.Tests.EditMode")]
[assembly: InternalsVisibleTo("PurrNet.HostMigration.Tests.PlayMode.Editor")]
[assembly: InternalsVisibleTo("PurrNet.HostMigration.Tests.Live")]
[assembly: InternalsVisibleTo("PurrNet.HostMigration.Tests.PlayMode")]

namespace PurrNet.HostMigration
{
    public sealed class HostMigrationContext
    {
        private readonly PlayerID[] _players;
        private readonly HostMigrationTransportTargetRecord[] _transportTargets;
        private readonly PlayerID[] _playersThatCannotHost;

        internal HostMigrationContext(NetworkManager networkManager, PlayerID localPlayer,
            bool hasLocalPlayer, PlayerID[] players, bool wasHost,
            ConnectionState clientState, ConnectionState serverState,
            HostMigrationHandoffAuthorization handoffAuthorization = default,
            bool isGracefulHandoff = false,
            PlayerID authoritativeHostPlayer = default,
            bool hasAuthoritativeHostPlayer = false,
            string migrationAttemptId = null,
            bool isHandoffRecovery = false,
            PlayerID recoveryExcludedPlayer = default,
            bool hasRecoveryExcludedPlayer = false,
            string sessionId = null,
            HostMigrationTransportTargetRecord[] transportTargets = null,
            uint authoritativeHostTerm = 0,
            bool isUncommittedHandoffRecovery = false,
            PlayerID[] playersThatCannotHost = null)
        {
            _playersThatCannotHost = playersThatCannotHost == null || playersThatCannotHost.Length == 0
                ? Array.Empty<PlayerID>()
                : (PlayerID[])playersThatCannotHost.Clone();
            this.isUncommittedHandoffRecovery = isUncommittedHandoffRecovery;
            this.networkManager = networkManager;
            this.localPlayer = localPlayer;
            this.hasLocalPlayer = hasLocalPlayer;
            _players = players ?? Array.Empty<PlayerID>();
            this.wasHost = wasHost;
            this.clientState = clientState;
            this.serverState = serverState;
            this.handoffAuthorization = handoffAuthorization;
            this.isGracefulHandoff = isGracefulHandoff;
            this.authoritativeHostPlayer = authoritativeHostPlayer;
            this.hasAuthoritativeHostPlayer = hasAuthoritativeHostPlayer;
            this.migrationAttemptId = migrationAttemptId ?? string.Empty;
            this.isHandoffRecovery = isHandoffRecovery;
            this.recoveryExcludedPlayer = recoveryExcludedPlayer;
            this.hasRecoveryExcludedPlayer = hasRecoveryExcludedPlayer;
            this.sessionId = sessionId ?? string.Empty;
            this.authoritativeHostTerm = hasAuthoritativeHostPlayer ? authoritativeHostTerm : 0;
            _transportTargets = transportTargets == null || transportTargets.Length == 0
                ? Array.Empty<HostMigrationTransportTargetRecord>()
                : (HostMigrationTransportTargetRecord[])transportTargets.Clone();
        }

        public NetworkManager networkManager { get; }

        public PlayerID localPlayer { get; }

        public bool hasLocalPlayer { get; }

        public IReadOnlyList<PlayerID> players => _players;

        public bool wasHost { get; }

        public ConnectionState clientState { get; }

        public ConnectionState serverState { get; }

        /// <summary>
        /// Private, adapter-specific authorization sent only to the selected replacement host.
        /// This is empty for unclean host loss and for adapters that do not require authorization.
        /// </summary>
        public HostMigrationHandoffAuthorization handoffAuthorization { get; }

        /// <summary>
        /// True when the leaving host selected the replacement through READY/COMMIT.
        /// Relay adapters must not use unclean-loss election fallbacks in this mode.
        /// </summary>
        public bool isGracefulHandoff { get; }

        /// <summary>
        /// True while resolving any accepted graceful handoff, including irreversible
        /// post-COMMIT recovery. The previously authoritative host is not a reconnect target
        /// in this mode even if the relay has not fenced its old socket yet.
        /// </summary>
        public bool isHandoffRecovery { get; }

        /// <summary>
        /// A handoff recovery where this player lost its connection before it saw COMMIT. The leaving host may have
        /// aborted and still be hosting, so it is a reconnect target as after an ordinary lost connection.
        /// </summary>
        public bool isUncommittedHandoffRecovery { get; }

        /// <summary>
        /// Candidate excluded from reclaiming the same failed transition reservation. Relay
        /// adapters may let this player advance a later vacant generation only when no other
        /// locally eligible winner remains.
        /// </summary>
        public PlayerID recoveryExcludedPlayer { get; }

        public bool hasRecoveryExcludedPlayer { get; }

        public bool isLocalRecoveryCandidateExcluded =>
            hasRecoveryExcludedPlayer && hasLocalPlayer &&
            recoveryExcludedPlayer == localPlayer;

        public PlayerID authoritativeHostPlayer { get; }

        public bool hasAuthoritativeHostPlayer { get; }

        /// <summary>The current host's migration term, or 0 when no authoritative host is known.</summary>
        public uint authoritativeHostTerm { get; }

        /// <summary>
        /// Stable opaque correlation ID for every adapter call made by one bounded migration.
        /// Adapters use it to preserve external idempotency keys across in-attempt retries.
        /// </summary>
        public string migrationAttemptId { get; }

        /// <summary>
        /// Stable opaque session generated by the original host and retained across promotions.
        /// An authoritative transport session/incarnation may replace it in a resolved target.
        /// </summary>
        public string sessionId { get; }

        public bool TryGetTransportTarget(PlayerID player, out HostMigrationTarget target)
        {
            for (int i = 0; i < _transportTargets.Length; i++)
            {
                var record = _transportTargets[i];
                if (record.player != player || !record.isValid)
                    continue;

                target = record.target;
                return true;
            }

            target = default;
            return false;
        }

        public bool ContainsPlayer(PlayerID player)
        {
            for (int i = 0; i < _players.Length; i++)
            {
                if (_players[i] == player)
                    return true;
            }

            return false;
        }

        /// <summary>
        /// Players that cannot host, such as browser players when the transport has no relay: a browser cannot
        /// accept connections. The built-in election skips them; a custom strategy should too.
        /// </summary>
        public IReadOnlyList<PlayerID> playersThatCannotHost => _playersThatCannotHost;

        /// <summary>
        /// True for a human player that can host. False for the server, bots and
        /// <see cref="playersThatCannotHost"/>.
        /// </summary>
        public bool CanHost(PlayerID player)
        {
            if (player.isServer || player.isBot)
                return false;

            for (int i = 0; i < _playersThatCannotHost.Length; i++)
            {
                if (_playersThatCannotHost[i] == player)
                    return false;
            }

            return true;
        }

        public bool ContainsEligiblePlayer(PlayerID player)
        {
            if (player.isServer || player.isBot)
                return false;

            for (int i = 0; i < _players.Length; i++)
            {
                var candidate = _players[i];
                if (!candidate.isServer && !candidate.isBot && candidate == player)
                    return true;
            }

            return false;
        }
    }
}
