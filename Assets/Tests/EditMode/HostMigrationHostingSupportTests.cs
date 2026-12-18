using System.Collections.Generic;
using NUnit.Framework;
using PurrNet.Transports;
using UnityEngine;

namespace PurrNet.HostMigration.Tests
{
    // Players that cannot host (browser players without a relay, or allowHosting off) are never elected.
    public sealed class HostMigrationHostingSupportTests
    {
        private static PlayerID P(ulong id) => HostMigrationContextFactory.Player(id);

        [Test]
        public void ContextReportsPlayersThatCannotHost()
        {
            var context = new HostMigrationContext(null, P(5), true, new[] { P(2), P(3), P(5) }, false,
                ConnectionState.Disconnected, ConnectionState.Disconnected,
                playersThatCannotHost: new[] { P(2) });

            Assert.IsFalse(context.CanHost(P(2)));
            Assert.IsTrue(context.CanHost(P(3)));
            Assert.IsFalse(context.CanHost(PlayerID.Server));
            Assert.IsFalse(context.CanHost(HostMigrationContextFactory.Player(1, true)));
            CollectionAssert.AreEqual(new[] { P(2) }, context.playersThatCannotHost);
        }

        [Test]
        public void LowestPlayerStrategySkipsPlayersThatCannotHost()
        {
            var context = new HostMigrationContext(null, P(5), true, new[] { P(2), P(3), P(5) }, false,
                ConnectionState.Disconnected, ConnectionState.Disconnected,
                playersThatCannotHost: new[] { P(2) });

            Assert.IsTrue(HostMigrationStrategy.TrySelectLowestClientPlayer(context, out var promoted));
            Assert.AreEqual(P(3), promoted);
        }

        [Test]
        public void LowestPlayerStrategyFindsNobodyWhenNoPlayerCanHost()
        {
            var context = new HostMigrationContext(null, P(5), true, new[] { P(2), P(5) }, false,
                ConnectionState.Disconnected, ConnectionState.Disconnected,
                playersThatCannotHost: new[] { P(2), P(5) });

            Assert.IsFalse(HostMigrationStrategy.TrySelectLowestClientPlayer(context, out _));
        }

        [Test]
        public void ElectionSkipsPlayerTheHostSaidCannotHost()
        {
            var rig = Rig.Create();
            try
            {
                rig.orchestrator.RecordLocalPlayer(P(5));
                rig.orchestrator.RecordPlayerJoined(P(2));
                rig.orchestrator.RecordPlayerJoined(P(3));
                rig.orchestrator.RecordHostingSupportSnapshot(P(2));

                Assert.IsTrue(rig.orchestrator.TryCreatePlan(out var plan));
                Assert.AreEqual(P(3), plan.promotedPlayer);
                Assert.IsTrue(plan.shouldTransfer);
            }
            finally
            {
                rig.Destroy();
            }
        }

        [Test]
        public void BrowserPlayerWithoutRelayDoesNotElectItself()
        {
            var rig = Rig.Create();
            try
            {
                rig.orchestrator.simulateBrowserForTests = true;
                rig.orchestrator.RecordLocalPlayer(P(2));
                rig.orchestrator.RecordPlayerJoined(P(3));

                Assert.IsFalse(rig.orchestrator.canHost);
                Assert.IsTrue(rig.orchestrator.TryCreatePlan(out var plan));
                Assert.AreEqual(P(3), plan.promotedPlayer);
                Assert.IsTrue(plan.shouldTransfer);
            }
            finally
            {
                rig.Destroy();
            }
        }

        [Test]
        public void BrowserPlayerCanHostThroughRelay()
        {
            var rig = Rig.Create();
            var relayAdapter = ScriptableObject.CreateInstance<PurrTransportRelayHostMigrationAdapter>();
            var relayLikeAdapter = ScriptableObject.CreateInstance<RelayLikeAdapter>();
            try
            {
                rig.orchestrator.simulateBrowserForTests = true;
                rig.orchestrator.transportAdapter = relayAdapter;
                Assert.IsTrue(relayAdapter.canHostFromBrowser);
                Assert.IsTrue(rig.orchestrator.canHost);

                rig.orchestrator.transportAdapter = relayLikeAdapter;
                rig.orchestrator.RecordLocalPlayer(P(2));
                rig.orchestrator.RecordPlayerJoined(P(3));

                Assert.IsTrue(rig.orchestrator.TryCreatePlan(out var plan));
                Assert.AreEqual(P(2), plan.promotedPlayer);
                Assert.IsTrue(plan.shouldPromote);
            }
            finally
            {
                Object.DestroyImmediate(relayAdapter);
                Object.DestroyImmediate(relayLikeAdapter);
                rig.Destroy();
            }
        }

