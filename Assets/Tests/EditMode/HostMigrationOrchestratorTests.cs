using NUnit.Framework;
using PurrNet.Transports;
using UnityEngine;

namespace PurrNet.HostMigration.Tests
{
    public sealed class HostMigrationOrchestratorTests
    {
        [Test]
        public void TryCreatePlanIgnoresDepartedHostLocalPlayer()
        {
            var rig = OrchestratorRig.Create();
            try
            {
                var deadHostLocalPlayer = HostMigrationContextFactory.Player(1);
                var localPlayer = HostMigrationContextFactory.Player(5);
                var fallbackPlayer = HostMigrationContextFactory.Player(7);

                rig.orchestrator.RecordLocalPlayer(localPlayer);
                rig.orchestrator.RecordPlayerJoined(deadHostLocalPlayer);
                rig.orchestrator.RecordPlayerJoined(fallbackPlayer);
                rig.orchestrator.RecordPlayerLeft(deadHostLocalPlayer);

                Assert.IsTrue(rig.orchestrator.TryCreatePlan(out var plan));
                Assert.AreEqual(HostMigrationDecision.PromoteToServer, plan.decision);
                Assert.AreEqual(localPlayer, plan.promotedPlayer);
            }
            finally
            {
                rig.Destroy();
            }
        }

        [Test]
        public void TryCreatePlanUsesEndpointProviderForTransferPlan()
        {
            var rig = OrchestratorRig.Create();
            var adapter = ScriptableObject.CreateInstance<DirectEndpointHostMigrationTransportAdapter>();
            var provider = ScriptableObject.CreateInstance<RecordingEndpointProvider>();
            try
            {
                var localPlayer = HostMigrationContextFactory.Player(5);
                var promotedPlayer = HostMigrationContextFactory.Player(2);
                provider.endpoint = new HostMigrationEndpoint("10.0.0.2", 9002);
                adapter.endpointProvider = provider;
                adapter.requireEndpointForTransfer = true;

                rig.orchestrator.RecordLocalPlayer(localPlayer);
                rig.orchestrator.RecordPlayerJoined(promotedPlayer);
                rig.orchestrator.transportAdapter = adapter;

                Assert.IsTrue(rig.orchestrator.TryCreatePlan(out var plan));
                Assert.IsTrue(plan.shouldTransfer);
                Assert.AreEqual(promotedPlayer, plan.promotedPlayer);
                Assert.AreEqual("10.0.0.2", plan.endpoint.address);
                Assert.AreEqual(9002, plan.endpoint.port);
                Assert.AreEqual("direct", plan.target.provider);
                Assert.AreSame(adapter, plan.transportAdapter);
                Assert.AreEqual(1, provider.callCount);
                Assert.AreEqual(promotedPlayer, provider.promotedPlayer);
                Assert.AreSame(rig.networkManager, provider.context.networkManager);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(adapter);
                UnityEngine.Object.DestroyImmediate(provider);
                rig.Destroy();
            }
        }

        [Test]
        public void TryCreatePlanFailsWhenDirectTransferRequiresMissingEndpoint()
        {
            var rig = OrchestratorRig.Create();
            var adapter = ScriptableObject.CreateInstance<DirectEndpointHostMigrationTransportAdapter>();
            try
            {
                var localPlayer = HostMigrationContextFactory.Player(5);
                var promotedPlayer = HostMigrationContextFactory.Player(2);
                adapter.requireEndpointForTransfer = true;

                rig.orchestrator.RecordLocalPlayer(localPlayer);
                rig.orchestrator.RecordPlayerJoined(promotedPlayer);
                rig.orchestrator.transportAdapter = adapter;

                Assert.IsFalse(rig.orchestrator.TryCreatePlan(out _));
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(adapter);
                rig.Destroy();
            }
        }

        [Test]
        public void ClientRequestedDisconnectDoesNotStartAutomaticMigration()
        {
            var rig = OrchestratorRig.Create();
            try
            {
                rig.SeedDisconnectSnapshot();
                rig.orchestrator.RecordTransportDisconnected(new Connection(1), DisconnectReason.ClientRequest, false);
                rig.orchestrator.RecordClientConnectionState(ConnectionState.Disconnected);

                Assert.IsFalse(rig.orchestrator.isMigrating);
            }
            finally
            {
                rig.Destroy();
            }
        }

        [Test]
        public void ServerRequestedDisconnectStartsAutomaticMigration()
        {
            var rig = OrchestratorRig.Create();
            try
            {
                rig.SeedDisconnectSnapshot();
                rig.orchestrator.RecordTransportDisconnected(new Connection(1), DisconnectReason.ServerRequest, false);
                rig.orchestrator.RecordClientConnectionState(ConnectionState.Disconnected);

                Assert.IsTrue(rig.orchestrator.isMigrating);
            }
            finally
            {
                rig.Destroy();
            }
        }

