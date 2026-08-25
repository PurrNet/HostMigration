using System;
using System.Collections.Generic;
using UnityEngine;

namespace PurrNet.HostMigration
{
    [Serializable]
    public sealed class HostMigrationPlan
    {
        [SerializeField] private HostMigrationDecision _decision;
        [SerializeField] private PlayerID _localPlayer;
        [SerializeField] private PlayerID _promotedPlayer;
        [SerializeField] private HostMigrationTarget _target;
        [SerializeField] private HostMigrationTransportAdapter _transportAdapter;
        [SerializeField] private string _reason;
        [SerializeField] private uint _hostTerm;
        [SerializeField] private bool _isAuthoritativeHostReconnect;
        [SerializeField] private PlayerID[] _expectedPlayers;
        [NonSerialized] private IReadOnlyList<PlayerID> _expectedPlayersView;

        public HostMigrationPlan(HostMigrationDecision decision, PlayerID localPlayer,
            PlayerID promotedPlayer, HostMigrationEndpoint endpoint, string reason)
            : this(decision, localPlayer, promotedPlayer, HostMigrationTarget.FromEndpoint(endpoint),
                null, reason, 0)
        {
        }

        public HostMigrationPlan(HostMigrationDecision decision, PlayerID localPlayer,
            PlayerID promotedPlayer, HostMigrationTarget target,
            HostMigrationTransportAdapter transportAdapter, string reason, uint hostTerm = 0,
            bool isAuthoritativeHostReconnect = false,
            IReadOnlyList<PlayerID> expectedPlayers = null)
        {
            _decision = decision;
            _localPlayer = localPlayer;
            _promotedPlayer = promotedPlayer;
            _target = target;
            _transportAdapter = transportAdapter;
            _reason = reason ?? string.Empty;
            _hostTerm = hostTerm;
            _isAuthoritativeHostReconnect = isAuthoritativeHostReconnect;
            _expectedPlayers = HostMigrationRoster.Normalize(expectedPlayers);
            _expectedPlayersView = Array.AsReadOnly(_expectedPlayers);
        }

        public HostMigrationDecision decision => _decision;

        public PlayerID localPlayer => _localPlayer;

        public PlayerID promotedPlayer => _promotedPlayer;

        public HostMigrationTarget target => _target;

        public HostMigrationEndpoint endpoint => _target.endpoint;

        public HostMigrationTransportAdapter transportAdapter => _transportAdapter;

        public string reason => _reason;

        /// <summary>
        /// Authoritative migration epoch for this resolved plan. Zero means the transport does
        /// not provide an external epoch and the orchestrator's cached term is used.
        /// </summary>
        public uint hostTerm => _hostTerm;

        /// <summary>
        /// True when relay state proved that the authoritative host never migrated and this
        /// client is only reconnecting to it. The host term is preserved.
        /// </summary>
        public bool isAuthoritativeHostReconnect => _isAuthoritativeHostReconnect;

        /// <summary>
        /// Immutable human-player roster observed at the migration cut. Promotion and transfer
        /// consumers use it as continuity input; the promoted candidate's retained state and
        /// first authoritative snapshot remain the best-effort source of truth.
        /// </summary>
        public IReadOnlyList<PlayerID> expectedPlayers
        {
            get
            {
                if (_expectedPlayers == null || _expectedPlayers.Length == 0)
                    return Array.Empty<PlayerID>();

                return _expectedPlayersView ??= Array.AsReadOnly(_expectedPlayers);
            }
        }

        public bool ContainsExpectedPlayer(PlayerID player)
        {
            return HostMigrationRoster.Contains(_expectedPlayers, player);
        }

        public bool shouldPromote => _decision == HostMigrationDecision.PromoteToServer;

        public bool shouldTransfer => _decision == HostMigrationDecision.TransferToServer;
    }

    internal static class HostMigrationRoster
    {
        public static PlayerID[] Normalize(IReadOnlyList<PlayerID> players,
            bool hasExcludedPlayer = false, PlayerID excludedPlayer = default)
        {
            if (players == null || players.Count == 0)
                return Array.Empty<PlayerID>();

            var normalized = new List<PlayerID>(players.Count);
            for (int i = 0; i < players.Count; i++)
            {
                var player = players[i];
                if (player.isServer || player.isBot ||
                    (hasExcludedPlayer && player == excludedPlayer) ||
                    Contains(normalized, player))
                    continue;

                normalized.Add(player);
            }

            normalized.Sort((left, right) => left.id.value.CompareTo(right.id.value));
            return normalized.ToArray();
        }

        public static bool Contains(IReadOnlyList<PlayerID> players, PlayerID player)
        {
            if (players == null)
                return false;

            for (int i = 0; i < players.Count; i++)
            {
                if (players[i] == player)
                    return true;
            }

            return false;
        }

        public static PlayerID[] Include(IReadOnlyList<PlayerID> players, PlayerID player)
        {
            if (player.isServer || player.isBot || Contains(players, player))
                return Normalize(players);

            var count = players?.Count ?? 0;
            var expanded = new PlayerID[count + 1];
            for (int i = 0; i < count; i++)
                expanded[i] = players[i];
            expanded[count] = player;
            return Normalize(expanded);
        }

        public static bool SequenceEqual(IReadOnlyList<PlayerID> left,
            IReadOnlyList<PlayerID> right)
        {
            var leftCount = left?.Count ?? 0;
            var rightCount = right?.Count ?? 0;
            if (leftCount != rightCount)
                return false;

            for (int i = 0; i < leftCount; i++)
            {
                if (left[i] != right[i])
                    return false;
            }

            return true;
        }
    }
}