        [Test]
        public void PlayerWithHostingOffDoesNotElectItself()
        {
            var rig = Rig.Create();
            try
            {
                rig.orchestrator.allowHosting = false;
                rig.orchestrator.RecordLocalPlayer(P(2));
                rig.orchestrator.RecordPlayerJoined(P(3));

                Assert.IsFalse(rig.orchestrator.canHost);
                Assert.IsTrue(rig.orchestrator.TryCreatePlan(out var plan));
                Assert.AreEqual(P(3), plan.promotedPlayer);
            }
            finally
            {
                rig.Destroy();
            }
        }

        [Test]
        public void PlayerListedByTheHostDoesNotElectItselfEither()
        {
            // Everyone elects from the host's list, so this player skips itself like the others do.
            var rig = Rig.Create();
            try
            {
                rig.orchestrator.RecordLocalPlayer(P(2));
                rig.orchestrator.RecordPlayerJoined(P(3));
                rig.orchestrator.RecordHostingSupportSnapshot(P(2));

                Assert.IsTrue(rig.orchestrator.TryCreatePlan(out var plan));
                Assert.AreEqual(P(3), plan.promotedPlayer);
            }
            finally
            {
                rig.Destroy();
            }
        }

        [Test]
        public void NoPlayerThatCanHostFailsWithClearReason()
        {
            var rig = Rig.Create();
            try
            {
                rig.orchestrator.simulateBrowserForTests = true;
                rig.orchestrator.RecordLocalPlayer(P(5));
                rig.orchestrator.RecordPlayerJoined(P(2));
                rig.orchestrator.RecordHostingSupportSnapshot(P(2));

                Assert.IsFalse(rig.orchestrator.TryCreatePlanForTests(out _, out var failure));
                StringAssert.Contains("can host", failure);
                StringAssert.Contains("relay", failure);
            }
            finally
            {
                rig.Destroy();
            }
        }

        [Test]
        public void CustomStrategyThatPicksPlayerThatCannotHostFails()
        {
            var rig = Rig.Create();
            var strategy = ScriptableObject.CreateInstance<FixedStrategy>();
            try
            {
                strategy.promotedPlayer = P(2);
                rig.orchestrator.strategy = strategy;
                rig.orchestrator.RecordLocalPlayer(P(5));
                rig.orchestrator.RecordPlayerJoined(P(2));
                rig.orchestrator.RecordHostingSupportSnapshot(P(2));

                Assert.IsFalse(rig.orchestrator.TryCreatePlanForTests(out _, out var failure));
                StringAssert.Contains("cannot host", failure);
            }
            finally
            {
                Object.DestroyImmediate(strategy);
                rig.Destroy();
            }
        }

        [Test]
        public void HostHandoffSkipsCandidateThatCannotHost()
        {
            var rig = Rig.Create();
            try
            {
                rig.orchestrator.RecordLocalPlayer(P(1));
                rig.orchestrator.RecordPlayerJoined(P(1));
                rig.orchestrator.RecordPlayerJoined(P(2));
                rig.orchestrator.RecordPlayerJoined(P(3));
                rig.orchestrator.RecordCurrentHost(P(1));
                rig.orchestrator.RecordHostingSupport(P(2), false);

                Assert.IsTrue(rig.orchestrator.TryCreateHostHandoffPlan(out var plan));
                Assert.AreEqual(P(3), plan.promotedPlayer);
            }
            finally
            {
                rig.Destroy();
            }
        }

        [Test]
        public void HostHandoffToNomineeThatCannotHostFails()
        {
            var rig = Rig.Create();
            try
            {
                rig.orchestrator.RecordLocalPlayer(P(1));
                rig.orchestrator.RecordPlayerJoined(P(1));
                rig.orchestrator.RecordPlayerJoined(P(2));
                rig.orchestrator.RecordCurrentHost(P(1));
                rig.orchestrator.RecordHostingSupport(P(2), false);

                Assert.IsFalse(rig.orchestrator.TryCreateHostHandoffPlan(P(2), out _, out var failure));
                StringAssert.Contains("cannot host", failure);
            }
            finally
            {
                rig.Destroy();
            }
        }

        [Test]
        public void HostSendsTheListWhenItChanges()
        {
            var rig = Rig.Create();
            var broadcasts = new List<PlayerID[]>();
            try
            {
                rig.orchestrator.hostingSupportBroadcastOverride =
                    snapshot => broadcasts.Add(snapshot.playersThatCannotHost);

                rig.orchestrator.RecordHostingSupport(P(2), false);
                rig.orchestrator.RecordHostingSupport(P(2), false);
                rig.orchestrator.RecordHostingSupport(P(3), true);
                rig.orchestrator.RecordHostingSupport(P(2), true);

                Assert.AreEqual(2, broadcasts.Count, "Only changes are sent.");
                CollectionAssert.AreEqual(new[] { P(2) }, broadcasts[0]);
                CollectionAssert.IsEmpty(broadcasts[1]);
            }
            finally
            {
                rig.Destroy();
            }
        }

