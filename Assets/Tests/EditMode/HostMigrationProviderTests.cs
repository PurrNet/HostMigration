using NUnit.Framework;
using UnityEngine;

namespace PurrNet.HostMigration.Tests
{
    public sealed class HostMigrationProviderTests
    {
        [Test]
        public void StaticProviderReturnsDefaultEndpoint()
        {
            var provider = ScriptableObject.CreateInstance<StaticHostMigrationEndpointProvider>();
            try
            {
                Assert.IsTrue(provider.TryGetEndpoint(null, HostMigrationContextFactory.Player(2), out var endpoint));
                Assert.AreEqual("127.0.0.1", endpoint.address);
                Assert.AreEqual(7777, endpoint.port);
            }
            finally
            {
                Object.DestroyImmediate(provider);
            }
        }

        [Test]
        public void TableProviderReturnsMatchingPlayerEndpoint()
        {
            var provider = ScriptableObject.CreateInstance<HostMigrationEndpointTableProvider>();
            try
            {
                provider.SetEntries(
                    new HostMigrationEndpointEntry(2, new HostMigrationEndpoint("10.0.0.2", 9002)),
                    new HostMigrationEndpointEntry(4, new HostMigrationEndpoint("10.0.0.4", 9004)));

                Assert.IsTrue(provider.TryGetEndpoint(null, HostMigrationContextFactory.Player(4), out var endpoint));
                Assert.AreEqual("10.0.0.4", endpoint.address);
                Assert.AreEqual(9004, endpoint.port);
            }
            finally
            {
                Object.DestroyImmediate(provider);
            }
        }

        [Test]
        public void TableProviderUsesFallbackOnlyWhenEnabled()
        {
            var provider = ScriptableObject.CreateInstance<HostMigrationEndpointTableProvider>();
            try
            {
                provider.SetFallbackEndpoint(new HostMigrationEndpoint("10.0.0.99", 9099), false);
                Assert.IsFalse(provider.TryGetEndpoint(null, HostMigrationContextFactory.Player(7), out _));

                provider.SetFallbackEndpoint(new HostMigrationEndpoint("10.0.0.99", 9099), true);
                Assert.IsTrue(provider.TryGetEndpoint(null, HostMigrationContextFactory.Player(7), out var endpoint));
                Assert.AreEqual("10.0.0.99", endpoint.address);
                Assert.AreEqual(9099, endpoint.port);
            }
            finally
            {
                Object.DestroyImmediate(provider);
            }
        }

    }
}
