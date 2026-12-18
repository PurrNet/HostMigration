using System;
using System.Collections;
using System.IO;
using System.Text;
using PurrNet.HostMigration;
using PurrNet.Transports;
using UnityEngine;

namespace PurrNet.HostMigration.Tests.PlayMode
{
    public sealed class HostMigrationStandaloneBootstrap : MonoBehaviour
    {
        [SerializeField] private NetworkManager _networkManager;
        [SerializeField] private UDPTransport _transport;
        [SerializeField] private HostMigrationOrchestrator _orchestrator;

        private HostMigrationProcessArgs _args;
        private string _failure;
        private int _plansSelected;
        private int _promotions;
        private string _firstLocalPlayer;
        private int _transfers;
        private int _handoffsStarted;
        private int _migrationsCompleted;
        private int _promotedCompletedBeforeHost;
        private int _hostReady;
        private int _hostReadyWhileNotHost;
        private bool _claimedHandoff;
        private bool _successMarked;
        private float _lastMigrationActivityAt;
        private const float ClaimSettleSeconds = 1f;

        private string countPath => Path.Combine(_args.coordinationPath, "handoff-count.txt");

        private float _nextHeartbeatAt;

        private void Update()
        {
            if (_args == null || Time.realtimeSinceStartup < _nextHeartbeatAt)
                return;

            _nextHeartbeatAt = Time.realtimeSinceStartup + 1f;
            Debug.Log($"[HM Heartbeat] t={Time.realtimeSinceStartup:0.0} " +
                      $"pid={System.Diagnostics.Process.GetCurrentProcess().Id} " +
                      $"port={(_transport ? _transport.serverPort : 0)} " +
                      $"cleaning={DescribeCleaning()} " +
                      $"serverTick={DescribeTick(true)} clientTick={DescribeTick(false)} {DescribeState()}");
        }

        private string DescribeCleaning()
        {
            if (!_networkManager)
                return "<none>";

            var type = typeof(NetworkManager);
            const System.Reflection.BindingFlags flags =
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
            var cleaningClient = type.GetField("_isCleaningClient", flags)?.GetValue(_networkManager);
            var cleaningServer = type.GetField("_isCleaningServer", flags)?.GetValue(_networkManager);
            return $"{cleaningClient}/{cleaningServer}";
        }

        private string DescribeTick(bool asServer)
        {
            if (!_networkManager ||
                !_networkManager.TryGetModule(out PurrNet.Modules.TickManager tick, asServer))
                return "<none>";
            return tick.localTick.ToString();
        }

        internal void Configure(NetworkManager networkManager, UDPTransport transport,
            HostMigrationOrchestrator orchestrator)
        {
            _networkManager = networkManager;
            _transport = transport;
            _orchestrator = orchestrator;
        }

        private void Awake()
        {
            if (!_networkManager)
                _networkManager = GetComponent<NetworkManager>();
            if (!_transport)
                _transport = GetComponent<UDPTransport>();
            if (!_orchestrator)
                _orchestrator = GetComponent<HostMigrationOrchestrator>();

            if (_networkManager)
            {
                _networkManager.startServerFlags = StartFlags.None;
                _networkManager.startClientFlags = StartFlags.None;
            }
        }

        private void Start()
        {
            if (!HostMigrationProcessArgs.TryLoad(out _args, out var failure))
            {
                FailAndQuit(failure);
                return;
            }

            if (!_networkManager || !_transport || !_orchestrator)
            {
                FailAndQuit("Host migration process harness scene is missing required components.");
                return;
            }

            Directory.CreateDirectory(_args.coordinationPath);
            Directory.CreateDirectory(Path.GetDirectoryName(_args.resultsPath) ?? ".");

            // A browser build: it can host only through the relay.
            _orchestrator.simulateBrowserForTests = _args.simulateBrowser;
            Debug.Log($"[HM Process] browser={_args.simulateBrowser}, canHost={_orchestrator.canHost}");

            ConfigureTransport();
            SubscribeOrchestrator();
            StartCoroutine(_args.scenario == HostMigrationProcessArgs.ScenarioRejoin ? RunRejoin() :
                _args.scenario == HostMigrationProcessArgs.ScenarioKick ? RunKick() :
                _args.scenario == HostMigrationProcessArgs.ScenarioDrop ? RunDrop() : Run());
        }

        private void ConfigureTransport()
        {
            if (_networkManager.transport is PurrTransport relay)
            {
                relay.roomName = File.ReadAllText(Path.Combine(_args.coordinationPath,
                    HostMigrationProcessArgs.RelayRoomFile)).Trim();
                return;
            }

            _transport.serverPort = _args.port;
            _transport.address = _args.host;
            _transport.maxConnections = Mathf.Max(_transport.maxConnections, _args.clientCount + 8);
        }

