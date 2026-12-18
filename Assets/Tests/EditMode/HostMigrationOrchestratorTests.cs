using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using PurrNet.Transports;
using UnityEngine;
using UnityEngine.TestTools;

namespace PurrNet.HostMigration.Tests
{
    public sealed class HostMigrationOrchestratorTests
    {
        [Test]
        public void WarnsOnceWhenCookiesLiveWithConnection()
        {
            var gameObject = new GameObject("HostMigrationCookieScope");
            try
            {
                var manager = gameObject.AddComponent<NetworkManager>();
                manager.cookieScope = PurrNet.Modules.CookieScope.LiveWithConnection;

                LogAssert.Expect(LogType.Warning,
                    new System.Text.RegularExpressions.Regex("Cookie Scope LiveWithConnection.*new PlayerID"));
                HostMigrationOrchestrator.EnsureConfigured(manager);
                HostMigrationOrchestrator.EnsureConfigured(manager);

                LogAssert.NoUnexpectedReceived();
            }
            finally
            {
                Object.DestroyImmediate(gameObject);
            }
        }

        [Test]
        public void WarnsOnceWhenPlayerCookiesAreNotShared([Values(false, true)] bool shared)
        {
            var gameObject = new GameObject("HostMigrationCookieSharing");
            var rules = ScriptableObject.CreateInstance<NetworkRules>();
            try
            {
                var hostMigrationRules = typeof(NetworkRules).GetField("_hostMigrationRules",
                    BindingFlags.Instance | BindingFlags.NonPublic);
                var value = (HostMigrationRules)hostMigrationRules.GetValue(rules);
                value.migrateAsHost = true;
                value.sharePlayerCookiesWithPeers = shared;
                hostMigrationRules.SetValue(rules, value);

                var manager = gameObject.AddComponent<NetworkManager>();
                manager.cookieScope = PurrNet.Modules.CookieScope.LiveWithProcess;
                manager.SetNetworkRules(rules);

                if (!shared)
                {
                    LogAssert.Expect(LogType.Warning,
                        new System.Text.RegularExpressions.Regex("Share Player Cookies With Peers is off.*new PlayerID"));
                }

                HostMigrationOrchestrator.EnsureConfigured(manager);
                HostMigrationOrchestrator.EnsureConfigured(manager);

                LogAssert.NoUnexpectedReceived();
            }
            finally
            {
                Object.DestroyImmediate(gameObject);
                Object.DestroyImmediate(rules);
            }
        }

        [Test]
        public void NoCookieWarningWhenPlayerIdsSurviveTheConnection()
        {
            var gameObject = new GameObject("HostMigrationCookieScope");
            try
            {
                var manager = gameObject.AddComponent<NetworkManager>();
                manager.cookieScope = PurrNet.Modules.CookieScope.LiveWithProcess;
                HostMigrationOrchestrator.EnsureConfigured(manager);

                LogAssert.NoUnexpectedReceived();
            }
            finally
            {
                Object.DestroyImmediate(gameObject);
            }
        }

        [Test]
        public void HostReadyWaitsForPromotedHostClient()
        {
            var rig = OrchestratorRig.Create();
            try
            {
                var events = new List<string>();
                var isHost = false;
                rig.orchestrator.isLocalHostOverride = () => isHost;
                rig.orchestrator.migratesAsHostOverride = () => true;
                rig.orchestrator.migrationCompleted += _ => events.Add("completed");
                rig.orchestrator.migrationHostReady += _ => events.Add("hostReady");
                var plan = PromotionPlan();

                // Server listening, local client not back yet: only migrationCompleted.
                CompleteMigration(rig, plan);
                CollectionAssert.AreEqual(new[] { "completed" }, events);

                rig.orchestrator.RecordClientConnectionState(ConnectionState.Connecting);
                CollectionAssert.AreEqual(new[] { "completed" }, events);

                isHost = true;
                rig.orchestrator.RecordClientConnectionState(ConnectionState.Connected);
                CollectionAssert.AreEqual(new[] { "completed", "hostReady" }, events);

                // Only once per migration.
                rig.orchestrator.RecordClientConnectionState(ConnectionState.Connected);
                CollectionAssert.AreEqual(new[] { "completed", "hostReady" }, events);
            }
            finally
            {
                rig.Destroy();
            }
        }

        // Seen in the multi-process harness: the promoted peer's client reaches Connected (isHost true) before its
        // login returns a PlayerID. migrationHostReady waits for the PlayerID.
        [Test]
        public void HostReadyWaitsForLocalPlayerId()
        {
            var rig = OrchestratorRig.Create();
            try
            {
                var events = new List<string>();
                var isHost = false;
                var hasLocalPlayer = false;
                rig.orchestrator.isLocalHostOverride = () => isHost && hasLocalPlayer;
                rig.orchestrator.migratesAsHostOverride = () => true;
                rig.orchestrator.migrationCompleted += _ => events.Add("completed");
                rig.orchestrator.migrationHostReady += _ => events.Add("hostReady");

                CompleteMigration(rig, PromotionPlan());

                isHost = true;
                rig.orchestrator.RecordClientConnectionState(ConnectionState.Connected);
                CollectionAssert.AreEqual(new[] { "completed" }, events);

                hasLocalPlayer = true;
                rig.orchestrator.RecordLocalPlayer(HostMigrationContextFactory.Player(2));
                CollectionAssert.AreEqual(new[] { "completed", "hostReady" }, events);
            }
            finally
            {
                rig.Destroy();
            }
        }

        [Test]
        public void HostReadyFollowsCompletedWhenClientIsAlreadyBack()
        {
            var rig = OrchestratorRig.Create();
            try
            {
                var events = new List<string>();
                HostMigrationPlan readyPlan = null;
                rig.orchestrator.isLocalHostOverride = () => true;
                rig.orchestrator.migratesAsHostOverride = () => true;
                rig.orchestrator.migrationCompleted += _ => events.Add("completed");
                rig.orchestrator.migrationHostReady += p =>
                {
                    events.Add("hostReady");
                    readyPlan = p;
                };
                var plan = PromotionPlan();

                CompleteMigration(rig, plan);

                CollectionAssert.AreEqual(new[] { "completed", "hostReady" }, events);
                Assert.AreSame(plan, readyPlan);
            }
            finally
            {
                rig.Destroy();
            }
        }

        [TestCase(false, HostMigrationDecision.PromoteToServer, false, TestName = "HostReadyNotRaisedForServerOnlyPromotion")]
        [TestCase(true, HostMigrationDecision.TransferToServer, false, TestName = "HostReadyNotRaisedAfterTransfer")]
        [TestCase(true, HostMigrationDecision.PromoteToServer, true, TestName = "HostReadyDroppedWhenClientFailsToReturn")]
        public void HostReadyNotRaised(bool migratesAsHost, HostMigrationDecision decision, bool clientDropsFirst)
        {
            var rig = OrchestratorRig.Create();
            try
            {
                var hostReady = 0;
                var isHost = false;
                rig.orchestrator.isLocalHostOverride = () => isHost;
                rig.orchestrator.migratesAsHostOverride = () => migratesAsHost;
                rig.orchestrator.migrationHostReady += _ => hostReady++;

                CompleteMigration(rig, PromotionPlan(decision));
                if (clientDropsFirst)
                    rig.orchestrator.RecordClientConnectionState(ConnectionState.Disconnected);

                // A later, unrelated client start on this peer is not the promotion coming back.
                isHost = true;
                rig.orchestrator.RecordClientConnectionState(ConnectionState.Connected);

                Assert.AreEqual(0, hostReady);
            }
            finally
            {
                rig.Destroy();
            }
        }

        private static HostMigrationPlan PromotionPlan(
            HostMigrationDecision decision = HostMigrationDecision.PromoteToServer)
        {
            var local = HostMigrationContextFactory.Player(2);
            return new HostMigrationPlan(decision, local, local, default(HostMigrationTarget), null, "test");
        }

