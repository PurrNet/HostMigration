using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using PurrNet.HostMigration;
using PurrNet.HostMigration.Tests.PlayMode;
using PurrNet.Modules;
using PurrNet.Transports;
using UnityEditor;
using UnityEditor.Build.Reporting;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace PurrNet.HostMigration.Tests.PlayMode.Editor
{
    public static class HostMigrationPlayModeProcessTestCommand
    {
        private const string ScenePath = "Assets/Tests/PlayMode/Generated/HostMigrationProcessHarness.unity";
        private const string AdapterAssetPath = "Assets/Tests/PlayMode/Generated/HostMigrationProcessTransportAdapter.asset";
        private const string RelayAdapterAssetPath = "Assets/Tests/PlayMode/Generated/HostMigrationProcessRelayAdapter.asset";
        private const string HostMigrationRulesGuid = "b3cc9b883bf37db4c95ae5b62c48ffc7";
        private const string NetworkPrefabsPath = "Assets/Prefabs/NetworkPrefabs.asset";
        private const int DefaultClientCount = 3;
        private const int DefaultHandoffs = 2;
        private const int DefaultTimeoutSeconds = 120;
        private const string CookieScopeWarning = "uses Cookie Scope LiveWithConnection";

        public static void Run()
        {
            var resultsRoot = GetArgument("-hostMigrationProcessResults") ??
                              Path.GetFullPath("Build/hostmigration-playmode-process");
            var scenario = GetArgument("-hostMigrationProcessScenario") ??
                           HostMigrationProcessArgs.ScenarioHandoff;
            var rejoinScenario = scenario == HostMigrationProcessArgs.ScenarioRejoin;
            var transportName = GetArgument("-hostMigrationProcessTransport") ?? HostMigrationProcessArgs.TransportUdp;
            var useRelay = transportName == HostMigrationProcessArgs.TransportRelay;
            var usePeerAdapter = transportName == HostMigrationProcessArgs.TransportPeer;
            if (!useRelay && !usePeerAdapter && transportName != HostMigrationProcessArgs.TransportUdp)
                throw new ArgumentException($"Unknown -hostMigrationProcessTransport '{transportName}'.");
            if (useRelay && rejoinScenario)
                throw new ArgumentException("The rejoin scenario moves between UDP addresses and can't run over the relay.");
            if (usePeerAdapter && scenario == HostMigrationProcessArgs.ScenarioHandoff)
                throw new ArgumentException("A handoff needs a second port, and peers on one machine share one.");
            var dropScenario = scenario == HostMigrationProcessArgs.ScenarioDrop;
            if (dropScenario && !usePeerAdapter)
                throw new ArgumentException("The drop scenario needs -hostMigrationProcessTransport peer.");
            var kickScenario = scenario == HostMigrationProcessArgs.ScenarioKick;
            var clientCount = rejoinScenario ? 1 : GetIntArgument("-hostMigrationProcessClientCount", DefaultClientCount);
            var firstLeave = GetArgument("-hostMigrationProcessFirstLeave") ?? HostMigrationProcessArgs.LeaveHandoff;
            var secondLeave = GetArgument("-hostMigrationProcessSecondLeave") ?? HostMigrationProcessArgs.LeaveHandoff;
            var rejoinMode = GetArgument("-hostMigrationProcessRejoinMode") ?? HostMigrationProcessArgs.RejoinSameSession;
            var handoffs = HasArgument("-hostMigrationProcessHandoffs")
                ? GetIntArgument("-hostMigrationProcessHandoffs", DefaultHandoffs)
                : scenario == HostMigrationProcessArgs.ScenarioLostHost ? 0 : DefaultHandoffs;
            var timeoutSeconds = GetIntArgument("-hostMigrationProcessTimeout", DefaultTimeoutSeconds);
            var cookieScopeText = GetArgument("-hostMigrationProcessCookieScope");
            var cookieScope = CookieScope.LiveWithProcess;
            if (cookieScopeText != null && !Enum.TryParse(cookieScopeText, out cookieScope))
                throw new ArgumentException($"Unknown -hostMigrationProcessCookieScope '{cookieScopeText}'.");

            try
            {
                if (Directory.Exists(resultsRoot))
                    Directory.Delete(resultsRoot, true);

                Directory.CreateDirectory(resultsRoot);

                CreateHarnessScene(cookieScope, useRelay, usePeerAdapter);
                // Packet loss simulation is compiled out of release builds.
                var playerPath = BuildHarnessPlayer(resultsRoot,
                    dropScenario ? BuildOptions.Development : BuildOptions.None);
                var port = ReservePortRange(clientCount + 1);
                var coordinationPath = Path.Combine(resultsRoot, "coordination");
                Directory.CreateDirectory(coordinationPath);
                File.WriteAllText(Path.Combine(coordinationPath, "handoff-count.txt"), "0");
                File.WriteAllText(Path.Combine(coordinationPath, HostMigrationProcessArgs.RelayRoomFile),
                    $"hm-harness-{Guid.NewGuid():N}");

                var resultFiles = LaunchAndWait(
                    playerPath,
                    resultsRoot,
                    coordinationPath,
                    port,
                    clientCount,
                    handoffs,
                    scenario,
                    timeoutSeconds,
                    firstLeave,
                    secondLeave,
                    rejoinMode);

                if (rejoinScenario)
                    ValidateRejoinResults(resultFiles, firstLeave, secondLeave, rejoinMode);
                else if (kickScenario || dropScenario)
                    ValidateKickResults(resultFiles);
                else
                    ValidateResults(resultFiles, coordinationPath, handoffs, clientCount, scenario,
                        cookieScope != CookieScope.LiveWithConnection);
                ValidateBrowsers(resultFiles, useRelay, GetIntArgument("-hostMigrationProcessBrowsers", 0));
                ValidateHostReady(resultFiles);
                ValidateProcessLogs(resultsRoot, cookieScope == CookieScope.LiveWithConnection);
                UnityEngine.Debug.Log($"Host migration process PlayMode harness passed. Results: {resultsRoot}");
                EditorApplication.Exit(0);
            }
            catch (Exception e)
            {
                UnityEngine.Debug.LogError($"Host migration process PlayMode harness failed: {e}");
                EditorApplication.Exit(1);
            }
        }

        private static void CreateHarnessScene(CookieScope cookieScope, bool useRelay, bool usePeerAdapter)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(ScenePath) ?? ".");

            var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            var gameObject = new GameObject("HostMigrationProcessHarness");
            var networkManager = gameObject.AddComponent<NetworkManager>();
            var transport = gameObject.AddComponent<UDPTransport>();
            networkManager.transport = useRelay ? gameObject.AddComponent<PurrTransport>() : transport;
            networkManager.startServerFlags = StartFlags.None;
            networkManager.startClientFlags = StartFlags.None;
            networkManager.cookieScope = cookieScope;

            var networkRulesPath = AssetDatabase.GUIDToAssetPath(HostMigrationRulesGuid);
            var networkRules = LoadRequiredAsset<NetworkRules>(networkRulesPath);
            var networkPrefabs = LoadRequiredAsset<NetworkPrefabs>(NetworkPrefabsPath);
            networkManager.SetNetworkRules(networkRules);
            networkManager.SetPrefabProvider(networkPrefabs);

            var orchestrator = gameObject.AddComponent<HostMigrationOrchestrator>();
            var bootstrap = gameObject.AddComponent<HostMigrationStandaloneBootstrap>();
            // None for the peer transport: the orchestrator makes its own.
            HostMigrationTransportAdapter adapter = usePeerAdapter ? null
                : useRelay ? GetOrCreateAsset<PurrTransportRelayHostMigrationAdapter>(RelayAdapterAssetPath)
                : GetOrCreateAsset<HostMigrationProcessTransportAdapter>(AdapterAssetPath);

            orchestrator.networkManager = networkManager;
            orchestrator.transportAdapter = adapter;
            orchestrator.migrationDelaySeconds = 0.1f;
            orchestrator.hostHandoffTimeoutSeconds = useRelay ? 15f : 2f;
            bootstrap.Configure(networkManager, transport, orchestrator);

            EditorSceneManager.SaveScene(scene, ScenePath);
            AssetDatabase.Refresh();
        }

        private static T LoadRequiredAsset<T>(string path) where T : UnityEngine.Object
        {
            if (string.IsNullOrWhiteSpace(path))
                throw new FileNotFoundException($"Required asset path was empty for {typeof(T).Name}.");

            var asset = AssetDatabase.LoadAssetAtPath<T>(path);
            if (!asset)
                throw new FileNotFoundException($"Required asset '{path}' could not be loaded as {typeof(T).Name}.");

            return asset;
        }

        private static T GetOrCreateAsset<T>(string path) where T : ScriptableObject
        {
            var asset = AssetDatabase.LoadAssetAtPath<T>(path);
            if (asset)
                return asset;

            Directory.CreateDirectory(Path.GetDirectoryName(path) ?? ".");
            asset = ScriptableObject.CreateInstance<T>();
            AssetDatabase.CreateAsset(asset, path);
            AssetDatabase.SaveAssets();
            return asset;
        }

        private static string BuildHarnessPlayer(string resultsRoot, BuildOptions options)
        {
            var buildTarget = GetBuildTarget();
            var buildPath = GetPlayerPath(resultsRoot, buildTarget);
            Directory.CreateDirectory(Path.GetDirectoryName(buildPath) ?? ".");

            var report = BuildPipeline.BuildPlayer(new BuildPlayerOptions
            {
                scenes = new[] { ScenePath },
                locationPathName = buildPath,
                target = buildTarget,
                options = options
            });

            if (report.summary.result != BuildResult.Succeeded)
                throw new InvalidOperationException($"Build failed: {report.summary.result}");

            return GetExecutablePath(buildPath, buildTarget);
        }

        private static BuildTarget GetBuildTarget()
        {
            return Application.platform switch
            {
                RuntimePlatform.WindowsEditor => BuildTarget.StandaloneWindows64,
                RuntimePlatform.LinuxEditor => BuildTarget.StandaloneLinux64,
                RuntimePlatform.OSXEditor => BuildTarget.StandaloneOSX,
                _ => throw new NotSupportedException($"Unsupported editor platform: {Application.platform}")
            };
        }

        private static string GetPlayerPath(string resultsRoot, BuildTarget target)
        {
            var buildDir = Path.Combine(resultsRoot, "Player");
            return target switch
            {
                BuildTarget.StandaloneWindows64 => Path.Combine(buildDir, "HostMigrationProcessHarness.exe"),
                BuildTarget.StandaloneLinux64 => Path.Combine(buildDir, "HostMigrationProcessHarness.x86_64"),
                BuildTarget.StandaloneOSX => Path.Combine(buildDir, "HostMigrationProcessHarness.app"),
                _ => throw new NotSupportedException($"Unsupported build target: {target}")
            };
        }

        private static string GetExecutablePath(string buildPath, BuildTarget target)
        {
            if (target != BuildTarget.StandaloneOSX)
                return buildPath;

            return Path.Combine(buildPath, "Contents", "MacOS", Path.GetFileNameWithoutExtension(buildPath));
        }

        private static List<string> LaunchAndWait(string playerPath, string resultsRoot, string coordinationPath,
            ushort port, int clientCount, int handoffs, string scenario, int timeoutSeconds,
            string firstLeave, string secondLeave, string rejoinMode)
        {
            var processes = new List<Process>();
            var resultFiles = new List<string>();
            var lostHostScenario = scenario == HostMigrationProcessArgs.ScenarioLostHost;
            var hostKilled = false;

            try
            {
                var hostResult = Path.Combine(resultsRoot, "host.json");
                if (!lostHostScenario)
                    resultFiles.Add(hostResult);

                processes.Add(StartProcess(playerPath, resultsRoot, "host", -1, hostResult,
                    coordinationPath, port, clientCount, handoffs, scenario, timeoutSeconds, firstLeave, secondLeave, rejoinMode));
                WaitForHostListening(coordinationPath, processes[0]);

                for (int i = 0; i < clientCount; i++)
                {
                    var result = Path.Combine(resultsRoot, $"client-{i}.json");
                    resultFiles.Add(result);
                    processes.Add(StartProcess(playerPath, resultsRoot, "client", i, result,
                        coordinationPath, port, clientCount, handoffs, scenario, timeoutSeconds, firstLeave, secondLeave, rejoinMode));
                }

                var deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
                if (lostHostScenario)
                {
                    WaitForReadyFiles(coordinationPath, processes, clientCount, deadline);
                    TryKill(processes[0]);
                    hostKilled = true;
                }

                while (DateTime.UtcNow < deadline)
                {
                    var allExited = true;
                    for (int i = 0; i < processes.Count; i++)
                    {
                        if (!processes[i].HasExited)
                        {
                            allExited = false;
                            break;
                        }
                    }

                    if (allExited)
                        break;

                    System.Threading.Thread.Sleep(250);
                }

                var timedOut = false;
                for (int i = 0; i < processes.Count; i++)
                {
                    if (!processes[i].HasExited)
                    {
                        timedOut = true;
                        TryKill(processes[i]);
                    }
                }

                if (timedOut)
                    throw new TimeoutException($"Process harness timed out after {timeoutSeconds}s. Logs: {resultsRoot}");

                var electedDied = Path.Combine(coordinationPath, HostMigrationProcessArgs.ElectedDiedFile);
                var diedClient = File.Exists(electedDied) ? int.Parse(File.ReadAllText(electedDied)) : -1;
                if (diedClient >= 0)
                    resultFiles.Remove(Path.Combine(resultsRoot, $"client-{diedClient}.json"));

                for (int i = 0; i < processes.Count; i++)
                {
                    if (lostHostScenario && hostKilled && i == 0)
                        continue;

                    if (diedClient >= 0 && i == diedClient + 1)
                        continue;

                    // In the rejoin scenario the second leaver kills its own process: Q (client 0) in
                    // same-session, P (host) in new-session.
                    var killedIndex = rejoinMode == HostMigrationProcessArgs.RejoinNewSession ? 0 : 1;
                    if (scenario == HostMigrationProcessArgs.ScenarioRejoin &&
                        secondLeave == HostMigrationProcessArgs.LeaveKill && i == killedIndex)
                        continue;

                    if (processes[i].ExitCode != 0)
                        throw new InvalidOperationException(
                            $"Process {i} exited with code {processes[i].ExitCode}. Logs: {resultsRoot}");
                }

                return resultFiles;
            }
            finally
            {
                for (int i = 0; i < processes.Count; i++)
                    processes[i].Dispose();
            }
        }

        private static Process StartProcess(string playerPath, string resultsRoot, string role, int clientIndex,
            string resultPath, string coordinationPath, ushort port, int clientCount, int handoffs,
            string scenario, int timeoutSeconds, string firstLeave, string secondLeave,
            string rejoinMode)
        {
            var name = clientIndex < 0 ? role : $"{role}-{clientIndex}";
            var logPath = Path.Combine(resultsRoot, $"{name}.log");
            var processMigrationTimeout = Math.Max(10, timeoutSeconds - 5);
            var processConnectTimeout = Math.Max(10, Math.Min(60, timeoutSeconds / 2));
            var args =
                $"-batchmode -nographics -logFile \"{logPath}\" " +
                $"-hm-scenario {scenario} -hm-firstLeave {firstLeave} -hm-secondLeave {secondLeave} -hm-rejoinMode {rejoinMode} " +
                $"-hm-role {role} -hm-clientIndex {clientIndex} -hm-clientCount {clientCount} " +
                $"-hm-maxHandoffs {handoffs} -hm-port {port} -hm-host 127.0.0.1 " +
                $"-hm-connectTimeout {processConnectTimeout} -hm-migrationTimeout {processMigrationTimeout} -hm-settleSeconds 1 " +
                $"-hm-coordination \"{coordinationPath}\" -hm-results \"{resultPath}\"" +
                (HasArgument("-hostMigrationProcessKillElected") ? " -hm-killElected" : "") +
                (clientIndex >= 0 && clientIndex < GetIntArgument("-hostMigrationProcessBrowsers", 0)
                    ? " -hm-browser"
                    : "");

            return Process.Start(new ProcessStartInfo
            {
                FileName = playerPath,
                Arguments = args,
                UseShellExecute = false,
                CreateNoWindow = true
            });
        }

        // A client that joins a relay room before the host has opened it is refused.
        private static void WaitForHostListening(string coordinationPath, Process host)
        {
            var path = Path.Combine(coordinationPath, HostMigrationProcessArgs.HostListeningFile);
            var deadline = DateTime.UtcNow.AddSeconds(60);
            while (!File.Exists(path))
            {
                if (host.HasExited)
                    throw new InvalidOperationException("The host process exited before it was listening.");
                if (DateTime.UtcNow > deadline)
                    throw new TimeoutException("Timed out waiting for the host process to listen.");
                System.Threading.Thread.Sleep(100);
            }
        }

        private static void WaitForReadyFiles(string coordinationPath, List<Process> processes,
            int clientCount, DateTime deadline)
        {
            while (DateTime.UtcNow < deadline)
            {
                for (int i = 0; i < processes.Count; i++)
                {
                    if (processes[i].HasExited)
                        throw new InvalidOperationException(
                            $"Process {i} exited before the lost-host scenario was ready.");
                }

                if (ReadyFilesExist(coordinationPath, clientCount))
                    return;

                System.Threading.Thread.Sleep(100);
            }

            throw new TimeoutException("Timed out waiting for lost-host process readiness files.");
        }

        private static bool ReadyFilesExist(string coordinationPath, int clientCount)
        {
            if (!File.Exists(Path.Combine(coordinationPath, "ready-host")))
                return false;

            for (int i = 0; i < clientCount; i++)
            {
                if (!File.Exists(Path.Combine(coordinationPath, $"ready-client-{i}")))
                    return false;
            }

            return true;
        }

        private static void ValidateResults(List<string> resultFiles, string coordinationPath,
            int expectedHandoffs, int clientCount, string scenario, bool keepsPlayerIds)
        {
            var results = new List<HostMigrationProcessResult>();
            for (int i = 0; i < resultFiles.Count; i++)
            {
                if (!File.Exists(resultFiles[i]))
                    throw new FileNotFoundException($"Missing process result file: {resultFiles[i]}");

                var result = JsonUtility.FromJson<HostMigrationProcessResult>(File.ReadAllText(resultFiles[i]));
                results.Add(result);
                if (result == null || !result.success)
                    throw new InvalidOperationException($"Process result failed in {resultFiles[i]}: {result?.message}");

                if ((result.isServer || result.isClient) && string.Equals(result.localPlayer, "<none>", StringComparison.Ordinal))
                    throw new InvalidOperationException(
                        $"Process result stayed active without a ready local player in {resultFiles[i]}: {result.message}");
            }

            var finalCountPath = Path.Combine(coordinationPath, "handoff-count.txt");
            var finalHandoffs = File.Exists(finalCountPath) &&
                                int.TryParse(File.ReadAllText(finalCountPath), out var parsed)
                ? parsed
                : 0;

            if (scenario == HostMigrationProcessArgs.ScenarioHandoff && finalHandoffs != expectedHandoffs)
                throw new InvalidOperationException($"Expected {expectedHandoffs} handoffs, observed {finalHandoffs}.");

            var handoffSources = 0;
            var promotedHosts = 0;
            var transfers = 0;
            var finalHosts = 0;

            for (int i = 0; i < results.Count; i++)
            {
                if (results[i].handoffsStarted > 0)
                    handoffSources++;
                if (results[i].promotions > 0)
                    promotedHosts++;
                if (results[i].transfers > 0)
                    transfers++;
                if (results[i].isServer && results[i].isClient)
                    finalHosts++;
            }

            if (scenario == HostMigrationProcessArgs.ScenarioHandoff)
            {
                if (handoffSources != expectedHandoffs)
                    throw new InvalidOperationException($"Expected {expectedHandoffs} handoff source processes, observed {handoffSources}.");

                if (promotedHosts != expectedHandoffs)
                    throw new InvalidOperationException($"Expected {expectedHandoffs} promoted host processes, observed {promotedHosts}.");

                if (transfers < 1)
                    throw new InvalidOperationException("Expected at least one transfer client process.");
            }
            else
            {
                if (handoffSources != 0)
                    throw new InvalidOperationException($"Expected no clean handoff source processes, observed {handoffSources}.");

                if (promotedHosts != 1)
                    throw new InvalidOperationException($"Expected one promoted host process after lost host, observed {promotedHosts}.");

                if (transfers < clientCount - 1)
                    throw new InvalidOperationException(
                        $"Expected at least {clientCount - 1} transfer client processes after lost host, observed {transfers}.");
            }

            if (finalHosts != 1)
                throw new InvalidOperationException($"Expected one final active host, observed {finalHosts}.");

            ValidateSurvivorsAgree(results, keepsPlayerIds);
        }

        // Everyone still in the match names the same host and session, the host is that player, and with cookies
        // that outlive the connection everyone kept the PlayerID it joined with.
        private static void ValidateSurvivorsAgree(List<HostMigrationProcessResult> results, bool keepsPlayerIds)
        {
            string host = null;
            string session = null;
            for (int i = 0; i < results.Count; i++)
            {
                var result = results[i];
                if (!result.isServer && !result.isClient)
                    continue;

                var name = $"{result.role} {result.clientIndex}";
                host ??= result.hostPlayer;
                session ??= result.sessionId;
                if (result.hostPlayer != host || result.sessionId != session)
                    throw new InvalidOperationException(
                        $"{name} names host {result.hostPlayer} in session '{result.sessionId}', another survivor " +
                        $"names host {host} in session '{session}'.");

                if (result.isServer && result.localPlayer != result.hostPlayer)
                    throw new InvalidOperationException(
                        $"{name} hosts as {result.localPlayer}, but the survivors name {result.hostPlayer} as host.");

                if (keepsPlayerIds && result.localPlayer != result.firstLocalPlayer)
                    throw new InvalidOperationException(
                        $"{name} joined as {result.firstLocalPlayer} and came back as {result.localPlayer}.");
            }

            if (host == null || host == "<none>" || string.IsNullOrEmpty(session))
                throw new InvalidOperationException($"The survivors know no host ({host}) or session ('{session}').");
        }

        // -hostMigrationProcessBrowsers n: clients 0 to n-1 behave as browser (WebGL) builds. Without the relay they
        // must never host and must still end up in the match; with it, a browser player must have hosted.
        private static void ValidateBrowsers(List<string> resultFiles, bool useRelay, int browsers)
        {
            if (browsers <= 0)
                return;

            var browserPromotions = 0;
            var browserResults = 0;
            for (int i = 0; i < resultFiles.Count; i++)
            {
                if (!File.Exists(resultFiles[i]))
                    continue;

                var result = ReadResult(resultFiles[i]);
                if (!result.simulatedBrowser)
                    continue;

                browserResults++;
                browserPromotions += result.promotions;
                var name = Path.GetFileNameWithoutExtension(resultFiles[i]);
                if (!useRelay && result.promotions > 0)
                    throw new InvalidOperationException(
                        $"{name} is a browser player and hosted without the relay: {result.message}");
                // A player that handed the host off leaves the match.
                if (!result.isClient && result.handoffsStarted == 0)
                    throw new InvalidOperationException($"{name} (browser) is no longer in the match: {result.message}");
            }

            if (browserResults == 0)
                throw new InvalidOperationException("No process ran as a browser player.");

            if (useRelay && browserPromotions == 0)
                throw new InvalidOperationException("No browser player hosted through the relay.");

            UnityEngine.Debug.Log($"Browser players: {browserResults}, hosted {browserPromotions} time(s) " +
                                  (useRelay ? "through the relay." : "(none: no relay)."));
        }

        // Every process passed its own checks; nobody migrated and the host is the only host.
        private static void ValidateKickResults(List<string> resultFiles)
        {
            for (int i = 0; i < resultFiles.Count; i++)
            {
                var result = ReadResult(resultFiles[i]);
                var name = Path.GetFileNameWithoutExtension(resultFiles[i]);
                if (!result.success)
                    throw new InvalidOperationException($"{name} failed: {result.message}");
                if (result.plansSelected != 0 || result.promotions != 0 || result.transfers != 0)
                    throw new InvalidOperationException($"{name} migrated after a kick: {result.message}");
                UnityEngine.Debug.Log($"Kick scenario {name}: {result.message}");
            }

            var host = ReadResult(resultFiles[0]);
            if (!(host.isServer && host.isClient))
                throw new InvalidOperationException($"The host stopped hosting: {host.message}");
        }

        private static void ValidateRejoinResults(List<string> resultFiles, string firstLeave, string secondLeave,
            string rejoinMode)
        {
            // resultFiles[0] is P (first host), resultFiles[1] is Q (promoted when P left).
            var p = ReadResult(resultFiles[0]);
            var q = ReadResult(resultFiles[1]);
            var newSession = rejoinMode == HostMigrationProcessArgs.RejoinNewSession;
            var survivor = newSession ? q : p;
            var survivorName = newSession ? "Q" : "P";

            if (!p.success)
                throw new InvalidOperationException($"P failed: {p.message}");
            if (!q.success)
                throw new InvalidOperationException($"Q failed: {q.message}");
            if (q.promotions < 1)
                throw new InvalidOperationException($"Q was never promoted after P left ({firstLeave}).");

            var expectedSurvivorPromotions = newSession ? 2 : 1;
            if (survivor.promotions < expectedSurvivorPromotions || !(survivor.isServer && survivor.isClient))
                throw new InvalidOperationException(
                    $"{survivorName} (a former host) was not promoted when the later host left ({secondLeave}): " +
                    survivor.message);

            UnityEngine.Debug.Log($"Rejoin scenario {rejoinMode} ({firstLeave}/{secondLeave}): " +
                                  $"P plans={p.plansSelected} promotions={p.promotions}; " +
                                  $"Q plans={q.plansSelected} promotions={q.promotions}.");
        }

        // The harness rules migrate as host, so every promotion must raise migrationHostReady exactly once, only
        // after the promoted peer is host again with its local PlayerID, and never for a transfer.
        private static void ValidateHostReady(List<string> resultFiles)
        {
            for (int i = 0; i < resultFiles.Count; i++)
            {
                var result = ReadResult(resultFiles[i]);
                var name = Path.GetFileNameWithoutExtension(resultFiles[i]);
                if (result.hostReady != result.promotions)
                    throw new InvalidOperationException(
                        $"{name}: migrationHostReady raised {result.hostReady} times for {result.promotions} promotions " +
                        $"(transfers={result.transfers}, completed={result.migrationsCompleted}).");
                if (result.hostReadyWhileNotHost != 0)
                    throw new InvalidOperationException(
                        $"{name}: migrationHostReady raised {result.hostReadyWhileNotHost} times before the peer was " +
                        "host with a local PlayerID.");

                UnityEngine.Debug.Log($"HostReady {name}: promotions={result.promotions}, transfers={result.transfers}, " +
                                      $"completed={result.migrationsCompleted}, hostReady={result.hostReady}, " +
                                      $"promotedCompletedBeforeHost={result.promotedCompletedBeforeHost}.");
            }
        }

        private static HostMigrationProcessResult ReadResult(string path)
        {
            if (!File.Exists(path))
                throw new FileNotFoundException($"Missing process result file: {path}");

            return JsonUtility.FromJson<HostMigrationProcessResult>(File.ReadAllText(path)) ??
                   throw new InvalidOperationException($"Unreadable process result file: {path}");
        }

        // With LiveWithConnection cookies each process must log the cookie-scope warning exactly once (and no
        // other warning); with any other scope it must never appear.
        private static void ValidateProcessLogs(string resultsRoot, bool expectCookieWarning)
        {
            var logFiles = Directory.GetFiles(resultsRoot, "*.log", SearchOption.TopDirectoryOnly);
            for (int i = 0; i < logFiles.Length; i++)
            {
                var lines = File.ReadAllLines(logFiles[i]);
                var cookieWarnings = 0;
                for (int lineIndex = 0; lineIndex < lines.Length; lineIndex++)
                {
                    var line = lines[lineIndex];
                    if (line.IndexOf(CookieScopeWarning, StringComparison.Ordinal) >= 0)
                    {
                        cookieWarnings++;
                        if (expectCookieWarning)
                            continue;
                    }

                    if (!IsDisallowedProcessLogLine(line))
                        continue;

                    throw new InvalidOperationException(
                        $"Process log contains a warning/error in {logFiles[i]}:{lineIndex + 1}: {line}");
                }

                var expected = expectCookieWarning ? 1 : 0;
                if (cookieWarnings != expected)
                    throw new InvalidOperationException(
                        $"Expected {expected} cookie-scope warning(s) in {logFiles[i]}, found {cookieWarnings}.");
                if (expectCookieWarning)
                    UnityEngine.Debug.Log($"Cookie-scope warning logged once in {Path.GetFileName(logFiles[i])}.");
            }
        }

        private static bool IsDisallowedProcessLogLine(string line)
        {
            if (string.IsNullOrWhiteSpace(line))
                return false;

            return line.IndexOf("Exception", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   line.IndexOf("Error", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   line.IndexOf("Warning", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   line.IndexOf("failed", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   line.IndexOf("timeout", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   line.IndexOf("Unexpected packet", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   line.IndexOf("Cannot promote", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   line.IndexOf("Ignoring duplicate", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   line.IndexOf("Bind exception", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static ushort ReservePortRange(int portCount)
        {
            const int attempts = 100;
            const int minBasePort = 12000;
            const int maxBasePort = 24000;
            var random = new System.Random();

            for (int attempt = 0; attempt < attempts; attempt++)
            {
                var basePort = random.Next(minBasePort, maxBasePort - portCount);

                var reservations = new List<UdpClient>();
                try
                {
                    for (int offset = 0; offset < portCount; offset++)
                    {
                        reservations.Add(new UdpClient(new IPEndPoint(IPAddress.Loopback, basePort + offset)));
                    }

                    return (ushort)basePort;
                }
                catch (SocketException)
                {
                }
                finally
                {
                    for (int i = 0; i < reservations.Count; i++)
                        reservations[i].Close();
                }
            }

            throw new InvalidOperationException($"Could not reserve {portCount} adjacent UDP ports.");
        }

        private static void TryKill(Process process)
        {
            try
            {
                process.Kill();
            }
            catch
            {
            }
        }

        private static string GetArgument(string name)
        {
            var args = Environment.GetCommandLineArgs();
            for (int i = 0; i < args.Length - 1; i++)
            {
                if (args[i] == name)
                    return args[i + 1];
            }

            return null;
        }

        private static int GetIntArgument(string name, int fallback)
        {
            return GetArgument(name) is { } text && int.TryParse(text, out var parsed) ? parsed : fallback;
        }

        private static bool HasArgument(string name)
        {
            var args = Environment.GetCommandLineArgs();
            for (int i = 0; i < args.Length; i++)
            {
                if (args[i] == name)
                    return true;
            }

            return false;
        }
    }
}
