using PurrNet.Packing;
using PurrNet.Transports;

namespace PurrNet.HostMigration.Tests
{
    internal static class HostMigrationContextFactory
    {
        public static PlayerID Player(ulong id, bool isBot = false)
        {
            return new PlayerID(new PackedULong(id), isBot);
        }

        public static HostMigrationContext Create(
            PlayerID localPlayer,
            bool hasLocalPlayer,
            PlayerID[] players,
            bool wasHost = false,
            ConnectionState clientState = ConnectionState.Disconnected,
            ConnectionState serverState = ConnectionState.Disconnected)
        {
            return new HostMigrationContext(
                null,
                localPlayer,
                hasLocalPlayer,
                players,
                wasHost,
                clientState,
                serverState);
        }
    }
}