        private static void CompleteMigration(OrchestratorRig rig, HostMigrationPlan plan)
        {
            var finish = typeof(HostMigrationOrchestrator).GetMethod("FinishMigrationSuccess",
                BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.IsNotNull(finish);
            finish.Invoke(rig.orchestrator, new object[] { plan });
        }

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
                rig.orchestrator.RecordCurrentHost(deadHostLocalPlayer);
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
                rig.orchestrator.RecordCurrentHost(deadHostLocalPlayer);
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
                rig.orchestrator.RecordCurrentHost(deadHostLocalPlayer);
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
        public void MigrationWithoutAdapterRetainsGeneratedSessionScope()
        {
            var rig = OrchestratorRig.Create();
            try
            {
                var oldHost = HostMigrationContextFactory.Player(1);
                var promotedPlayer = HostMigrationContextFactory.Player(2);
                var localPlayer = HostMigrationContextFactory.Player(5);
                rig.orchestrator.RecordLocalPlayer(localPlayer);
                rig.orchestrator.RecordPlayerJoined(oldHost);
                rig.orchestrator.RecordPlayerJoined(promotedPlayer);
                rig.orchestrator.RecordCurrentHost(oldHost, 3, "generated-session");
                rig.orchestrator.RecordPlayerLeft(oldHost);

                Assert.IsTrue(rig.orchestrator.TryCreatePlan(out var plan));
                Assert.AreEqual("generated-session", plan.target.sessionId);
                Assert.IsFalse(plan.target.hasAddress);
            }
            finally
            {
                rig.Destroy();
            }
        }

        [Test]
        public void GeneratedSessionIdIsOpaqueAndStableForOrchestratorLifetime()
        {
            var rig = OrchestratorRig.Create();
            try
            {
                var first = (string)InvokePrivate(rig.orchestrator,
                    "EnsureCurrentSessionId");
                var second = (string)InvokePrivate(rig.orchestrator,
                    "EnsureCurrentSessionId");

                Assert.IsNotEmpty(first);
                Assert.AreEqual(32, first.Length);
                Assert.AreEqual(first, second);
            }
            finally
            {
                rig.Destroy();
            }
        }

        [Test]
        public void PromotedHostRetainsRoutesUntilPeersReconnect()
        {
            var waitingPeer = HostMigrationContextFactory.Player(2);
            var reconnectedPeer = HostMigrationContextFactory.Player(5);
            var departedPeer = HostMigrationContextFactory.Player(7);
            var retained = new[]
            {
                new HostMigrationTransportTargetRecord(waitingPeer,
                    new HostMigrationTarget("peer", "old-2", 0, "session-1")),
                new HostMigrationTransportTargetRecord(reconnectedPeer,
                    new HostMigrationTarget("peer", "old-5", 0, "session-1")),
                new HostMigrationTransportTargetRecord(departedPeer,
                    new HostMigrationTarget("peer", "old-7", 0, "session-1"))
            };
            var refreshed = new[]
            {
                new HostMigrationTransportTargetRecord(reconnectedPeer,
                    new HostMigrationTarget("peer", "new-5", 0, "session-1"))
            };

            var merged = HostMigrationOrchestrator.MergeTransportTargetDirectory(
                new[] { waitingPeer, reconnectedPeer }, retained, refreshed);

            Assert.AreEqual(2, merged.Count);
            Assert.AreEqual(waitingPeer, merged[0].player);
            Assert.AreEqual("old-2", merged[0].address);
            Assert.AreEqual(reconnectedPeer, merged[1].player);
            Assert.AreEqual("new-5", merged[1].address);
        }

        [Test]
        public void EmptyInitialTransportDirectoryIsNotBroadcastOrTargeted()
        {
            var rig = OrchestratorRig.Create();
            var adapter = ScriptableObject.CreateInstance<ConfigurableAdapter>();
            try
            {
                var broadcasts = 0;
                var targetedSends = 0;
                rig.orchestrator.transportTargetDirectoryBroadcastOverride = _ => broadcasts++;
                rig.orchestrator.transportTargetDirectorySenderOverride = (_, _) => targetedSends++;
                SetNetworkRole(rig.networkManager, "isServer", true);

                rig.orchestrator.transportAdapter = adapter;
                InvokePrivate(rig.orchestrator,
                    "RefreshAndPublishTransportTargetDirectory");
                InvokePrivate(rig.orchestrator,
                    "PublishTransportTargetDirectoryToJoiningPlayer",
                    HostMigrationContextFactory.Player(2));

                Assert.AreEqual(0, broadcasts);
                Assert.AreEqual(0, targetedSends);
            }
            finally
            {
                Object.DestroyImmediate(adapter);
                rig.Destroy();
            }
        }

        [Test]
        public void JoiningPlayerDoesNotReceiveDuplicateOfFreshDirectoryBroadcast()
        {
            var rig = OrchestratorRig.Create();
            var adapter = ScriptableObject.CreateInstance<ConfigurableAdapter>();
            try
            {
                var player = HostMigrationContextFactory.Player(2);
                var broadcasts = 0;
                var targetedSends = 0;
                var broadcastRecords = 0;
                adapter.advertiseTransportTargets = true;
                rig.orchestrator.transportTargetDirectoryBroadcastOverride = snapshot =>
                {
                    broadcasts++;
                    broadcastRecords = snapshot.records.Length;
                };
                rig.orchestrator.transportTargetDirectorySenderOverride = (_, _) => targetedSends++;
                SetNetworkRole(rig.networkManager, "isServer", true);
                rig.orchestrator.transportAdapter = adapter;
                rig.orchestrator.RecordPlayerJoined(player);

                InvokePrivate(rig.orchestrator,
                    "PublishTransportTargetDirectoryToJoiningPlayer", player);

                Assert.AreEqual(1, broadcasts);
                Assert.AreEqual(1, broadcastRecords);
                Assert.AreEqual(0, targetedSends,
                    "The reliable broadcast already included the joining player.");

                InvokePrivate(rig.orchestrator,
                    "PublishTransportTargetDirectoryToJoiningPlayer", player);

                Assert.AreEqual(1, broadcasts);
                Assert.AreEqual(1, targetedSends,
                    "An unchanged directory still needs targeted catch-up for a late join.");
            }
            finally
            {
                Object.DestroyImmediate(adapter);
                rig.Destroy();
            }
        }

        [Test]
        public void NonEmptyTransportDirectoryTransitionBroadcastsEmptyClear()
        {
            var rig = OrchestratorRig.Create();
            var adapter = ScriptableObject.CreateInstance<ConfigurableAdapter>();
            try
            {
                var player = HostMigrationContextFactory.Player(2);
                var publishedRecordCounts = new List<int>();
                adapter.advertiseTransportTargets = true;
                rig.orchestrator.transportTargetDirectoryBroadcastOverride = snapshot =>
                    publishedRecordCounts.Add(snapshot.records.Length);
                SetNetworkRole(rig.networkManager, "isServer", true);
                rig.orchestrator.transportAdapter = adapter;
                rig.orchestrator.RecordPlayerJoined(player);

                InvokePrivate(rig.orchestrator,
                    "RefreshAndPublishTransportTargetDirectory");
                adapter.advertiseTransportTargets = false;
                rig.orchestrator.RecordPlayerLeft(player, true);

                CollectionAssert.AreEqual(new[] { 1, 0 }, publishedRecordCounts,
                    "The empty snapshot is meaningful only when it clears prior routes.");
            }
            finally
            {
                Object.DestroyImmediate(adapter);
                rig.Destroy();
            }
        }

        [Test]
        public void GracefulPlanUsesAuthoritativePrepareRosterInsteadOfLocalSnapshot()
        {
            var rig = OrchestratorRig.Create();
            try
            {
                var leavingHost = HostMigrationContextFactory.Player(1);
                var promotedPlayer = HostMigrationContextFactory.Player(2);
                var localPlayer = HostMigrationContextFactory.Player(5);
                var locallyObservedExtra = HostMigrationContextFactory.Player(7);
                rig.orchestrator.RecordLocalPlayer(localPlayer);
                rig.orchestrator.RecordPlayerJoined(leavingHost);
                rig.orchestrator.RecordPlayerJoined(promotedPlayer);
                rig.orchestrator.RecordPlayerJoined(locallyObservedExtra);
                rig.orchestrator.RecordCurrentHost(leavingHost, 3);
                rig.orchestrator.RecordHandoffRequest(new HostMigrationHandoffRequest(
                    42, leavingHost, promotedPlayer, 4, false,
                    new[] { localPlayer, promotedPlayer }));

                Assert.IsTrue(rig.orchestrator.TryCreatePlan(out var plan));
                Assert.AreEqual(2, plan.expectedPlayers.Count);
                Assert.IsTrue(plan.ContainsExpectedPlayer(localPlayer));
                Assert.IsTrue(plan.ContainsExpectedPlayer(promotedPlayer));
                Assert.IsFalse(plan.ContainsExpectedPlayer(locallyObservedExtra));
            }
            finally
            {
                rig.Destroy();
            }
        }

        [Test]
        public void PreparedRelaySessionReplacesReusableTargetScopeAndPreservesRoster()
        {
            var rig = OrchestratorRig.Create();
            try
            {
                var localPlayer = HostMigrationContextFactory.Player(5);
                var promotedPlayer = HostMigrationContextFactory.Player(2);
                var context = new HostMigrationContext(rig.networkManager, localPlayer, true,
                    new[] { promotedPlayer, localPlayer }, false,
                    ConnectionState.Disconnected, ConnectionState.Disconnected);
                var prepared = new HostMigrationPlan(HostMigrationDecision.TransferToServer,
                    localPlayer, promotedPlayer,
                    new HostMigrationTarget("purrtransport", null, 0, null, "{}"),
                    null, "test", 4, false, context.players);
                var preparation = new HostMigrationPreparationResult();
                preparation.SucceedWithResolvedPromotedPlayer(promotedPlayer, 4,
                    "relay-incarnation-v1");
                var method = typeof(HostMigrationOrchestrator).GetMethod(
                    "TryResolvePreparedPlan", BindingFlags.Instance | BindingFlags.NonPublic);
                Assert.IsNotNull(method);
                var args = new object[] { prepared, context, preparation, null, null };

                Assert.IsTrue((bool)method.Invoke(rig.orchestrator, args));
                var resolved = (HostMigrationPlan)args[3];
                Assert.AreEqual("relay-incarnation-v1", resolved.target.sessionId);
                Assert.AreEqual(4u, resolved.hostTerm);
                Assert.AreEqual(2, resolved.expectedPlayers.Count);

                rig.orchestrator.RecordCurrentHost(promotedPlayer, resolved.hostTerm,
                    "generated-session");
                rig.orchestrator.CommitSuccessfulMigration(resolved, resolved.hostTerm);
                Assert.AreEqual("relay-incarnation-v1",
                    rig.orchestrator.currentSessionId,
                    "An authoritative transport incarnation must replace the generated fallback.");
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
                Object.DestroyImmediate(adapter);
                Object.DestroyImmediate(provider);
                rig.Destroy();
            }
        }

        [Test]
        public void DirectPlanUsesGeneratedSessionAndLetsProviderOverrideIt()
        {
            var rig = OrchestratorRig.Create();
            var adapter = ScriptableObject.CreateInstance<DirectEndpointHostMigrationTransportAdapter>();
            var provider = ScriptableObject.CreateInstance<RecordingEndpointProvider>();
            try
            {
                var localPlayer = HostMigrationContextFactory.Player(5);
                var promotedPlayer = HostMigrationContextFactory.Player(2);
                var oldHost = HostMigrationContextFactory.Player(1);
                provider.endpoint = new HostMigrationEndpoint("10.0.0.2", 9002);
                adapter.endpointProvider = provider;
                rig.orchestrator.RecordLocalPlayer(localPlayer);
                rig.orchestrator.RecordCurrentHost(oldHost, 3, "generated-session");
                rig.orchestrator.RecordPlayerLeft(oldHost);
                rig.orchestrator.RecordPlayerJoined(promotedPlayer);
                rig.orchestrator.transportAdapter = adapter;

                Assert.IsTrue(rig.orchestrator.TryCreatePlan(out var generatedPlan));
                Assert.AreEqual("generated-session", generatedPlan.target.sessionId);

                provider.sessionId = "match-incarnation-v1";
                Assert.IsTrue(rig.orchestrator.TryCreatePlan(out var scopedPlan));
                Assert.AreEqual("match-incarnation-v1", scopedPlan.target.sessionId);
            }
            finally
            {
                Object.DestroyImmediate(adapter);
                Object.DestroyImmediate(provider);
                rig.Destroy();
            }
        }

        [Test]
        public void HandoffAuthorizationMustMatchPreparedSessionAndCurrentTerm()
        {
            var rig = OrchestratorRig.Create();
            try
            {
                var localHost = HostMigrationContextFactory.Player(1);
                var replacement = HostMigrationContextFactory.Player(2);
                rig.orchestrator.RecordLocalPlayer(localHost);
                rig.orchestrator.RecordCurrentHost(localHost, 5);
                var plan = new HostMigrationPlan(HostMigrationDecision.TransferToServer,
                    localHost, replacement,
                    new HostMigrationTarget("purrtransport", null, 0,
                        "relay-incarnation-v1", "{}"),
                    null, "test", 6);

                var matching = new HostMigrationHandoffPreparationResult();
                matching.SucceedWithAuthorization("purrtransport", "{}",
                    "relay-incarnation-v1", 5);
                Assert.IsTrue(rig.orchestrator.TryValidateHandoffAuthorizationScope(
                    plan, matching, out var failure), failure);

                var changedSession = new HostMigrationHandoffPreparationResult();
                changedSession.SucceedWithAuthorization("purrtransport", "{}",
                    "relay-incarnation-v2", 5);
                Assert.IsFalse(rig.orchestrator.TryValidateHandoffAuthorizationScope(
                    plan, changedSession, out failure));
                StringAssert.Contains("different migration session", failure);

                var missingScope = new HostMigrationHandoffPreparationResult();
                missingScope.SucceedWithAuthorization("purrtransport", "{}");
                Assert.IsFalse(rig.orchestrator.TryValidateHandoffAuthorizationScope(
                    plan, missingScope, out failure));
                StringAssert.Contains("different migration session", failure);

                var staleTerm = new HostMigrationHandoffPreparationResult();
                staleTerm.SucceedWithAuthorization("purrtransport", "{}",
                    "relay-incarnation-v1", 4);
                Assert.IsFalse(rig.orchestrator.TryValidateHandoffAuthorizationScope(
                    plan, staleTerm, out failure));
                StringAssert.Contains("stale authoritative host term", failure);
            }
            finally
            {
                rig.Destroy();
            }
        }

        [Test]
        public void DirectTransferUsesTheAdvertisedEndpoint_WhenTheSessionIsKnown()
        {
            var adapter = ScriptableObject.CreateInstance<DirectEndpointHostMigrationTransportAdapter>();
            try
            {
                var localPlayer = HostMigrationContextFactory.Player(5);
                var promotedPlayer = HostMigrationContextFactory.Player(2);
                var context = new HostMigrationContext(null, localPlayer, true,
                    new[] { promotedPlayer, localPlayer }, false,
                    ConnectionState.Disconnected, ConnectionState.Disconnected,
                    sessionId: "session-1",
                    transportTargets: new[]
                    {
                        new HostMigrationTransportTargetRecord(promotedPlayer,
                            new HostMigrationTarget("direct", "10.0.0.2", 9002, "session-1"))
                    });

                Assert.IsTrue(adapter.TryCreateTransferTarget(context, promotedPlayer,
                    out var target, out var failure), failure);
                Assert.AreEqual("10.0.0.2", target.address);
                Assert.AreEqual(9002, target.port);
                Assert.AreEqual("session-1", target.sessionId);
            }
            finally
            {
                Object.DestroyImmediate(adapter);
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
        public void PeerTransportIsAutoAdaptedAndConsumesReplicatedEndpoint()
        {
            var gameObject = new GameObject("HostMigrationPeerTransportTests");
            var adapter = ScriptableObject.CreateInstance<PeerEndpointHostMigrationTransportAdapter>();
            var directAdapter = ScriptableObject.CreateInstance<DirectEndpointHostMigrationTransportAdapter>();
            try
            {
                var peerTransport = gameObject.AddComponent<HostMigrationPeerTestTransport>();
                var manager = gameObject.AddComponent<NetworkManager>();
                manager.transport = peerTransport;
                var orchestrator = gameObject.AddComponent<HostMigrationOrchestrator>();
                orchestrator.networkManager = manager;

                Assert.IsInstanceOf<PeerEndpointHostMigrationTransportAdapter>(
                    orchestrator.transportAdapter);

                var localPlayer = HostMigrationContextFactory.Player(5);
                var promotedPlayer = HostMigrationContextFactory.Player(2);
                var advertised = new HostMigrationTarget("peer", "opaque-peer-2", 0,
                    "session-1");
                var context = new HostMigrationContext(manager, localPlayer, true,
                    new[] { promotedPlayer, localPlayer }, false,
                    ConnectionState.Disconnected, ConnectionState.Disconnected,
                    sessionId: "session-1",
                    transportTargets: new[]
                    {
                        new HostMigrationTransportTargetRecord(promotedPlayer, advertised)
                    });

                Assert.IsTrue(adapter.TryCreateTransferTarget(context, promotedPlayer,
                    out var target, out var failure), failure);
                Assert.AreEqual("opaque-peer-2", target.address);
                Assert.AreEqual("session-1", target.sessionId);

                var plan = new HostMigrationPlan(HostMigrationDecision.TransferToServer,
                    localPlayer, promotedPlayer, target, adapter, "test", 2, false,
                    context.players);
                var result = new HostMigrationPreparationResult();
                var routine = adapter.PrepareTransfer(plan, context, result);
                while (routine.MoveNext())
                {
                }

                Assert.IsTrue(result.succeeded, result.failure);
                Assert.AreEqual("opaque-peer-2", peerTransport.preparedEndpoint.address);
                Assert.IsFalse(peerTransport.preparedForPromotion);

                Assert.IsTrue(adapter.TryCreatePromotionTarget(context, localPlayer,
                    out var promotionTarget, out failure), failure);
                var promotionPlan = new HostMigrationPlan(
                    HostMigrationDecision.PromoteToServer, localPlayer, localPlayer,
                    promotionTarget, adapter, "test", 2, false, context.players);
                var promotionResult = new HostMigrationPreparationResult();
                routine = adapter.PreparePromotion(promotionPlan, context, promotionResult);
                while (routine.MoveNext())
                {
                }

                Assert.IsTrue(promotionResult.succeeded, promotionResult.failure);
                Assert.IsTrue(peerTransport.preparedForPromotion);
                Assert.IsFalse(peerTransport.preparedEndpoint.isValid,
                    "Promotion delegates an empty endpoint to the transport's native self route.");

                var wrongProviderContext = new HostMigrationContext(manager, localPlayer, true,
                    new[] { promotedPlayer, localPlayer }, false,
                    ConnectionState.Disconnected, ConnectionState.Disconnected,
                    sessionId: "session-1",
                    transportTargets: new[]
                    {
                        new HostMigrationTransportTargetRecord(promotedPlayer,
                            new HostMigrationTarget("direct", "wrong-for-peer", 9000,
                                "session-1"))
                    });
                Assert.IsTrue(adapter.TryCreateTransferTarget(wrongProviderContext,
                    promotedPlayer, out var peerFallback, out failure), failure);
                Assert.IsFalse(peerFallback.hasAddress,
                    "The peer adapter must not consume another provider's cached route.");

                var peerOnlyContext = new HostMigrationContext(manager, localPlayer, true,
                    new[] { promotedPlayer, localPlayer }, false,
                    ConnectionState.Disconnected, ConnectionState.Disconnected,
                    sessionId: "session-1",
                    transportTargets: new[]
                    {
                        new HostMigrationTransportTargetRecord(promotedPlayer,
                            new HostMigrationTarget("peer", "wrong-for-direct", 0,
                                "session-1"))
                    });
                Assert.IsTrue(directAdapter.TryCreateTransferTarget(peerOnlyContext,
                    promotedPlayer, out var directFallback, out failure), failure);
                Assert.IsFalse(directFallback.hasAddress,
                    "The direct adapter must not consume another provider's cached route.");
            }
            finally
            {
                Object.DestroyImmediate(directAdapter);
                Object.DestroyImmediate(adapter);
                Object.DestroyImmediate(gameObject);
            }
        }

        [Test]
        public void RemoteDisconnectStartsAutomaticMigrationEvenWhenTransportReasonLooksClientRequested()
        {
            var rig = OrchestratorRig.Create();
            var adapter = ScriptableObject.CreateInstance<ConfigurableAdapter>();
            try
            {
                adapter.yieldBeforePromotionPreparation = true;
                rig.orchestrator.transportAdapter = adapter;
                rig.SeedDisconnectSnapshot();
                rig.orchestrator.RecordClientConnectionState(ConnectionState.Disconnected);
                rig.orchestrator.RecordClientDisconnected(new ClientDisconnectInfo(
                    new Connection(1), DisconnectReason.ClientRequest, false));

                Assert.IsTrue(rig.orchestrator.isMigrating);
            }
            finally
            {
                Object.DestroyImmediate(adapter);
                rig.Destroy();
            }
        }

        [Test]
        public void NetworkManagerClientDisconnectStartsMigrationUnlessLocal()
        {
            var rig = OrchestratorRig.Create();
            var adapter = ScriptableObject.CreateInstance<ConfigurableAdapter>();
            try
            {
                adapter.yieldBeforePromotionPreparation = true;
                rig.orchestrator.transportAdapter = adapter;
                rig.SeedDisconnectSnapshot();
                rig.orchestrator.RecordClientConnectionState(ConnectionState.Disconnected);

                RaiseNetworkManagerEvent(rig.networkManager, "onClientDisconnected",
                    new ClientDisconnectInfo(new Connection(1), DisconnectReason.ClientRequest, true));
                Assert.IsFalse(rig.orchestrator.isMigrating);

                RaiseNetworkManagerEvent(rig.networkManager, "onClientDisconnected",
                    new ClientDisconnectInfo(new Connection(1), DisconnectReason.Timeout, false));
                Assert.IsTrue(rig.orchestrator.isMigrating);
            }
            finally
            {
                Object.DestroyImmediate(adapter);
                rig.Destroy();
            }
        }

        [Test]
        public void KickedClientDoesNotStartMigration()
        {
            var rig = OrchestratorRig.Create();
            var adapter = ScriptableObject.CreateInstance<ConfigurableAdapter>();
            try
            {
                adapter.yieldBeforePromotionPreparation = true;
                rig.orchestrator.transportAdapter = adapter;
                rig.SeedDisconnectSnapshot();
                rig.orchestrator.RecordClientConnectionState(ConnectionState.Disconnected);

                RaiseNetworkManagerEvent(rig.networkManager, "onClientDisconnected",
                    new ClientDisconnectInfo(new Connection(1), DisconnectReason.ServerRequest, false, true));
                Assert.IsFalse(rig.orchestrator.isMigrating, "a kick is not a host loss");

                RaiseNetworkManagerEvent(rig.networkManager, "onClientDisconnected",
                    new ClientDisconnectInfo(new Connection(1), DisconnectReason.ServerRequest, false, false));
                Assert.IsTrue(rig.orchestrator.isMigrating, "the same disconnect without a kick still migrates");
            }
            finally
            {
                Object.DestroyImmediate(adapter);
                rig.Destroy();
            }
        }

        [Test]
        public void PromotedHostRosterIsForwardedFromNetworkManager()
        {
            var rig = OrchestratorRig.Create();
            try
            {
                var player = HostMigrationContextFactory.Player(4);
                PlayerID ready = default, departed = default;
                var completed = 0;
                rig.orchestrator.migrationPlayerReady += p => ready = p;
                rig.orchestrator.migrationPlayerDeparted += p => departed = p;
                rig.orchestrator.migrationRosterCompleted += () => completed++;

                Assert.IsFalse(rig.orchestrator.isHostMigrationRosterPending);
                Assert.AreEqual(0, rig.orchestrator.pendingHostMigrationPlayers.Count);
                Assert.IsFalse(rig.orchestrator.ConfirmHostMigrationPlayerDeparture(player));

                RaiseNetworkManagerEvent(rig.networkManager, "onHostMigrationPlayerReturned", player);
                RaiseNetworkManagerEvent(rig.networkManager, "onHostMigrationPlayerDeparted",
                    HostMigrationContextFactory.Player(6));
                RaiseNetworkManagerEvent(rig.networkManager, "onHostMigrationRosterSettled");

                Assert.AreEqual(player, ready);
                Assert.AreEqual(HostMigrationContextFactory.Player(6), departed);
                Assert.AreEqual(1, completed);
            }
            finally
            {
                rig.Destroy();
            }
        }

        [Test]
        public void PromotionStopsWaitingForTheHostThatLeft()
        {
            var rig = OrchestratorRig.Create();
            try
            {
                var leavingHost = HostMigrationContextFactory.Player(1);
                var localPlayer = HostMigrationContextFactory.Player(2);
                var peer = HostMigrationContextFactory.Player(3);
                rig.orchestrator.RecordLocalPlayer(localPlayer);
                rig.orchestrator.RecordPlayerJoined(leavingHost);
                rig.orchestrator.RecordPlayerJoined(peer);
                rig.orchestrator.RecordCurrentHost(leavingHost, 4);
                rig.orchestrator.RecordHandoffRequest(
                    new HostMigrationHandoffRequest(7, leavingHost, localPlayer, 5, false));

                // What PurrNet's promotion captured from the promoted client's player list.
                var pending = (List<PlayerID>)typeof(NetworkManager).GetField("_hostMigrationPendingPlayers",
                    BindingFlags.Instance | BindingFlags.NonPublic).GetValue(rig.networkManager);
                pending.Add(leavingHost);
                pending.Add(peer);

                PlayerID departed = default;
                rig.orchestrator.migrationPlayerDeparted += p => departed = p;
                InvokePrivate(rig.orchestrator, "ConfirmKnownDepartures");

                Assert.AreEqual(leavingHost, departed);
                CollectionAssert.AreEqual(new[] { peer }, rig.orchestrator.pendingHostMigrationPlayers);
                Assert.IsTrue(rig.orchestrator.isHostMigrationRosterPending);
            }
            finally
            {
                rig.Destroy();
            }
        }

        [Test]
        public void UdpAndPurrTransportAreAutoAdapted()
        {
            var udpObject = new GameObject("HostMigrationUdpAutoAdapt");
            var relayObject = new GameObject("HostMigrationRelayAutoAdapt");
            try
            {
                var udp = udpObject.AddComponent<UDPTransport>();
                var udpManager = udpObject.AddComponent<NetworkManager>();
                udpManager.transport = udp;
                var udpOrchestrator = udpObject.AddComponent<HostMigrationOrchestrator>();
                udpOrchestrator.networkManager = udpManager;
                Assert.IsInstanceOf<PeerEndpointHostMigrationTransportAdapter>(
                    udpOrchestrator.transportAdapter);

                var relay = relayObject.AddComponent<PurrTransport>();
                var relayManager = relayObject.AddComponent<NetworkManager>();
                relayManager.transport = relay;
                var relayOrchestrator = relayObject.AddComponent<HostMigrationOrchestrator>();
                relayOrchestrator.networkManager = relayManager;
                Assert.IsInstanceOf<PurrTransportRelayHostMigrationAdapter>(
                    relayOrchestrator.transportAdapter);
            }
            finally
            {
                Object.DestroyImmediate(udpObject);
                Object.DestroyImmediate(relayObject);
            }
        }

        [Test]
        public void PromotionDroppingInheritedConnectionsDoesNotMarkPeersDeparted()
        {
            var rig = OrchestratorRig.Create();
            var promoting = typeof(NetworkManager).GetProperty(nameof(NetworkManager.isPromotingToServer));
            try
            {
                var transferring = HostMigrationContextFactory.Player(3);
                var leftForReal = HostMigrationContextFactory.Player(4);
                rig.orchestrator.RecordLocalPlayer(HostMigrationContextFactory.Player(2));
                rig.orchestrator.RecordPlayerJoined(transferring);
                rig.orchestrator.RecordPlayerJoined(leftForReal);

                // PurrNet's PostPromoteToServer reports every inherited peer as leaving while it is still promoting.
                promoting.SetValue(rig.networkManager, true);
                rig.orchestrator.RecordPlayerLeft(transferring, asServer: true);
                promoting.SetValue(rig.networkManager, false);
                rig.orchestrator.RecordPlayerLeft(leftForReal, asServer: true);

                Assert.IsFalse((bool)InvokePrivate(rig.orchestrator, "IsDepartedPlayer", transferring),
                    "a peer the promotion dropped would be confirmed departed while it reconnects");
                Assert.IsTrue((bool)InvokePrivate(rig.orchestrator, "IsDepartedPlayer", leftForReal));
            }
            finally
            {
                promoting.SetValue(rig.networkManager, false);
                rig.Destroy();
            }
        }

        [Test]
        public void AutomaticAdapterFollowsATransportSwappedAfterSetup()
        {
            var managerObject = new GameObject("HostMigrationSwappedTransport");
            var assigned = ScriptableObject.CreateInstance<PeerEndpointHostMigrationTransportAdapter>();
            try
            {
                // CRACKED's scene starts on the relay and its connection code switches to UDP or Steam at runtime.
                var relay = managerObject.AddComponent<PurrTransport>();
                var udp = managerObject.AddComponent<UDPTransport>();
                var manager = managerObject.AddComponent<NetworkManager>();
                manager.transport = relay;
                var orchestrator = managerObject.AddComponent<HostMigrationOrchestrator>();
                orchestrator.networkManager = manager;
                Assert.IsInstanceOf<PurrTransportRelayHostMigrationAdapter>(orchestrator.transportAdapter);

                // The relay room needs its old host until the claim; a direct route does not.
                Assert.IsTrue(orchestrator.transportAdapter.keepsLeavingHostServerUntilClaimed);

                manager.transport = udp;
                orchestrator.RecordClientConnectionState(ConnectionState.Connected);
                Assert.IsInstanceOf<PeerEndpointHostMigrationTransportAdapter>(orchestrator.transportAdapter);
                Assert.IsFalse(orchestrator.transportAdapter.keepsLeavingHostServerUntilClaimed);

                manager.transport = relay;
                orchestrator.RecordClientConnectionState(ConnectionState.Connected);
                Assert.IsInstanceOf<PurrTransportRelayHostMigrationAdapter>(orchestrator.transportAdapter);

                // An adapter the game assigned is kept whatever the transport.
                orchestrator.transportAdapter = assigned;
                orchestrator.RecordClientConnectionState(ConnectionState.Connected);
                Assert.AreSame(assigned, orchestrator.transportAdapter);
            }
            finally
            {
                Object.DestroyImmediate(managerObject);
                Object.DestroyImmediate(assigned);
            }
        }

        [Test]
        public void ClientRequestedDisconnectDoesNotStartAutomaticMigration()
        {
            var rig = OrchestratorRig.Create();
            try
            {
                rig.SeedDisconnectSnapshot();
                rig.orchestrator.RecordClientConnectionState(ConnectionState.Disconnected);
                rig.orchestrator.RecordTransportDisconnected(
                    new Connection(1), DisconnectReason.ClientRequest, false);

                Assert.IsFalse(rig.orchestrator.isMigrating);
            }
            finally
            {
                rig.Destroy();
            }
        }

        [Test]
        public void HostLosingItsOwnClientAfterItsServerStoppedDoesNotMigrate()
        {
            var rig = OrchestratorRig.Create();
            string failure = null;
            try
            {
                var host = HostMigrationContextFactory.Player(1);
                rig.orchestrator.migrationFailed += reason => failure = reason;
                rig.orchestrator.RecordLocalPlayer(host);
                rig.orchestrator.RecordCurrentHost(host);
                rig.orchestrator.RecordPlayerJoined(host);
                rig.orchestrator.RecordPlayerJoined(HostMigrationContextFactory.Player(2));
                rig.orchestrator.RecordClientConnectionState(ConnectionState.Connected);
                rig.orchestrator.RecordTransportDisconnected(new Connection(1), DisconnectReason.Timeout, false);
                rig.orchestrator.RecordClientConnectionState(ConnectionState.Disconnected);

                Assert.IsFalse(rig.orchestrator.isMigrating);
                Assert.IsNull(failure);
            }
            finally
            {
                rig.Destroy();
            }
        }

        [Test]
        public void AutomaticDisconnectRequiresAuthoritativeHostState()
        {
            var rig = OrchestratorRig.Create();
            string failure = null;
            try
            {
                rig.orchestrator.migrationFailed += reason => failure = reason;
                rig.orchestrator.RecordLocalPlayer(HostMigrationContextFactory.Player(5));
                rig.orchestrator.RecordPlayerJoined(HostMigrationContextFactory.Player(1));
                rig.orchestrator.RecordClientConnectionState(ConnectionState.Connected);
                rig.orchestrator.RecordClientConnectionState(ConnectionState.Disconnected);
                rig.orchestrator.RecordTransportDisconnected(
                    new Connection(1), DisconnectReason.Timeout, false);

                Assert.IsFalse(rig.orchestrator.isMigrating);
                StringAssert.Contains("authoritative host player", failure);
            }
            finally
            {
                rig.Destroy();
            }
        }

        [Test]
        public void RepeatedLossExcludesAuthoritativeCustomHighIdHost()
        {
            var rig = OrchestratorRig.Create();
            var adapter = ScriptableObject.CreateInstance<ConfigurableAdapter>();
            var strategy = ScriptableObject.CreateInstance<FixedStrategy>();
            try
            {
                var localPlayer = HostMigrationContextFactory.Player(2);
                var nextHost = HostMigrationContextFactory.Player(3);
                var currentHighIdHost = HostMigrationContextFactory.Player(4);

                strategy.promotedPlayer = nextHost;
                adapter.yieldBeforeTransferPreparation = true;
                rig.orchestrator.strategy = strategy;
                rig.orchestrator.transportAdapter = adapter;
                rig.orchestrator.RecordLocalPlayer(localPlayer);
                rig.orchestrator.RecordPlayerJoined(localPlayer);
                rig.orchestrator.RecordPlayerJoined(nextHost);
                rig.orchestrator.RecordPlayerJoined(currentHighIdHost);
                rig.orchestrator.RecordCurrentHost(currentHighIdHost, 2);
                rig.orchestrator.RecordClientConnectionState(ConnectionState.Connected);
                rig.orchestrator.RecordClientConnectionState(ConnectionState.Disconnected);
                rig.orchestrator.RecordTransportDisconnected(
                    new Connection(1), DisconnectReason.Timeout, false);

                Assert.IsTrue(rig.orchestrator.TryCreatePlan(out var plan));
                Assert.AreEqual(nextHost, plan.promotedPlayer);
                Assert.AreNotEqual(currentHighIdHost, plan.promotedPlayer);
                Assert.AreEqual(2u, rig.orchestrator.currentHostTerm);
            }
            finally
            {
                Object.DestroyImmediate(strategy);
                Object.DestroyImmediate(adapter);
                rig.Destroy();
            }
        }

        [Test]
        public void DefaultElectionSkipsLowerIdBot()
        {
            var rig = OrchestratorRig.Create();
            try
            {
                var localPlayer = HostMigrationContextFactory.Player(5);
                var bot = HostMigrationContextFactory.Player(1, true);
                var eligiblePlayer = HostMigrationContextFactory.Player(3);
                rig.orchestrator.RecordLocalPlayer(localPlayer);
                rig.orchestrator.RecordPlayerJoined(bot);
                rig.orchestrator.RecordPlayerJoined(eligiblePlayer);

                Assert.IsTrue(rig.orchestrator.TryCreatePlan(out var plan));
                Assert.AreEqual(eligiblePlayer, plan.promotedPlayer);
                Assert.IsFalse(plan.promotedPlayer.isBot);
            }
            finally
            {
                rig.Destroy();
            }
        }

        [Test]
        public void CustomAndForcedElectionRejectBotPlayer()
        {
            var rig = OrchestratorRig.Create();
            var strategy = ScriptableObject.CreateInstance<FixedStrategy>();
            try
            {
                var localPlayer = HostMigrationContextFactory.Player(5);
                var bot = HostMigrationContextFactory.Player(2, true);
                rig.orchestrator.RecordLocalPlayer(localPlayer);
                rig.orchestrator.RecordPlayerJoined(bot);
                strategy.promotedPlayer = bot;
                rig.orchestrator.strategy = strategy;

                Assert.IsFalse(rig.orchestrator.TryCreatePlan(out _));

                rig.orchestrator.strategy = null;
                rig.orchestrator.RecordHandoffRequest(new HostMigrationHandoffRequest(
                    42, HostMigrationContextFactory.Player(1), bot, 2, false));
                Assert.IsFalse(rig.orchestrator.TryCreatePlan(out _));
            }
            finally
            {
                Object.DestroyImmediate(strategy);
                rig.Destroy();
            }
        }

        [Test]
        public void RepeatedGracefulMigrationsAdvanceExactlyOneAuthoritativeTerm()
        {
            var rig = OrchestratorRig.Create();
            try
            {
                var firstHost = HostMigrationContextFactory.Player(7);
                var secondHost = HostMigrationContextFactory.Player(9);
                var thirdHost = HostMigrationContextFactory.Player(4);
                var endpoint = new HostMigrationEndpoint("127.0.0.1", 7777);

                rig.orchestrator.RecordCurrentHost(firstHost, 3);
                rig.orchestrator.RecordHandoffRequest(
                    new HostMigrationHandoffRequest(41, firstHost, secondHost, 4, false));
                rig.orchestrator.CommitSuccessfulMigration(new HostMigrationPlan(
                    HostMigrationDecision.TransferToServer, thirdHost, secondHost, endpoint, "first handoff"), 4);

                Assert.AreEqual(secondHost, rig.orchestrator.currentHostPlayer);
                Assert.AreEqual(4u, rig.orchestrator.currentHostTerm);

                rig.orchestrator.RecordHandoffRequest(
                    new HostMigrationHandoffRequest(42, secondHost, thirdHost, 5, false));
                rig.orchestrator.CommitSuccessfulMigration(new HostMigrationPlan(
                    HostMigrationDecision.PromoteToServer, thirdHost, thirdHost, endpoint, "second handoff"), 5);

                Assert.AreEqual(thirdHost, rig.orchestrator.currentHostPlayer);
                Assert.AreEqual(5u, rig.orchestrator.currentHostTerm);
            }
            finally
            {
                rig.Destroy();
            }
        }

        [Test]
        public void HandoffCommitRemainsAProposalUntilReplacementActivationSucceeds()
        {
            var rig = OrchestratorRig.Create();
            try
            {
                var leavingHost = HostMigrationContextFactory.Player(1);
                var proposedHost = HostMigrationContextFactory.Player(2);
                rig.orchestrator.RecordCurrentHost(leavingHost, 7);
                rig.orchestrator.RecordHandoffRequest(new HostMigrationHandoffRequest(
                    42, leavingHost, proposedHost, 8, false));

                rig.orchestrator.RecordHandoffCommit(new HostMigrationHandoffCommit(
                    42, leavingHost, proposedHost, 8));

                Assert.AreEqual(leavingHost, rig.orchestrator.currentHostPlayer);
                Assert.AreEqual(7u, rig.orchestrator.currentHostTerm);
                Assert.IsTrue(rig.orchestrator.hasMatchingHandoffCommitForTests);
            }
            finally
            {
                rig.Destroy();
            }
        }

        [Test]
        public void ReplayedPrepareCannotReuseOrLowerCompletedMigrationTerm()
        {
            var rig = OrchestratorRig.Create();
            var failures = new List<string>();
            try
            {
                var originalHost = HostMigrationContextFactory.Player(1);
                var currentHost = HostMigrationContextFactory.Player(2);
                var localPlayer = HostMigrationContextFactory.Player(3);
                var endpoint = new HostMigrationEndpoint("127.0.0.1", 7777);
                rig.orchestrator.migrationFailed += failures.Add;
                rig.orchestrator.RecordLocalPlayer(localPlayer);
                rig.orchestrator.RecordPlayerJoined(originalHost);
                rig.orchestrator.RecordPlayerJoined(currentHost);
                rig.orchestrator.RecordCurrentHost(originalHost, 4);
                rig.orchestrator.CommitSuccessfulMigration(new HostMigrationPlan(
                    HostMigrationDecision.TransferToServer, localPlayer, currentHost,
                    endpoint, "completed migration"), 5);

                rig.orchestrator.RecordHandoffMessage(currentHost,
                    new HostMigrationHandoffRequest(
                        41, currentHost, localPlayer, 5, false), false);
                rig.orchestrator.RecordHandoffMessage(currentHost,
                    new HostMigrationHandoffRequest(
                        42, currentHost, localPlayer, 4, false), false);

                Assert.AreEqual(2, failures.Count);
                StringAssert.Contains("stale host term", failures[0]);
                StringAssert.Contains("stale host term", failures[1]);
                Assert.IsFalse(rig.orchestrator.isMigrating);
                Assert.IsFalse(rig.orchestrator.hasPendingHandoffAcknowledgement);
                Assert.AreEqual(currentHost, rig.orchestrator.currentHostPlayer);
                Assert.AreEqual(5u, rig.orchestrator.currentHostTerm);
            }
            finally
            {
                rig.Destroy();
            }
        }

        [Test]
        public void UncleanMigrationKeepsFrozenTermWhenNewHostStateArrivesBeforeCompletion()
        {
            var rig = OrchestratorRig.Create();
            try
            {
                var departedHost = HostMigrationContextFactory.Player(8);
                var promotedHost = HostMigrationContextFactory.Player(3);
                var endpoint = new HostMigrationEndpoint("127.0.0.1", 7777);
                var plan = new HostMigrationPlan(HostMigrationDecision.TransferToServer,
                    HostMigrationContextFactory.Player(4), promotedHost, endpoint, "unclean transfer");

                rig.orchestrator.RecordCurrentHost(departedHost, 10);
                var frozenTargetTerm = rig.orchestrator.GetTargetHostTermForCurrentMigration();

                // The promoted host can publish while this transfer peer is still reconnecting.
                rig.orchestrator.RecordCurrentHost(promotedHost, 11);
                rig.orchestrator.CommitSuccessfulMigration(plan, frozenTargetTerm);

                Assert.AreEqual(promotedHost, rig.orchestrator.currentHostPlayer);
                Assert.AreEqual(11u, rig.orchestrator.currentHostTerm);
                Assert.AreEqual(12u, rig.orchestrator.GetTargetHostTermForCurrentMigration());
            }
            finally
            {
                rig.Destroy();
            }
        }

        [Test]
        public void LateJoinHostStateOverridesNoOrderingAssumptionAndRejectsStaleState()
        {
            var rig = OrchestratorRig.Create();
            try
            {
                var lateJoiner = HostMigrationContextFactory.Player(2);
                var authoritativeHost = HostMigrationContextFactory.Player(9);

                rig.orchestrator.RecordCurrentHost(authoritativeHost, 7);
                rig.orchestrator.RecordCurrentHost(HostMigrationContextFactory.Player(1), 6);
                rig.orchestrator.RecordLocalPlayer(lateJoiner);
                rig.orchestrator.RecordPlayerJoined(lateJoiner);
                rig.orchestrator.RecordPlayerJoined(authoritativeHost);

                Assert.IsTrue(rig.orchestrator.hasCurrentHostPlayer);
                Assert.AreEqual(authoritativeHost, rig.orchestrator.currentHostPlayer);
                Assert.AreEqual(7u, rig.orchestrator.currentHostTerm);
            }
            finally
            {
                rig.Destroy();
            }
        }

        [UnityTest]
        public IEnumerator ServerRequestedDisconnectHonorsMigrationDelay()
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
                rig.orchestrator.migrationDelaySeconds = 0.05f;
                rig.orchestrator.RecordLocalPlayer(HostMigrationContextFactory.Player(5));
                rig.orchestrator.RecordPlayerJoined(HostMigrationContextFactory.Player(1));
                rig.orchestrator.RecordCurrentHost(HostMigrationContextFactory.Player(1));
                rig.orchestrator.RecordPlayerJoined(HostMigrationContextFactory.Player(2));
                rig.orchestrator.RecordClientConnectionState(ConnectionState.Connected);
                rig.orchestrator.RecordTransportDisconnected(new Connection(1), DisconnectReason.ServerRequest, false);
                rig.orchestrator.RecordClientConnectionState(ConnectionState.Disconnected);

                yield return null;

                Assert.AreEqual(0, plans);
                Assert.IsNull(failure);

                Assert.AreEqual(0, plans);
                Assert.IsNull(failure);
                Assert.IsTrue(rig.orchestrator.isMigrating);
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
                rig.orchestrator.migrationDelaySeconds = 0f;
                rig.orchestrator.migrationFailed += reason => failure = reason;
                rig.orchestrator.RecordLocalPlayer(HostMigrationContextFactory.Player(2));
                rig.orchestrator.RecordPlayerJoined(HostMigrationContextFactory.Player(1));
                rig.orchestrator.RecordCurrentHost(HostMigrationContextFactory.Player(1));
                rig.orchestrator.RecordClientConnectionState(ConnectionState.Connected);
                rig.orchestrator.RecordTransportDisconnected(new Connection(1), DisconnectReason.ServerRequest, false);
                rig.orchestrator.RecordClientConnectionState(ConnectionState.Disconnected);

                Assert.IsTrue(rig.orchestrator.isPreservingClientStateForHostMigration);

                rig.orchestrator.RecordHandoffCommit(new HostMigrationHandoffCommit(
                    42,
                    HostMigrationContextFactory.Player(1),
                    HostMigrationContextFactory.Player(2),
                    2));

                var timeout = Time.realtimeSinceStartup + 1f;
                while (rig.orchestrator.isMigrating && Time.realtimeSinceStartup < timeout)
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
                rig.orchestrator.migrationDelaySeconds = 0f;
                rig.orchestrator.migrationFailed += reason => failure = reason;
                rig.orchestrator.RecordLocalPlayer(HostMigrationContextFactory.Player(5));
                rig.orchestrator.RecordPlayerJoined(HostMigrationContextFactory.Player(1));
                rig.orchestrator.RecordCurrentHost(HostMigrationContextFactory.Player(1));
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
                        42,
                        HostMigrationContextFactory.Player(1),
                        HostMigrationContextFactory.Player(2),
                        2,
                        false),
                    false);

                Assert.IsTrue(rig.orchestrator.isPreservingClientStateForHostMigration);

                yield return null;

                Assert.IsNull(failure);
                Assert.AreEqual(0, adapter.transferPreparationCount,
                    "A graceful client must not prepare before COMMIT.");
                Assert.IsTrue(rig.orchestrator.isPreservingClientStateForHostMigration);

                rig.orchestrator.RecordHandoffAbort(new HostMigrationHandoffAbort(
                    42, HostMigrationContextFactory.Player(1),
                    HostMigrationContextFactory.Player(2), "leaving host stayed active"));
                Assert.IsFalse(rig.orchestrator.isPreservingClientStateForHostMigration);
            }
            finally
            {
                Object.DestroyImmediate(adapter);
                rig.Destroy();
            }
        }

