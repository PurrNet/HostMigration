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
        // The PlayerID this process first joined with; a migration keeps it.
        public string firstLocalPlayer;
        // Who this process says hosts, and the session, when it finished. Every survivor must agree.
        public string hostPlayer;
        public string sessionId;
        public bool isServer;
        public bool isClient;
        public string serverState;
        public string clientState;
        public int playerCount;
        public int handoffCount;
        public int plansSelected;
        public int promotions;
        // This process behaved as a browser (WebGL) build.
        public bool simulatedBrowser;
        public int transfers;
        public int handoffsStarted;
        public int migrationsCompleted;
        public int promotedCompletedBeforeHost;
        public int hostReady;
        public int hostReadyWhileNotHost;
        public string message;
    }
}