        private void SubscribeOrchestrator()
        {
            _networkManager.onClientConnectionState += state =>
                Debug.Log($"[HM Process] clientState={state}: {DescribeState()}");
            _networkManager.onServerConnectionState += state =>
            {
                Debug.Log($"[HM Process] serverState={state}: {DescribeState()}");
                if (_args.role == HostMigrationProcessRole.Host && state == ConnectionState.Connected)
                    WriteCoordinationFile(HostMigrationProcessArgs.HostListeningFile, DescribeState());
            };
            _networkManager.onLocalPlayerReceivedID += player =>
            {
                _firstLocalPlayer ??= player.ToString();
                Debug.Log($"[HM Process] localPlayer={player}: {DescribeState()}");
            };
            _networkManager.onPlayerJoined += (player, isReconnect, asServer) =>
            {
                _lastMigrationActivityAt = Time.realtimeSinceStartup;
                Debug.Log($"[HM Process] playerJoined={player}, reconnect={isReconnect}, asServer={asServer}: {DescribeState()}");
            };
            _orchestrator.migrationPlayerReady += player =>
                _lastMigrationActivityAt = Time.realtimeSinceStartup;
            _networkManager.onPlayerLeft += (player, asServer) =>
                Debug.Log($"[HM Process] playerLeft={player}, asServer={asServer}: {DescribeState()}");
            _orchestrator.planSelected += plan =>
            {
                _plansSelected++;
                Debug.Log($"[HM Process] plan {_plansSelected}: decision={plan.decision}, local={plan.localPlayer}, promoted={plan.promotedPlayer}, target={plan.target}, {DescribeState()}");
            };
            _orchestrator.beforePromote += plan =>
            {
                _promotions++;
                Debug.Log($"[HM Process] promote {_promotions}: promoted={plan.promotedPlayer}, {DescribeState()}");

                var died = Path.Combine(_args.coordinationPath, HostMigrationProcessArgs.ElectedDiedFile);
                if (_args.killElected && !File.Exists(died))
                {
                    File.WriteAllText(died, _args.clientIndex.ToString());
                    System.Diagnostics.Process.GetCurrentProcess().Kill();
                }
            };
            _orchestrator.beforeTransfer += plan =>
            {
                _transfers++;
                Debug.Log($"[HM Process] transfer {_transfers}: promoted={plan.promotedPlayer}, target={plan.target}, {DescribeState()}");
            };
            _orchestrator.migrationCompleted += plan =>
            {
                _migrationsCompleted++;
                if (plan.shouldPromote && !_networkManager.isHost)
                    _promotedCompletedBeforeHost++;
                Debug.Log($"[HM Process] completed {_migrationsCompleted}: decision={plan.decision}, " +
                          $"isHost={_networkManager.isHost}, {DescribeState()}");
            };
            _orchestrator.migrationHostReady += plan =>
            {
                _hostReady++;
                // "Fully back as host": isHost and a local PlayerID, so localPlayer is usable.
                if (!_networkManager.isHost || !_networkManager.isLocalPlayerReady)
                    _hostReadyWhileNotHost++;
                Debug.Log($"[HM Process] hostReady {_hostReady}: decision={plan.decision}, promoted={plan.promotedPlayer}, " +
                          $"isHost={_networkManager.isHost}, {DescribeState()}");
            };
            _orchestrator.migrationFailed += reason =>
            {
                Debug.Log($"[HM Process] migrationFailed={reason}: {DescribeState()}");
                _failure = reason;
            };
        }

        private IEnumerator Run()
        {
            if (_args.role == HostMigrationProcessRole.Host)
            {
                _networkManager.StartServer();
                _networkManager.StartClient();
            }
            else
            {
                _networkManager.StartClient();
            }

            yield return WaitUntil(InitialReady, _args.connectTimeoutSeconds,
                () => $"Connection timeout: {DescribeState()}");

            if (!string.IsNullOrWhiteSpace(_failure))
            {
                Finish(false, _failure);
                yield break;
            }

            WriteReadyFile();

            var startedAt = Time.realtimeSinceStartup;
            var stableSince = -1f;

            while (Time.realtimeSinceStartup - startedAt < _args.migrationTimeoutSeconds)
            {
                if (!string.IsNullOrWhiteSpace(_failure))
                {
                    Finish(false, _failure);
                    yield break;
                }

                var handoffCount = ReadHandoffCount();
                if (ShouldClaimHandoff(handoffCount) && TryClaimNextHandoff(out var ordinal))
                {
                    _claimedHandoff = true;
                    _handoffsStarted++;
                    Debug.Log($"Host migration process starting handoff {ordinal}: {DescribeState()}");
                    _orchestrator.BeginHostHandoff();
                    stableSince = -1f;
                }

                if (IsFinished())
                {
                    if (stableSince < 0f)
                        stableSince = Time.realtimeSinceStartup;

                    if (Time.realtimeSinceStartup - stableSince >= _args.settleSeconds)
                    {
                        if (!_successMarked)
                            WriteSuccessFile();

                        if (!CanFinishScenario())
                            continue;

                        Finish(true, $"Completed process scenario: {DescribeState()}");
                        yield break;
                    }
                }
                else
                {
                    stableSince = -1f;
                }

                yield return null;
            }

            Finish(false, $"Migration timeout: {DescribeState()}");
        }

        private const string KickDoneFile = "kick-done";
        private const float KickSettleSeconds = 3f;
        private bool _clientDisconnected;
        private ClientDisconnectInfo _clientDisconnectInfo;