        [Test]
        public void HostSendsTheListToAJoiningPlayer()
        {
            var rig = Rig.Create();
            var sent = new List<(PlayerID, PlayerID[])>();
            try
            {
                rig.orchestrator.hostingSupportBroadcastOverride = _ => { };
                rig.orchestrator.hostingSupportSnapshotSenderOverride =
                    (player, snapshot) => sent.Add((player, snapshot.playersThatCannotHost));

                // Even an empty list: it replaces whatever the joiner kept from an earlier host.
                rig.orchestrator.RecordPlayerJoined(P(3), false, true);
                Assert.AreEqual(1, sent.Count);
                Assert.AreEqual(P(3), sent[0].Item1);
                CollectionAssert.IsEmpty(sent[0].Item2);

                rig.orchestrator.RecordHostingSupport(P(2), false);
                rig.orchestrator.RecordPlayerJoined(P(4), false, true);

                Assert.AreEqual(2, sent.Count);
                Assert.AreEqual(P(4), sent[1].Item1);
                CollectionAssert.AreEqual(new[] { P(2) }, sent[1].Item2);
            }
            finally
            {
                rig.Destroy();
            }
        }

        [Test]
        public void PlayerThatCannotHostTellsTheHostWhenItJoins()
        {
            var rig = Rig.Create();
            var sent = new List<bool>();
            try
            {
                rig.orchestrator.hostingSupportSenderOverride = message =>
                {
                    sent.Add(message.canHost);
                    return true;
                };
                rig.orchestrator.simulateBrowserForTests = true;
                rig.orchestrator.RecordLocalPlayer(P(2));

                CollectionAssert.AreEqual(new[] { false }, sent);
            }
            finally
            {
                rig.Destroy();
            }
        }

        [Test]
        public void PlayerThatCanHostSendsNothing()
        {
            var rig = Rig.Create();
            var sent = new List<bool>();
            try
            {
                rig.orchestrator.hostingSupportSenderOverride = message =>
                {
                    sent.Add(message.canHost);
                    return true;
                };
                rig.orchestrator.RecordLocalPlayer(P(2));

                CollectionAssert.IsEmpty(sent);
            }
            finally
            {
                rig.Destroy();
            }
        }

        [Test]
        public void TurningHostingOffAndOnAgainTellsTheHost()
        {
            var rig = Rig.Create();
            var sent = new List<bool>();
            try
            {
                rig.orchestrator.hostingSupportSenderOverride = message =>
                {
                    sent.Add(message.canHost);
                    return true;
                };
                rig.orchestrator.RecordLocalPlayer(P(2));
                rig.orchestrator.allowHosting = false;
                rig.orchestrator.allowHosting = false;
                rig.orchestrator.allowHosting = true;

                CollectionAssert.AreEqual(new[] { false, true }, sent);
            }
            finally
            {
                rig.Destroy();
            }
        }

        [Test]
        public void PlayerTheHostWronglyListsTellsTheHostItCanHost()
        {
            var rig = Rig.Create();
            var sent = new List<bool>();
            try
            {
                rig.orchestrator.hostingSupportSenderOverride = message =>
                {
                    sent.Add(message.canHost);
                    return true;
                };
                rig.orchestrator.RecordLocalPlayer(P(2));
                CollectionAssert.IsEmpty(sent);

                rig.orchestrator.RecordHostingSupportSnapshot(P(2));

                CollectionAssert.AreEqual(new[] { true }, sent);
            }
            finally
            {
                rig.Destroy();
            }
        }

        [Test]
        public void BrowserPlayerMissingFromTheHostListTellsTheHostAgain()
        {
            var rig = Rig.Create();
            var sent = new List<bool>();
            try
            {
                rig.orchestrator.hostingSupportSenderOverride = message =>
                {
                    sent.Add(message.canHost);
                    return true;
                };
                rig.orchestrator.simulateBrowserForTests = true;
                rig.orchestrator.RecordLocalPlayer(P(2));
                rig.orchestrator.RecordHostingSupportSnapshot(P(2));
                CollectionAssert.AreEqual(new[] { false }, sent, "Listed: nothing more to say.");

                rig.orchestrator.RecordHostingSupportSnapshot();

                CollectionAssert.AreEqual(new[] { false, false }, sent);
            }
            finally
            {
                rig.Destroy();
            }
        }

