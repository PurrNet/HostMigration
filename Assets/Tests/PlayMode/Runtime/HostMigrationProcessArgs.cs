using System;
using System.Runtime.CompilerServices;

[assembly: InternalsVisibleTo("PurrNet.HostMigration.Tests.PlayMode.Editor")]

namespace PurrNet.HostMigration.Tests.PlayMode
{
    public sealed class HostMigrationProcessArgs
    {
        public const string ScenarioHandoff = "handoff";
        public const string ScenarioLostHost = "lost-host";

        // A former host must migrate on a later host loss (see HostMigrationStandaloneBootstrap.RunRejoin).
        // Runs with one client.
        public const string ScenarioRejoin = "rejoin";

        // The host kicks client 0: it must leave without migrating while the host and the other clients carry on
        // (see HostMigrationStandaloneBootstrap.RunKick). Needs at least two clients.
        public const string ScenarioKick = "kick";

        // The client that would be elected loses only its own connection: it must return to the host, and nobody
        // migrates (see HostMigrationStandaloneBootstrap.RunDrop). UDP only, in a development build.
        public const string ScenarioDrop = "drop";
        public const string TransportUdp = "udp";

        // UDP with the built-in adapter. Every process shares 127.0.0.1 and one port.
        public const string TransportPeer = "peer";
        public const string TransportRelay = "relay";
        public const string RelayRoomFile = "relay-room.txt";
        public const string HostListeningFile = "host-listening";
        public const string RejoinSameSession = "same-session";
        public const string RejoinNewSession = "new-session";
        public const string LeaveHandoff = "handoff";
        public const string LeaveStop = "stop";
        public const string LeaveKill = "kill";

        // Holds the index of the client that killed itself, see killElected.
        public const string ElectedDiedFile = "elected-died";

        // Lost host only: the first elected player dies as well, right after it claimed the room.
        public bool killElected;

        // Behave as a browser (WebGL) build: it can host only through the relay.
        public bool simulateBrowser;
        public string scenario = ScenarioHandoff;
        public string firstLeave = LeaveHandoff;
        public string secondLeave = LeaveHandoff;
        public string rejoinMode = RejoinSameSession;
        public HostMigrationProcessRole role;
        public int clientIndex = -1;
        public int clientCount = 2;
        public int maxHandoffs = 2;
        public ushort port = 15000;
        public float connectTimeoutSeconds = 20f;
        public float migrationTimeoutSeconds = 45f;
        public float settleSeconds = 2f;
        public string host = "127.0.0.1";
        public string coordinationPath;
        public string resultsPath;

        public static bool TryLoad(out HostMigrationProcessArgs args, out string failure)
        {
            args = new HostMigrationProcessArgs();
            failure = null;

            if (!TryGetArgument("-hm-role", out var role))
            {
                failure = "Missing -hm-role argument.";
                return false;
            }

            switch (role)
            {
                case "host":
                    args.role = HostMigrationProcessRole.Host;
                    break;
                case "client":
                    args.role = HostMigrationProcessRole.Client;
                    break;
                default:
                    failure = $"Unknown -hm-role value '{role}'.";
                    return false;
            }

            TryGetInt("-hm-clientIndex", ref args.clientIndex);
            TryGetInt("-hm-clientCount", ref args.clientCount);
            TryGetInt("-hm-maxHandoffs", ref args.maxHandoffs);
            TryGetUShort("-hm-port", ref args.port);
            TryGetFloat("-hm-connectTimeout", ref args.connectTimeoutSeconds);
            TryGetFloat("-hm-migrationTimeout", ref args.migrationTimeoutSeconds);
            TryGetFloat("-hm-settleSeconds", ref args.settleSeconds);

            if (TryGetArgument("-hm-scenario", out var scenario))
                args.scenario = scenario;

            args.killElected = Array.IndexOf(Environment.GetCommandLineArgs(), "-hm-killElected") >= 0;
            args.simulateBrowser = Array.IndexOf(Environment.GetCommandLineArgs(), "-hm-browser") >= 0;

            if (TryGetArgument("-hm-firstLeave", out var firstLeave))
                args.firstLeave = firstLeave;

            if (TryGetArgument("-hm-secondLeave", out var secondLeave))
                args.secondLeave = secondLeave;

            if (TryGetArgument("-hm-rejoinMode", out var rejoinMode))
                args.rejoinMode = rejoinMode;

            if (TryGetArgument("-hm-host", out var host))
                args.host = host;

            TryGetArgument("-hm-coordination", out args.coordinationPath);
            TryGetArgument("-hm-results", out args.resultsPath);

            if (string.IsNullOrWhiteSpace(args.coordinationPath))
            {
                failure = "Missing -hm-coordination argument.";
                return false;
            }

            if (string.IsNullOrWhiteSpace(args.resultsPath))
            {
                failure = "Missing -hm-results argument.";
                return false;
            }

            if (args.clientCount < 1)
            {
                failure = "-hm-clientCount must be at least 1.";
                return false;
            }

            if (args.scenario != ScenarioHandoff && args.scenario != ScenarioLostHost &&
                args.scenario != ScenarioRejoin && args.scenario != ScenarioKick && args.scenario != ScenarioDrop)
            {
                failure = $"-hm-scenario must be '{ScenarioHandoff}', '{ScenarioLostHost}', '{ScenarioRejoin}', " +
                          $"'{ScenarioKick}' or '{ScenarioDrop}'.";
                return false;
            }

            if (args.scenario == ScenarioKick && args.clientCount < 2)
            {
                failure = "-hm-clientCount must be at least 2 for the kick scenario.";
                return false;
            }

            if (args.scenario == ScenarioRejoin)
            {
                if (args.rejoinMode != RejoinSameSession && args.rejoinMode != RejoinNewSession)
                {
                    failure = $"-hm-rejoinMode must be '{RejoinSameSession}' or '{RejoinNewSession}'.";
                    return false;
                }

                if (args.firstLeave != LeaveHandoff && args.firstLeave != LeaveStop)
                {
                    failure = $"-hm-firstLeave must be '{LeaveHandoff}' or '{LeaveStop}'.";
                    return false;
                }

                if (args.secondLeave != LeaveHandoff && args.secondLeave != LeaveStop &&
                    args.secondLeave != LeaveKill)
                {
                    failure = $"-hm-secondLeave must be '{LeaveHandoff}', '{LeaveStop}' or '{LeaveKill}'.";
                    return false;
                }

                return true;
            }

            if (args.maxHandoffs < 0 || args.scenario == ScenarioHandoff && args.maxHandoffs < 1)
            {
                failure = args.scenario == ScenarioHandoff
                    ? "-hm-maxHandoffs must be at least 1 for handoff scenarios."
                    : "-hm-maxHandoffs must be at least 0.";
                return false;
            }

            return true;
        }

        private static bool TryGetArgument(string name, out string value)
        {
            var args = Environment.GetCommandLineArgs();
            for (int i = 0; i < args.Length - 1; i++)
            {
                if (args[i] == name)
                {
                    value = args[i + 1];
                    return true;
                }
            }

            value = null;
            return false;
        }

        private static void TryGetInt(string name, ref int value)
        {
            if (TryGetArgument(name, out var text) && int.TryParse(text, out var parsed))
                value = parsed;
        }

        private static void TryGetUShort(string name, ref ushort value)
        {
            if (TryGetArgument(name, out var text) && ushort.TryParse(text, out var parsed))
                value = parsed;
        }

        private static void TryGetFloat(string name, ref float value)
        {
            if (TryGetArgument(name, out var text) && float.TryParse(text, out var parsed))
                value = parsed;
        }
    }
}