        [Test]
        public void SelectedReplacementWaitsForMatchingPrivateHandoffAuthorization()
        {
            var rig = OrchestratorRig.Create();
            var adapter = ScriptableObject.CreateInstance<ConfigurableAdapter>();
            string failure = null;
            try
            {
                var leavingHost = HostMigrationContextFactory.Player(1);
                var localPromotedPlayer = HostMigrationContextFactory.Player(2);
                var request = new HostMigrationHandoffRequest(42, leavingHost,
                    localPromotedPlayer, 2, true);

                adapter.promotionPreparationFailure = "promotion blocked";
                rig.orchestrator.transportAdapter = adapter;
                rig.orchestrator.migrationFailed += reason => failure = reason;
                rig.orchestrator.RecordLocalPlayer(localPromotedPlayer);
                rig.orchestrator.RecordPlayerJoined(leavingHost);
                rig.orchestrator.RecordPlayerJoined(localPromotedPlayer);
                rig.orchestrator.RecordCurrentHost(leavingHost);
                rig.orchestrator.RecordHandoffMessage(leavingHost, request, false);

                Assert.IsTrue(rig.orchestrator.isMigrating);
                Assert.IsFalse(rig.orchestrator.hasPendingHandoffAcknowledgement);
                Assert.AreEqual(0, adapter.promotionPreparationCount);

                rig.orchestrator.RecordHandoffAuthorization(
                    new HostMigrationHandoffAuthorization(41, "purrtransport", "stale"));
                Assert.IsTrue(rig.orchestrator.isMigrating);

                rig.orchestrator.RecordHandoffAuthorization(
                    new HostMigrationHandoffAuthorization(42, "purrtransport", "private-grant"));
                Assert.IsTrue(rig.orchestrator.isMigrating);
                Assert.AreEqual(0, adapter.promotionPreparationCount);

                rig.orchestrator.RecordHandoffCommit(new HostMigrationHandoffCommit(
                    42, leavingHost, localPromotedPlayer, 2));
                Assert.IsTrue(rig.orchestrator.hasMatchingHandoffCommitForTests);
                Assert.IsNull(failure);
                Assert.AreEqual(0, adapter.promotionPreparationCount);
                Assert.IsFalse(rig.orchestrator.hasPendingHandoffAcknowledgement);
            }
            finally
            {
                Object.DestroyImmediate(adapter);
                rig.Destroy();
            }
        }

