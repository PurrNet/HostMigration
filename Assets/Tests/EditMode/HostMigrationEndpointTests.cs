using NUnit.Framework;

namespace PurrNet.HostMigration.Tests
{
    public sealed class HostMigrationEndpointTests
    {
        [Test]
        public void EndpointIsValidOnlyWhenAddressAndPortAreSet()
        {
            Assert.IsTrue(new HostMigrationEndpoint("127.0.0.1", 7777).isValid);
            Assert.IsFalse(new HostMigrationEndpoint(null, 7777).isValid);
            Assert.IsFalse(new HostMigrationEndpoint("127.0.0.1", 0).isValid);
            Assert.IsFalse(default(HostMigrationEndpoint).isValid);
        }

        [Test]
        public void ToStringUsesAddressAndPortWhenValid()
        {
            Assert.AreEqual("10.0.0.5:1234", new HostMigrationEndpoint("10.0.0.5", 1234).ToString());
            Assert.AreEqual("<unset>", default(HostMigrationEndpoint).ToString());
        }
    }
}
