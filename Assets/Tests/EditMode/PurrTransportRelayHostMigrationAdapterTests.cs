using System;
using System.Collections;
using System.Threading.Tasks;
using NUnit.Framework;
using PurrNet.Transports;
using UnityEngine;
using Object = UnityEngine.Object;

namespace PurrNet.HostMigration.Tests
{
    public sealed class PurrTransportRelayHostMigrationAdapterTests
    {
        private static readonly PlayerID Local = HostMigrationContextFactory.Player(2);
        private static readonly PlayerID Other = HostMigrationContextFactory.Player(3);

        [Test]
        public void RelayWinnerNeedsALaterGenerationAndAHumanPlayer()
        {
            var context = HostMigrationContextFactory.Create(Local, true,
                new[] { Local, Other, HostMigrationContextFactory.Player(9, true) });

            Assert.IsFalse(PurrTransportRelayHostMigrationAdapter.TryResolveRelayWinner(
                State(4, "3"), 4, context, out _), "Same generation: nobody claimed yet.");
            Assert.IsFalse(PurrTransportRelayHostMigrationAdapter.TryResolveRelayWinner(
                State(5, ""), 4, context, out _));
            Assert.IsFalse(PurrTransportRelayHostMigrationAdapter.TryResolveRelayWinner(
                State(5, "9"), 4, context, out _), "Bots never host.");

            Assert.IsTrue(PurrTransportRelayHostMigrationAdapter.TryResolveRelayWinner(
                State(5, PurrTransport.RelayPlayerId(Other)), 4, context, out var winner));
            Assert.AreEqual(Other, winner);

            Assert.IsTrue(PurrTransportRelayHostMigrationAdapter.TryResolveRelayWinner(
                State(5, "7"), 4, context, out winner), "The relay wins over a divergent snapshot.");
            Assert.AreEqual(HostMigrationContextFactory.Player(7), winner);
        }

        [Test]
        public void CodedRefusalsDecideRetriesAndMessagesCoverOldRelays()
        {
            Assert.IsFalse(PurrTransportRelayHostMigrationAdapter.IsTransientRelayFailure(
                "PurrTransport relay handoff authorization failed [invalid_host_secret]: nope"));
            Assert.IsTrue(PurrTransportRelayHostMigrationAdapter.IsTransientRelayFailure(
                "PurrTransport relay migration claim failed [generation_mismatch]: taken"));
            Assert.IsTrue(PurrTransportRelayHostMigrationAdapter.IsTransientRelayFailure(
                "Relay migration/claim failed: 503"));

            // Relays without codes.
            Assert.IsFalse(PurrTransportRelayHostMigrationAdapter.IsTransientRelayFailure(
                "PurrTransport relay migration claim failed: Invalid migration secret"));
            Assert.IsFalse(PurrTransportRelayHostMigrationAdapter.IsTransientRelayFailure(
                "PurrTransport relay migration claim failed: Room not found"));
            Assert.IsFalse(PurrTransportRelayHostMigrationAdapter.IsTransientRelayFailure(
                "This PurrTransport never joined a relay room, so it cannot claim one."));
        }

        [Test]
        public void LostHostClaimUsesTheJoinGenerationWithoutAuthorization()
        {
            using var rig = RelayRig.Create();
            int? claimedWith = null;
            string claimedAuthorization = "unset";
            rig.adapter.generationOverride = _ => 3;
            rig.adapter.stateReaderOverride = _ => throw new AssertionException("No state read when the generation is known.");
            rig.adapter.claimOverride = (_, player, generation, authorization) =>
            {
                claimedWith = generation;
                claimedAuthorization = authorization;
                return Task.FromResult(State(4, PurrTransport.RelayPlayerId(player)));
            };

            var result = rig.Promote(rig.context);

            Assert.IsTrue(result.succeeded, result.failure);
            Assert.IsFalse(result.hasResolvedPromotedPlayer);
            Assert.AreEqual(3, claimedWith);
            Assert.IsNull(claimedAuthorization);
        }

        [Test]
        public void OldRelayWithoutGenerationReadsTheStateBeforeClaiming()
        {
            using var rig = RelayRig.Create();
            int? claimedWith = null;
            rig.adapter.generationOverride = _ => null;
            rig.adapter.stateReaderOverride = _ => Task.FromResult(State(6, null));
            rig.adapter.claimOverride = (_, player, generation, _) =>
            {
                claimedWith = generation;
                return Task.FromResult(State(7, PurrTransport.RelayPlayerId(player)));
            };

            Assert.IsTrue(rig.Promote(rig.context).succeeded);
            Assert.AreEqual(6, claimedWith);
        }

