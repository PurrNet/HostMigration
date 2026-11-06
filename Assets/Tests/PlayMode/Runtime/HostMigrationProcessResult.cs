using System;

namespace PurrNet.HostMigration.Tests.PlayMode
{
    [Serializable]
    public sealed class HostMigrationProcessResult
    {
        public bool success;
        public string role;
        public int clientIndex;
        public string localPlayer;
        public bool isServer;
        public bool isClient;
        public string serverState;
        public string clientState;
        public int playerCount;
        public int handoffCount;
        public int plansSelected;
        public int promotions;
        public int transfers;
        public int handoffsStarted;
        public int migrationsCompleted;
        public int promotedCompletedBeforeHost;
        public int hostReady;
        public int hostReadyWhileNotHost;
        public string message;
    }
}