        // The host kicks client 0. Client 0 must be told it was kicked and must not migrate; the host and the other
        // clients must carry on in the same session with nobody migrating.
        private IEnumerator RunKick()
        {
            _networkManager.onClientDisconnected += info =>
            {
                _clientDisconnected = true;
                _clientDisconnectInfo = info;
                Debug.Log($"[HM Kick] clientDisconnected reason={info.reason}, local={info.wasLocalRequest}, " +
                          $"kicked={info.wasKicked}: {DescribeState()}");
            };

            if (_args.role == HostMigrationProcessRole.Host)
            {
                _networkManager.StartServer();
                _networkManager.StartClient();
            }
            else
            {
                _networkManager.StartClient();
            }

            yield return WaitUntil(Connected, _args.connectTimeoutSeconds,
                () => $"Connection timeout: {DescribeState()}");
            if (!string.IsNullOrWhiteSpace(_failure))
            {
                Finish(false, _failure);
                yield break;
            }

            WriteReadyFile();

            if (_args.role == HostMigrationProcessRole.Host)
                yield return KickAsHost();
            else if (_args.clientIndex == 0)
                yield return BeKicked();
            else
                yield return WatchKick();
        }

        private IEnumerator KickAsHost()
        {
            yield return WaitUntil(() => AllClientsReady() && _networkManager.playerCount >= _args.clientCount + 1,
                _args.connectTimeoutSeconds, () => $"Not every client joined: {DescribeState()}");
            if (!string.IsNullOrWhiteSpace(_failure))
            {
                Finish(false, _failure);
                yield break;
            }

            var kicked = ReadClientPlayer(0);
            if (!kicked.HasValue)
            {
                Finish(false, $"Could not read client 0's PlayerID: {DescribeState()}");
                yield break;
            }

            Debug.Log($"[HM Kick] kicking {kicked.Value}: {DescribeState()}");
            _networkManager.playerModule.KickPlayer(kicked.Value);

            yield return new WaitForSecondsRealtime(KickSettleSeconds);

            if (!IsActiveHost() || _networkManager.playerCount != _args.clientCount || _plansSelected != 0)
            {
                Finish(false, $"The host did not carry on after the kick: {DescribeState()}");
                yield break;
            }

            WriteCoordinationFile(KickDoneFile, DescribeState());
            Finish(true, $"Kicked {kicked.Value} and kept hosting: {DescribeState()}");
        }

        private IEnumerator BeKicked()
        {
            yield return WaitUntil(() => _clientDisconnected, _args.migrationTimeoutSeconds,
                () => $"Never disconnected by the kick: {DescribeState()}");
            if (!string.IsNullOrWhiteSpace(_failure))
            {
                Finish(false, _failure);
                yield break;
            }

            if (!_clientDisconnectInfo.wasKicked || _clientDisconnectInfo.wasLocalRequest)
            {
                Finish(false, $"The disconnect was not reported as a kick (local={_clientDisconnectInfo.wasLocalRequest}, " +
                              $"kicked={_clientDisconnectInfo.wasKicked}): {DescribeState()}");
                yield break;
            }

            yield return new WaitForSecondsRealtime(KickSettleSeconds);

            if (_plansSelected != 0 || _promotions != 0 || _orchestrator.isMigrating || !IsOffline())
            {
                Finish(false, $"The kicked client tried to migrate: {DescribeState()}");
                yield break;
            }

            Finish(true, $"Kicked: left without migrating: {DescribeState()}");
        }

        private IEnumerator WatchKick()
        {
            var donePath = Path.Combine(_args.coordinationPath, KickDoneFile);
            yield return WaitUntil(() => File.Exists(donePath), _args.migrationTimeoutSeconds,
                () => $"The host never finished the kick: {DescribeState()}");
            if (!string.IsNullOrWhiteSpace(_failure))
            {
                Finish(false, _failure);
                yield break;
            }

            if (_clientDisconnected || !Connected() || _plansSelected != 0 ||
                _networkManager.playerCount != _args.clientCount)
            {
                Finish(false, $"Another client's kick disturbed this one: {DescribeState()}");
                yield break;
            }

            Finish(true, $"Stayed in the session through another client's kick: {DescribeState()}");
        }

        private const string DropDoneFile = "drop-done";

