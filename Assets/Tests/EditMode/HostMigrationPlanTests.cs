using NUnit.Framework;

namespace PurrNet.HostMigration.Tests
{
    public sealed class HostMigrationPlanTests
    {
        [Test]
        public void PromotionPlanExposesPromotionFlags()
        {
            var local = HostMigrationContextFactory.Player(2);
            var endpoint = new HostMigrationEndpoint("127.0.0.1", 7777);
            var plan = new HostMigrationPlan(HostMigrationDecision.PromoteToServer, local, local, endpoint, null);

            Assert.AreEqual(HostMigrationDecision.PromoteToServer, plan.decision);
            Assert.IsTrue(plan.shouldPromote);
            Assert.IsFalse(plan.shouldTransfer);
            Assert.AreEqual(string.Empty, plan.reason);
            Assert.AreEqual(endpoint.address, plan.endpoint.address);
            Assert.AreEqual(endpoint.port, plan.endpoint.port);
        }

        [Test]
        public void TransferPlanExposesTransferFlags()
        {
            var local = HostMigrationContextFactory.Player(3);
            var promoted = HostMigrationContextFactory.Player(2);
            var plan = new HostMigrationPlan(
                HostMigrationDecision.TransferToServer,
                local,
                promoted,
                default,
                "Lowest player ID");

            Assert.IsFalse(plan.shouldPromote);
            Assert.IsTrue(plan.shouldTransfer);
            Assert.AreEqual(promoted, plan.promotedPlayer);
            Assert.AreEqual("Lowest player ID", plan.reason);
        }

        [Test]
        public void PlanOwnsCanonicalExpectedPlayerRoster()
        {
            var local = HostMigrationContextFactory.Player(5);
            var promoted = HostMigrationContextFactory.Player(2);
            var bot = HostMigrationContextFactory.Player(3, true);
            var source = new[] { local, bot, promoted, local };
            var plan = new HostMigrationPlan(HostMigrationDecision.TransferToServer,
                local, promoted, new HostMigrationTarget("relay", null, 0, "room-v1"),
                null, "test", 4, false, source);

            source[0] = HostMigrationContextFactory.Player(99);

            Assert.AreEqual(2, plan.expectedPlayers.Count);
            Assert.AreEqual(promoted, plan.expectedPlayers[0]);
            Assert.AreEqual(local, plan.expectedPlayers[1]);
            Assert.IsTrue(plan.ContainsExpectedPlayer(promoted));
            Assert.IsFalse(plan.ContainsExpectedPlayer(bot));
        }

        [Test]
        public void TargetSessionCanBeResolvedWithoutLosingRouteMetadata()
        {
            var target = new HostMigrationTarget("relay", "relay.example", 7777,
                null, "{\"room\":\"test\"}");

            var resolved = target.WithSessionId("room-incarnation-v1");

            Assert.AreEqual("room-incarnation-v1", resolved.sessionId);
            Assert.AreEqual(target.provider, resolved.provider);
            Assert.AreEqual(target.address, resolved.address);
            Assert.AreEqual(target.port, resolved.port);
            Assert.AreEqual(target.payloadJson, resolved.payloadJson);
        }
    }
}
