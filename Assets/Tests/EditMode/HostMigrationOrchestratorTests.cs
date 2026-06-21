using System.Collections;
using NUnit.Framework;
using PurrNet.Transports;
using UnityEngine;
using UnityEngine.TestTools;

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
        public void HardHostDisconnectIgnoresPresumedHostLocalPlayer()
        {
            var rig = OrchestratorRig.Create();
            var adapter = ScriptableObject.CreateInstance<ConfigurableAdapter>();
            try
            {
                var deadHostLocalPlayer = HostMigrationContextFactory.Player(1);
                var localPlayer = HostMigrationContextFactory.Player(5);
                var fallbackPlayer = HostMigrationContextFactory.Player(7);

                adapter.yieldBeforePromotionPreparation = true;
                rig.orchestrator.transportAdapter = adapter;
                rig.orchestrator.RecordLocalPlayer(localPlayer);
                rig.orchestrator.RecordPlayerJoined(deadHostLocalPlayer);
                rig.orchestrator.RecordPlayerJoined(fallbackPlayer);
                rig.orchestrator.RecordClientConnectionState(ConnectionState.Connected);
                rig.orchestrator.RecordTransportDisconnected(new Connection(1), DisconnectReason.ServerRequest, false);
                rig.orchestrator.RecordClientConnectionState(ConnectionState.Disconnected);

                Assert.IsTrue(rig.orchestrator.TryCreatePlan(out var plan));
                Assert.AreEqual(HostMigrationDecision.PromoteToServer, plan.decision);
                Assert.AreEqual(localPlayer, plan.promotedPlayer);
            }
            finally
            {
                Object.DestroyImmediate(adapter);
                rig.Destroy();
            }
        }

        [Test]
        public void HardHostDisconnectTransfersToLowestSurvivingClient()
        {
            var rig = OrchestratorRig.Create();
            var adapter = ScriptableObject.CreateInstance<ConfigurableAdapter>();
            try
            {
                var deadHostLocalPlayer = HostMigrationContextFactory.Player(1);
                var promotedPlayer = HostMigrationContextFactory.Player(2);
                var localPlayer = HostMigrationContextFactory.Player(5);

                adapter.yieldBeforeTransferPreparation = true;
                rig.orchestrator.transportAdapter = adapter;
                rig.orchestrator.RecordLocalPlayer(localPlayer);
                rig.orchestrator.RecordPlayerJoined(deadHostLocalPlayer);
                rig.orchestrator.RecordPlayerJoined(promotedPlayer);
                rig.orchestrator.RecordClientConnectionState(ConnectionState.Connected);
                rig.orchestrator.RecordTransportDisconnected(new Connection(1), DisconnectReason.ServerRequest, false);
                rig.orchestrator.RecordClientConnectionState(ConnectionState.Disconnected);

                Assert.IsTrue(rig.orchestrator.TryCreatePlan(out var plan));
                Assert.AreEqual(HostMigrationDecision.TransferToServer, plan.decision);
                Assert.AreEqual(promotedPlayer, plan.promotedPlayer);
            }
            finally
            {
                Object.DestroyImmediate(adapter);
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
                Object.DestroyImmediate(adapter);
                Object.DestroyImmediate(provider);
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
                Object.DestroyImmediate(adapter);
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
            var adapter = ScriptableObject.CreateInstance<ConfigurableAdapter>();
            try
            {
                adapter.yieldBeforePromotionPreparation = true;
                rig.orchestrator.transportAdapter = adapter;
                rig.SeedDisconnectSnapshot();
                rig.orchestrator.RecordTransportDisconnected(new Connection(1), DisconnectReason.ServerRequest, false);
                rig.orchestrator.RecordClientConnectionState(ConnectionState.Disconnected);

                Assert.IsTrue(rig.orchestrator.isMigrating);
            }
            finally
            {
                Object.DestroyImmediate(adapter);
                rig.Destroy();
            }
        }

        [UnityTest]
        public IEnumerator ServerRequestedDisconnectSkipsMigrationDelay()
        {
            var rig = OrchestratorRig.Create();
            var adapter = ScriptableObject.CreateInstance<ConfigurableAdapter>();
            var plans = 0;
            string failure = null;
            try
            {
                adapter.transferPreparationFailure = "transfer blocked";
                rig.orchestrator.transportAdapter = adapter;
                rig.orchestrator.planSelected += _ => plans++;
                rig.orchestrator.migrationFailed += reason => failure = reason;
                rig.orchestrator.migrationDelaySeconds = 10f;
                rig.orchestrator.RecordLocalPlayer(HostMigrationContextFactory.Player(5));
                rig.orchestrator.RecordPlayerJoined(HostMigrationContextFactory.Player(1));
                rig.orchestrator.RecordPlayerJoined(HostMigrationContextFactory.Player(2));
                rig.orchestrator.RecordClientConnectionState(ConnectionState.Connected);
                rig.orchestrator.RecordTransportDisconnected(new Connection(1), DisconnectReason.ServerRequest, false);
                rig.orchestrator.RecordClientConnectionState(ConnectionState.Disconnected);

                yield return null;

                Assert.AreEqual(1, plans);
                Assert.AreEqual("transfer blocked", failure);
                Assert.IsFalse(rig.orchestrator.isMigrating);
            }
            finally
            {
                Object.DestroyImmediate(adapter);
                rig.Destroy();
            }
        }

        [UnityTest]
        public IEnumerator HardHostDisconnectPreservesClientStateForPromotionPreparation()
        {
            var rig = OrchestratorRig.Create();
            var adapter = ScriptableObject.CreateInstance<ConfigurableAdapter>();
            string failure = null;
            try
            {
                adapter.yieldBeforePromotionPreparation = true;
                adapter.promotionPreparationFailure = "promotion blocked";
                rig.orchestrator.transportAdapter = adapter;
                rig.orchestrator.migrationFailed += reason => failure = reason;
                rig.orchestrator.RecordLocalPlayer(HostMigrationContextFactory.Player(2));
                rig.orchestrator.RecordPlayerJoined(HostMigrationContextFactory.Player(1));
                rig.orchestrator.RecordClientConnectionState(ConnectionState.Connected);
                rig.orchestrator.RecordTransportDisconnected(new Connection(1), DisconnectReason.ServerRequest, false);
                rig.orchestrator.RecordClientConnectionState(ConnectionState.Disconnected);

                Assert.IsTrue(rig.orchestrator.isPreservingClientStateForHostMigration);

                yield return null;

                Assert.AreEqual("promotion blocked", failure);
                Assert.IsFalse(rig.orchestrator.isPreservingClientStateForHostMigration);
            }
            finally
            {
                Object.DestroyImmediate(adapter);
                rig.Destroy();
            }
        }

        [UnityTest]
        public IEnumerator HardHostDisconnectPreservesClientStateForTransferPreparation()
        {
            var rig = OrchestratorRig.Create();
            var adapter = ScriptableObject.CreateInstance<ConfigurableAdapter>();
            string failure = null;
            try
            {
                adapter.yieldBeforeTransferPreparation = true;
                adapter.transferPreparationFailure = "transfer blocked";
                rig.orchestrator.transportAdapter = adapter;
                rig.orchestrator.migrationFailed += reason => failure = reason;
                rig.orchestrator.RecordLocalPlayer(HostMigrationContextFactory.Player(5));
                rig.orchestrator.RecordPlayerJoined(HostMigrationContextFactory.Player(1));
                rig.orchestrator.RecordPlayerJoined(HostMigrationContextFactory.Player(2));
                rig.orchestrator.RecordClientConnectionState(ConnectionState.Connected);
                rig.orchestrator.RecordTransportDisconnected(new Connection(1), DisconnectReason.ServerRequest, false);
                rig.orchestrator.RecordClientConnectionState(ConnectionState.Disconnected);

                Assert.IsTrue(rig.orchestrator.isPreservingClientStateForHostMigration);

                yield return null;

                Assert.AreEqual("transfer blocked", failure);
                Assert.IsFalse(rig.orchestrator.isPreservingClientStateForHostMigration);
            }
            finally
            {
                Object.DestroyImmediate(adapter);
                rig.Destroy();
            }
        }

        [UnityTest]
        public IEnumerator HandoffRequestPreservesClientStateForTransferPreparation()
        {
            var rig = OrchestratorRig.Create();
            var adapter = ScriptableObject.CreateInstance<ConfigurableAdapter>();
            string failure = null;
            try
            {
                adapter.yieldBeforeTransferPreparation = true;
                adapter.transferPreparationFailure = "transfer blocked";
                rig.orchestrator.migrationDelaySeconds = 0f;
                rig.orchestrator.transportAdapter = adapter;
                rig.orchestrator.migrationFailed += reason => failure = reason;
                rig.orchestrator.RecordLocalPlayer(HostMigrationContextFactory.Player(5));
                rig.orchestrator.RecordPlayerJoined(HostMigrationContextFactory.Player(1));
                rig.orchestrator.RecordPlayerJoined(HostMigrationContextFactory.Player(2));
                rig.orchestrator.RecordHandoffMessage(
                    HostMigrationContextFactory.Player(1),
                    new HostMigrationHandoffRequest(
                        HostMigrationContextFactory.Player(1),
                        HostMigrationContextFactory.Player(2)),
                    false);

                Assert.IsTrue(rig.orchestrator.isPreservingClientStateForHostMigration);

                yield return null;

                Assert.AreEqual("transfer blocked", failure);
                Assert.IsFalse(rig.orchestrator.isPreservingClientStateForHostMigration);
            }
            finally
            {
                Object.DestroyImmediate(adapter);
                rig.Destroy();
            }
        }

        [UnityTest]
        public IEnumerator HandoffRequestWaitsForTransferReconnectBeforeStartingMigration()
        {
            var rig = OrchestratorRig.Create();
            var adapter = ScriptableObject.CreateInstance<ConfigurableAdapter>();
            var plans = 0;
            string failure = null;
            try
            {
                var leavingHostPlayer = HostMigrationContextFactory.Player(2);
                var localPlayer = HostMigrationContextFactory.Player(3);
                var remainingPlayer = HostMigrationContextFactory.Player(4);

                adapter.promotionPreparationFailure = "promotion blocked";
                rig.orchestrator.migrationDelaySeconds = 10f;
                rig.orchestrator.transportAdapter = adapter;
                rig.orchestrator.planSelected += _ => plans++;
                rig.orchestrator.migrationFailed += reason => failure = reason;
                rig.orchestrator.transferReconnectStableSeconds = 60f;
                rig.orchestrator.RecordClientConnectionState(ConnectionState.Connected);
                rig.orchestrator.RecordLocalPlayer(localPlayer);
                rig.orchestrator.RecordPlayerJoined(leavingHostPlayer);
                rig.orchestrator.RecordPlayerJoined(localPlayer);
                rig.orchestrator.RecordPlayerJoined(remainingPlayer);
                rig.orchestrator.RecordTransferReconnectStarted(leavingHostPlayer);
                rig.orchestrator.RecordClientConnectionState(ConnectionState.Disconnected);
                rig.orchestrator.RecordClientConnectionState(ConnectionState.Connected);

                rig.orchestrator.RecordHandoffMessage(leavingHostPlayer,
                    new HostMigrationHandoffRequest(42, leavingHostPlayer, localPlayer), false);

                Assert.IsFalse(rig.orchestrator.isMigrating);
                Assert.IsTrue(rig.orchestrator.hasPendingHandoffAcknowledgement);
                Assert.AreEqual(0, plans);

                rig.orchestrator.transferReconnectStableSeconds = 0f;
                rig.orchestrator.RecordTransferReconnectTick();
                yield return null;

                Assert.AreEqual(1, plans);
                Assert.AreEqual("promotion blocked", failure);
                Assert.IsFalse(rig.orchestrator.hasPendingHandoffAcknowledgement);
            }
            finally
            {
                Object.DestroyImmediate(adapter);
                rig.Destroy();
            }
        }

        [Test]
        public void AutomaticMigrationCanBeDisabled()
        {
            var rig = OrchestratorRig.Create();
            try
            {
                rig.SeedDisconnectSnapshot();
                rig.orchestrator.migrateAutomaticallyOnDisconnect = false;
                rig.orchestrator.RecordTransportDisconnected(new Connection(1), DisconnectReason.ServerRequest, false);
                rig.orchestrator.RecordClientConnectionState(ConnectionState.Disconnected);

                Assert.IsFalse(rig.orchestrator.isMigrating);
            }
            finally
            {
                rig.Destroy();
            }
        }

        [Test]
        public void DisconnectWithoutCachedLocalPlayerDoesNotStartAutomaticMigration()
        {
            var rig = OrchestratorRig.Create();
            try
            {
                rig.orchestrator.migrateAutomaticallyOnDisconnect = true;
                rig.orchestrator.RecordClientConnectionState(ConnectionState.Connected);
                rig.orchestrator.RecordTransportDisconnected(new Connection(1), DisconnectReason.ServerRequest, false);
                rig.orchestrator.RecordClientConnectionState(ConnectionState.Disconnected);

                Assert.IsFalse(rig.orchestrator.isMigrating);
            }
            finally
            {
                rig.Destroy();
            }
        }

        [Test]
        public void ConnectingClientDoesNotStartAnotherMigration()
        {
            var rig = OrchestratorRig.Create();
            try
            {
                rig.SeedDisconnectSnapshot();
                rig.orchestrator.RecordClientConnectionState(ConnectionState.Connecting);

                rig.orchestrator.BeginMigration();

                Assert.IsFalse(rig.orchestrator.isMigrating);
            }
            finally
            {
                rig.Destroy();
            }
        }

        [UnityTest]
        public IEnumerator DuplicateBeginMigrationOnlyRunsOnePlan()
        {
            var rig = OrchestratorRig.Create();
            var adapter = ScriptableObject.CreateInstance<ConfigurableAdapter>();
            var plans = 0;
            string failure = null;
            try
            {
                adapter.transferPreparationFailure = "transfer blocked";
                rig.orchestrator.migrationDelaySeconds = 0f;
                rig.orchestrator.transportAdapter = adapter;
                rig.orchestrator.planSelected += _ => plans++;
                rig.orchestrator.migrationFailed += reason => failure = reason;
                rig.orchestrator.RecordLocalPlayer(HostMigrationContextFactory.Player(5));
                rig.orchestrator.RecordPlayerJoined(HostMigrationContextFactory.Player(2));

                rig.orchestrator.BeginMigration();
                rig.orchestrator.BeginMigration();
                yield return null;

                Assert.AreEqual(1, plans);
                Assert.AreEqual("transfer blocked", failure);
                Assert.IsFalse(rig.orchestrator.isMigrating);
            }
            finally
            {
                Object.DestroyImmediate(adapter);
                rig.Destroy();
            }
        }

        [UnityTest]
        public IEnumerator AutomaticDisconnectDoesNotStartSecondMigrationWhileOneIsRunning()
        {
            var rig = OrchestratorRig.Create();
            var adapter = ScriptableObject.CreateInstance<ConfigurableAdapter>();
            var plans = 0;
            try
            {
                adapter.transferPreparationFailure = "transfer blocked";
                rig.orchestrator.migrationDelaySeconds = 0f;
                rig.orchestrator.transportAdapter = adapter;
                rig.orchestrator.planSelected += _ => plans++;
                rig.SeedDisconnectSnapshot();
                rig.orchestrator.RecordPlayerJoined(HostMigrationContextFactory.Player(2));

                rig.orchestrator.BeginMigration();
                rig.orchestrator.RecordTransportDisconnected(new Connection(1), DisconnectReason.ServerRequest, false);
                rig.orchestrator.RecordClientConnectionState(ConnectionState.Disconnected);
                yield return null;

                Assert.AreEqual(1, plans);
                Assert.IsFalse(rig.orchestrator.isMigrating);
            }
            finally
            {
                Object.DestroyImmediate(adapter);
                rig.Destroy();
            }
        }

        [Test]
        public void TransferReconnectBlocksAutomaticDisconnectMigration()
        {
            var rig = OrchestratorRig.Create();
            try
            {
                rig.SeedDisconnectSnapshot();
                rig.orchestrator.RecordTransferReconnectStarted();
                rig.orchestrator.RecordClientConnectionState(ConnectionState.Disconnected);

                Assert.IsFalse(rig.orchestrator.isMigrating);
                Assert.IsTrue(rig.orchestrator.isWaitingForTransferReconnect);
            }
            finally
            {
                rig.Destroy();
            }
        }

        [UnityTest]
        public IEnumerator LocalPlayerReceivedBeforeReconnectStateDoesNotClearTransferWait()
        {
            var rig = OrchestratorRig.Create();
            try
            {
                var localPlayer = HostMigrationContextFactory.Player(5);
                rig.orchestrator.transferReconnectStableSeconds = 0f;
                rig.orchestrator.RecordLocalPlayer(localPlayer);
                rig.orchestrator.RecordTransferReconnectStarted();

                rig.orchestrator.RecordLocalPlayer(localPlayer);
                Assert.IsTrue(rig.orchestrator.isWaitingForTransferReconnect);

                rig.orchestrator.RecordClientConnectionState(ConnectionState.Disconnected);
                rig.orchestrator.RecordLocalPlayer(localPlayer);
                Assert.IsTrue(rig.orchestrator.isWaitingForTransferReconnect);

                rig.orchestrator.RecordClientConnectionState(ConnectionState.Connected);
                rig.orchestrator.RecordLocalPlayer(localPlayer);
                rig.orchestrator.RecordTransferReconnectTick();
                yield return null;

                Assert.IsFalse(rig.orchestrator.isWaitingForTransferReconnect);
            }
            finally
            {
                rig.Destroy();
            }
        }

        [Test]
        public void TransferReconnectSuppressesTransientDisconnectWhileSettling()
        {
            var rig = OrchestratorRig.Create();
            var adapter = ScriptableObject.CreateInstance<ConfigurableAdapter>();
            try
            {
                var promotedPlayer = HostMigrationContextFactory.Player(2);
                var localPlayer = HostMigrationContextFactory.Player(5);
                var fallbackPlayer = HostMigrationContextFactory.Player(7);
                adapter.yieldBeforePromotionPreparation = true;
                rig.orchestrator.transferReconnectStableSeconds = 1f;
                rig.orchestrator.transportAdapter = adapter;
                rig.orchestrator.RecordLocalPlayer(localPlayer);
                rig.orchestrator.RecordPlayerJoined(promotedPlayer);
                rig.orchestrator.RecordPlayerJoined(fallbackPlayer);
                rig.orchestrator.RecordClientConnectionState(ConnectionState.Connected);
                rig.orchestrator.RecordTransferReconnectStarted(promotedPlayer);

                rig.orchestrator.RecordClientConnectionState(ConnectionState.Disconnected);
                rig.orchestrator.RecordClientConnectionState(ConnectionState.Connected);
                rig.orchestrator.RecordPlayerJoined(promotedPlayer, true);
                rig.orchestrator.RecordLocalPlayer(localPlayer);
                Assert.IsTrue(rig.orchestrator.isWaitingForTransferReconnect);

                rig.orchestrator.RecordPlayerLeft(promotedPlayer);
                rig.orchestrator.RecordClientConnectionState(ConnectionState.Disconnected);

                Assert.IsFalse(rig.orchestrator.isMigrating);
                Assert.IsTrue(rig.orchestrator.isWaitingForTransferReconnect);
            }
            finally
            {
                Object.DestroyImmediate(adapter);
                rig.Destroy();
            }
        }

        [UnityTest]
        public IEnumerator MigrationFailureRaisedWhenNoCandidateCanBeSelected()
        {
            var rig = OrchestratorRig.Create();
            var strategy = ScriptableObject.CreateInstance<RejectingStrategy>();
            string failure = null;
            var plans = 0;
            try
            {
                rig.orchestrator.migrationDelaySeconds = 0f;
                rig.orchestrator.strategy = strategy;
                rig.orchestrator.planSelected += _ => plans++;
                rig.orchestrator.migrationFailed += reason => failure = reason;
                rig.orchestrator.RecordLocalPlayer(HostMigrationContextFactory.Player(5));
                rig.orchestrator.RecordPlayerJoined(HostMigrationContextFactory.Player(2));

                rig.orchestrator.BeginMigration();
                yield return null;

                Assert.AreEqual(0, plans);
                StringAssert.Contains("could not select", failure);
                Assert.IsFalse(rig.orchestrator.isMigrating);
            }
            finally
            {
                Object.DestroyImmediate(strategy);
                rig.Destroy();
            }
        }

        [UnityTest]
        public IEnumerator AdapterCanHandleFailureRaisesMigrationFailed()
        {
            var rig = OrchestratorRig.Create();
            var adapter = ScriptableObject.CreateInstance<ConfigurableAdapter>();
            string failure = null;
            try
            {
                adapter.canHandle = false;
                rig.orchestrator.migrationDelaySeconds = 0f;
                rig.orchestrator.transportAdapter = adapter;
                rig.orchestrator.migrationFailed += reason => failure = reason;
                rig.orchestrator.RecordLocalPlayer(HostMigrationContextFactory.Player(5));

                rig.orchestrator.BeginMigration();
                yield return null;

                StringAssert.Contains("cannot handle", failure);
                Assert.IsFalse(rig.orchestrator.isMigrating);
            }
            finally
            {
                Object.DestroyImmediate(adapter);
                rig.Destroy();
            }
        }

        [UnityTest]
        public IEnumerator PromotionTargetFailureRaisesMigrationFailed()
        {
            var rig = OrchestratorRig.Create();
            var adapter = ScriptableObject.CreateInstance<ConfigurableAdapter>();
            string failure = null;
            try
            {
                adapter.promotionTargetFailure = "promotion target unavailable";
                rig.orchestrator.migrationDelaySeconds = 0f;
                rig.orchestrator.transportAdapter = adapter;
                rig.orchestrator.migrationFailed += reason => failure = reason;
                rig.orchestrator.RecordLocalPlayer(HostMigrationContextFactory.Player(5));

                rig.orchestrator.BeginMigration();
                yield return null;

                Assert.AreEqual("promotion target unavailable", failure);
                Assert.IsFalse(rig.orchestrator.isMigrating);
            }
            finally
            {
                Object.DestroyImmediate(adapter);
                rig.Destroy();
            }
        }

        [UnityTest]
        public IEnumerator TransferTargetFailureRaisesMigrationFailed()
        {
            var rig = OrchestratorRig.Create();
            var adapter = ScriptableObject.CreateInstance<ConfigurableAdapter>();
            string failure = null;
            try
            {
                adapter.transferTargetFailure = "transfer target unavailable";
                rig.orchestrator.migrationDelaySeconds = 0f;
                rig.orchestrator.transportAdapter = adapter;
                rig.orchestrator.migrationFailed += reason => failure = reason;
                rig.orchestrator.RecordLocalPlayer(HostMigrationContextFactory.Player(5));
                rig.orchestrator.RecordPlayerJoined(HostMigrationContextFactory.Player(2));

                rig.orchestrator.BeginMigration();
                yield return null;

                Assert.AreEqual("transfer target unavailable", failure);
                Assert.IsFalse(rig.orchestrator.isMigrating);
            }
            finally
            {
                Object.DestroyImmediate(adapter);
                rig.Destroy();
            }
        }

        [UnityTest]
        public IEnumerator PromotionPreparationFailureRaisesMigrationFailed()
        {
            var rig = OrchestratorRig.Create();
            var adapter = ScriptableObject.CreateInstance<ConfigurableAdapter>();
            string failure = null;
            try
            {
                adapter.promotionPreparationFailure = "promotion preparation failed";
                rig.orchestrator.migrationDelaySeconds = 0f;
                rig.orchestrator.transportAdapter = adapter;
                rig.orchestrator.migrationFailed += reason => failure = reason;
                rig.orchestrator.RecordLocalPlayer(HostMigrationContextFactory.Player(5));

                rig.orchestrator.BeginMigration();
                yield return null;

                Assert.AreEqual("promotion preparation failed", failure);
                Assert.IsFalse(rig.orchestrator.isMigrating);
            }
            finally
            {
                Object.DestroyImmediate(adapter);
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
        public void ServerSideHandoffMessageIsIgnored()
        {
            var rig = OrchestratorRig.Create();
            try
            {
                var localPlayer = HostMigrationContextFactory.Player(5);
                var expectedPromotedPlayer = HostMigrationContextFactory.Player(2);
                var ignoredPromotedPlayer = HostMigrationContextFactory.Player(7);

                rig.orchestrator.RecordLocalPlayer(localPlayer);
                rig.orchestrator.RecordPlayerJoined(expectedPromotedPlayer);
                rig.orchestrator.RecordPlayerJoined(ignoredPromotedPlayer);
                rig.orchestrator.RecordHandoffMessage(
                    HostMigrationContextFactory.Player(1),
                    new HostMigrationHandoffRequest(
                        HostMigrationContextFactory.Player(1),
                        ignoredPromotedPlayer),
                    true);

                Assert.IsTrue(rig.orchestrator.TryCreatePlan(out var plan));
                Assert.AreEqual(expectedPromotedPlayer, plan.promotedPlayer);
            }
            finally
            {
                rig.Destroy();
            }
        }

        [Test]
        public void HandoffMessageForLocalLeavingHostIsIgnored()
        {
            var rig = OrchestratorRig.Create();
            try
            {
                var localLeavingHostPlayer = HostMigrationContextFactory.Player(1);
                var fallbackPromotedPlayer = HostMigrationContextFactory.Player(2);
                var missingForcedPlayer = HostMigrationContextFactory.Player(7);

                rig.orchestrator.RecordLocalPlayer(localLeavingHostPlayer);
                rig.orchestrator.RecordPlayerJoined(fallbackPromotedPlayer);
                rig.orchestrator.RecordHandoffMessage(
                    HostMigrationContextFactory.Player(2),
                    new HostMigrationHandoffRequest(localLeavingHostPlayer, missingForcedPlayer),
                    false);

                Assert.IsFalse(rig.orchestrator.isMigrating);
            }
            finally
            {
                rig.Destroy();
            }
        }

        [Test]
        public void TryCreateHostHandoffPlanExcludesPreviouslyDepartedHostPlayer()
        {
            var rig = OrchestratorRig.Create();
            try
            {
                var departedHostPlayer = HostMigrationContextFactory.Player(1);
                var localHostPlayer = HostMigrationContextFactory.Player(2);
                var promotedPlayer = HostMigrationContextFactory.Player(3);

                rig.orchestrator.RecordLocalPlayer(localHostPlayer);
                rig.orchestrator.RecordPlayerJoined(departedHostPlayer);
                rig.orchestrator.RecordPlayerJoined(localHostPlayer);
                rig.orchestrator.RecordPlayerJoined(promotedPlayer);
                rig.orchestrator.RecordHandoffRequest(
                    new HostMigrationHandoffRequest(departedHostPlayer, localHostPlayer));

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
        public void DepartedPlayerCanRejoinAndBecomeEligibleAgain()
        {
            var rig = OrchestratorRig.Create();
            try
            {
                var rejoinedPlayer = HostMigrationContextFactory.Player(1);
                var localPlayer = HostMigrationContextFactory.Player(5);
                var fallbackPlayer = HostMigrationContextFactory.Player(7);

                rig.orchestrator.RecordLocalPlayer(localPlayer);
                rig.orchestrator.RecordPlayerJoined(rejoinedPlayer);
                rig.orchestrator.RecordPlayerJoined(fallbackPlayer);
                rig.orchestrator.RecordPlayerLeft(rejoinedPlayer);
                rig.orchestrator.RecordPlayerJoined(rejoinedPlayer, isReconnect: true);

                Assert.IsTrue(rig.orchestrator.TryCreatePlan(out var plan));
                Assert.AreEqual(HostMigrationDecision.TransferToServer, plan.decision);
                Assert.AreEqual(rejoinedPlayer, plan.promotedPlayer);
            }
            finally
            {
                rig.Destroy();
            }
        }

        [Test]
        public void TryCreateHostHandoffPlanFailsWhenOnlyDepartedCandidatesRemain()
        {
            var rig = OrchestratorRig.Create();
            try
            {
                var departedHostPlayer = HostMigrationContextFactory.Player(1);
                var localHostPlayer = HostMigrationContextFactory.Player(2);

                rig.orchestrator.RecordLocalPlayer(localHostPlayer);
                rig.orchestrator.RecordPlayerJoined(departedHostPlayer);
                rig.orchestrator.RecordPlayerJoined(localHostPlayer);
                rig.orchestrator.RecordHandoffRequest(
                    new HostMigrationHandoffRequest(departedHostPlayer, localHostPlayer));

                Assert.IsFalse(rig.orchestrator.TryCreateHostHandoffPlan(out _));
            }
            finally
            {
                rig.Destroy();
            }
        }

        [Test]
        public void HandoffRequestCanForcePromotedPlayerMissingFromLocalSnapshot()
        {
            var rig = OrchestratorRig.Create();
            try
            {
                var leavingHostPlayer = HostMigrationContextFactory.Player(1);
                var requestedPromotedPlayer = HostMigrationContextFactory.Player(3);
                var localPlayer = HostMigrationContextFactory.Player(5);

                rig.orchestrator.RecordLocalPlayer(localPlayer);
                rig.orchestrator.RecordPlayerJoined(localPlayer);
                rig.orchestrator.RecordHandoffRequest(
                    new HostMigrationHandoffRequest(42, leavingHostPlayer, requestedPromotedPlayer));

                Assert.IsTrue(rig.orchestrator.TryCreatePlan(out var plan));
                Assert.AreEqual(HostMigrationDecision.TransferToServer, plan.decision);
                Assert.AreEqual(requestedPromotedPlayer, plan.promotedPlayer);
            }
            finally
            {
                rig.Destroy();
            }
        }

        [Test]
        public void StrategySelectionMustBeInEligibleSnapshot()
        {
            var rig = OrchestratorRig.Create();
            var strategy = ScriptableObject.CreateInstance<FixedStrategy>();
            try
            {
                var departedPlayer = HostMigrationContextFactory.Player(1);
                var localPlayer = HostMigrationContextFactory.Player(5);
                var fallbackPlayer = HostMigrationContextFactory.Player(7);

                strategy.promotedPlayer = departedPlayer;
                rig.orchestrator.strategy = strategy;
                rig.orchestrator.RecordLocalPlayer(localPlayer);
                rig.orchestrator.RecordPlayerJoined(departedPlayer);
                rig.orchestrator.RecordPlayerJoined(fallbackPlayer);
                rig.orchestrator.RecordPlayerLeft(departedPlayer);

                Assert.IsFalse(rig.orchestrator.TryCreatePlan(out _));
            }
            finally
            {
                Object.DestroyImmediate(strategy);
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
        public void HostHandoffAcknowledgementsTrackEligibleClients()
        {
            var rig = OrchestratorRig.Create();
            try
            {
                var leavingHostPlayer = HostMigrationContextFactory.Player(1);
                var promotedPlayer = HostMigrationContextFactory.Player(2);
                var transferPlayer = HostMigrationContextFactory.Player(5);
                var request = new HostMigrationHandoffRequest(42, leavingHostPlayer, promotedPlayer);

                rig.orchestrator.RecordLocalPlayer(leavingHostPlayer);
                rig.orchestrator.RecordPlayerJoined(leavingHostPlayer);
                rig.orchestrator.RecordPlayerJoined(promotedPlayer);
                rig.orchestrator.RecordPlayerJoined(transferPlayer);

                rig.orchestrator.StartHostHandoffAcknowledgements(request);

                Assert.AreEqual(2, rig.orchestrator.pendingHostHandoffAcknowledgementCount);

                rig.orchestrator.RecordHandoffAcknowledgement(promotedPlayer,
                    new HostMigrationHandoffAcknowledgement(42, leavingHostPlayer, promotedPlayer),
                    true);

                Assert.AreEqual(1, rig.orchestrator.pendingHostHandoffAcknowledgementCount);

                rig.orchestrator.RecordHandoffAcknowledgement(transferPlayer,
                    new HostMigrationHandoffAcknowledgement(42, leavingHostPlayer, promotedPlayer),
                    true);

                Assert.AreEqual(0, rig.orchestrator.pendingHostHandoffAcknowledgementCount);
            }
            finally
            {
                rig.Destroy();
            }
        }

        [Test]
        public void HostHandoffAcknowledgementsIgnoreStaleOrClientSideMessages()
        {
            var rig = OrchestratorRig.Create();
            try
            {
                var leavingHostPlayer = HostMigrationContextFactory.Player(1);
                var promotedPlayer = HostMigrationContextFactory.Player(2);
                var request = new HostMigrationHandoffRequest(42, leavingHostPlayer, promotedPlayer);

                rig.orchestrator.RecordLocalPlayer(leavingHostPlayer);
                rig.orchestrator.RecordPlayerJoined(leavingHostPlayer);
                rig.orchestrator.RecordPlayerJoined(promotedPlayer);
                rig.orchestrator.StartHostHandoffAcknowledgements(request);

                rig.orchestrator.RecordHandoffAcknowledgement(promotedPlayer,
                    new HostMigrationHandoffAcknowledgement(42, leavingHostPlayer, promotedPlayer),
                    false);
                rig.orchestrator.RecordHandoffAcknowledgement(promotedPlayer,
                    new HostMigrationHandoffAcknowledgement(43, leavingHostPlayer, promotedPlayer),
                    true);
                rig.orchestrator.RecordHandoffAcknowledgement(promotedPlayer,
                    new HostMigrationHandoffAcknowledgement(42, promotedPlayer, promotedPlayer),
                    true);

                Assert.AreEqual(1, rig.orchestrator.pendingHostHandoffAcknowledgementCount);

                rig.orchestrator.RecordHandoffAcknowledgement(promotedPlayer,
                    new HostMigrationHandoffAcknowledgement(42, leavingHostPlayer, promotedPlayer),
                    true);

                Assert.AreEqual(0, rig.orchestrator.pendingHostHandoffAcknowledgementCount);
            }
            finally
            {
                rig.Destroy();
            }
        }

        [Test]
        public void HostHandoffAcknowledgementsIgnoreLeavingHostAndDepartedPlayers()
        {
            var rig = OrchestratorRig.Create();
            try
            {
                var leavingHostPlayer = HostMigrationContextFactory.Player(1);
                var promotedPlayer = HostMigrationContextFactory.Player(2);
                var departedPlayer = HostMigrationContextFactory.Player(5);
                var request = new HostMigrationHandoffRequest(42, leavingHostPlayer, promotedPlayer);

                rig.orchestrator.RecordLocalPlayer(leavingHostPlayer);
                rig.orchestrator.RecordPlayerJoined(leavingHostPlayer);
                rig.orchestrator.RecordPlayerJoined(promotedPlayer);
                rig.orchestrator.RecordPlayerJoined(departedPlayer);
                rig.orchestrator.RecordPlayerLeft(departedPlayer);

                rig.orchestrator.StartHostHandoffAcknowledgements(request);

                Assert.AreEqual(1, rig.orchestrator.pendingHostHandoffAcknowledgementCount);
            }
            finally
            {
                rig.Destroy();
            }
        }

        [Test]
        public void HostHandoffAcknowledgementsTreatServerSideLeaveAsHandled()
        {
            var rig = OrchestratorRig.Create();
            try
            {
                var leavingHostPlayer = HostMigrationContextFactory.Player(1);
                var promotedPlayer = HostMigrationContextFactory.Player(2);
                var request = new HostMigrationHandoffRequest(42, leavingHostPlayer, promotedPlayer);

                rig.orchestrator.RecordLocalPlayer(leavingHostPlayer);
                rig.orchestrator.RecordPlayerJoined(leavingHostPlayer);
                rig.orchestrator.RecordPlayerJoined(promotedPlayer);
                rig.orchestrator.StartHostHandoffAcknowledgements(request);

                Assert.AreEqual(1, rig.orchestrator.pendingHostHandoffAcknowledgementCount);

                rig.orchestrator.RecordPlayerLeft(promotedPlayer, true);

                Assert.AreEqual(0, rig.orchestrator.pendingHostHandoffAcknowledgementCount);
            }
            finally
            {
                rig.Destroy();
            }
        }

        [UnityTest]
        public IEnumerator TransferPreparationFailureRaisesMigrationFailed()
        {
            var rig = OrchestratorRig.Create();
            var adapter = ScriptableObject.CreateInstance<FailingTransferAdapter>();
            string failure = null;
            try
            {
                rig.orchestrator.migrationDelaySeconds = 0f;
                rig.orchestrator.transportAdapter = adapter;
                rig.orchestrator.migrationFailed += reason => failure = reason;
                rig.orchestrator.RecordLocalPlayer(HostMigrationContextFactory.Player(5));
                rig.orchestrator.RecordPlayerJoined(HostMigrationContextFactory.Player(2));

                rig.orchestrator.BeginMigration();
                yield return null;

                Assert.AreEqual(FailingTransferAdapter.Failure, failure);
                Assert.IsFalse(rig.orchestrator.isMigrating);
            }
            finally
            {
                Object.DestroyImmediate(adapter);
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
                Object.DestroyImmediate(gameObject);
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
                Object.DestroyImmediate(child);
                Object.DestroyImmediate(parent);
            }
        }

        private sealed class FailingTransferAdapter : HostMigrationTransportAdapter
        {
            public const string Failure = "transfer preparation failed";

            public override bool CanHandle(HostMigrationContext context)
            {
                return true;
            }

            public override bool TryCreatePromotionTarget(HostMigrationContext context,
                PlayerID promotedPlayer, out HostMigrationTarget target, out string failure)
            {
                target = new HostMigrationTarget("failing", "127.0.0.1", 7777);
                failure = null;
                return true;
            }

            public override bool TryCreateTransferTarget(HostMigrationContext context,
                PlayerID promotedPlayer, out HostMigrationTarget target, out string failure)
            {
                target = new HostMigrationTarget("failing", "127.0.0.1", 7777);
                failure = null;
                return true;
            }

            public override IEnumerator PrepareTransfer(HostMigrationPlan plan,
                HostMigrationContext context, HostMigrationPreparationResult result)
            {
                result.Fail(Failure);
                yield break;
            }
        }

        private sealed class ConfigurableAdapter : HostMigrationTransportAdapter
        {
            public bool canHandle = true;
            public string promotionTargetFailure;
            public string transferTargetFailure;
            public string promotionPreparationFailure;
            public string transferPreparationFailure;
            public bool yieldBeforePromotionPreparation;
            public bool yieldBeforeTransferPreparation;

            public override bool CanHandle(HostMigrationContext context)
            {
                return canHandle;
            }

            public override bool TryCreatePromotionTarget(HostMigrationContext context,
                PlayerID promotedPlayer, out HostMigrationTarget target, out string failure)
            {
                return TryCreateTarget(promotionTargetFailure, out target, out failure);
            }

            public override bool TryCreateTransferTarget(HostMigrationContext context,
                PlayerID promotedPlayer, out HostMigrationTarget target, out string failure)
            {
                return TryCreateTarget(transferTargetFailure, out target, out failure);
            }

            public override IEnumerator PreparePromotion(HostMigrationPlan plan,
                HostMigrationContext context, HostMigrationPreparationResult result)
            {
                if (yieldBeforePromotionPreparation)
                    yield return null;

                CompletePreparation(promotionPreparationFailure, result);
            }

            public override IEnumerator PrepareTransfer(HostMigrationPlan plan,
                HostMigrationContext context, HostMigrationPreparationResult result)
            {
                if (yieldBeforeTransferPreparation)
                    yield return null;

                CompletePreparation(transferPreparationFailure, result);
            }

            private static bool TryCreateTarget(string targetFailure,
                out HostMigrationTarget target, out string failure)
            {
                if (!string.IsNullOrWhiteSpace(targetFailure))
                {
                    target = default;
                    failure = targetFailure;
                    return false;
                }

                target = new HostMigrationTarget("configurable", "127.0.0.1", 7777);
                failure = null;
                return true;
            }

            private static void CompletePreparation(string preparationFailure,
                HostMigrationPreparationResult result)
            {
                if (string.IsNullOrWhiteSpace(preparationFailure))
                    result.Succeed();
                else result.Fail(preparationFailure);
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

        private sealed class RejectingStrategy : HostMigrationStrategy
        {
            public override bool TrySelectPromotedPlayer(HostMigrationContext context, out PlayerID promotedPlayer)
            {
                promotedPlayer = default;
                return false;
            }
        }

        private sealed class FixedStrategy : HostMigrationStrategy
        {
            public PlayerID promotedPlayer;

            public override bool TrySelectPromotedPlayer(HostMigrationContext context, out PlayerID promotedPlayer)
            {
                promotedPlayer = this.promotedPlayer;
                return !promotedPlayer.isServer;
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
                var rig = new OrchestratorRig(gameObject, networkManager, orchestrator)
                {
                    orchestrator =
                    {
                        networkManager = networkManager,
                        migrationDelaySeconds = 10f
                    }
                };
                return rig;
            }

            public void Destroy()
            {
                Object.DestroyImmediate(_gameObject);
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