        private IEnumerator RunDrop()
        {
            _networkManager.onClientDisconnected += _ =>
            {
                _clientDisconnected = true;
                Debug.Log($"[HM Drop] clientDisconnected: {DescribeState()}");
            };

            if (_args.role == HostMigrationProcessRole.Host)
                _networkManager.StartServer();
            _networkManager.StartClient();

            yield return WaitUntil(Connected, _args.connectTimeoutSeconds,
                () => $"Connection timeout: {DescribeState()}");
            if (!string.IsNullOrWhiteSpace(_failure)) { Finish(false, _failure); yield break; }

            WriteReadyFile();
            yield return WaitUntil(() => AllClientsReady() && _networkManager.playerCount == _args.clientCount + 1,
                _args.connectTimeoutSeconds, () => $"Not every client joined: {DescribeState()}");
            if (!string.IsNullOrWhiteSpace(_failure)) { Finish(false, _failure); yield break; }

            var player = _networkManager.localPlayer;
            if (_args.role == HostMigrationProcessRole.Client && IsFirstClient(player))
            {
                // Long enough for the host's migration data to have arrived.
                yield return new WaitForSecondsRealtime(KickSettleSeconds);
                SimulateNoConnection(true);
                yield return WaitUntil(() => _clientDisconnected, _args.migrationTimeoutSeconds,
                    () => $"The connection never dropped: {DescribeState()}");
                SimulateNoConnection(false);
                yield return WaitUntil(() => Connected() && !_orchestrator.isMigrating, _args.migrationTimeoutSeconds,
                    () => $"Never got back to the host: {DescribeState()}");
                yield return new WaitForSecondsRealtime(KickSettleSeconds);
                WriteCoordinationFile(DropDoneFile, DescribeState());
            }
            else
            {
                var donePath = Path.Combine(_args.coordinationPath, DropDoneFile);
                yield return WaitUntil(() => File.Exists(donePath), _args.migrationTimeoutSeconds,
                    () => $"The dropped client never finished: {DescribeState()}");
            }

            if (!string.IsNullOrWhiteSpace(_failure)) { Finish(false, _failure); yield break; }

            var isHost = _args.role == HostMigrationProcessRole.Host;
            if (_plansSelected != 0 || _networkManager.isServer != isHost || !Connected() ||
                _networkManager.localPlayer != player || _networkManager.playerCount != _args.clientCount + 1)
            {
                Finish(false, $"One client's lost connection changed the session: {DescribeState()}");
                yield break;
            }

            // The host leaves last, or its exit would be a real host loss.
            if (isHost)
                yield return new WaitForSecondsRealtime(KickSettleSeconds);
            Finish(true, $"Still in the same session: {DescribeState()}");
        }

        private bool IsFirstClient(PlayerID player)
        {
            for (int i = 0; i < _args.clientCount; i++)
            {
                var other = ReadClientPlayer(i);
                if (!other.HasValue || other.Value.id.value < player.id.value)
                    return false;
            }

            return true;
        }

        private void SimulateNoConnection(bool enabled)
        {
            var simulation = NetworkSimulation.@default;
            simulation.includeInBuild = true;
            simulation.simulatePacketLoss = enabled;
            simulation.packetLossChance = 100;
            _transport.networkSimulation = simulation;
        }

        private bool AllClientsReady()
        {
            for (int i = 0; i < _args.clientCount; i++)
            {
                if (!File.Exists(Path.Combine(_args.coordinationPath, $"ready-client-{i}")))
                    return false;
            }

            return true;
        }

        private PlayerID? ReadClientPlayer(int clientIndex)
        {
            var path = Path.Combine(_args.coordinationPath, $"player-client-{clientIndex}");
            if (!File.Exists(path) || !ulong.TryParse(File.ReadAllText(path).Trim(), out var id))
                return null;

            for (int i = 0; i < _networkManager.players.Count; i++)
            {
                if (_networkManager.players[i].id.value == id)
                    return _networkManager.players[i];
            }

            return null;
        }

        private const string RejoinEndpointFile = "rejoin-endpoint";
        private const string RejoinedFile = "rejoined";
        private const string SessionEndedFile = "session1-ended";
        private const string NewSessionHostingFile = "new-session-hosting";
        private const float RejoinOfflineGraceSeconds = 1f;

        // Spyboticer's Bug 2 (a former host never migrates on a later host loss). Two peers, P (role host) and
        // Q (role client).
        // same-session (the reported steps): P hosts, Q joins, P leaves and Q is promoted, P joins Q's
        //   promoted session again, Q leaves. P must be promoted.
        // new-session: P hosts, Q joins, P leaves and Q is promoted (Q is now a former host), Q ends that
        //   session, P hosts a new lobby, Q joins it, P leaves. Q must be promoted.
        private IEnumerator RunRejoin()
        {
            var isP = _args.role == HostMigrationProcessRole.Host;
            if (isP)
            {
                _networkManager.StartServer();
                _networkManager.StartClient();
            }
            else
            {
                _networkManager.StartClient();
            }

            yield return WaitUntil(() => Connected() && _networkManager.playerCount >= 2 &&
                                         !_orchestrator.isHostMigrationRosterPending,
                _args.connectTimeoutSeconds, () => $"Initial connection timeout: {DescribeState()}");
            if (!string.IsNullOrWhiteSpace(_failure)) { Finish(false, _failure); yield break; }

            WriteReadyFile();
            Debug.Log($"[HM Rejoin] mode={_args.rejoinMode} phase=session1-ready: {DescribeState()}");

            if (_args.rejoinMode == HostMigrationProcessArgs.RejoinSameSession)
                yield return isP ? SameSessionFormerHost() : SameSessionPromoted();
            else
                yield return isP ? NewSessionHost() : NewSessionFormerHost();
        }

        // P in same-session: leave, rejoin Q's promoted session, then survive Q leaving.
        private IEnumerator SameSessionFormerHost()
        {
            yield return new WaitForSecondsRealtime(ClaimSettleSeconds);
            yield return Leave("P-leaves", _args.firstLeave, false);
            if (!string.IsNullOrWhiteSpace(_failure)) { Finish(false, _failure); yield break; }

            var endpointPath = Path.Combine(_args.coordinationPath, RejoinEndpointFile);
            yield return WaitUntil(() => File.Exists(endpointPath), _args.migrationTimeoutSeconds,
                () => $"Q never published its promoted endpoint: {DescribeState()}");
            if (!string.IsNullOrWhiteSpace(_failure)) { Finish(false, _failure); yield break; }

            var endpoint = File.ReadAllText(endpointPath).Trim().Split(':');
            yield return JoinAsClient(endpoint[0], ushort.Parse(endpoint[1]), "P-joins-Q");
            if (!string.IsNullOrWhiteSpace(_failure)) { Finish(false, _failure); yield break; }

            yield return SurviveHostLeaving("Q");
        }