        [UnityTest]
        public IEnumerator GracefulReadyPrecedesCommitAndTransportPreparation()
        {
            var rig = OrchestratorRig.Create();
            var adapter = ScriptableObject.CreateInstance<ConfigurableAdapter>();
            var acknowledgements = 0;
            string failure = null;
            try
            {
                var leavingHost = HostMigrationContextFactory.Player(1);
                var localPlayer = HostMigrationContextFactory.Player(2);
                adapter.promotionPreparationFailure = "promotion blocked";
                rig.orchestrator.transportAdapter = adapter;
                rig.orchestrator.handoffAcknowledgementSenderOverride = _ =>
                {
                    acknowledgements++;
                    return true;
                };
                rig.orchestrator.migrationFailed += reason => failure = reason;
                rig.orchestrator.RecordLocalPlayer(localPlayer);
                rig.orchestrator.RecordPlayerJoined(leavingHost);
                rig.orchestrator.RecordCurrentHost(leavingHost);

                rig.orchestrator.RecordHandoffMessage(leavingHost,
                    new HostMigrationHandoffRequest(42, leavingHost, localPlayer, 2, false), false);

                Assert.AreEqual(1, acknowledgements);
                Assert.AreEqual(0, adapter.promotionPreparationCount);
                Assert.IsTrue(rig.orchestrator.isMigrating);

                yield return null;

                Assert.AreEqual(0, adapter.promotionPreparationCount);
                Assert.IsNull(failure);

                rig.orchestrator.RecordHandoffCommit(
                    new HostMigrationHandoffCommit(42, leavingHost, localPlayer, 2));
                Assert.IsTrue(rig.orchestrator.hasMatchingHandoffCommitForTests);
                Assert.AreEqual(0, adapter.promotionPreparationCount);
                Assert.IsNull(failure);
            }
            finally
            {
                Object.DestroyImmediate(adapter);
                rig.Destroy();
            }
        }

        [Test]
        public void MatchingPreCommitAbortCancelsReadyClientAndAllowsRetry()
        {
            var rig = OrchestratorRig.Create();
            var adapter = ScriptableObject.CreateInstance<ConfigurableAdapter>();
            var acknowledgements = 0;
            string aborted = null;
            try
            {
                var leavingHost = HostMigrationContextFactory.Player(1);
                var localPlayer = HostMigrationContextFactory.Player(2);
                rig.orchestrator.transportAdapter = adapter;
                rig.orchestrator.handoffAcknowledgementSenderOverride = _ =>
                {
                    acknowledgements++;
                    return true;
                };
                rig.orchestrator.migrationAborted += reason => aborted = reason;
                rig.orchestrator.RecordLocalPlayer(localPlayer);
                rig.orchestrator.RecordPlayerJoined(leavingHost);
                rig.orchestrator.RecordCurrentHost(leavingHost);

                var request = new HostMigrationHandoffRequest(42, leavingHost, localPlayer, 2, false);
                rig.orchestrator.RecordHandoffMessage(leavingHost, request, false);
                Assert.IsTrue(rig.orchestrator.isMigrating);
                Assert.IsTrue(rig.orchestrator.isPreservingClientStateForHostMigration);

                rig.orchestrator.RecordHandoffAbort(new HostMigrationHandoffAbort(
                    42, leavingHost, localPlayer, "peer was not ready"));

                Assert.IsFalse(rig.orchestrator.isMigrating);
                Assert.IsFalse(rig.orchestrator.isPreservingClientStateForHostMigration);
                Assert.IsFalse(rig.orchestrator.hasPendingHandoffAcknowledgement);
                Assert.AreEqual("peer was not ready", aborted);
                Assert.AreEqual(0, adapter.promotionPreparationCount);

                rig.orchestrator.RecordHandoffMessage(leavingHost,
                    new HostMigrationHandoffRequest(43, leavingHost, localPlayer, 2, false), false);

                Assert.IsTrue(rig.orchestrator.isMigrating);
                Assert.AreEqual(2, acknowledgements);
            }
            finally
            {
                Object.DestroyImmediate(adapter);
                rig.Destroy();
            }
        }

        [Test]
        public void DuplicatePrepareDuringActiveMigrationResendsReadyIdempotently()
        {
            var rig = OrchestratorRig.Create();
            var acknowledgements = 0;
            try
            {
                var leavingHost = HostMigrationContextFactory.Player(1);
                var localPlayer = HostMigrationContextFactory.Player(2);
                var request = new HostMigrationHandoffRequest(
                    42, leavingHost, localPlayer, 2, false);
                rig.orchestrator.handoffAcknowledgementSenderOverride = received =>
                {
                    Assert.AreEqual(request.requestId, received.requestId);
                    acknowledgements++;
                    return true;
                };
                rig.orchestrator.RecordLocalPlayer(localPlayer);
                rig.orchestrator.RecordPlayerJoined(leavingHost);
                rig.orchestrator.RecordCurrentHost(leavingHost);

                rig.orchestrator.RecordHandoffMessage(leavingHost, request, false);
                Assert.IsTrue(rig.orchestrator.isMigrating);
                Assert.AreEqual(1, acknowledgements);

                rig.orchestrator.RecordHandoffMessage(leavingHost, request, false);

                Assert.AreEqual(2, acknowledgements);
                Assert.IsTrue(rig.orchestrator.isMigrating);
                Assert.IsFalse(rig.orchestrator.hasPendingHandoffAcknowledgement);
            }
            finally
            {
                rig.Destroy();
            }
        }

        [Test]
        public void HostCrashBetweenReadyAndCommitPivotsToUncleanMigration()
        {
            var rig = OrchestratorRig.Create();
            var adapter = ScriptableObject.CreateInstance<ConfigurableAdapter>();
            string failure = null;
            try
            {
                var leavingHost = HostMigrationContextFactory.Player(1);
                var localPlayer = HostMigrationContextFactory.Player(2);
                adapter.promotionPreparationFailure = "promotion blocked";
                rig.orchestrator.transportAdapter = adapter;
                rig.orchestrator.migrationFailed += reason => failure = reason;
                rig.orchestrator.RecordLocalPlayer(localPlayer);
                rig.orchestrator.RecordPlayerJoined(leavingHost);
                rig.orchestrator.RecordCurrentHost(leavingHost, 4);

                rig.orchestrator.RecordHandoffMessage(leavingHost,
                    new HostMigrationHandoffRequest(42, leavingHost, localPlayer, 5, true), false);

                Assert.IsTrue(rig.orchestrator.isMigrating);
                Assert.AreEqual(0, adapter.promotionPreparationCount);

                rig.orchestrator.RecordTransportDisconnected(
                    new Connection(1), DisconnectReason.Timeout, false);

                Assert.IsTrue(rig.orchestrator.handoffPivotedToUncleanForTests);
                Assert.IsNull(failure);
                Assert.AreEqual(0, adapter.promotionPreparationCount);

                Assert.IsTrue(rig.orchestrator.TryCreatePlan(out var retryPlan));
                Assert.AreEqual(localPlayer, retryPlan.promotedPlayer,
                    "The crashed leaving host must remain departed after the pivot.");
            }
            finally
            {
                Object.DestroyImmediate(adapter);
                rig.Destroy();
            }
        }

        [Test]
        public void SelectedClientWithCommitButNoAuthorizationPivotsWhenHostCrashes()
        {
            var rig = OrchestratorRig.Create();
            var adapter = ScriptableObject.CreateInstance<ConfigurableAdapter>();
            string failure = null;
            try
            {
                var leavingHost = HostMigrationContextFactory.Player(1);
                var localPlayer = HostMigrationContextFactory.Player(2);
                adapter.promotionPreparationFailure = "promotion blocked";
                rig.orchestrator.transportAdapter = adapter;
                rig.orchestrator.migrationFailed += reason => failure = reason;
                rig.orchestrator.RecordLocalPlayer(localPlayer);
                rig.orchestrator.RecordPlayerJoined(leavingHost);
                rig.orchestrator.RecordCurrentHost(leavingHost, 4);

                var request = new HostMigrationHandoffRequest(
                    42, leavingHost, localPlayer, 5, true);
                rig.orchestrator.RecordHandoffMessage(leavingHost, request, false);
                rig.orchestrator.RecordHandoffCommit(
                    new HostMigrationHandoffCommit(42, leavingHost, localPlayer, 5));
                Assert.IsTrue(rig.orchestrator.isMigrating);
                Assert.AreEqual(0, adapter.promotionPreparationCount);

                rig.orchestrator.RecordTransportDisconnected(
                    new Connection(1), DisconnectReason.Timeout, false);

                Assert.IsTrue(rig.orchestrator.handoffPivotedToUncleanForTests);
                Assert.IsNull(failure);
                Assert.AreEqual(0, adapter.promotionPreparationCount);
            }
            finally
            {
                Object.DestroyImmediate(adapter);
                rig.Destroy();
            }
        }

        [UnityTest]
        public IEnumerator CommitThenDisconnectRetainsRecoveryPastOriginalDeadline()
        {
            var rig = OrchestratorRig.Create();
            var adapter = ScriptableObject.CreateInstance<ConfigurableAdapter>();
            string failure = null;
            try
            {
                var leavingHost = HostMigrationContextFactory.Player(1);
                var localPlayer = HostMigrationContextFactory.Player(2);
                adapter.promotionPreparationYieldFrames = 100000;
                rig.orchestrator.transportAdapter = adapter;
                rig.orchestrator.migrationDelaySeconds = 0f;
                rig.orchestrator.migrationTimeoutSeconds = 0.1f;
                rig.orchestrator.migrationFailed += reason => failure = reason;
                rig.orchestrator.RecordLocalPlayer(localPlayer);
                rig.orchestrator.RecordPlayerJoined(leavingHost);
                rig.orchestrator.RecordCurrentHost(leavingHost, 4);

                var request = new HostMigrationHandoffRequest(
                    42, leavingHost, localPlayer, 5, true);
                rig.orchestrator.RecordHandoffMessage(leavingHost, request, false);
                rig.orchestrator.RecordHandoffCommit(
                    new HostMigrationHandoffCommit(42, leavingHost, localPlayer, 5));
                rig.orchestrator.RecordTransportDisconnected(
                    new Connection(1), DisconnectReason.Timeout, false);

                var observeUntil = Time.realtimeSinceStartup + 0.25f;
                while (Time.realtimeSinceStartup < observeUntil)
                    yield return null;

                Assert.IsTrue(rig.orchestrator.handoffPivotedToUncleanForTests);
                Assert.IsTrue(rig.orchestrator.isMigrating,
                    "A distributed COMMIT keeps authoritative recovery alive past the caller timeout.");
                Assert.IsNull(failure);
            }
            finally
            {
                Object.DestroyImmediate(adapter);
                rig.Destroy();
            }
        }

        [UnityTest]
        public IEnumerator CommittedRecovery_BacksOff_AndFailsAtItsOwnTimeout()
        {
            var rig = OrchestratorRig.Create();
            var adapter = ScriptableObject.CreateInstance<ConfigurableAdapter>();
            string failure = null;
            try
            {
                var leavingHost = HostMigrationContextFactory.Player(1);
                var localPlayer = HostMigrationContextFactory.Player(2);
                adapter.promotionPreparationFailure = "relay unreachable";
                adapter.retryFailedPreparations = true;
                rig.orchestrator.transportAdapter = adapter;
                rig.orchestrator.migrationDelaySeconds = 0f;
                rig.orchestrator.migrationTimeoutSeconds = 0.1f;
                rig.orchestrator.committedRecoveryTimeoutSeconds = 1f;
                rig.orchestrator.migrationFailed += reason => failure = reason;
                rig.orchestrator.RecordLocalPlayer(localPlayer);
                rig.orchestrator.RecordPlayerJoined(leavingHost);
                rig.orchestrator.RecordCurrentHost(leavingHost, 4);

                var request = new HostMigrationHandoffRequest(42, leavingHost, localPlayer, 5, true);
                rig.orchestrator.RecordHandoffMessage(leavingHost, request, false);
                rig.orchestrator.RecordHandoffCommit(new HostMigrationHandoffCommit(42, leavingHost, localPlayer, 5));
                rig.orchestrator.RecordTransportDisconnected(new Connection(1), DisconnectReason.Timeout, false);

                yield return WaitUntilDone(rig, 5f);

                Assert.IsNotNull(failure, "A recovery that cannot reach the relay must end and say so.");
                Assert.Less(adapter.promotionPreparationCount, 20,
                    "A failing relay is retried with a growing delay, not every frame.");
            }
            finally
            {
                Object.DestroyImmediate(adapter);
                rig.Destroy();
            }
        }

        [Test]
        public void CommittedHandoffIgnoresLateCorrelatedAbort()
        {
            var rig = OrchestratorRig.Create();
            string aborted = null;
            try
            {
                var leavingHost = HostMigrationContextFactory.Player(1);
                var localPlayer = HostMigrationContextFactory.Player(2);
                var request = new HostMigrationHandoffRequest(
                    42, leavingHost, localPlayer, 5, false);
                rig.orchestrator.migrationAborted += reason => aborted = reason;
                rig.orchestrator.RecordLocalPlayer(localPlayer);
                rig.orchestrator.RecordPlayerJoined(leavingHost);
                rig.orchestrator.RecordCurrentHost(leavingHost, 4);
                rig.orchestrator.RecordHandoffMessage(leavingHost, request, false);
                rig.orchestrator.RecordHandoffCommit(
                    new HostMigrationHandoffCommit(42, leavingHost, localPlayer, 5));

                rig.orchestrator.RecordHandoffAbort(new HostMigrationHandoffAbort(
                    42, leavingHost, localPlayer, "late abort"));

                Assert.IsNull(aborted);
                Assert.IsTrue(rig.orchestrator.isMigrating);
                Assert.IsTrue(rig.orchestrator.hasMatchingHandoffCommitForTests);
            }
            finally
            {
                rig.Destroy();
            }
        }

        [Test]
        public void SelectedClientWithCommitButNoAuthorizationPivotsAtWaitDeadline()
        {
            var rig = OrchestratorRig.Create();
            try
            {
                var leavingHost = HostMigrationContextFactory.Player(1);
                var localPlayer = HostMigrationContextFactory.Player(2);
                rig.orchestrator.RecordLocalPlayer(localPlayer);
                rig.orchestrator.RecordPlayerJoined(leavingHost);
                rig.orchestrator.RecordCurrentHost(leavingHost, 4);

                var request = new HostMigrationHandoffRequest(
                    42, leavingHost, localPlayer, 5, true);
                rig.orchestrator.RecordHandoffRequest(request);
                rig.orchestrator.RecordHandoffCommit(
                    new HostMigrationHandoffCommit(42, leavingHost, localPlayer, 5));

                // This is the exact state transition taken when the bounded COMMIT/auth wait
                // reaches its deadline after COMMIT was received without the private packet.
                InvokePrivate(rig.orchestrator,
                    "PivotCommittedHandoffWithoutAuthorization");

                Assert.IsTrue(rig.orchestrator.handoffPivotedToUncleanForTests,
                    "A delivered COMMIT must not become terminal merely because its private send was lost.");
                Assert.IsFalse(rig.orchestrator.hasMatchingHandoffCommitForTests);
            }
            finally
            {
                rig.Destroy();
            }
        }

        [Test]
        public void CommittedGrantFenceFailureClearsAuthorizationAndContinuesUncleanRecovery()
        {
            var rig = OrchestratorRig.Create();
            var adapter = ScriptableObject.CreateInstance<PivotingAdapter>();
            try
            {
                var leavingHost = HostMigrationContextFactory.Player(1);
                var localPlayer = HostMigrationContextFactory.Player(2);
                var request = new HostMigrationHandoffRequest(
                    42, leavingHost, localPlayer, 5, true);
                rig.orchestrator.RecordLocalPlayer(localPlayer);
                rig.orchestrator.RecordPlayerJoined(leavingHost);
                rig.orchestrator.RecordCurrentHost(leavingHost, 4);
                rig.orchestrator.RecordHandoffRequest(request);
                rig.orchestrator.RecordHandoffAuthorization(
                    new HostMigrationHandoffAuthorization(42, "test", "grant"));
                rig.orchestrator.RecordHandoffCommit(
                    new HostMigrationHandoffCommit(42, leavingHost, localPlayer, 5));

                var context = new HostMigrationContext(rig.networkManager, localPlayer, true,
                    new[] { localPlayer }, false, ConnectionState.Connected,
                    ConnectionState.Disconnected,
                    new HostMigrationHandoffAuthorization(42, "test", "grant"),
                    true, leavingHost, true, "attempt", true);
                var plan = new HostMigrationPlan(HostMigrationDecision.PromoteToServer,
                    localPlayer, localPlayer, default, adapter, "committed graceful", 5);
                var method = typeof(HostMigrationOrchestrator).GetMethod(
                    "ShouldRetryPreparationFailure",
                    BindingFlags.Instance | BindingFlags.NonPublic);
                Assert.IsNotNull(method);
                var args = new object[]
                {
                    plan,
                    context,
                    "grant expired",
                    null
                };

                Assert.IsTrue((bool)method.Invoke(rig.orchestrator, args));
                Assert.IsNull(args[3]);
                Assert.IsTrue(rig.orchestrator.handoffPivotedToUncleanForTests);
                Assert.IsFalse(rig.orchestrator.hasMatchingHandoffCommitForTests);
            }
            finally
            {
                Object.DestroyImmediate(adapter);
                rig.Destroy();
            }
        }

        [Test]
        public void IrreversibleRecoveryCanObserveAuthorityWithNoLocalElectionCandidate()
        {
            var rig = OrchestratorRig.Create();
            var adapter = ScriptableObject.CreateInstance<ConfigurableAdapter>();
            try
            {
                var leavingHost = HostMigrationContextFactory.Player(1);
                var localPlayer = HostMigrationContextFactory.Player(2);
                adapter.canResolveAuthorityWithoutCandidate = true;
                rig.orchestrator.transportAdapter = adapter;
                rig.orchestrator.RecordLocalPlayer(localPlayer);
                rig.orchestrator.RecordCurrentHost(leavingHost, 4);
                rig.orchestrator.RecordHandoffRequest(new HostMigrationHandoffRequest(
                    42, leavingHost, localPlayer, 5, true));

                InvokePrivate(rig.orchestrator, "EnterIrreversibleHandoffRecovery");
                InvokePrivate(rig.orchestrator, "ExcludeFailedRecoveryCandidate", localPlayer);

                Assert.IsTrue(rig.orchestrator.TryCreatePlan(out var plan));
                Assert.IsTrue(plan.shouldTransfer,
                    "The placeholder may only enter PrepareTransfer for authoritative observation.");
                Assert.AreEqual(localPlayer, plan.promotedPlayer);
                StringAssert.Contains("authoritative recovery", plan.reason.ToLowerInvariant());
            }
            finally
            {
                Object.DestroyImmediate(adapter);
                rig.Destroy();
            }
        }

