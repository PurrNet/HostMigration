using System;
using PurrNet.Packing;
using UnityEngine;

namespace PurrNet.HostMigration
{
    [Serializable]
    public struct HostMigrationEndpoint
    {
        [SerializeField] private string _address;
        [SerializeField] private ushort _port;

        public HostMigrationEndpoint(string address, ushort port)
        {
            _address = address;
            _port = port;
        }

        public string address => _address;

        public ushort port => _port;

        public bool isValid => !string.IsNullOrWhiteSpace(_address) && _port != 0;

        public override string ToString()
        {
            return isValid ? $"{_address}:{_port}" : "<unset>";
        }
    }

    [Serializable]
    public struct HostMigrationTarget
    {
        [SerializeField] private string _provider;
        [SerializeField] private string _address;
        [SerializeField] private ushort _port;
        [SerializeField] private string _sessionId;
        [SerializeField] private string _payloadJson;

        public HostMigrationTarget(string provider, string address, ushort port,
            string sessionId = null, string payloadJson = null)
        {
            _provider = provider;
            _address = address;
            _port = port;
            _sessionId = sessionId;
            _payloadJson = payloadJson;
        }

        public static HostMigrationTarget FromEndpoint(HostMigrationEndpoint endpoint,
            string provider = "direct", string sessionId = null)
        {
            return new HostMigrationTarget(provider, endpoint.address, endpoint.port, sessionId);
        }

        public string provider => _provider;

        public string address => _address;

        public ushort port => _port;

        public string sessionId => _sessionId;

        public string payloadJson => _payloadJson;

        public HostMigrationTarget WithSessionId(string sessionId)
        {
            return new HostMigrationTarget(_provider, _address, _port, sessionId, _payloadJson);
        }

        public HostMigrationEndpoint endpoint => new HostMigrationEndpoint(_address, _port);

        /// <summary>
        /// True when the target carries an opaque transport address. Some peer transports do
        /// not use ports, so this is intentionally broader than <see cref="hasDirectEndpoint"/>.
        /// </summary>
        public bool hasAddress => !string.IsNullOrWhiteSpace(_address);

        public bool hasDirectEndpoint => endpoint.isValid;

        public bool isValid =>
            hasAddress ||
            !string.IsNullOrWhiteSpace(_sessionId) ||
            !string.IsNullOrWhiteSpace(_payloadJson);

        public override string ToString()
        {
            if (hasAddress)
                return _port == 0
                    ? $"{_provider}:{_address}"
                    : $"{_provider}:{_address}:{_port}";

            if (!string.IsNullOrWhiteSpace(_sessionId))
                return $"{_provider}:session:{_sessionId}";

            return isValid ? $"{_provider}:payload" : "<unset>";
        }
    }

    /// <summary>
    /// Non-secret transport target advertised by a healthy host for one player. The payload is
    /// opaque to the orchestrator; the matching transport adapter owns its interpretation.
    /// Keeping this directory warm lets surviving peers rebind after an unclean host loss.
    /// </summary>
    [Serializable]
    public struct HostMigrationTransportTargetRecord : IPackedAuto
    {
        public PlayerID player;
        public string provider;
        public string address;
        public ushort port;
        public string sessionId;
        public string payload;

        public HostMigrationTransportTargetRecord(PlayerID player, HostMigrationTarget target)
        {
            this.player = player;
            provider = target.provider ?? string.Empty;
            address = target.address ?? string.Empty;
            port = target.port;
            sessionId = target.sessionId ?? string.Empty;
            payload = target.payloadJson ?? string.Empty;
        }

        public HostMigrationTarget target => new HostMigrationTarget(
            provider, address, port, sessionId, payload);

        public bool isValid => !player.isServer && !player.isBot && target.isValid;
    }

    [Serializable]
    internal struct HostMigrationTransportTargetSnapshot : IPackedAuto
    {
        public HostMigrationTransportTargetRecord[] records;

        public HostMigrationTransportTargetSnapshot(HostMigrationTransportTargetRecord[] records)
        {
            this.records = records ?? Array.Empty<HostMigrationTransportTargetRecord>();
        }
    }
}