        // Q in same-session: get promoted, wait for P to rejoin, then leave.
        private IEnumerator SameSessionPromoted()
        {
            yield return WaitForFirstPromotion();
            if (!string.IsNullOrWhiteSpace(_failure)) { Finish(false, _failure); yield break; }

            WriteCoordinationFile(RejoinEndpointFile,
                $"{_args.host}:{_transport.serverPort}");

            yield return WaitForRejoinedPeer();
            if (!string.IsNullOrWhiteSpace(_failure)) { Finish(false, _failure); yield break; }

            yield return Leave("Q-leaves", _args.secondLeave, true);
        }

        // P in new-session: leave, host a new lobby once Q ended its promoted session, wait for Q, then leave.
        private IEnumerator NewSessionHost()
        {
            yield return new WaitForSecondsRealtime(ClaimSettleSeconds);
            yield return Leave("P-leaves", _args.firstLeave, false);
            if (!string.IsNullOrWhiteSpace(_failure)) { Finish(false, _failure); yield break; }

            var endedPath = Path.Combine(_args.coordinationPath, SessionEndedFile);
            yield return WaitUntil(() => File.Exists(endedPath), _args.migrationTimeoutSeconds,
                () => $"Q never ended its promoted session: {DescribeState()}");
            if (!string.IsNullOrWhiteSpace(_failure)) { Finish(false, _failure); yield break; }

            yield return new WaitForSecondsRealtime(RejoinOfflineGraceSeconds);
            _transport.address = _args.host;
            _transport.serverPort = _args.port;
            Debug.Log($"[HM Rejoin] phase=P-hosts-new-session on {_args.host}:{_args.port}: {DescribeState()}");
            _networkManager.StartServer();
            _networkManager.StartClient();
            yield return WaitUntil(() => IsActiveHost(), _args.connectTimeoutSeconds,
                () => $"P could not host a new session: {DescribeState()}");
            if (!string.IsNullOrWhiteSpace(_failure)) { Finish(false, _failure); yield break; }

            WriteCoordinationFile(NewSessionHostingFile, DescribeState());

            yield return WaitForRejoinedPeer();
            if (!string.IsNullOrWhiteSpace(_failure)) { Finish(false, _failure); yield break; }

            yield return Leave("P-leaves-new-session", _args.secondLeave, true);
        }

        // Q in new-session: get promoted, end that session, join P's new lobby, then survive P leaving.
        private IEnumerator NewSessionFormerHost()
        {
            yield return WaitForFirstPromotion();
            if (!string.IsNullOrWhiteSpace(_failure)) { Finish(false, _failure); yield break; }

            yield return new WaitForSecondsRealtime(ClaimSettleSeconds);
            Debug.Log($"[HM Rejoin] phase=Q-ends-promoted-session: {DescribeState()}");
            _networkManager.StopServer();
            _networkManager.StopClient();
            yield return WaitUntil(IsOffline, _args.connectTimeoutSeconds,
                () => $"Q did not go offline after ending its session: {DescribeState()}");
            if (!string.IsNullOrWhiteSpace(_failure)) { Finish(false, _failure); yield break; }

            WriteCoordinationFile(SessionEndedFile, DescribeState());

            var hostingPath = Path.Combine(_args.coordinationPath, NewSessionHostingFile);
            yield return WaitUntil(() => File.Exists(hostingPath), _args.migrationTimeoutSeconds,
                () => $"P never hosted a new session: {DescribeState()}");
            if (!string.IsNullOrWhiteSpace(_failure)) { Finish(false, _failure); yield break; }

            yield return JoinAsClient(_args.host, _args.port, "Q-joins-P-new-session");
            if (!string.IsNullOrWhiteSpace(_failure)) { Finish(false, _failure); yield break; }

            yield return SurviveHostLeaving("P");
        }

        // Written to a temp file and moved into place so the other process never reads a partial file.
        private void WriteCoordinationFile(string name, string text)
        {
            var path = Path.Combine(_args.coordinationPath, name);
            var temp = path + ".tmp";
            File.WriteAllText(temp, text);
            if (File.Exists(path))
                File.Delete(path);
            File.Move(temp, path);
        }

        private IEnumerator WaitForFirstPromotion()
        {
            yield return WaitUntil(() => _promotions > 0 && IsActiveHost() && !_orchestrator.isHostMigrationRosterPending,
                _args.migrationTimeoutSeconds, () => $"Q was not promoted after P left: {DescribeState()}");
            Debug.Log($"[HM Rejoin] phase=Q-promoted: {DescribeState()}");
        }

