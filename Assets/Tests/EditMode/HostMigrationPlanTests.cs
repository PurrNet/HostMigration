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
    }
}
