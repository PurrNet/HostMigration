using System;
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

        public HostMigrationPlan(HostMigrationDecision decision, PlayerID localPlayer,
            PlayerID promotedPlayer, HostMigrationEndpoint endpoint, string reason)
            : this(decision, localPlayer, promotedPlayer, HostMigrationTarget.FromEndpoint(endpoint),
                null, reason)
        {
        }

        public HostMigrationPlan(HostMigrationDecision decision, PlayerID localPlayer,
            PlayerID promotedPlayer, HostMigrationTarget target,
            HostMigrationTransportAdapter transportAdapter, string reason)
        {
            _decision = decision;
            _localPlayer = localPlayer;
            _promotedPlayer = promotedPlayer;
            _target = target;
            _transportAdapter = transportAdapter;
            _reason = reason ?? string.Empty;
        }

        public HostMigrationDecision decision => _decision;

        public PlayerID localPlayer => _localPlayer;

        public PlayerID promotedPlayer => _promotedPlayer;

        public HostMigrationTarget target => _target;

        public HostMigrationEndpoint endpoint => _target.endpoint;

        public HostMigrationTransportAdapter transportAdapter => _transportAdapter;

        public string reason => _reason;

        public bool shouldPromote => _decision == HostMigrationDecision.PromoteToServer;

        public bool shouldTransfer => _decision == HostMigrationDecision.TransferToServer;
    }
}