        [Test]
        public void HandoffClaimPassesTheAuthorization()
        {
            using var rig = RelayRig.Create();
            string claimedAuthorization = null;
            rig.adapter.generationOverride = _ => 1;
            rig.adapter.claimOverride = (_, player, _, authorization) =>
            {
                claimedAuthorization = authorization;
                return Task.FromResult(State(2, PurrTransport.RelayPlayerId(player)));
            };

            var result = rig.Promote(rig.HandoffContext("grant-1"));

            Assert.IsTrue(result.succeeded, result.failure);
            Assert.AreEqual("grant-1", claimedAuthorization);
        }

        [Test]
        public void GenerationMismatchTransfersToTheRelayWinner()
        {
            using var rig = RelayRig.Create();
            rig.adapter.generationOverride = _ => 1;
            rig.adapter.claimOverride = (_, _, _, _) =>
                Task.FromException<MigrationJoinInfo>(new RelayMigrationRejectedException("generation_mismatch", "taken"));
            rig.adapter.stateReaderOverride = _ => Task.FromResult(State(2, PurrTransport.RelayPlayerId(Other)));

            var result = rig.Promote(rig.context);

            Assert.IsTrue(result.succeeded, result.failure);
            Assert.IsTrue(result.hasResolvedPromotedPlayer);
            Assert.AreEqual(Other, result.resolvedPromotedPlayer);
        }

        [Test]
        public void OldRelayMismatchMessageAlsoTransfersAndRetriesUseTheNewGeneration()
        {
            using var rig = RelayRig.Create();
            int? claimedWith = null;
            rig.adapter.generationOverride = _ => 1;
            rig.adapter.claimOverride = (_, _, generation, _) =>
            {
                claimedWith = generation;
                return Task.FromException<MigrationJoinInfo>(
                    new Exception("Migration generation mismatch. Expected 1, current 2"));
            };
            // The relay names this peer (an earlier claim of ours landed): no one to transfer to, retry instead.
            rig.adapter.stateReaderOverride = _ => Task.FromResult(State(2, PurrTransport.RelayPlayerId(Local)));

            var result = rig.Promote(rig.context);
            Assert.IsFalse(result.succeeded);
            StringAssert.Contains("[generation_mismatch]", result.failure);
            Assert.IsTrue(rig.adapter.ShouldRetryAfterPreparationFailure(null, rig.context, result.failure));

            rig.Promote(rig.context);
            Assert.AreEqual(2, claimedWith, "The retry claims against the generation the relay reported.");
        }

        [Test]
        public void HostConnectedIsRetriedForAShortWhileOnLostHost()
        {
            using var rig = RelayRig.Create();
            var now = 100d;
            rig.adapter.clockOverride = () => now;
            rig.adapter.claimRetryDelaySeconds = 0f;
            rig.adapter.generationOverride = _ => 1;
            rig.adapter.claimOverride = (_, _, _, _) =>
                Task.FromException<MigrationJoinInfo>(new RelayMigrationRejectedException("host_connected", "host is here"));

            var result = rig.Promote(rig.context);
            Assert.IsFalse(result.succeeded);
            StringAssert.Contains("[host_connected]", result.failure);
            Assert.IsTrue(rig.adapter.ShouldRetryAfterPreparationFailure(null, rig.context, result.failure));
            Assert.IsFalse(rig.adapter.ShouldPivotCommittedHandoffAfterPreparationFailure(
                null, rig.context, result.failure), "No authorization to drop on a lost host.");

            now += 30d;
            Assert.IsFalse(rig.adapter.ShouldRetryAfterPreparationFailure(null, rig.context, result.failure),
                "The relay should have noticed a lost host by now.");
        }

        [Test]
        public void HostConnectedOnAHandoffDropsTheAuthorization()
        {
            using var rig = RelayRig.Create();
            rig.adapter.generationOverride = _ => 1;
            rig.adapter.claimOverride = (_, _, _, _) =>
                Task.FromException<MigrationJoinInfo>(new RelayMigrationRejectedException("host_connected", "expired"));

            var handoff = rig.HandoffContext("grant-1");
            var result = rig.Promote(handoff);

            Assert.IsFalse(result.succeeded);
            Assert.IsTrue(rig.adapter.ShouldPivotCommittedHandoffAfterPreparationFailure(null, handoff, result.failure));
        }