        [Test]
        public void NomineeThatCannotHostRefusesTheHandoff()
        {
            var rig = Rig.Create();
            var failures = new List<string>();
            try
            {
                rig.orchestrator.migrationFailed += failures.Add;
                rig.orchestrator.allowHosting = false;
                rig.orchestrator.RecordLocalPlayer(P(2));
                rig.orchestrator.RecordPlayerJoined(P(1));
                rig.orchestrator.RecordPlayerJoined(P(2));
                rig.orchestrator.RecordCurrentHost(P(1), 1);

                rig.orchestrator.RecordHandoffMessage(P(1),
                    new HostMigrationHandoffRequest(7, P(1), P(2), 2, false, new[] { P(1), P(2) }), false);

                Assert.AreEqual(1, failures.Count);
                StringAssert.Contains("cannot host", failures[0]);
                Assert.IsFalse(rig.orchestrator.isMigrating);
                Assert.IsFalse(rig.orchestrator.hasPendingHandoffAcknowledgement);
            }
            finally
            {
                rig.Destroy();
            }
        }

        [Test]
        public void NomineeThatCanHostAcceptsTheHandoff()
        {
            var rig = Rig.Create();
            var failures = new List<string>();
            try
            {
                rig.orchestrator.migrationFailed += failures.Add;
                rig.orchestrator.RecordLocalPlayer(P(2));
                rig.orchestrator.RecordPlayerJoined(P(1));
                rig.orchestrator.RecordPlayerJoined(P(2));
                rig.orchestrator.RecordCurrentHost(P(1), 1);

                rig.orchestrator.RecordHandoffMessage(P(1),
                    new HostMigrationHandoffRequest(7, P(1), P(2), 2, false, new[] { P(1), P(2) }), false);

                CollectionAssert.IsEmpty(failures);
                Assert.IsTrue(rig.orchestrator.isMigrating || rig.orchestrator.hasPendingHandoffAcknowledgement);
            }
            finally
            {
                rig.Destroy();
            }
        }

        [Test]
        public void ANewSessionForgetsTheList()
        {
            var rig = Rig.Create();
            try
            {
                rig.orchestrator.RecordHostingSupportSnapshot(P(2));
                CollectionAssert.AreEqual(new[] { P(2) }, rig.orchestrator.playersThatCannotHost);

                rig.orchestrator.RecordSessionBoundary(ConnectionState.Disconnected, ConnectionState.Disconnected);
                rig.orchestrator.RecordSessionBoundary(ConnectionState.Connecting, ConnectionState.Disconnected);

                CollectionAssert.IsEmpty(rig.orchestrator.playersThatCannotHost);
            }
            finally
            {
                rig.Destroy();
            }
        }

        [Test]
        public void PromotedHostDoesNotWaitOnPlayersThatCannotHost()
        {
            // An elected player that cannot start its server normally gives up so the next one can host. When nobody
            // else can host, it keeps trying for the whole migration instead.
            var rig = Rig.Create();
            try
            {
                rig.orchestrator.RecordLocalPlayer(P(2));
                rig.orchestrator.RecordPlayerJoined(P(3));
                Assert.IsTrue(rig.orchestrator.anotherPlayerCanHostForTests);

                rig.orchestrator.RecordHostingSupportSnapshot(P(3));
                Assert.IsFalse(rig.orchestrator.anotherPlayerCanHostForTests);
            }
            finally
            {
                rig.Destroy();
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

        private sealed class RelayLikeAdapter : HostMigrationTransportAdapter
        {
            public override bool canHostFromBrowser => true;

            public override bool CanHandle(HostMigrationContext context) => true;

            public override bool TryCreatePromotionTarget(HostMigrationContext context, PlayerID promotedPlayer,
                out HostMigrationTarget target, out string failure)
            {
                target = default;
                failure = null;
                return true;
            }

            public override bool TryCreateTransferTarget(HostMigrationContext context, PlayerID promotedPlayer,
                out HostMigrationTarget target, out string failure)
            {
                target = default;
                failure = null;
                return true;
            }
        }

        private sealed class Rig
        {
            private GameObject _gameObject;
            public HostMigrationOrchestrator orchestrator;

            public static Rig Create()
            {
                var gameObject = new GameObject("HostMigrationHostingSupportTests");
                // Without relay routing: browser players cannot host here.
                var transport = gameObject.AddComponent<UDPTransport>();
                var networkManager = gameObject.AddComponent<NetworkManager>();
                networkManager.transport = transport;
                var orchestrator = gameObject.AddComponent<HostMigrationOrchestrator>();
                orchestrator.networkManager = networkManager;
                orchestrator.migrationDelaySeconds = 10f;
                orchestrator.handoffAcknowledgementSenderOverride = _ => true;
                orchestrator.handoffCandidateConnectionReadinessOverride = _ => true;
                orchestrator.handoffCandidateSceneReadinessFailureOverride = _ => null;
                orchestrator.hostingSupportSenderOverride = _ => true;
                return new Rig { _gameObject = gameObject, orchestrator = orchestrator };
            }

            public void Destroy()
            {
                Object.DestroyImmediate(_gameObject);
            }
        }
    }
}