        [Test]
        public void UncleanRetryCanObserveAuthorityAfterLocalPromoterWasExcluded()
        {
            var rig = OrchestratorRig.Create();
            var adapter = ScriptableObject.CreateInstance<ConfigurableAdapter>();
            try
            {
                var departedHost = HostMigrationContextFactory.Player(1);
                var failedLocalPromoter = HostMigrationContextFactory.Player(9);
                adapter.canResolveAuthorityWithoutCandidate = true;
                rig.orchestrator.transportAdapter = adapter;
                rig.orchestrator.RecordLocalPlayer(failedLocalPromoter);
                rig.orchestrator.RecordPlayerJoined(departedHost);
                rig.orchestrator.RecordCurrentHost(departedHost, 4);
                rig.orchestrator.RecordPlayerLeft(departedHost);
                InvokePrivate(rig.orchestrator, "ExcludeFailedRecoveryCandidate",
                    failedLocalPromoter);

                Assert.IsTrue(rig.orchestrator.TryCreatePlan(out var plan));
                Assert.IsTrue(plan.shouldTransfer);
                Assert.AreEqual(failedLocalPromoter, plan.promotedPlayer,
                    "The excluded local ID is observation metadata, not permission to reclaim.");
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
                rig.orchestrator.SetAutomaticDisconnectMigrationForTests(false);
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
                rig.orchestrator.SetAutomaticDisconnectMigrationForTests(true);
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

                Assert.AreEqual(0, plans,
                    "planSelected is raised only after adapter resolution succeeds.");
                Assert.AreEqual("transfer blocked", failure);
                Assert.AreEqual(1, adapter.transferPreparationCount);
                Assert.IsFalse(rig.orchestrator.isMigrating);
            }
            finally
            {
                Object.DestroyImmediate(adapter);
                rig.Destroy();
            }
        }

        [UnityTest]
        public IEnumerator OutgoingHostHandoffSignalIsSynchronousAndClearedOnDisable()
        {
            var rig = OrchestratorRig.Create();
            var adapter = ScriptableObject.CreateInstance<ConfigurableAdapter>();
            try
            {
                var localHost = HostMigrationContextFactory.Player(1);
                var replacement = HostMigrationContextFactory.Player(2);
                adapter.yieldBeforeHandoffPreparation = true;
                rig.orchestrator.transportAdapter = adapter;
                rig.orchestrator.RecordLocalPlayer(localHost);
                rig.orchestrator.RecordPlayerJoined(localHost);
                rig.orchestrator.RecordPlayerJoined(replacement);
                rig.orchestrator.RecordCurrentHost(localHost);
                SetNetworkRole(rig.networkManager, "isServer", true);
                SetNetworkRole(rig.networkManager, "isClient", true);

                Assert.IsTrue(rig.orchestrator.TryBeginHostHandoff());
                Assert.IsTrue(rig.orchestrator.isOutgoingHostHandoff,
                    "The source signal must be visible before the handoff coroutine advances.");

                rig.Disable();

                Assert.IsFalse(rig.orchestrator.isOutgoingHostHandoff);
                Assert.IsFalse(rig.orchestrator.isMigrating);
                yield return null;
            }
            finally
            {
                Object.DestroyImmediate(adapter);
                rig.Destroy();
            }
        }