        private IEnumerator WaitForRejoinedPeer()
        {
            var rejoinedPath = Path.Combine(_args.coordinationPath, RejoinedFile);
            yield return WaitUntil(() => File.Exists(rejoinedPath) && IsActiveHost() &&
                                         _networkManager.playerCount >= 2 &&
                                         !_orchestrator.isHostMigrationRosterPending,
                _args.migrationTimeoutSeconds, () => $"The other peer never joined this session: {DescribeState()}");
            yield return new WaitForSecondsRealtime(ClaimSettleSeconds);
        }

        private IEnumerator JoinAsClient(string address, ushort port, string phase)
        {
            yield return new WaitForSecondsRealtime(RejoinOfflineGraceSeconds);
            _transport.address = address;
            _transport.serverPort = port;
            Debug.Log($"[HM Rejoin] phase={phase} at {address}:{port}: {DescribeState()}");
            _networkManager.StartClient();

            yield return WaitUntil(() => _networkManager.isClient &&
                                         _networkManager.clientState == ConnectionState.Connected &&
                                         _networkManager.isLocalPlayerReady && _networkManager.playerCount >= 2,
                _args.connectTimeoutSeconds, () => $"Could not join {address}:{port}: {DescribeState()}");
            if (!string.IsNullOrWhiteSpace(_failure))
                yield break;

            Debug.Log($"[HM Rejoin] phase={phase}-joined: {DescribeState()}");
            WriteCoordinationFile(RejoinedFile, DescribeState());
        }

        // Leaves the current session. With finish, writes this process's result and exits.
        private IEnumerator Leave(string phase, string mode, bool finish)
        {
            Debug.Log($"[HM Rejoin] phase={phase} ({mode}): {DescribeState()}");

            if (mode == HostMigrationProcessArgs.LeaveKill)
            {
                WriteResult(true, $"{phase}: killing the process: {DescribeState()}");
                System.Diagnostics.Process.GetCurrentProcess().Kill();
                yield break;
            }

            if (mode == HostMigrationProcessArgs.LeaveHandoff)
            {
                _handoffsStarted++;
                _orchestrator.BeginHostHandoff();
            }
            else
            {
                _networkManager.StopServer();
                _networkManager.StopClient();
            }

            yield return WaitUntil(IsOffline, _args.connectTimeoutSeconds,
                () => $"Did not go offline after {phase}: {DescribeState()}");

            if (finish)
                Finish(string.IsNullOrWhiteSpace(_failure), _failure ?? $"{phase} done: {DescribeState()}");
        }

        // The peer that was host earlier must be promoted when the current host leaves. The reported bug:
        // it drops offline with no plan and no migrationFailed.
        private IEnumerator SurviveHostLeaving(string hostName)
        {
            var promotionsBefore = _promotions;
            var plansBefore = _plansSelected;
            var startedAt = Time.realtimeSinceStartup;
            var offlineSince = -1f;
            var stableSince = -1f;
            while (Time.realtimeSinceStartup - startedAt < _args.migrationTimeoutSeconds)
            {
                if (!string.IsNullOrWhiteSpace(_failure))
                {
                    Finish(false, $"Migration failed after {hostName} left: {_failure}");
                    yield break;
                }

                if (_promotions > promotionsBefore && IsActiveHost())
                {
                    if (stableSince < 0f)
                        stableSince = Time.realtimeSinceStartup;
                    if (Time.realtimeSinceStartup - stableSince >= _args.settleSeconds)
                    {
                        Finish(true, $"Promoted after {hostName} left: {DescribeState()}");
                        yield break;
                    }
                }
                else stableSince = -1f;

                if (IsOffline() && !_orchestrator.isMigrating && _plansSelected == plansBefore)
                {
                    if (offlineSince < 0f)
                        offlineSince = Time.realtimeSinceStartup;
                    if (Time.realtimeSinceStartup - offlineSince >= 5f)
                    {
                        Finish(false, $"Dropped without migrating after {hostName} left " +
                                      $"(no plan, no migrationFailed): {DescribeState()}");
                        yield break;
                    }
                }
                else offlineSince = -1f;

                yield return null;
            }

            Finish(false, $"Not promoted after {hostName} left: {DescribeState()}");
        }

        private bool IsActiveHost()
        {
            return _networkManager.isServer &&
                   _networkManager.isClient &&
                   _networkManager.serverState == ConnectionState.Connected &&
                   _networkManager.clientState == ConnectionState.Connected &&
                   _networkManager.isLocalPlayerReady &&
                   !_orchestrator.isMigrating;
        }

        private bool Connected()
        {
            if (_args.role == HostMigrationProcessRole.Host)
            {
                return _networkManager.isServer &&
                       _networkManager.isClient &&
                       _networkManager.serverState == ConnectionState.Connected &&
                       _networkManager.clientState == ConnectionState.Connected &&
                       _networkManager.isLocalPlayerReady;
            }

            return _networkManager.isClient &&
                   _networkManager.clientState == ConnectionState.Connected &&
                   _networkManager.isLocalPlayerReady;
        }

        private bool InitialReady()
        {
            if (!Connected())
                return false;

            if (_args.scenario != HostMigrationProcessArgs.ScenarioLostHost)
                return true;

            return _networkManager.playerCount >= _args.clientCount + 1;
        }

