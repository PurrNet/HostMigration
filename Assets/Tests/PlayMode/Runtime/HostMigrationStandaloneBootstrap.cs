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
        private int _transfers;
        private int _handoffsStarted;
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

            ConfigureTransport();
            SubscribeOrchestrator();
            StartCoroutine(Run());
        }

        private void ConfigureTransport()
        {
            _transport.serverPort = _args.port;
            _transport.address = _args.host;
            _transport.maxConnections = Mathf.Max(_transport.maxConnections, _args.clientCount + 8);
        }

        private void SubscribeOrchestrator()
        {
            _networkManager.onClientConnectionState += state =>
                Debug.Log($"[HM Process] clientState={state}: {DescribeState()}");
            _networkManager.onServerConnectionState += state =>
                Debug.Log($"[HM Process] serverState={state}: {DescribeState()}");
            _networkManager.onLocalPlayerReceivedID += player =>
                Debug.Log($"[HM Process] localPlayer={player}: {DescribeState()}");
            _networkManager.onPlayerJoined += (player, isReconnect, asServer) =>
            {
                _lastMigrationActivityAt = Time.realtimeSinceStartup;
                Debug.Log($"[HM Process] playerJoined={player}, reconnect={isReconnect}, asServer={asServer}: {DescribeState()}");
            };
            _networkManager.onHostMigrationPlayerReady += (player, transition) =>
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
            };
            _orchestrator.beforeTransfer += plan =>
            {
                _transfers++;
                Debug.Log($"[HM Process] transfer {_transfers}: promoted={plan.promotedPlayer}, target={plan.target}, {DescribeState()}");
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
                   !_networkManager.isHostMigrationRosterPending &&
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

        private bool HasExpectedActivePlayers()
        {
            return _networkManager.playerCount >= ExpectedActivePlayerCount();
        }

        private int ExpectedActivePlayerCount()
        {
            if (_args.scenario == HostMigrationProcessArgs.ScenarioLostHost)
                return Mathf.Max(1, _args.clientCount);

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

            for (int i = 0; i < _args.clientCount; i++)
            {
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
            var result = new HostMigrationProcessResult
            {
                success = success,
                role = _args != null ? _args.role.ToString() : "<unloaded>",
                clientIndex = _args != null ? _args.clientIndex : -1,
                localPlayer = _networkManager && _networkManager.isLocalPlayerReady ? _networkManager.localPlayer.ToString() : "<none>",
                isServer = _networkManager && _networkManager.isServer,
                isClient = _networkManager && _networkManager.isClient,
                serverState = _networkManager ? _networkManager.serverState.ToString() : "<none>",
                clientState = _networkManager ? _networkManager.clientState.ToString() : "<none>",
                playerCount = _networkManager ? _networkManager.playerCount : 0,
                handoffCount = _args != null ? ReadHandoffCount() : 0,
                plansSelected = _plansSelected,
                promotions = _promotions,
                transfers = _transfers,
                handoffsStarted = _handoffsStarted,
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

            if (success)
                Debug.Log(message);
            else Debug.LogError(message);

            Application.Quit(success ? 0 : 1);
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
