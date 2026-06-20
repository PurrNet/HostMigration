using NUnit.Framework;
using PurrNet.Transports;
using UnityEngine;

namespace PurrNet.HostMigration.Tests
{
    public sealed class PurrTransportRelayHostMigrationAdapterTests
    {
        [Test]
        public void BuildRelayUrlNormalizesSlash()
        {
            Assert.AreEqual("https://relay.example/migration/current",
                PurrTransportRelayHostMigrationAdapter.BuildRelayUrl("https://relay.example", "migration/current"));
            Assert.AreEqual("https://relay.example/migration/current",
                PurrTransportRelayHostMigrationAdapter.BuildRelayUrl("https://relay.example/", "/migration/current"));
        }

        [Test]
        public void PlayerIdHeaderUsesNumericId()
        {
            Assert.AreEqual("27",
                PurrTransportRelayHostMigrationAdapter.PlayerIdToHeader(HostMigrationContextFactory.Player(27)));
        }

        [Test]
        public void TryCreatePromotionTargetUsesPurrTransportRoom()
        {
            var rig = PurrTransportRig.Create();
            var adapter = ScriptableObject.CreateInstance<PurrTransportRelayHostMigrationAdapter>();
            try
            {
                rig.transport.masterServer = "https://relay.example/";
                rig.transport.roomName = "room-123";

                var context = rig.CreateContext(HostMigrationContextFactory.Player(5));
                Assert.IsTrue(adapter.TryCreatePromotionTarget(context, context.localPlayer,
                    out var target, out var failure), failure);

                Assert.AreEqual("purrtransport", target.provider);
                Assert.AreEqual("room-123", target.sessionId);
                StringAssert.Contains("\"masterServer\":\"https://relay.example/\"", target.payloadJson);
                StringAssert.Contains("\"roomName\":\"room-123\"", target.payloadJson);
                StringAssert.Contains("\"promotedPlayerId\":\"5\"", target.payloadJson);
            }
            finally
            {
                Object.DestroyImmediate(adapter);
                rig.Destroy();
            }
        }

        [Test]
        public void TryCreatePromotionTargetFailsWithoutRoomName()
        {
            var rig = PurrTransportRig.Create();
            var adapter = ScriptableObject.CreateInstance<PurrTransportRelayHostMigrationAdapter>();
            try
            {
                rig.transport.masterServer = "https://relay.example/";
                rig.transport.roomName = null;

                var context = rig.CreateContext(HostMigrationContextFactory.Player(5));
                Assert.IsFalse(adapter.TryCreatePromotionTarget(context, context.localPlayer,
                    out _, out var failure));

                StringAssert.Contains("room name", failure);
            }
            finally
            {
                Object.DestroyImmediate(adapter);
                rig.Destroy();
            }
        }

        private sealed class PurrTransportRig
        {
            private readonly GameObject _gameObject;

            public readonly NetworkManager networkManager;
            public readonly PurrTransport transport;

            private PurrTransportRig(GameObject gameObject, NetworkManager networkManager,
                PurrTransport transport)
            {
                _gameObject = gameObject;
                this.networkManager = networkManager;
                this.transport = transport;
            }

            public static PurrTransportRig Create()
            {
                var gameObject = new GameObject("PurrTransportRelayHostMigrationAdapterTests");
                var networkManager = gameObject.AddComponent<NetworkManager>();
                var transport = gameObject.AddComponent<PurrTransport>();
                networkManager.transport = transport;
                return new PurrTransportRig(gameObject, networkManager, transport);
            }

            public HostMigrationContext CreateContext(PlayerID localPlayer)
            {
                return new HostMigrationContext(networkManager, localPlayer, true,
                    new[] { localPlayer }, false, ConnectionState.Connected, ConnectionState.Disconnected);
            }

            public void Destroy()
            {
                Object.DestroyImmediate(_gameObject);
            }
        }
    }
}