        private bool ShouldClaimHandoff(int handoffCount)
        {
            if (_args.scenario != HostMigrationProcessArgs.ScenarioHandoff ||
                _claimedHandoff ||
                handoffCount >= _args.maxHandoffs)
                return false;

            var expectedPlayers = Mathf.Max(2, _args.clientCount + 1 - handoffCount);
            return Time.realtimeSinceStartup - _lastMigrationActivityAt >= ClaimSettleSeconds &&
                   !_orchestrator.isHostMigrationRosterPending &&
                   _networkManager.isServer &&
                   _networkManager.isClient &&
                   _networkManager.serverState == ConnectionState.Connected &&
                   _networkManager.clientState == ConnectionState.Connected &&
                   _networkManager.isLocalPlayerReady &&
                   _networkManager.playerCount >= expectedPlayers &&
                   !_orchestrator.isMigrating;
        }

        private bool IsFinished()
        {
            if (_claimedHandoff && IsOffline())
                return true;

            if (_args.scenario == HostMigrationProcessArgs.ScenarioLostHost &&
                _args.role == HostMigrationProcessRole.Host)
                return false;

            if (!RequiredMigrationsComplete())
                return false;

            if (!MigrationActivityObserved())
                return false;

            if (_networkManager.isServer &&
                _networkManager.isClient &&
                _networkManager.serverState == ConnectionState.Connected &&
                _networkManager.clientState == ConnectionState.Connected &&
                _networkManager.isLocalPlayerReady &&
                HasExpectedActivePlayers() &&
                !_orchestrator.isMigrating)
                return true;

            return !_networkManager.isServer &&
                   _networkManager.isClient &&
                   _networkManager.clientState == ConnectionState.Connected &&
                   _networkManager.isLocalPlayerReady &&
                   HasExpectedActivePlayers() &&
                   !_orchestrator.isMigrating;
        }

        private bool CanFinishScenario()
        {
            return AllExpectedSuccessFilesReady();
        }

        private bool IsFinalActiveHost()
        {
            return RequiredMigrationsComplete() &&
                   MigrationActivityObserved() &&
                   _networkManager.isServer &&
                   _networkManager.isClient &&
                   _networkManager.serverState == ConnectionState.Connected &&
                   _networkManager.clientState == ConnectionState.Connected &&
                   _networkManager.isLocalPlayerReady &&
                   HasExpectedActivePlayers() &&
                   !_orchestrator.isMigrating;
        }

        // Exactly: a player listed twice, or one that left and is still listed, is a broken roster.
        private bool HasExpectedActivePlayers()
        {
            return _networkManager.playerCount == ExpectedActivePlayerCount();
        }

        private int ExpectedActivePlayerCount()
        {
            if (_args.scenario == HostMigrationProcessArgs.ScenarioLostHost)
                return Mathf.Max(1, _args.killElected ? _args.clientCount - 1 : _args.clientCount);

            var completedHandoffs = Mathf.Min(ReadHandoffCount(), _args.maxHandoffs);
            return Mathf.Max(1, _args.clientCount + 1 - completedHandoffs);
        }

        private bool AllExpectedSuccessFilesReady()
        {
            if (_args == null || string.IsNullOrWhiteSpace(_args.coordinationPath))
                return false;

            if (_args.scenario != HostMigrationProcessArgs.ScenarioLostHost &&
                !File.Exists(Path.Combine(_args.coordinationPath, "success-host")))
                return false;

            var died = Path.Combine(_args.coordinationPath, HostMigrationProcessArgs.ElectedDiedFile);
            if (_args.killElected && !File.Exists(died))
                return false;

            for (int i = 0; i < _args.clientCount; i++)
            {
                if (_args.killElected && File.ReadAllText(died) == i.ToString())
                    continue;

                if (!File.Exists(Path.Combine(_args.coordinationPath, $"success-client-{i}")))
                    return false;
            }

            return true;
        }

        private bool RequiredMigrationsComplete()
        {
            return _args.scenario == HostMigrationProcessArgs.ScenarioLostHost ||
                   ReadHandoffCount() >= _args.maxHandoffs;
        }

        private bool MigrationActivityObserved()
        {
            return _args.scenario != HostMigrationProcessArgs.ScenarioLostHost ||
                   _promotions > 0 ||
                   _transfers > 0;
        }

        private bool IsOffline()
        {
            return !_networkManager.isServer &&
                   !_networkManager.isClient &&
                   _networkManager.serverState == ConnectionState.Disconnected &&
                   _networkManager.clientState == ConnectionState.Disconnected;
        }

        private IEnumerator WaitUntil(Func<bool> condition, float timeoutSeconds, Func<string> timeoutFailure)
        {
            var startedAt = Time.realtimeSinceStartup;
            while (!condition())
            {
                if (!string.IsNullOrWhiteSpace(_failure))
                    yield break;

                if (Time.realtimeSinceStartup - startedAt >= timeoutSeconds)
                {
                    _failure = timeoutFailure();
                    yield break;
                }

                yield return null;
            }
        }