        [Test]
        public void TryCreateHostHandoffPlanExcludesLocalHostPlayer()
        {
            var rig = OrchestratorRig.Create();
            try
            {
                var localHostPlayer = HostMigrationContextFactory.Player(1);
                var promotedPlayer = HostMigrationContextFactory.Player(2);

                rig.orchestrator.RecordLocalPlayer(localHostPlayer);
                rig.orchestrator.RecordPlayerJoined(localHostPlayer);
                rig.orchestrator.RecordPlayerJoined(promotedPlayer);

                Assert.IsTrue(rig.orchestrator.TryCreateHostHandoffPlan(out var plan));
                Assert.AreEqual(HostMigrationDecision.TransferToServer, plan.decision);
                Assert.AreEqual(promotedPlayer, plan.promotedPlayer);
            }
            finally
            {
                rig.Destroy();
            }
        }

        [Test]
        public void HandoffRequestForcesPromotedPlayer()
        {
            var rig = OrchestratorRig.Create();
            try
            {
                var leavingHostPlayer = HostMigrationContextFactory.Player(1);
                var lowerPlayer = HostMigrationContextFactory.Player(2);
                var localPlayer = HostMigrationContextFactory.Player(5);
                var requestedPromotedPlayer = HostMigrationContextFactory.Player(7);

                rig.orchestrator.RecordLocalPlayer(localPlayer);
                rig.orchestrator.RecordPlayerJoined(leavingHostPlayer);
                rig.orchestrator.RecordPlayerJoined(lowerPlayer);
                rig.orchestrator.RecordPlayerJoined(requestedPromotedPlayer);
                rig.orchestrator.RecordHandoffRequest(
                    new HostMigrationHandoffRequest(leavingHostPlayer, requestedPromotedPlayer));

                Assert.IsTrue(rig.orchestrator.TryCreatePlan(out var plan));
                Assert.IsTrue(plan.shouldTransfer);
                Assert.AreEqual(requestedPromotedPlayer, plan.promotedPlayer);
            }
            finally
            {
                rig.Destroy();
            }
        }

        [Test]
        public void ResetAssignsNetworkManagerOnSameGameObject()
        {
            var gameObject = new GameObject("HostMigrationOrchestratorResetTests");
            try
            {
                var networkManager = gameObject.AddComponent<NetworkManager>();
                var orchestrator = gameObject.AddComponent<HostMigrationOrchestrator>();
                orchestrator.networkManager = null;

                orchestrator.Reset();

                Assert.AreSame(networkManager, orchestrator.networkManager);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(gameObject);
            }
        }

        [Test]
        public void ResetDoesNotAssignParentNetworkManager()
        {
            var parent = new GameObject("HostMigrationOrchestratorParentResetTests");
            var child = new GameObject("HostMigrationOrchestratorChildResetTests");
            try
            {
                child.transform.SetParent(parent.transform);
                parent.AddComponent<NetworkManager>();
                var orchestrator = child.AddComponent<HostMigrationOrchestrator>();
                orchestrator.networkManager = null;

                orchestrator.Reset();

                Assert.IsNull(orchestrator.networkManager);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(child);
                UnityEngine.Object.DestroyImmediate(parent);
            }
        }

        private sealed class RecordingEndpointProvider : HostMigrationEndpointProvider
        {
            public HostMigrationEndpoint endpoint;
            public int callCount;
            public HostMigrationContext context;
            public PlayerID promotedPlayer;

            public override bool TryGetEndpoint(HostMigrationContext context, PlayerID promotedPlayer,
                out HostMigrationEndpoint endpoint)
            {
                callCount++;
                this.context = context;
                this.promotedPlayer = promotedPlayer;
                endpoint = this.endpoint;
                return endpoint.isValid;
            }
        }

        private sealed class OrchestratorRig
        {
            private readonly GameObject _gameObject;

            public readonly NetworkManager networkManager;
            public readonly HostMigrationOrchestrator orchestrator;

            private OrchestratorRig(GameObject gameObject, NetworkManager networkManager,
                HostMigrationOrchestrator orchestrator)
            {
                _gameObject = gameObject;
                this.networkManager = networkManager;
                this.orchestrator = orchestrator;
            }

            public static OrchestratorRig Create()
            {
                var gameObject = new GameObject("HostMigrationOrchestratorTests");
                var networkManager = gameObject.AddComponent<NetworkManager>();
                var orchestrator = gameObject.AddComponent<HostMigrationOrchestrator>();
                var rig = new OrchestratorRig(gameObject, networkManager, orchestrator);
                rig.orchestrator.networkManager = networkManager;
                rig.orchestrator.migrationDelaySeconds = 10f;
                return rig;
            }

            public void Destroy()
            {
                UnityEngine.Object.DestroyImmediate(_gameObject);
            }

            public void SeedDisconnectSnapshot()
            {
                orchestrator.RecordLocalPlayer(HostMigrationContextFactory.Player(5));
                orchestrator.RecordClientConnectionState(ConnectionState.Connected);
                orchestrator.migrateAutomaticallyOnDisconnect = true;
                orchestrator.ignoreClientRequestedDisconnects = true;
            }
        }
    }
}
