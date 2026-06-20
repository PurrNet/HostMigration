using System;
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
            string provider = "direct")
        {
            return new HostMigrationTarget(provider, endpoint.address, endpoint.port);
        }

        public string provider => _provider;

        public string address => _address;

        public ushort port => _port;

        public string sessionId => _sessionId;

        public string payloadJson => _payloadJson;

        public HostMigrationEndpoint endpoint => new HostMigrationEndpoint(_address, _port);

        public bool hasDirectEndpoint => endpoint.isValid;

        public bool isValid =>
            hasDirectEndpoint ||
            !string.IsNullOrWhiteSpace(_sessionId) ||
            !string.IsNullOrWhiteSpace(_payloadJson);

        public override string ToString()
        {
            if (hasDirectEndpoint)
                return $"{_provider}:{_address}:{_port}";

            if (!string.IsNullOrWhiteSpace(_sessionId))
                return $"{_provider}:session:{_sessionId}";

            return isValid ? $"{_provider}:payload" : "<unset>";
        }
    }
}
