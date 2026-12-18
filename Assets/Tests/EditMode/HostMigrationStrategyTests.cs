using NUnit.Framework;
using PurrNet.Transports;
using UnityEngine;

namespace PurrNet.HostMigration.Tests
{
    public sealed class HostMigrationStrategyTests
    {
        [Test]
        public void LowestPlayerStrategySelectsLowestNonServerPlayer()
        {
            var local = HostMigrationContextFactory.Player(5);
            var context = HostMigrationContextFactory.Create(
                local,
                true,
                new[]
                {
                    PlayerID.Server,
                    HostMigrationContextFactory.Player(8),
                    HostMigrationContextFactory.Player(3),
                    HostMigrationContextFactory.Player(5)
                },
                clientState: ConnectionState.Disconnected);

            Assert.IsTrue(HostMigrationStrategy.TrySelectLowestClientPlayer(context, out var promoted));
            Assert.AreEqual(3ul, promoted.id.value);
        }

        [Test]
        public void LowestPlayerStrategyReturnsFalseWhenOnlyServerIsKnown()
        {
            var context = HostMigrationContextFactory.Create(
                HostMigrationContextFactory.Player(2),
                true,
                new[] { PlayerID.Server });

            Assert.IsFalse(HostMigrationStrategy.TrySelectLowestClientPlayer(context, out var promoted));
            Assert.IsTrue(promoted.isServer);
        }

        [Test]
        public void LowestPlayerStrategyObjectUsesSameSelectionRule()
        {
            var strategy = ScriptableObject.CreateInstance<LowestPlayerIdHostMigrationStrategy>();
            try
            {
                var context = HostMigrationContextFactory.Create(
                    HostMigrationContextFactory.Player(9),
                    true,
                    new[]
                    {
                        HostMigrationContextFactory.Player(4),
                        HostMigrationContextFactory.Player(2),
                        HostMigrationContextFactory.Player(6)
                    });

                Assert.IsTrue(strategy.TrySelectPromotedPlayer(context, out var promoted));
                Assert.AreEqual(2ul, promoted.id.value);
            }
            finally
            {
                Object.DestroyImmediate(strategy);
            }
        }
    }
}