        [UnityTest]
        public IEnumerator OutgoingHostHandoffSignalClearsWhenPreparationFails()
        {
            var rig = OrchestratorRig.Create();
            var adapter = ScriptableObject.CreateInstance<ConfigurableAdapter>();
            string failure = null;
            try
            {
                var localHost = HostMigrationContextFactory.Player(1);
                var replacement = HostMigrationContextFactory.Player(2);
                adapter.handoffPreparationFailure = "handoff preparation blocked";
                rig.orchestrator.transportAdapter = adapter;
                rig.orchestrator.migrationFailed += reason => failure = reason;
                rig.orchestrator.RecordLocalPlayer(localHost);
                rig.orchestrator.RecordPlayerJoined(localHost);
                rig.orchestrator.RecordPlayerJoined(replacement);
                rig.orchestrator.RecordCurrentHost(localHost);
                SetNetworkRole(rig.networkManager, "isServer", true);
                SetNetworkRole(rig.networkManager, "isClient", true);

                Assert.IsTrue(rig.orchestrator.TryBeginHostHandoff());
                Assert.IsTrue(rig.orchestrator.isOutgoingHostHandoff);

                var timeout = Time.realtimeSinceStartup + 1f;
                while (rig.orchestrator.isMigrating && Time.realtimeSinceStartup < timeout)
                    yield return null;

                Assert.AreEqual("handoff preparation blocked", failure);
                Assert.IsFalse(rig.orchestrator.isOutgoingHostHandoff);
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
            string failure = null;
            try
            {
                adapter.transferPreparationFailure = "transfer blocked";
                rig.orchestrator.migrationDelaySeconds = 0f;
                rig.orchestrator.transportAdapter = adapter;
                rig.orchestrator.planSelected += _ => plans++;
                rig.orchestrator.migrationFailed += reason => failure = reason;
                rig.SeedDisconnectSnapshot();
                rig.orchestrator.RecordPlayerJoined(HostMigrationContextFactory.Player(2));

                rig.orchestrator.BeginMigration();
                rig.orchestrator.RecordTransportDisconnected(new Connection(1), DisconnectReason.ServerRequest, false);
                rig.orchestrator.RecordClientConnectionState(ConnectionState.Disconnected);
                yield return null;

                Assert.AreEqual(0, plans,
                    "planSelected is raised only after adapter resolution succeeds.");
                Assert.AreEqual("transfer blocked", failure);
                Assert.AreEqual(1, adapter.transferPreparationCount);
                Assert.IsFalse(rig.orchestrator.isMigrating);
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
                rig.orchestrator.RecordCurrentHost(localHostPlayer);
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
        public void HostHandoffDefaultElectionSkipsCandidateWithoutCompleteSceneReadiness()
        {
            var rig = OrchestratorRig.Create();
            try
            {
                var localHostPlayer = HostMigrationContextFactory.Player(1);
                var lowerUnreadyCandidate = HostMigrationContextFactory.Player(2);
                var readyCandidate = HostMigrationContextFactory.Player(3);

                rig.orchestrator.handoffCandidateSceneReadinessFailureOverride = player =>
                    player == lowerUnreadyCandidate ? "candidate is still loading a scene" : null;
                rig.orchestrator.RecordLocalPlayer(localHostPlayer);
                rig.orchestrator.RecordPlayerJoined(localHostPlayer);
                rig.orchestrator.RecordPlayerJoined(lowerUnreadyCandidate);
                rig.orchestrator.RecordPlayerJoined(readyCandidate);
                rig.orchestrator.RecordCurrentHost(localHostPlayer);

                Assert.IsTrue(rig.orchestrator.TryCreateHostHandoffPlan(out var plan));
                Assert.AreEqual(readyCandidate, plan.promotedPlayer);
            }
            finally
            {
                rig.Destroy();
            }
        }

        [Test]
        public void HostNominatedCandidateMustBeAuthenticatedAndSceneReady()
        {
            var rig = OrchestratorRig.Create();
            try
            {
                var localHostPlayer = HostMigrationContextFactory.Player(1);
                var candidate = HostMigrationContextFactory.Player(2);
                rig.orchestrator.RecordLocalPlayer(localHostPlayer);
                rig.orchestrator.RecordPlayerJoined(localHostPlayer);
                rig.orchestrator.RecordCurrentHost(localHostPlayer);

                Assert.IsFalse(rig.orchestrator.TryCreateHostHandoffPlan(
                    candidate, out _, out var authenticationFailure));
                StringAssert.Contains("not an authenticated player", authenticationFailure);

                rig.orchestrator.RecordPlayerJoined(candidate);
                rig.orchestrator.handoffCandidateSceneReadinessFailureOverride = _ =>
                    "candidate has not finished receiving the scene";

                Assert.IsFalse(rig.orchestrator.TryCreateHostHandoffPlan(
                    candidate, out _, out var readinessFailure));
                StringAssert.Contains("not finished receiving", readinessFailure);

                rig.orchestrator.handoffCandidateSceneReadinessFailureOverride = _ => null;
                Assert.IsTrue(rig.orchestrator.TryCreateHostHandoffPlan(
                    candidate, out var plan, out _));
                Assert.AreEqual(candidate, plan.promotedPlayer);
            }
            finally
            {
                rig.Destroy();
            }
        }

        [Test]
        public void CandidateReadinessRequiresPublicOrAssignedScenesOnly()
        {
            Assert.IsTrue(HostMigrationOrchestrator.RequiresCandidateSceneReadiness(
                true, false), "A public scene missing membership must block nomination.");
            Assert.IsTrue(HostMigrationOrchestrator.RequiresCandidateSceneReadiness(
                false, true), "An assigned private scene must finish loading.");
            Assert.IsFalse(HostMigrationOrchestrator.RequiresCandidateSceneReadiness(
                false, false), "An unrelated private scene must not disqualify a candidate.");
        }

        [Test]
        public void PublicSceneStillLoadingOnTheHostBlocksNomination()
        {
            PurrNet.Modules.PendingSceneOperation Loading(bool isPublic) => new()
            {
                settings = new PurrNet.Modules.PurrSceneSettings { isPublic = isPublic }
            };

            Assert.IsTrue(HostMigrationOrchestrator.IsLoadingPublicScene(new[] { Loading(false), Loading(true) }));
            Assert.IsFalse(HostMigrationOrchestrator.IsLoadingPublicScene(new[] { Loading(false) }));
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
                rig.orchestrator.RecordCurrentHost(localHostPlayer, 2);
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

        [TestCase(2u, TestName = "FormerHostMigratesWhenRejoinedPromotedHostLeaves")]
        [TestCase(1u, TestName = "FormerHostMigratesWhenNewSessionReusesItsOldTerm")]
        public void FormerHostMigratesWhenLaterHostLeaves(uint rejoinedSessionTerm)
        {
            var rig = OrchestratorRig.Create();
            var adapter = ScriptableObject.CreateInstance<ConfigurableAdapter>();
            try
            {
                var formerHost = HostMigrationContextFactory.Player(1);
                var promotedHost = HostMigrationContextFactory.Player(2);
                var failures = new List<string>();
                rig.orchestrator.migrationFailed += failures.Add;

                adapter.yieldBeforePromotionPreparation = true;
                rig.orchestrator.transportAdapter = adapter;

                // A hosts and B joins.
                rig.orchestrator.RecordClientConnectionState(ConnectionState.Connecting);
                rig.orchestrator.RecordClientConnectionState(ConnectionState.Connected);
                rig.orchestrator.RecordLocalPlayer(formerHost);
                rig.orchestrator.RecordPlayerJoined(promotedHost);
                rig.orchestrator.RecordCurrentHost(formerHost, 1, "session-a");

                // A leaves (B is promoted elsewhere). PurrNet reports the state before the disconnect.
                rig.orchestrator.RecordClientConnectionState(ConnectionState.Disconnected);
                rig.orchestrator.RecordClientDisconnected(new ClientDisconnectInfo(new Connection(1),
                    DisconnectReason.ClientRequest, true));
                Assert.IsFalse(rig.orchestrator.isMigrating);

                // A rejoins B's session as a client.
                rig.orchestrator.RecordClientConnectionState(ConnectionState.Connecting);
                rig.orchestrator.RecordClientConnectionState(ConnectionState.Connected);
                rig.orchestrator.RecordLocalPlayer(formerHost);
                rig.orchestrator.RecordPlayerJoined(promotedHost);
                rig.orchestrator.RecordCurrentHost(promotedHost, rejoinedSessionTerm, "session-b");

                Assert.AreEqual(promotedHost, rig.orchestrator.currentHostPlayer);
                Assert.AreEqual(rejoinedSessionTerm, rig.orchestrator.currentHostTerm);

                // B leaves: A must migrate instead of treating the loss as its own shutdown.
                rig.orchestrator.RecordClientConnectionState(ConnectionState.Disconnected);
                rig.orchestrator.RecordTransportDisconnected(new Connection(1), DisconnectReason.ServerRequest, false);

                CollectionAssert.IsEmpty(failures);
                Assert.IsTrue(rig.orchestrator.isMigrating);
                Assert.IsTrue(rig.orchestrator.TryCreatePlan(out var plan));
                Assert.AreEqual(HostMigrationDecision.PromoteToServer, plan.decision);
                Assert.AreEqual(formerHost, plan.promotedPlayer);
            }
            finally
            {
                Object.DestroyImmediate(adapter);
                rig.Destroy();
            }
        }

        // Order seen in the multi-process rejoin scenario when a host stops its server and then its client:
        // server Disconnected while the client is Connected, then client Disconnected while serverState still
        // reads Disconnecting.
        [TestCase(ConnectionState.Disconnecting, false, TestName = "SessionEndsWhenOtherRoleStillReportsDisconnecting")]
        [TestCase(ConnectionState.Connected, true, TestName = "SessionContinuesWhileOtherRoleIsConnected")]
        public void SessionBoundaryUsesOtherRoleState(ConnectionState otherRoleState, bool keepsHost)
        {
            var rig = OrchestratorRig.Create();
            try
            {
                var formerHost = HostMigrationContextFactory.Player(2);
                rig.orchestrator.RecordClientConnectionState(ConnectionState.Connected);
                rig.orchestrator.RecordLocalPlayer(formerHost);
                rig.orchestrator.RecordCurrentHost(formerHost, 2, "session-a");

                rig.orchestrator.RecordSessionBoundary(ConnectionState.Disconnected, ConnectionState.Connected);
                rig.orchestrator.RecordSessionBoundary(ConnectionState.Disconnected, otherRoleState);
                rig.orchestrator.RecordClientConnectionState(ConnectionState.Connecting);

                Assert.AreEqual(keepsHost, rig.orchestrator.hasCurrentHostPlayer);
                if (!keepsHost)
                {
                    // A new session at a lower term is accepted instead of being ignored as stale.
                    var newHost = HostMigrationContextFactory.Player(1);
                    rig.orchestrator.RecordCurrentHost(newHost, 1, "session-b");
                    Assert.AreEqual(newHost, rig.orchestrator.currentHostPlayer);
                    Assert.AreEqual(1u, rig.orchestrator.currentHostTerm);
                }
            }
            finally
            {
                rig.Destroy();
            }
        }

        [Test]
        public void ReconnectDuringMigrationKeepsSessionState()
        {
            var rig = OrchestratorRig.Create();
            var adapter = ScriptableObject.CreateInstance<ConfigurableAdapter>();
            try
            {
                var deadHost = HostMigrationContextFactory.Player(1);
                var localPlayer = HostMigrationContextFactory.Player(5);

                adapter.yieldBeforePromotionPreparation = true;
                rig.orchestrator.transportAdapter = adapter;
                rig.orchestrator.RecordClientConnectionState(ConnectionState.Connected);
                rig.orchestrator.RecordLocalPlayer(localPlayer);
                rig.orchestrator.RecordPlayerJoined(deadHost);
                rig.orchestrator.RecordCurrentHost(deadHost, 4, "session-a");
                rig.orchestrator.RecordClientConnectionState(ConnectionState.Disconnected);
                rig.orchestrator.RecordTransportDisconnected(new Connection(1), DisconnectReason.ServerRequest, false);
                Assert.IsTrue(rig.orchestrator.isMigrating);

                // The migration's own reconnect is part of the same session.
                rig.orchestrator.RecordClientConnectionState(ConnectionState.Connecting);

                Assert.IsTrue(rig.orchestrator.hasCurrentHostPlayer);
                Assert.AreEqual(deadHost, rig.orchestrator.currentHostPlayer);
                Assert.AreEqual(4u, rig.orchestrator.currentHostTerm);
            }
            finally
            {
                Object.DestroyImmediate(adapter);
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
                rig.orchestrator.RecordCurrentHost(localHostPlayer, 2);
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
                var bot = HostMigrationContextFactory.Player(3, true);
                var request = new HostMigrationHandoffRequest(42, leavingHostPlayer, promotedPlayer);

                rig.orchestrator.RecordLocalPlayer(leavingHostPlayer);
                rig.orchestrator.RecordPlayerJoined(leavingHostPlayer);
                rig.orchestrator.RecordPlayerJoined(promotedPlayer);
                rig.orchestrator.RecordPlayerJoined(transferPlayer);
                rig.orchestrator.RecordPlayerJoined(bot);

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
        public void MismatchedHandoffProtocolDoesNotSendReady()
        {
            var rig = OrchestratorRig.Create();
            var acknowledgements = 0;
            string failure = null;
            try
            {
                var leavingHost = HostMigrationContextFactory.Player(1);
                var localPlayer = HostMigrationContextFactory.Player(2);
                var request = new HostMigrationHandoffRequest(
                    42, leavingHost, localPlayer, 2, false);
                request.protocolVersion++;
                rig.orchestrator.handoffAcknowledgementSenderOverride = _ =>
                {
                    acknowledgements++;
                    return true;
                };
                rig.orchestrator.migrationFailed += reason => failure = reason;
                rig.orchestrator.RecordLocalPlayer(localPlayer);
                rig.orchestrator.RecordPlayerJoined(leavingHost);
                rig.orchestrator.RecordCurrentHost(leavingHost);

                rig.orchestrator.RecordHandoffMessage(leavingHost, request, false);

                Assert.AreEqual(0, acknowledgements);
                Assert.IsFalse(rig.orchestrator.isMigrating);
                StringAssert.Contains("protocol", failure);
            }
            finally
            {
                rig.Destroy();
            }
        }

        [Test]
        public void MismatchedHandoffFingerprintDoesNotSendReady()
        {
            var rig = OrchestratorRig.Create();
            var acknowledgements = 0;
            string failure = null;
            try
            {
                var leavingHost = HostMigrationContextFactory.Player(1);
                var localPlayer = HostMigrationContextFactory.Player(2);
                var request = new HostMigrationHandoffRequest(
                    42, leavingHost, localPlayer, 2, false);
                request.compatibilityFingerprint =
                    HostMigrationCompatibility.CreateFingerprint("different-build");
                rig.orchestrator.handoffAcknowledgementSenderOverride = _ =>
                {
                    acknowledgements++;
                    return true;
                };
                rig.orchestrator.migrationFailed += reason => failure = reason;
                rig.orchestrator.RecordLocalPlayer(localPlayer);
                rig.orchestrator.RecordPlayerJoined(leavingHost);
                rig.orchestrator.RecordCurrentHost(leavingHost);

                rig.orchestrator.RecordHandoffMessage(leavingHost, request, false);

                Assert.AreEqual(0, acknowledgements);
                Assert.IsFalse(rig.orchestrator.isMigrating);
                StringAssert.Contains("compatibility ID", failure);
            }
            finally
            {
                rig.Destroy();
            }
        }

        [Test]
        public void HandoffCompatibilityDefaultsToProtocolOnlyAndHashesExplicitIds()
        {
            Assert.AreEqual(string.Empty,
                HostMigrationCompatibility.CreateFingerprint(null));
            Assert.IsTrue(HostMigrationCompatibility.IsValidFingerprint(string.Empty));

            var first = HostMigrationCompatibility.CreateFingerprint(" build-contract ");
            var second = HostMigrationCompatibility.CreateFingerprint("build-contract");
            Assert.AreEqual(HostMigrationCompatibility.FingerprintLength, first.Length);
            Assert.AreEqual(first, second);
            Assert.AreNotEqual(first,
                HostMigrationCompatibility.CreateFingerprint("other-contract"));
            Assert.IsTrue(HostMigrationCompatibility.IsValidFingerprint(first));
        }

        [Test]
        public void TamperedHandoffAcknowledgementDoesNotSatisfyReady()
        {
            var rig = OrchestratorRig.Create();
            try
            {
                var leavingHost = HostMigrationContextFactory.Player(1);
                var promotedPlayer = HostMigrationContextFactory.Player(2);
                var request = new HostMigrationHandoffRequest(
                    42, leavingHost, promotedPlayer, 2, false);
                rig.orchestrator.RecordLocalPlayer(leavingHost);
                rig.orchestrator.RecordPlayerJoined(promotedPlayer);
                rig.orchestrator.StartHostHandoffAcknowledgements(request);

                rig.orchestrator.RecordHandoffAcknowledgement(promotedPlayer,
                    new HostMigrationHandoffAcknowledgement(
                        request.requestId, leavingHost, promotedPlayer,
                        request.protocolVersion,
                        HostMigrationCompatibility.CreateFingerprint("tampered-build")),
                    true);

                Assert.AreEqual(1,
                    rig.orchestrator.pendingHostHandoffAcknowledgementCount);
                Assert.IsFalse(rig.orchestrator.TryValidatePostAuthorizationCommitBarrier(
                    out var failure));
                StringAssert.Contains("not every peer was READY", failure);

                rig.orchestrator.RecordHandoffAcknowledgement(promotedPlayer,
                    new HostMigrationHandoffAcknowledgement(
                        request.requestId, leavingHost, promotedPlayer,
                        request.protocolVersion, request.compatibilityFingerprint),
                    true);

                Assert.AreEqual(0,
                    rig.orchestrator.pendingHostHandoffAcknowledgementCount);
                Assert.IsTrue(rig.orchestrator.TryValidatePostAuthorizationCommitBarrier(
                    out failure), failure);
            }
            finally
            {
                rig.Destroy();
            }
        }

        [Test]
        public void CandidateSceneReadinessIsRecheckedImmediatelyBeforeCommit()
        {
            var rig = OrchestratorRig.Create();
            try
            {
                var leavingHost = HostMigrationContextFactory.Player(1);
                var promotedPlayer = HostMigrationContextFactory.Player(2);
                var request = new HostMigrationHandoffRequest(
                    42, leavingHost, promotedPlayer, 2, false);
                rig.orchestrator.RecordLocalPlayer(leavingHost);
                rig.orchestrator.RecordPlayerJoined(promotedPlayer);
                rig.orchestrator.StartHostHandoffAcknowledgements(request);
                rig.orchestrator.RecordHandoffAcknowledgement(promotedPlayer,
                    new HostMigrationHandoffAcknowledgement(
                        request.requestId, leavingHost, promotedPlayer,
                        request.protocolVersion, request.compatibilityFingerprint),
                    true);

                rig.orchestrator.handoffCandidateSceneReadinessFailureOverride = _ =>
                    "candidate began unloading an authoritative scene";

                Assert.IsFalse(rig.orchestrator.TryValidatePostAuthorizationCommitBarrier(
                    out var failure));
                StringAssert.Contains("no longer ready", failure);
                StringAssert.Contains("began unloading", failure);
            }
            finally
            {
                rig.Destroy();
            }
        }

        [Test]
        public void CandidateSceneOverrideCannotBypassMissingLiveConnection()
        {
            var rig = OrchestratorRig.Create();
            try
            {
                var leavingHost = HostMigrationContextFactory.Player(1);
                var candidate = HostMigrationContextFactory.Player(2);
                rig.orchestrator.RecordLocalPlayer(leavingHost);
                rig.orchestrator.RecordPlayerJoined(candidate);
                rig.orchestrator.RecordCurrentHost(leavingHost, 4);
                SetNetworkRole(rig.networkManager, "isServer", true);
                SetNetworkRole(rig.networkManager, "isClient", true);

                var sceneChecks = 0;
                rig.orchestrator.handoffCandidateConnectionReadinessOverride = _ => false;
                rig.orchestrator.handoffCandidateSceneReadinessFailureOverride = _ =>
                {
                    sceneChecks++;
                    return null;
                };

                Assert.IsFalse(rig.orchestrator.TryGetHostHandoffCandidateReadiness(
                    candidate, out var failure));
                StringAssert.Contains("no live authenticated server connection", failure);
                Assert.AreEqual(0, sceneChecks,
                    "Scene readiness must not turn retained logical state into a live candidate.");

                rig.orchestrator.handoffCandidateConnectionReadinessOverride = _ => true;
                rig.orchestrator.handoffCandidateSceneReadinessFailureOverride = _ =>
                    "candidate scene state is incomplete";
                Assert.IsFalse(rig.orchestrator.TryGetHostHandoffCandidateReadiness(
                    candidate, out failure));
                StringAssert.Contains("scene state is incomplete", failure,
                    "The scene-only test seam remains available after connection proof succeeds.");
            }
            finally
            {
                rig.Destroy();
            }
        }

        [Test]
        public void ClientJoiningDuringReadyIsEnrolledAndSentHandoffRequest()
        {
            var rig = OrchestratorRig.Create();
            var sent = 0;
            try
            {
                var leavingHost = HostMigrationContextFactory.Player(1);
                var promotedPlayer = HostMigrationContextFactory.Player(2);
                var latePlayer = HostMigrationContextFactory.Player(4);
                var bot = HostMigrationContextFactory.Player(3, true);
                var request = new HostMigrationHandoffRequest(
                    42, leavingHost, promotedPlayer, 2, false);
                rig.orchestrator.RecordLocalPlayer(leavingHost);
                rig.orchestrator.RecordPlayerJoined(promotedPlayer);
                rig.orchestrator.StartHostHandoffAcknowledgements(request);
                rig.orchestrator.handoffPeerSenderOverride = (player, received) =>
                {
                    Assert.AreEqual(request.requestId, received.requestId);
                    sent++;
                    return true;
                };

                rig.orchestrator.RecordPlayerJoined(latePlayer, false, true);
                rig.orchestrator.RecordPlayerJoined(bot, false, true);

                Assert.AreEqual(2, rig.orchestrator.pendingHostHandoffAcknowledgementCount);
                Assert.AreEqual(1, sent);
            }
            finally
            {
                rig.Destroy();
            }
        }

        [Test]
        public void ClientJoiningDuringAuthorizationBlocksCommitUntilItIsReady()
        {
            var rig = OrchestratorRig.Create();
            try
            {
                var leavingHost = HostMigrationContextFactory.Player(1);
                var promotedPlayer = HostMigrationContextFactory.Player(2);
                var latePlayer = HostMigrationContextFactory.Player(4);
                var request = new HostMigrationHandoffRequest(
                    42, leavingHost, promotedPlayer, 2, true);
                rig.orchestrator.RecordLocalPlayer(leavingHost);
                rig.orchestrator.RecordPlayerJoined(promotedPlayer);
                rig.orchestrator.StartHostHandoffAcknowledgements(request);
                rig.orchestrator.RecordHandoffAcknowledgement(promotedPlayer,
                    new HostMigrationHandoffAcknowledgement(
                        request.requestId, leavingHost, promotedPlayer), true);
                Assert.IsTrue(rig.orchestrator.TryValidatePostAuthorizationCommitBarrier(out _));

                // This models a join callback occurring while the authorization coroutine is
                // yielding. The post-await barrier must observe the newly enrolled peer.
                rig.orchestrator.handoffPeerSenderOverride = (_, _) => true;
                rig.orchestrator.RecordPlayerJoined(latePlayer, false, true);

                Assert.IsFalse(rig.orchestrator.TryValidatePostAuthorizationCommitBarrier(
                    out var failure));
                StringAssert.Contains("not every peer was READY", failure);

                rig.orchestrator.RecordHandoffAcknowledgement(latePlayer,
                    new HostMigrationHandoffAcknowledgement(
                        request.requestId, leavingHost, promotedPlayer), true);
                Assert.IsTrue(rig.orchestrator.TryValidatePostAuthorizationCommitBarrier(out _));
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
        public void SelectedReplacementLeaveDoesNotSatisfyReadyAndFlagsAbort()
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

                Assert.AreEqual(1, rig.orchestrator.pendingHostHandoffAcknowledgementCount);
                Assert.IsTrue(rig.orchestrator.activeHandoffSelectedPlayerDeparted);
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

        [UnityTest]
        public IEnumerator TransitionFailureReleasesPreservedStateAndCancelsAdapterPreparation()
        {
            var rig = OrchestratorRig.Create();
            var adapter = ScriptableObject.CreateInstance<ConfigurableAdapter>();
            string failure = null;
            try
            {
                var host = HostMigrationContextFactory.Player(1);
                var localPlayer = HostMigrationContextFactory.Player(2);
                rig.orchestrator.transportAdapter = adapter;
                rig.orchestrator.migrationDelaySeconds = 0f;
                rig.orchestrator.migrationTimeoutSeconds = 0.25f;
                rig.orchestrator.migrationFailed += reason => failure = reason;
                // The bare NetworkManager is not set up (no NetworkRules, transport never initialized), so
                // PurrNet's promotion throws, logs it, and rolls back. That is the transition failure under test.
                LogAssert.Expect(LogType.Exception, new System.Text.RegularExpressions.Regex(".+"));
                // PurrNet's rollback then stops a listener whose server modules were never registered and
                // throws again (NullReferenceException in ModulesCollection.OnConnectionState).
                LogAssert.Expect(LogType.Exception, new System.Text.RegularExpressions.Regex(".+"));
                rig.orchestrator.RecordLocalPlayer(localPlayer);
                rig.orchestrator.RecordPlayerJoined(host);
                rig.orchestrator.RecordCurrentHost(host);
                rig.orchestrator.RecordClientConnectionState(ConnectionState.Connected);
                rig.orchestrator.RecordClientConnectionState(ConnectionState.Disconnected);
                rig.orchestrator.RecordTransportDisconnected(
                    new Connection(1), DisconnectReason.Timeout, false);

                var timeout = Time.realtimeSinceStartup + 1f;
                while (rig.orchestrator.isMigrating && Time.realtimeSinceStartup < timeout)
                    yield return null;

                Assert.IsFalse(rig.orchestrator.isMigrating);
                Assert.IsFalse(rig.orchestrator.isPreservingClientStateForHostMigration);
                Assert.IsFalse(rig.networkManager.isClientStatePreservedForHostMigration,
                    "The final failure must release the client state PurrNet kept for a retry.");
                Assert.IsFalse(rig.networkManager.keepClientStateOnFailedHostMigration,
                    "The orchestrator restores the NetworkManager setting after each attempt.");
                Assert.IsNotNull(failure);
                Assert.AreEqual(1, adapter.cancelPreparationCount);
            }
            finally
            {
                Object.DestroyImmediate(adapter);
                rig.Destroy();
            }
        }

        [UnityTest]
        public IEnumerator DisableStopsThirdPartyPreparationCoroutineAndCleansUp()
        {
            var rig = OrchestratorRig.Create();
            var adapter = ScriptableObject.CreateInstance<ConfigurableAdapter>();
            string failure = null;
            try
            {
                var host = HostMigrationContextFactory.Player(1);
                var localPlayer = HostMigrationContextFactory.Player(2);
                adapter.promotionPreparationWaitSeconds = 10f;
                rig.orchestrator.transportAdapter = adapter;
                rig.orchestrator.migrationDelaySeconds = 0f;
                rig.orchestrator.migrationFailed += reason => failure = reason;
                rig.orchestrator.RecordLocalPlayer(localPlayer);
                rig.orchestrator.RecordPlayerJoined(host);
                rig.orchestrator.RecordCurrentHost(host);
                rig.orchestrator.RecordClientConnectionState(ConnectionState.Connected);
                rig.orchestrator.RecordClientConnectionState(ConnectionState.Disconnected);
                rig.orchestrator.RecordTransportDisconnected(
                    new Connection(1), DisconnectReason.Timeout, false);

                yield return null;

                Assert.IsTrue(rig.orchestrator.isMigrating);
                rig.Disable();

                Assert.IsFalse(rig.orchestrator.isMigrating);
                Assert.IsFalse(rig.orchestrator.isPreservingClientStateForHostMigration);
                Assert.IsNull(failure);
                Assert.AreEqual(1, adapter.cancelPreparationCount);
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
            public bool canResolveAuthorityWithoutCandidate;
            public bool advertiseTransportTargets;
            public string promotionTargetFailure;
            public string transferTargetFailure;
            public string promotionPreparationFailure;
            public string transferPreparationFailure;
            public string handoffPreparationFailure;
            public bool yieldBeforePromotionPreparation;
            public bool yieldBeforeTransferPreparation;
            public bool yieldBeforeHandoffPreparation;
            public float promotionPreparationWaitSeconds;
            public int promotionPreparationYieldFrames;
            public int cancelPreparationCount;
            public int promotionPreparationCount;
            public int transferPreparationCount;
            public bool retryFailedTransfers;
            public float giveUpTransferAfterSeconds;
            public float tryOldHostForSeconds;
            public float waitForElectedPlayerSeconds;
            public bool isReachingHost;
            public HostMigrationContext lastPromotionContext;

            internal override float electedPlayerDelaySeconds => waitForElectedPlayerSeconds;

            internal override bool IsReachingHost(HostMigrationContext context) => isReachingHost;

            internal override float transferAttemptSeconds => giveUpTransferAfterSeconds;

            internal override float returnToHostSeconds => tryOldHostForSeconds;

            public override bool ShouldRetryAfterTransitionFailure(HostMigrationPlan plan,
                HostMigrationContext context, HostMigrationTransitionOutcome transitionResult)
            {
                return retryFailedTransfers && plan.shouldTransfer;
            }

            public bool retryFailedPreparations;

            public override bool ShouldRetryAfterPreparationFailure(HostMigrationPlan plan,
                HostMigrationContext context, string failure)
            {
                return retryFailedPreparations;
            }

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

            public override bool TryCreateAuthorityResolutionTarget(HostMigrationContext context,
                out HostMigrationTarget target, out string failure)
            {
                if (!canResolveAuthorityWithoutCandidate)
                {
                    target = default;
                    failure = "authority resolution disabled";
                    return false;
                }

                return TryCreateTarget(transferTargetFailure, out target, out failure);
            }

            public override bool TryGetAdvertisedTransportTarget(HostMigrationContext context,
                PlayerID player, out HostMigrationTarget target)
            {
                target = advertiseTransportTargets
                    ? new HostMigrationTarget("configurable", $"peer-{player.id.value}", 0,
                        "directory-session")
                    : default;
                return target.isValid;
            }

            public override IEnumerator PreparePromotion(HostMigrationPlan plan,
                HostMigrationContext context, HostMigrationPreparationResult result)
            {
                promotionPreparationCount++;
                lastPromotionContext = context;

                if (yieldBeforePromotionPreparation)
                    yield return null;

                for (int i = 0; i < promotionPreparationYieldFrames; i++)
                    yield return null;

                if (promotionPreparationWaitSeconds > 0f)
                    yield return new WaitForSecondsRealtime(promotionPreparationWaitSeconds);

                CompletePreparation(promotionPreparationFailure, result);
            }

            public override IEnumerator PrepareTransfer(HostMigrationPlan plan,
                HostMigrationContext context, HostMigrationPreparationResult result)
            {
                transferPreparationCount++;
                if (yieldBeforeTransferPreparation)
                    yield return null;

                CompletePreparation(transferPreparationFailure, result);
            }

            public override IEnumerator PrepareHostHandoff(HostMigrationPlan plan,
                HostMigrationContext context, HostMigrationHandoffPreparationResult result)
            {
                if (yieldBeforeHandoffPreparation)
                    yield return null;

                if (string.IsNullOrWhiteSpace(handoffPreparationFailure))
                    result.Succeed();
                else result.Fail(handoffPreparationFailure);
            }

            public override void CancelPreparation(HostMigrationPlan plan, HostMigrationContext context)
            {
                cancelPreparationCount++;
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

        private sealed class PivotingAdapter : HostMigrationTransportAdapter
        {
            public override bool CanHandle(HostMigrationContext context) => true;

            public override bool TryCreatePromotionTarget(HostMigrationContext context,
                PlayerID promotedPlayer, out HostMigrationTarget target, out string failure)
            {
                target = default;
                failure = null;
                return true;
            }

            public override bool TryCreateTransferTarget(HostMigrationContext context,
                PlayerID promotedPlayer, out HostMigrationTarget target, out string failure)
            {
                target = default;
                failure = null;
                return true;
            }

            public override bool ShouldPivotCommittedHandoffAfterPreparationFailure(
                HostMigrationPlan plan, HostMigrationContext context, string failure)
            {
                return context.isHandoffRecovery;
            }
        }

        private sealed class RecordingEndpointProvider : HostMigrationEndpointProvider
        {
            public HostMigrationEndpoint endpoint;
            public string sessionId;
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

            public override bool TryGetMigrationSessionId(HostMigrationContext context,
                PlayerID promotedPlayer, out string sessionId)
            {
                sessionId = this.sessionId;
                return !string.IsNullOrWhiteSpace(sessionId);
            }
        }

        private static object InvokePrivate(object instance, string methodName,
            params object[] arguments)
        {
            var method = instance.GetType().GetMethod(methodName,
                BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.IsNotNull(method, $"Method {methodName} was not found.");
            return method.Invoke(instance, arguments);
        }

        private static void RaiseNetworkManagerEvent(NetworkManager manager, string eventName,
            params object[] arguments)
        {
            var field = typeof(NetworkManager).GetField(eventName,
                BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.IsNotNull(field, $"NetworkManager event `{eventName}` backing field was not found.");
            var handler = field.GetValue(manager) as System.Delegate;
            Assert.IsNotNull(handler, $"Nothing subscribed to NetworkManager.{eventName}.");
            handler.DynamicInvoke(arguments);
        }

        private static void SetNetworkRole(NetworkManager manager, string propertyName, bool value)
        {
            var field = typeof(NetworkManager).GetField($"<{propertyName}>k__BackingField",
                BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.IsNotNull(field, $"NetworkManager role `{propertyName}` backing field was not found.");
            field.SetValue(manager, value);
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

        private static IEnumerator WaitFrames(int frames)
        {
            for (int i = 0; i < frames; i++)
                yield return null;
        }

        private static void SeedClientWaitingForCommit(OrchestratorRig rig, ConfigurableAdapter adapter,
            PlayerID local, PlayerID host, PlayerID nominee)
        {
            adapter.promotionPreparationFailure = "promotion blocked";
            rig.orchestrator.transportAdapter = adapter;
            rig.orchestrator.RecordLocalPlayer(local);
            rig.orchestrator.RecordPlayerJoined(host);
            if (nominee != local)
                rig.orchestrator.RecordPlayerJoined(nominee);
            rig.orchestrator.RecordCurrentHost(host, 4);
            rig.orchestrator.RecordHandoffMessage(host,
                new HostMigrationHandoffRequest(42, host, nominee, 5, true), false);
            Assert.IsTrue(rig.orchestrator.isMigrating);
        }

        [UnityTest]
        public IEnumerator HostCrashBeforeCommit_ElectsAgain_WhenTheNomineeWentWithIt()
        {
            var rig = OrchestratorRig.Create();
            var adapter = ScriptableObject.CreateInstance<ConfigurableAdapter>();
            try
            {
                var host = HostMigrationContextFactory.Player(1);
                var local = HostMigrationContextFactory.Player(2);
                var nominee = HostMigrationContextFactory.Player(4);
                SeedClientWaitingForCommit(rig, adapter, local, host, nominee);

                rig.orchestrator.RecordPlayerLeft(nominee);
                rig.orchestrator.RecordTransportDisconnected(new Connection(1), DisconnectReason.Timeout, false);
                yield return WaitFrames(5);

                Assert.AreEqual(1, adapter.promotionPreparationCount,
                    "The running migration must elect a remaining player instead of following the abandoned nomination.");
            }
            finally
            {
                Object.DestroyImmediate(adapter);
                rig.Destroy();
            }
        }

        [UnityTest]
        public IEnumerator LeavingBeforeCommit_EndsTheHandoff([Values(true, false)] bool kicked)
        {
            var rig = OrchestratorRig.Create();
            var adapter = ScriptableObject.CreateInstance<ConfigurableAdapter>();
            string failure = null;
            try
            {
                var host = HostMigrationContextFactory.Player(1);
                var local = HostMigrationContextFactory.Player(2);
                rig.orchestrator.migrationFailed += reason => failure = reason;
                SeedClientWaitingForCommit(rig, adapter, local, host, local);

                rig.orchestrator.RecordClientDisconnected(new ClientDisconnectInfo(new Connection(1),
                    kicked ? DisconnectReason.ServerRequest : DisconnectReason.ClientRequest, !kicked, kicked));
                yield return WaitFrames(5);

                Assert.AreEqual(0, adapter.promotionPreparationCount, "A player who left must not take over the match.");
                Assert.IsFalse(rig.orchestrator.isMigrating);
                Assert.IsNull(failure, "Leaving is not a failed migration.");
            }
            finally
            {
                Object.DestroyImmediate(adapter);
                rig.Destroy();
            }
        }

        [Test]
        public void Disable_StopsPurrNetFromKeepingClientStateForARetry()
        {
            var rig = OrchestratorRig.Create();
            var adapter = ScriptableObject.CreateInstance<ConfigurableAdapter>();
            try
            {
                var host = HostMigrationContextFactory.Player(1);
                var local = HostMigrationContextFactory.Player(2);
                SeedClientWaitingForCommit(rig, adapter, local, host, local);
                // What a running PurrNet transition sets. Its rollback reads this a frame after the cancel.
                rig.networkManager.keepClientStateOnFailedHostMigration = true;
                typeof(NetworkManager).GetProperty(nameof(NetworkManager.isPromotingToServer))!
                    .SetValue(rig.networkManager, true);

                rig.Disable();

                Assert.IsFalse(rig.networkManager.keepClientStateOnFailedHostMigration);
                Assert.IsFalse(rig.networkManager.isClientStatePreservedForHostMigration);
            }
            finally
            {
                Object.DestroyImmediate(adapter);
                rig.Destroy();
            }
        }

        [UnityTest]
        public IEnumerator FailedManualMigration_ReleasesTheClientStatePurrNetKept()
        {
            var rig = OrchestratorRig.Create();
            var adapter = ScriptableObject.CreateInstance<ConfigurableAdapter>();
            try
            {
                adapter.promotionPreparationFailure = "promotion blocked";
                rig.orchestrator.transportAdapter = adapter;
                rig.orchestrator.migrationDelaySeconds = 0f;
                rig.orchestrator.RecordLocalPlayer(HostMigrationContextFactory.Player(2));
                // PurrNet keeps it when a transition fails, whether or not the orchestrator asked.
                rig.networkManager.PreserveClientStateForHostMigration();

                rig.orchestrator.BeginMigration();
                yield return WaitFrames(5);

                Assert.IsFalse(rig.orchestrator.isMigrating);
                Assert.IsFalse(rig.networkManager.isClientStatePreservedForHostMigration);
            }
            finally
            {
                Object.DestroyImmediate(adapter);
                rig.Destroy();
            }
        }

        [UnityTest]
        public IEnumerator HandoffStartedWhileReturningToTheHost_IsStillAnswered()
        {
            var rig = OrchestratorRig.Create();
            var adapter = ScriptableObject.CreateInstance<ConfigurableAdapter>();
            HostMigrationPlan completed = null;
            try
            {
                var host = HostMigrationContextFactory.Player(1);
                var local = HostMigrationContextFactory.Player(2);
                var other = HostMigrationContextFactory.Player(3);
                adapter.tryOldHostForSeconds = 0.5f;
                rig.orchestrator.migrationCompleted += plan => completed ??= plan;
                rig.orchestrator.networkTransitionOverride = (plan, _) =>
                {
                    if (plan.shouldTransfer && plan.promotedPlayer == host)
                    {
                        rig.orchestrator.RecordClientConnectionState(ConnectionState.Connected);
                        rig.orchestrator.RecordCurrentHost(host, 4);
                        // The host starts a handoff in the same moment this player gets back.
                        rig.orchestrator.RecordHandoffMessage(host,
                            new HostMigrationHandoffRequest(43, host, other, 5, true), false);
                    }

                    return Task.FromResult(HostMigrationTransitionOutcome.Success("connected"));
                };
                LoseHost(rig, adapter, local, host, other);

                var until = Time.realtimeSinceStartup + 6f;
                while (completed == null && Time.realtimeSinceStartup < until)
                {
                    UnityEditor.EditorApplication.QueuePlayerLoopUpdate();
                    yield return null;
                }

                Assert.IsTrue(completed != null && completed.isAuthoritativeHostReconnect, "it did not get back");
                yield return WaitFrames(3);
                Assert.IsTrue(rig.orchestrator.hasPendingHandoffAcknowledgement || rig.orchestrator.isMigrating,
                    "the PREPARE that arrived during the return was dropped, so READY never goes out");
            }
            finally
            {
                Object.DestroyImmediate(adapter);
                rig.Destroy();
            }
        }

        [UnityTest]
        public IEnumerator NomineeThatLostOnlyItsOwnConnectionBeforeCommit_ReturnsToTheHost()
        {
            var rig = OrchestratorRig.Create();
            var adapter = ScriptableObject.CreateInstance<ConfigurableAdapter>();
            var tried = new List<PlayerID>();
            HostMigrationPlan completed = null;
            string failure = null;
            try
            {
                var host = HostMigrationContextFactory.Player(1);
                var local = HostMigrationContextFactory.Player(2);
                var other = HostMigrationContextFactory.Player(3);
                adapter.tryOldHostForSeconds = 0.5f;
                rig.orchestrator.migrationCompleted += plan => completed = plan;
                rig.orchestrator.migrationFailed += reason => failure = reason;
                rig.orchestrator.networkTransitionOverride = (plan, _) =>
                {
                    tried.Add(plan.promotedPlayer);
                    if (plan.shouldTransfer && plan.promotedPlayer == host)
                    {
                        rig.orchestrator.RecordClientConnectionState(ConnectionState.Connected);
                        rig.orchestrator.RecordCurrentHost(host, 4);
                    }

                    return Task.FromResult(HostMigrationTransitionOutcome.Success("connected"));
                };

                // The host asked this player to take over, then aborted; the ABORT was lost with the connection.
                SeedClientWaitingForCommit(rig, adapter, local, host, local);
                adapter.promotionPreparationFailure = null;
                rig.orchestrator.RecordPlayerJoined(other);
                rig.orchestrator.RecordTransportDisconnected(new Connection(1), DisconnectReason.Timeout, false);
                yield return WaitUntilDone(rig);

                Assert.AreEqual(0, adapter.promotionPreparationCount,
                    "It must not take over a match whose host may still be there.");
                CollectionAssert.AreEqual(new[] { host }, tried);
                Assert.IsNull(failure, failure);
                Assert.IsTrue(completed != null && completed.isAuthoritativeHostReconnect);
            }
            finally
            {
                Object.DestroyImmediate(adapter);
                rig.Destroy();
            }
        }

        [UnityTest]
        public IEnumerator HostCrashBeforeCommit_KeepsTheNominee_WhileItIsStillHere()
        {
            var rig = OrchestratorRig.Create();
            var adapter = ScriptableObject.CreateInstance<ConfigurableAdapter>();
            try
            {
                var host = HostMigrationContextFactory.Player(1);
                var local = HostMigrationContextFactory.Player(2);
                var nominee = HostMigrationContextFactory.Player(4);
                adapter.transferPreparationFailure = "transfer blocked";
                SeedClientWaitingForCommit(rig, adapter, local, host, nominee);

                rig.orchestrator.RecordTransportDisconnected(new Connection(1), DisconnectReason.Timeout, false);
                Assert.IsTrue(rig.orchestrator.TryCreatePlan(out var plan));
                Assert.AreEqual(nominee, plan.promotedPlayer,
                    "A peer that saw COMMIT follows the nominee, so one that did not must as well.");
                yield return WaitFrames(5);

                Assert.AreEqual(0, adapter.promotionPreparationCount);
                Assert.AreEqual(1, adapter.transferPreparationCount);
            }
            finally
            {
                Object.DestroyImmediate(adapter);
                rig.Destroy();
            }
        }

        [Test]
        public void DeactivatedAfterCommit_CanMigrateAgainOnceReactivated()
        {
            var rig = OrchestratorRig.Create();
            var adapter = ScriptableObject.CreateInstance<ConfigurableAdapter>();
            string failure = null;
            try
            {
                var host = HostMigrationContextFactory.Player(1);
                var local = HostMigrationContextFactory.Player(2);
                rig.orchestrator.migrationFailed += reason => failure = reason;
                SeedClientWaitingForCommit(rig, adapter, local, host, local);
                rig.orchestrator.RecordHandoffCommit(new HostMigrationHandoffCommit(42, host, local, 5));

                rig.orchestrator.gameObject.SetActive(false);
                rig.Disable();
                rig.orchestrator.gameObject.SetActive(true);
                rig.Enable();

                Assert.IsFalse(rig.orchestrator.isMigrating, "Unity stopped the coroutine, so nothing can finish it.");
                Assert.IsNotNull(failure);
            }
            finally
            {
                Object.DestroyImmediate(adapter);
                rig.Destroy();
            }
        }

        [Test]
        public void LowestPlayerIdStrategyAsset_SkipsTheLeavingHost()
        {
            var rig = OrchestratorRig.Create();
            var strategy = ScriptableObject.CreateInstance<LowestPlayerIdHostMigrationStrategy>();
            try
            {
                var host = HostMigrationContextFactory.Player(1);
                rig.orchestrator.strategy = strategy;
                rig.orchestrator.RecordLocalPlayer(host);
                rig.orchestrator.RecordPlayerJoined(HostMigrationContextFactory.Player(2));
                rig.orchestrator.RecordPlayerJoined(HostMigrationContextFactory.Player(3));
                rig.orchestrator.RecordCurrentHost(host);

                Assert.IsTrue(rig.orchestrator.TryCreateHostHandoffPlan(out var plan));
                Assert.AreEqual(HostMigrationContextFactory.Player(2), plan.promotedPlayer);
            }
            finally
            {
                Object.DestroyImmediate(strategy);
                rig.Destroy();
            }
        }

        private static void LoseHost(OrchestratorRig rig, HostMigrationTransportAdapter adapter,
            PlayerID local, PlayerID host, PlayerID other, DisconnectReason reason = DisconnectReason.Timeout)
        {
            rig.orchestrator.transportAdapter = adapter;
            rig.orchestrator.migrationDelaySeconds = 0f;
            rig.orchestrator.RecordLocalPlayer(local);
            rig.orchestrator.RecordPlayerJoined(host);
            rig.orchestrator.RecordPlayerJoined(other);
            rig.orchestrator.RecordCurrentHost(host, 4);
            rig.orchestrator.RecordClientConnectionState(ConnectionState.Connected);
            rig.orchestrator.RecordTransportDisconnected(new Connection(1), reason, false);
        }

        private static Task<HostMigrationTransitionOutcome> NeverConnects(CancellationToken token)
        {
            var never = new TaskCompletionSource<HostMigrationTransitionOutcome>();
            token.Register(() => never.TrySetResult(new HostMigrationTransitionOutcome(
                HostMigrationTransitionStatus.Cancelled, "cancelled")));
            return never.Task;
        }

        [UnityTest]
        public IEnumerator LostConnection_TriesTheOldHostBeforeElecting(
            [Values("host is there", "host is gone", "host stopped")] string scenario)
        {
            var rig = OrchestratorRig.Create();
            var adapter = ScriptableObject.CreateInstance<ConfigurableAdapter>();
            var tried = new List<PlayerID>();
            HostMigrationPlan completed = null;
            var plansSelected = 0;
            try
            {
                var host = HostMigrationContextFactory.Player(1);
                var local = HostMigrationContextFactory.Player(2);
                var other = HostMigrationContextFactory.Player(3);
                adapter.tryOldHostForSeconds = 0.2f;
                rig.orchestrator.planSelected += _ => plansSelected++;
                rig.orchestrator.migrationCompleted += plan => completed = plan;
                rig.orchestrator.networkTransitionOverride = (plan, token) =>
                {
                    tried.Add(plan.promotedPlayer);
                    if (plan.shouldTransfer && scenario != "host is there")
                        return NeverConnects(token);

                    if (plan.shouldTransfer)
                    {
                        rig.orchestrator.RecordClientConnectionState(ConnectionState.Connected);
                        rig.orchestrator.RecordCurrentHost(host, 4);
                    }

                    return Task.FromResult(HostMigrationTransitionOutcome.Success("connected"));
                };
                LoseHost(rig, adapter, local, host, other, scenario == "host stopped"
                    ? DisconnectReason.ServerRequest
                    : DisconnectReason.Timeout);

                yield return WaitUntilDone(rig);

                if (scenario == "host is there")
                {
                    CollectionAssert.AreEqual(new[] { host }, tried);
                    Assert.AreEqual(0, plansSelected, "Nobody was elected.");
                    Assert.IsTrue(completed.isAuthoritativeHostReconnect);
                    Assert.AreEqual(host, rig.orchestrator.currentHostPlayer);
                    Assert.AreEqual(4u, completed.hostTerm);
                }
                else
                {
                    CollectionAssert.AreEqual(scenario == "host is gone" ? new[] { host, local } : new[] { local },
                        tried);
                    Assert.AreEqual(local, rig.orchestrator.currentHostPlayer);
                }
            }
            finally
            {
                Object.DestroyImmediate(adapter);
                rig.Destroy();
            }
        }

        [Test]
        public void PeerAdapter_ElectsTheNextPlayerWhenATransferFails()
        {
            var adapter = ScriptableObject.CreateInstance<PeerEndpointHostMigrationTransportAdapter>();
            try
            {
                var local = HostMigrationContextFactory.Player(2);
                var other = HostMigrationContextFactory.Player(3);
                var failure = HostMigrationTransitionOutcome.Failure("no answer");
                var transfer = new HostMigrationPlan(HostMigrationDecision.TransferToServer, local, other,
                    default(HostMigrationTarget), adapter, "test");
                var promotion = new HostMigrationPlan(HostMigrationDecision.PromoteToServer, local, local,
                    default(HostMigrationTarget), adapter, "test");

                Assert.Greater(adapter.transferAttemptSeconds, 0f);
                Assert.Greater(adapter.returnToHostSeconds, 0f);
                Assert.IsTrue(adapter.ShouldRetryAfterTransitionFailure(transfer, null, failure));
                Assert.IsFalse(adapter.ShouldRetryAfterTransitionFailure(promotion, null, failure));
            }
            finally
            {
                Object.DestroyImmediate(adapter);
            }
        }

        private static IEnumerator WaitSeconds(float seconds)
        {
            var until = Time.realtimeSinceStartupAsDouble + seconds;
            while (Time.realtimeSinceStartupAsDouble < until)
            {
                UnityEditor.EditorApplication.QueuePlayerLoopUpdate();
                yield return null;
            }
        }

        [Test]
        public void PeerAdapter_WaitsForAnElectedPlayerWhoNoticesTheLossLate()
        {
            var adapter = ScriptableObject.CreateInstance<PeerEndpointHostMigrationTransportAdapter>();
            try
            {
                const float timeoutSeconds = 5f;
                Assert.GreaterOrEqual(adapter.transferAttemptSeconds + adapter.electedPlayerDelaySeconds,
                    timeoutSeconds + adapter.returnToHostSeconds + adapter.promotionAttemptSeconds);
            }
            finally
            {
                Object.DestroyImmediate(adapter);
            }
        }

        [UnityTest]
        public IEnumerator HostThatSaidItStops_GivesTheElectedPlayerLongerToNotice(
            [Values(DisconnectReason.ServerRequest, DisconnectReason.Timeout)] DisconnectReason reason)
        {
            var rig = OrchestratorRig.Create();
            var adapter = ScriptableObject.CreateInstance<ConfigurableAdapter>();
            var startedAt = new List<double>();
            try
            {
                var host = HostMigrationContextFactory.Player(1);
                var elected = HostMigrationContextFactory.Player(2);
                var local = HostMigrationContextFactory.Player(5);
                adapter.retryFailedTransfers = true;
                adapter.giveUpTransferAfterSeconds = 0.2f;
                adapter.waitForElectedPlayerSeconds = 1f;
                rig.orchestrator.networkTransitionOverride = (plan, token) =>
                {
                    startedAt.Add(Time.realtimeSinceStartupAsDouble);
                    return plan.shouldPromote
                        ? Task.FromResult(HostMigrationTransitionOutcome.Success("hosting"))
                        : NeverConnects(token);
                };
                LoseHost(rig, adapter, local, host, elected, reason);
                yield return WaitUntilDone(rig);

                Assert.AreEqual(2, startedAt.Count);
                if (reason == DisconnectReason.ServerRequest)
                    Assert.GreaterOrEqual(startedAt[1] - startedAt[0], 1.2d);
                else
                    Assert.Less(startedAt[1] - startedAt[0], 1d);
            }
            finally
            {
                Object.DestroyImmediate(adapter);
                rig.Destroy();
            }
        }

        [UnityTest]
        public IEnumerator TransferThatReachedTheHost_IsNotGivenUp()
        {
            var rig = OrchestratorRig.Create();
            var adapter = ScriptableObject.CreateInstance<ConfigurableAdapter>();
            var tries = 0;
            try
            {
                var host = HostMigrationContextFactory.Player(1);
                var elected = HostMigrationContextFactory.Player(2);
                var local = HostMigrationContextFactory.Player(5);
                adapter.retryFailedTransfers = true;
                adapter.giveUpTransferAfterSeconds = 0.2f;
                adapter.isReachingHost = true;
                rig.orchestrator.networkTransitionOverride = (_, token) =>
                {
                    tries++;
                    return NeverConnects(token);
                };
                LoseHost(rig, adapter, local, host, elected);
                yield return WaitSeconds(1f);
                Assert.AreEqual(1, tries);

                adapter.isReachingHost = false;
                yield return WaitSeconds(0.3f);
                Assert.AreEqual(2, tries);
            }
            finally
            {
                Object.DestroyImmediate(adapter);
                rig.Destroy();
            }
        }

        [UnityTest]
        public IEnumerator PeerAdapter_PlayerWhoCannotHostFollowsTheNextOne()
        {
            var rig = OrchestratorRig.Create();
            var adapter = ScriptableObject.CreateInstance<PeerEndpointHostMigrationTransportAdapter>();
            var tried = new List<PlayerID>();
            try
            {
                var host = HostMigrationContextFactory.Player(1);
                var local = HostMigrationContextFactory.Player(2);
                var next = HostMigrationContextFactory.Player(3);
                rig.orchestrator.networkTransitionOverride = (plan, token) =>
                {
                    tried.Add(plan.promotedPlayer);
                    // The port stays taken.
                    if (plan.shouldPromote)
                        return NeverConnects(token);

                    rig.orchestrator.RecordClientConnectionState(ConnectionState.Connected);
                    rig.orchestrator.RecordCurrentHost(next, 5);
                    return Task.FromResult(HostMigrationTransitionOutcome.Success("connected"));
                };
                LoseHost(rig, adapter, local, host, next, DisconnectReason.ServerRequest);

                // The others stop waiting for this player after 8 seconds. It must not start hosting after that.
                yield return WaitUntilDone(rig, 7.5f);

                CollectionAssert.AreEqual(new[] { local, next }, tried);
                Assert.AreEqual(next, rig.orchestrator.currentHostPlayer);
            }
            finally
            {
                Object.DestroyImmediate(adapter);
                rig.Destroy();
            }
        }

        [UnityTest]
        public IEnumerator HostStateThatArrivesAfterTheMigration_ReplacesThePrediction([Values(4u, 5u, 6u)] uint term)
        {
            var rig = OrchestratorRig.Create();
            var adapter = ScriptableObject.CreateInstance<ConfigurableAdapter>();
            try
            {
                var host = HostMigrationContextFactory.Player(1);
                var elected = HostMigrationContextFactory.Player(2);
                var actual = HostMigrationContextFactory.Player(3);
                var local = HostMigrationContextFactory.Player(5);
                rig.orchestrator.networkTransitionOverride = (_, _) =>
                    Task.FromResult(HostMigrationTransitionOutcome.Success("connected"));
                LoseHost(rig, adapter, local, host, elected);
                rig.orchestrator.RecordClientConnectionState(ConnectionState.Connected);
                yield return WaitUntilDone(rig);
                Assert.AreEqual(elected, rig.orchestrator.currentHostPlayer);

                rig.orchestrator.RecordCurrentHost(actual, term);
                Assert.AreEqual(actual, rig.orchestrator.currentHostPlayer);
                Assert.AreEqual(term, rig.orchestrator.currentHostTerm);

                LogAssert.Expect(LogType.Warning, new System.Text.RegularExpressions.Regex("conflicting host migration state"));
                rig.orchestrator.RecordCurrentHost(elected, term);
                Assert.AreEqual(actual, rig.orchestrator.currentHostPlayer, "Only a prediction gives way.");
            }
            finally
            {
                Object.DestroyImmediate(adapter);
                rig.Destroy();
            }
        }

        [UnityTest]
        public IEnumerator KickedDuringAMigration_EndsIt()
        {
            var rig = OrchestratorRig.Create();
            var adapter = ScriptableObject.CreateInstance<ConfigurableAdapter>();
            var tries = 0;
            string failure = null;
            string abort = null;
            try
            {
                var host = HostMigrationContextFactory.Player(1);
                var elected = HostMigrationContextFactory.Player(2);
                var local = HostMigrationContextFactory.Player(5);
                adapter.retryFailedTransfers = true;
                rig.orchestrator.migrationFailed += reason => failure = reason;
                rig.orchestrator.migrationAborted += reason => abort = reason;
                rig.orchestrator.networkTransitionOverride = (_, token) =>
                {
                    tries++;
                    return NeverConnects(token);
                };
                LoseHost(rig, adapter, local, host, elected);
                for (int i = 0; i < 60 && tries == 0; i++)
                {
                    UnityEditor.EditorApplication.QueuePlayerLoopUpdate();
                    yield return null;
                }
                Assert.AreEqual(1, tries);

                rig.orchestrator.RecordClientDisconnected(new ClientDisconnectInfo(new Connection(1),
                    DisconnectReason.ServerRequest, false, true));
                yield return WaitFrames(10);

                Assert.IsFalse(rig.orchestrator.isMigrating);
                Assert.AreEqual(1, tries, "A kicked player must not come back or host the match.");
                Assert.IsNull(failure);
                Assert.IsNotNull(abort);
            }
            finally
            {
                Object.DestroyImmediate(adapter);
                rig.Destroy();
            }
        }

        [UnityTest]
        public IEnumerator HostLostBetweenCommitAndAuthorization_RecoversWithoutADeadline()
        {
            var rig = OrchestratorRig.Create();
            var adapter = ScriptableObject.CreateInstance<ConfigurableAdapter>();
            string failure = null;
            try
            {
                var host = HostMigrationContextFactory.Player(1);
                var local = HostMigrationContextFactory.Player(2);
                rig.orchestrator.migrationTimeoutSeconds = 0.5f;
                rig.orchestrator.migrationFailed += reason => failure = reason;
                rig.orchestrator.networkTransitionOverride = (_, _) =>
                    Task.FromResult(HostMigrationTransitionOutcome.Success("hosting"));
                SeedClientWaitingForCommit(rig, adapter, local, host, local);
                adapter.promotionPreparationFailure = null;
                // The relay can take longer than the ordinary deadline to let go of the old host.
                adapter.promotionPreparationWaitSeconds = 1f;

                rig.orchestrator.RecordHandoffCommit(new HostMigrationHandoffCommit(42, host, local, 5));
                rig.orchestrator.RecordTransportDisconnected(new Connection(1), DisconnectReason.Timeout, false);
                yield return WaitUntilDone(rig);

                Assert.IsNull(failure);
                Assert.AreEqual(local, rig.orchestrator.currentHostPlayer);
            }
            finally
            {
                Object.DestroyImmediate(adapter);
                rig.Destroy();
            }
        }

        [Test]
        public void DirectEndpointAdapter_StopsTheLeavingHostRightAway()
        {
            var adapter = ScriptableObject.CreateInstance<DirectEndpointHostMigrationTransportAdapter>();
            try
            {
                Assert.IsFalse(adapter.keepsLeavingHostServerUntilClaimed);
            }
            finally
            {
                Object.DestroyImmediate(adapter);
            }
        }

        [UnityTest]
        public IEnumerator LeavingFromAPlanCallback_EndsTheMigrationOnce(
            [Values("planSelected", "beforePromote")] string callback)
        {
            var rig = OrchestratorRig.Create();
            var adapter = ScriptableObject.CreateInstance<ConfigurableAdapter>();
            var aborted = 0;
            var failed = 0;
            var transitions = 0;
            var laterCallbacks = 0;
            try
            {
                var host = HostMigrationContextFactory.Player(1);
                var local = HostMigrationContextFactory.Player(2);
                var other = HostMigrationContextFactory.Player(3);
                var stopRequested = typeof(HostMigrationOrchestrator).GetMethod("OnClientStopRequested",
                    BindingFlags.Instance | BindingFlags.NonPublic);
                void Leave(HostMigrationPlan _) => stopRequested.Invoke(rig.orchestrator, null);

                rig.orchestrator.migrationAborted += _ => aborted++;
                rig.orchestrator.migrationFailed += _ => failed++;
                rig.orchestrator.networkTransitionOverride = (_, _) =>
                {
                    transitions++;
                    return Task.FromResult(HostMigrationTransitionOutcome.Success("connected"));
                };
                if (callback == "planSelected")
                {
                    rig.orchestrator.planSelected += Leave;
                    rig.orchestrator.planSelected += _ => laterCallbacks++;
                    rig.orchestrator.beforePromote += _ => laterCallbacks++;
                }
                else
                {
                    rig.orchestrator.beforePromote += Leave;
                    rig.orchestrator.beforePromote += _ => laterCallbacks++;
                }

                LoseHost(rig, adapter, local, host, other);
                yield return WaitUntilDone(rig);
                yield return WaitFrames(3);

                Assert.AreEqual(1, aborted, "Leaving ends the migration once.");
                Assert.AreEqual(0, failed, "Leaving is not a failed migration.");
                Assert.AreEqual(0, transitions, "A player who left must not take over the match.");
                Assert.AreEqual(0, laterCallbacks, "Nothing of the migration runs after the player left.");
            }
            finally
            {
                Object.DestroyImmediate(adapter);
                rig.Destroy();
            }
        }

        private static IEnumerator WaitUntilDone(OrchestratorRig rig, float seconds = 6f)
        {
            var until = Time.realtimeSinceStartup + seconds;
            while (rig.orchestrator.isMigrating && Time.realtimeSinceStartup < until)
            {
                // An idle editor does not advance coroutines.
                UnityEditor.EditorApplication.QueuePlayerLoopUpdate();
                yield return null;
            }

            Assert.IsFalse(rig.orchestrator.isMigrating);
        }

        [UnityTest]
        public IEnumerator Transfer_TakesTheHostFromTheServerItReached(
            [Values("old host", "another winner", "late answer")] string answer)
        {
            var rig = OrchestratorRig.Create();
            var adapter = ScriptableObject.CreateInstance<ConfigurableAdapter>();
            HostMigrationPlan completed = null;
            try
            {
                var host = HostMigrationContextFactory.Player(1);
                var elected = HostMigrationContextFactory.Player(2);
                var local = HostMigrationContextFactory.Player(5);
                var answered = answer == "old host" ? host : HostMigrationContextFactory.Player(3);
                var term = answer == "old host" ? 4u : 5u;
                rig.orchestrator.migrationCompleted += plan => completed = plan;
                rig.orchestrator.networkTransitionOverride = (plan, _) =>
                {
                    Assert.AreEqual(elected, plan.promotedPlayer);
                    if (answer != "late answer")
                        rig.orchestrator.RecordCurrentHost(answered, term);
                    return Task.FromResult(HostMigrationTransitionOutcome.Success("connected"));
                };
                LoseHost(rig, adapter, local, host, elected);

                if (answer == "late answer")
                {
                    yield return WaitFrames(5);
                    rig.orchestrator.RecordCurrentHost(answered, term);
                }

                yield return WaitUntilDone(rig);

                Assert.IsNotNull(completed);
                Assert.AreEqual(answered, completed.promotedPlayer);
                Assert.AreEqual(term, completed.hostTerm);
                Assert.AreEqual(answer == "old host", completed.isAuthoritativeHostReconnect);
                Assert.AreEqual(answered, rig.orchestrator.currentHostPlayer);
                Assert.AreEqual(term, rig.orchestrator.currentHostTerm);
            }
            finally
            {
                Object.DestroyImmediate(adapter);
                rig.Destroy();
            }
        }

        [UnityTest]
        public IEnumerator Transfer_ToAServerOfAnotherMatch_IsNotAccepted()
        {
            var rig = OrchestratorRig.Create();
            var adapter = ScriptableObject.CreateInstance<ConfigurableAdapter>();
            HostMigrationPlan completed = null;
            string failure = null;
            try
            {
                var host = HostMigrationContextFactory.Player(1);
                var elected = HostMigrationContextFactory.Player(2);
                var local = HostMigrationContextFactory.Player(5);
                var stranger = HostMigrationContextFactory.Player(7);
                rig.orchestrator.migrationCompleted += plan => completed = plan;
                rig.orchestrator.migrationFailed += reason => failure = reason;
                rig.orchestrator.networkTransitionOverride = (_, _) =>
                {
                    // The transport found a room, but it is another match.
                    rig.orchestrator.RecordCurrentHost(stranger, 9, "match-B");
                    return Task.FromResult(HostMigrationTransitionOutcome.Success("connected"));
                };
                rig.orchestrator.transportAdapter = adapter;
                rig.orchestrator.migrationDelaySeconds = 0f;
                rig.orchestrator.RecordLocalPlayer(local);
                rig.orchestrator.RecordPlayerJoined(host);
                rig.orchestrator.RecordPlayerJoined(elected);
                rig.orchestrator.RecordCurrentHost(host, 4, "match-A");
                rig.orchestrator.RecordClientConnectionState(ConnectionState.Connected);
                rig.orchestrator.RecordTransportDisconnected(new Connection(1), DisconnectReason.Timeout, false);

                yield return WaitUntilDone(rig);

                Assert.IsNull(completed, "the client settled in another match");
                Assert.IsNotNull(failure);
                StringAssert.Contains("another match", failure);
                Assert.AreEqual("match-A", rig.orchestrator.currentSessionId);
                Assert.AreNotEqual(stranger, rig.orchestrator.currentHostPlayer);
            }
            finally
            {
                Object.DestroyImmediate(adapter);
                rig.Destroy();
            }
        }

        [UnityTest]
        public IEnumerator Handoff_ReachingTheLeavingHostAgain_StillGoesToTheNominee()
        {
            var rig = OrchestratorRig.Create();
            var adapter = ScriptableObject.CreateInstance<ConfigurableAdapter>();
            var tried = new List<PlayerID>();
            HostMigrationPlan completed = null;
            try
            {
                var host = HostMigrationContextFactory.Player(1);
                var local = HostMigrationContextFactory.Player(2);
                var nominee = HostMigrationContextFactory.Player(4);
                adapter.retryFailedTransfers = true;
                adapter.giveUpTransferAfterSeconds = 0.2f;
                rig.orchestrator.migrationCompleted += plan => completed = plan;
                rig.orchestrator.networkTransitionOverride = (plan, _) =>
                {
                    tried.Add(plan.promotedPlayer);
                    // The nominee had not claimed the room yet on the first try, so it still led to the old host.
                    rig.orchestrator.RecordCurrentHost(tried.Count == 1 ? host : nominee, tried.Count == 1 ? 4u : 5u);
                    return Task.FromResult(HostMigrationTransitionOutcome.Success("connected"));
                };
                SeedClientWaitingForCommit(rig, adapter, local, host, nominee);
                rig.orchestrator.RecordClientConnectionState(ConnectionState.Connected);
                rig.orchestrator.RecordHandoffCommit(new HostMigrationHandoffCommit(42, host, nominee, 5));

                yield return WaitUntilDone(rig);

                CollectionAssert.AreEqual(new[] { nominee, nominee }, tried);
                Assert.AreEqual(nominee, completed?.promotedPlayer);
                Assert.AreEqual(nominee, rig.orchestrator.currentHostPlayer);
            }
            finally
            {
                Object.DestroyImmediate(adapter);
                rig.Destroy();
            }
        }

        [UnityTest]
        public IEnumerator ElectedPlayerNeverComesUp_ElectsTheNextOne()
        {
            var rig = OrchestratorRig.Create();
            var adapter = ScriptableObject.CreateInstance<ConfigurableAdapter>();
            var tried = new List<PlayerID>();
            try
            {
                var host = HostMigrationContextFactory.Player(1);
                var elected = HostMigrationContextFactory.Player(2);
                var local = HostMigrationContextFactory.Player(5);
                adapter.retryFailedTransfers = true;
                adapter.giveUpTransferAfterSeconds = 0.1f;
                rig.orchestrator.migrationTimeoutSeconds = 3f;
                rig.orchestrator.networkTransitionOverride = (plan, token) =>
                {
                    tried.Add(plan.promotedPlayer);
                    if (plan.shouldPromote)
                        return Task.FromResult(HostMigrationTransitionOutcome.Success("hosting"));

                    var never = new TaskCompletionSource<HostMigrationTransitionOutcome>();
                    token.Register(() => never.TrySetResult(new HostMigrationTransitionOutcome(
                        HostMigrationTransitionStatus.Cancelled, "cancelled")));
                    return never.Task;
                };
                LoseHost(rig, adapter, local, host, elected);

                yield return WaitUntilDone(rig);

                CollectionAssert.AreEqual(new[] { elected, local }, tried);
                Assert.AreEqual(local, rig.orchestrator.currentHostPlayer);
            }
            finally
            {
                Object.DestroyImmediate(adapter);
                rig.Destroy();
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
                // A new NetworkManager picks its own default transport; these tests need one without relay routing.
                var transport = gameObject.AddComponent<UDPTransport>();
                var networkManager = gameObject.AddComponent<NetworkManager>();
                networkManager.transport = transport;
                var orchestrator = gameObject.AddComponent<HostMigrationOrchestrator>();
                var rig = new OrchestratorRig(gameObject, networkManager, orchestrator)
                {
                    orchestrator =
                    {
                        networkManager = networkManager,
                        migrationDelaySeconds = 10f
                    }
                };
                rig.orchestrator.handoffAcknowledgementSenderOverride = _ => true;
                rig.orchestrator.handoffCandidateConnectionReadinessOverride = _ => true;
                rig.orchestrator.handoffCandidateSceneReadinessFailureOverride = _ => null;
                return rig;
            }

            public void Destroy()
            {
                Object.DestroyImmediate(_gameObject);
            }

            public void Disable()
            {
                var method = typeof(HostMigrationOrchestrator).GetMethod("OnDisable",
                    BindingFlags.Instance | BindingFlags.NonPublic);
                Assert.IsNotNull(method);
                method.Invoke(orchestrator, null);
            }

            public void Enable()
            {
                var method = typeof(HostMigrationOrchestrator).GetMethod("OnEnable",
                    BindingFlags.Instance | BindingFlags.NonPublic);
                Assert.IsNotNull(method);
                method.Invoke(orchestrator, null);
            }

            public void SeedDisconnectSnapshot()
            {
                orchestrator.RecordLocalPlayer(HostMigrationContextFactory.Player(5));
                var host = HostMigrationContextFactory.Player(1);
                orchestrator.RecordPlayerJoined(host);
                orchestrator.RecordCurrentHost(host);
                orchestrator.RecordClientConnectionState(ConnectionState.Connected);
                orchestrator.SetAutomaticDisconnectMigrationForTests(true);
                orchestrator.ignoreClientRequestedDisconnects = true;
            }
        }
    }

    internal sealed class HostMigrationPeerTestTransport : GenericTransport, ITransport,
        IHostMigrationPeerEndpointTransport
    {
        public override bool isSupported => true;
        public override ITransport transport => this;
        public ConnectionState clientState { get; private set; } = ConnectionState.Disconnected;
        public ConnectionState listenerState { get; private set; } = ConnectionState.Disconnected;
        public IReadOnlyList<Connection> connections => System.Array.Empty<Connection>();
        public PeerMigrationEndpoint preparedEndpoint { get; private set; }
        public bool preparedForPromotion { get; private set; }
        public bool supportsPeerHostMigration => true;

#pragma warning disable CS0067
        public event OnConnected onConnected;
        public event OnDisconnected onDisconnected;
        public event OnDataReceived onDataReceived;
        public event OnDataSent onDataSent;
        public event OnConnectionState onConnectionState;
#pragma warning restore CS0067

        public bool TryGetPeerMigrationEndpoint(Connection connection,
            out PeerMigrationEndpoint endpoint)
        {
            endpoint = new PeerMigrationEndpoint($"opaque-peer-{connection.connectionId}");
            return true;
        }

        public bool TryPreparePeerMigrationEndpoint(PeerMigrationEndpoint endpoint,
            bool isPromotion, out string failure)
        {
            preparedEndpoint = endpoint;
            preparedForPromotion = isPromotion;
            failure = null;
            return true;
        }

        public void Connect(string ip, ushort port)
        {
            clientState = ConnectionState.Connected;
        }

        public void Disconnect()
        {
            clientState = ConnectionState.Disconnected;
        }

        public void Listen(ushort port)
        {
            listenerState = ConnectionState.Connected;
        }

        public void StopListening()
        {
            listenerState = ConnectionState.Disconnected;
        }

        public void RaiseDataReceived(Connection conn, ByteData data, bool asServer)
        {
        }

        public void RaiseDataSent(Connection conn, ByteData data, bool asServer)
        {
        }

        public void SendToClient(Connection target, ByteData data,
            Channel method = Channel.ReliableOrdered)
        {
        }

        public void SendToServer(ByteData data, Channel method = Channel.ReliableOrdered)
        {
        }

        public void CloseConnection(Connection conn)
        {
        }

        public void ReceiveMessages(float delta)
        {
        }

        public void SendMessages(float delta)
        {
        }

        protected override void StartClientInternal()
        {
            clientState = ConnectionState.Connected;
        }

        protected override void StartServerInternal()
        {
            listenerState = ConnectionState.Connected;
        }
    }
}