        [Test]
        public void HostAuthorizesTheNomineeForTheHandoff()
        {
            using var rig = RelayRig.Create();
            PlayerID authorized = default;
            rig.adapter.authorizeOverride = (_, player) =>
            {
                authorized = player;
                return Task.FromResult("grant-7");
            };
            var plan = new HostMigrationPlan(HostMigrationDecision.TransferToServer, Local, Other,
                new HostMigrationTarget("purrtransport", "room", 0, "session-1"), rig.adapter, "test", 5);
            var context = new HostMigrationContext(rig.manager, Local, true, new[] { Local, Other }, true,
                ConnectionState.Connected, ConnectionState.Connected, authoritativeHostPlayer: Local,
                hasAuthoritativeHostPlayer: true, authoritativeHostTerm: 4);

            var preflight = new HostMigrationHandoffPreparationResult();
            Drain(rig.adapter.PrepareHostHandoff(plan, context, preflight));
            Assert.IsTrue(preflight.succeeded && preflight.requiresAuthorization);

            var result = new HostMigrationHandoffPreparationResult();
            Drain(rig.adapter.PrepareHostHandoffAuthorization(plan, context, result));

            Assert.IsTrue(result.succeeded, result.failure);
            Assert.AreEqual(Other, authorized);
            Assert.AreEqual("purrtransport", result.provider);
            Assert.AreEqual("grant-7", result.payload);
            Assert.AreEqual("session-1", result.resolvedSessionId);
            Assert.AreEqual(4u, result.resolvedHostTerm);
        }

        [Test]
        public void RejectedAuthorizationFailsTheHandoffForGood()
        {
            using var rig = RelayRig.Create();
            rig.adapter.authorizeOverride = (_, _) =>
                Task.FromException<string>(new RelayMigrationRejectedException("invalid_host_secret", "not the host"));
            var plan = new HostMigrationPlan(HostMigrationDecision.TransferToServer, Local, Other,
                default, rig.adapter, "test", 5);

            var result = new HostMigrationHandoffPreparationResult();
            Drain(rig.adapter.PrepareHostHandoffAuthorization(plan, rig.context, result));

            Assert.IsFalse(result.succeeded);
            StringAssert.Contains("[invalid_host_secret]", result.failure);
            Assert.IsFalse(PurrTransportRelayHostMigrationAdapter.IsTransientRelayFailure(result.failure));
        }

        [Test]
        public void TransferNeedsNoRelayWork()
        {
            using var rig = RelayRig.Create();
            rig.adapter.claimOverride = (_, _, _, _) => throw new AssertionException("A transfer must not claim.");
            var plan = new HostMigrationPlan(HostMigrationDecision.TransferToServer, Local, Other,
                default, rig.adapter, "test");
            var result = new HostMigrationPreparationResult();
            Drain(rig.adapter.PrepareTransfer(plan, rig.context, result));
            Assert.IsTrue(result.succeeded, result.failure);
        }

        private static MigrationJoinInfo State(int generation, string promotedPlayerId)
        {
            return new MigrationJoinInfo { generation = generation, promotedPlayerId = promotedPlayerId };
        }

        private static void Drain(IEnumerator routine)
        {
            var guard = 0;
            while (routine.MoveNext())
            {
                if (routine.Current is IEnumerator nested)
                    Drain(nested);
                Assert.Less(++guard, 100000, "The preparation never finished.");
            }
        }

        private sealed class RelayRig : IDisposable
        {
            public GameObject gameObject;
            public NetworkManager manager;
            public PurrTransportRelayHostMigrationAdapter adapter;
            public HostMigrationContext context;

            public static RelayRig Create()
            {
                var rig = new RelayRig { gameObject = new GameObject("RelayAdapterTests") };
                var transport = rig.gameObject.AddComponent<PurrTransport>();
                rig.manager = rig.gameObject.AddComponent<NetworkManager>();
                rig.manager.transport = transport;
                rig.adapter = ScriptableObject.CreateInstance<PurrTransportRelayHostMigrationAdapter>();
                rig.adapter.claimRetryDelaySeconds = 0f;
                rig.context = new HostMigrationContext(rig.manager, Local, true, new[] { Local, Other }, false,
                    ConnectionState.Disconnected, ConnectionState.Disconnected, migrationAttemptId: "attempt-1");
                return rig;
            }

            public HostMigrationContext HandoffContext(string grant)
            {
                return new HostMigrationContext(manager, Local, true, new[] { Local, Other }, false,
                    ConnectionState.Connected, ConnectionState.Disconnected,
                    new HostMigrationHandoffAuthorization(9, "purrtransport", grant), true,
                    migrationAttemptId: "attempt-2", isHandoffRecovery: true);
            }

            public HostMigrationPreparationResult Promote(HostMigrationContext promoteContext)
            {
                var plan = new HostMigrationPlan(HostMigrationDecision.PromoteToServer, Local, Local,
                    default, adapter, "test");
                var result = new HostMigrationPreparationResult();
                Drain(adapter.PreparePromotion(plan, promoteContext, result));
                return result;
            }

            public void Dispose()
            {
                Object.DestroyImmediate(adapter);
                Object.DestroyImmediate(gameObject);
            }
        }
    }
}