        private void WriteReadyFile()
        {
            try
            {
                if (_args.role == HostMigrationProcessRole.Client && _networkManager.isLocalPlayerReady)
                    File.WriteAllText(Path.Combine(_args.coordinationPath, $"player-client-{_args.clientIndex}"),
                        _networkManager.localPlayer.id.value.ToString());
                File.WriteAllText(Path.Combine(_args.coordinationPath, ReadyFileName()), DescribeState());
            }
            catch (Exception e)
            {
                _failure = $"Could not write host migration process ready file: {e.Message}";
            }
        }

        private string ReadyFileName()
        {
            return _args.role == HostMigrationProcessRole.Host
                ? "ready-host"
                : $"ready-client-{_args.clientIndex}";
        }

        private void WriteSuccessFile()
        {
            try
            {
                File.WriteAllText(Path.Combine(_args.coordinationPath, SuccessFileName()), DescribeState());
                _successMarked = true;
            }
            catch (Exception e)
            {
                _failure = $"Could not write host migration process success file: {e.Message}";
            }
        }

        private string SuccessFileName()
        {
            return _args.role == HostMigrationProcessRole.Host
                ? "success-host"
                : $"success-client-{_args.clientIndex}";
        }

        private bool TryClaimNextHandoff(out int ordinal)
        {
            ordinal = 0;

            for (int attempt = 0; attempt < 60; attempt++)
            {
                try
                {
                    using var stream = new FileStream(countPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                    var bytes = new byte[stream.Length];
                    var read = stream.Read(bytes, 0, bytes.Length);
                    var text = Encoding.UTF8.GetString(bytes, 0, read);
                    var current = int.TryParse(text, out var parsed) ? parsed : 0;
                    if (current >= _args.maxHandoffs)
                        return false;

                    ordinal = current + 1;
                    stream.SetLength(0);
                    stream.Position = 0;
                    var next = Encoding.UTF8.GetBytes(ordinal.ToString());
                    stream.Write(next, 0, next.Length);
                    return true;
                }
                catch (IOException)
                {
                }

                System.Threading.Thread.Sleep(25);
            }

            _failure = "Could not acquire host migration handoff coordination lock.";
            return false;
        }

        private int ReadHandoffCount()
        {
            try
            {
                if (!File.Exists(countPath))
                    return 0;

                var text = File.ReadAllText(countPath);
                return int.TryParse(text, out var parsed) ? parsed : 0;
            }
            catch (IOException)
            {
                return 0;
            }
        }

        private void FailAndQuit(string reason)
        {
            _failure = reason;
            Finish(false, reason);
        }

        private void Finish(bool success, string message)
        {
            success = WriteResult(success, message);

            if (success)
                Debug.Log(message);
            else Debug.LogError(message);

            Application.Quit(success ? 0 : 1);
        }

        private bool WriteResult(bool success, string message)
        {
            var result = new HostMigrationProcessResult
            {
                success = success,
                role = _args != null ? _args.role.ToString() : "<unloaded>",
                clientIndex = _args != null ? _args.clientIndex : -1,
                localPlayer = _networkManager && _networkManager.isLocalPlayerReady ? _networkManager.localPlayer.ToString() : "<none>",
                firstLocalPlayer = _firstLocalPlayer ?? "<none>",
                hostPlayer = _orchestrator && _orchestrator.currentHostPlayer.id.value != 0
                    ? _orchestrator.currentHostPlayer.ToString()
                    : "<none>",
                sessionId = _orchestrator ? _orchestrator.currentSessionId : null,
                isServer = _networkManager && _networkManager.isServer,
                isClient = _networkManager && _networkManager.isClient,
                serverState = _networkManager ? _networkManager.serverState.ToString() : "<none>",
                clientState = _networkManager ? _networkManager.clientState.ToString() : "<none>",
                playerCount = _networkManager ? _networkManager.playerCount : 0,
                handoffCount = _args != null ? ReadHandoffCount() : 0,
                plansSelected = _plansSelected,
                promotions = _promotions,
                simulatedBrowser = _args != null && _args.simulateBrowser,
                transfers = _transfers,
                handoffsStarted = _handoffsStarted,
                migrationsCompleted = _migrationsCompleted,
                promotedCompletedBeforeHost = _promotedCompletedBeforeHost,
                hostReady = _hostReady,
                hostReadyWhileNotHost = _hostReadyWhileNotHost,
                message = message
            };

            try
            {
                if (_args != null && !string.IsNullOrWhiteSpace(_args.resultsPath))
                    File.WriteAllText(_args.resultsPath, JsonUtility.ToJson(result, true));
            }
            catch (Exception e)
            {
                Debug.LogError($"Could not write host migration process result: {e}");
                success = false;
            }

            return success;
        }

        private string DescribeState()
        {
            var role = _args != null ? _args.role.ToString() : "<unloaded>";
            var clientIndex = _args != null ? _args.clientIndex : -1;
            return $"role={role}, clientIndex={clientIndex}, local={(_networkManager.isLocalPlayerReady ? _networkManager.localPlayer.ToString() : "<none>")}, " +
                   $"server={_networkManager.isServer}/{_networkManager.serverState}, client={_networkManager.isClient}/{_networkManager.clientState}, " +
                   $"players={_networkManager.playerCount}, handoffs={ReadHandoffCount()}, plans={_plansSelected}, " +
                   $"promotions={_promotions}, transfers={_transfers}, handoffsStarted={_handoffsStarted}";
        }
    }
}
