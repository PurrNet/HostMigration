using System;
using System.Collections;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using PurrNet.Modules;
using PurrNet.Transports;
using UnityEngine;
using UnityEngine.Serialization;

namespace PurrNet.HostMigration
{
    [DisallowMultipleComponent]
    [AddComponentMenu("PurrNet/Host Migration/Host Migration Orchestrator")]
    public sealed class HostMigrationOrchestrator : MonoBehaviour
    {
        private const float DefaultMigrationTimeoutSeconds = 30f;
        private const double ServerHostStateWaitSeconds = 2d;
        private const float TransitionRollbackGraceSeconds = 6f;
        private const float RoleShutdownGraceSeconds = 6f;

        [SerializeField] private NetworkManager _networkManager;
        [HostMigrationOptional("When empty, the lowest connected client player ID is selected.")]
        [SerializeField] private HostMigrationStrategy _strategy;
        [HostMigrationOptional("When empty, PurrNet promotion or transfer is called without transport preparation.")]
        [SerializeField] private HostMigrationTransportAdapter _transportAdapter;

        [Header("Automation")]
        [SerializeField] private bool _migrateAutomaticallyOnDisconnect = true;
        [SerializeField] private bool _ignoreClientRequestedDisconnects = true;
        [SerializeField, Min(0f)] private float _migrationDelaySeconds = 0.25f;
        [SerializeField, Min(0.1f), Tooltip("Bounds one migration attempt and the promoted " +
                                           "host's reconnect grace for retained peers.")]
        private float _migrationTimeoutSeconds = DefaultMigrationTimeoutSeconds;

        [SerializeField, Min(0f), Tooltip("Once a migration cannot go back (the leaving host committed a handoff), " +
                                          "how long a player keeps trying before it reports migrationFailed. " +
                                          "0 keeps trying until the player leaves.")]
        private float _committedRecoveryTimeoutSeconds = 60f;

        [Header("Host Handoff")]
        [FormerlySerializedAs("_hostHandoffDisconnectDelaySeconds")]
        [SerializeField, Min(0f)] private float _hostHandoffTimeoutSeconds = 2f;
        [SerializeField, Tooltip("Optional stable build/configuration identifier included in graceful " +
                                 "PREPARE/READY. Leave empty for protocol-only best-effort compatibility.")]
        private string _handoffCompatibilityId;

        [Header("Hosting")]
        [SerializeField, Tooltip("Whether this player may become the host. Browser (WebGL) players can host only " +
                                 "through the Purr relay; elsewhere they are never elected, whatever this says.")]
        private bool _allowHosting = true;

        private readonly List<PlayerID> _cachedPlayers = new List<PlayerID>();
        private readonly List<PlayerID> _departedPlayers = new List<PlayerID>();
        private readonly List<PlayerID> _pendingHandoffAcknowledgements = new List<PlayerID>();
        private readonly List<HostMigrationTransportTargetRecord> _transportTargetDirectory = new();

        // Players that said they cannot host. The host keeps it and sends it to every player.
        private readonly List<PlayerID> _playersThatCannotHost = new();

        // What this player last told the host: true when it said it cannot host.
        private bool _toldHostCannotHost;

        private NetworkManager _boundNetworkManager;
        private Coroutine _migrationRoutine;
        private bool _migrationActive;
        private Coroutine _preparationWorker;
        private CancellationTokenSource _migrationCancellation;
        private bool _migrationStoppedByDeactivation;
        private HostMigrationPlan _activeMigrationPlan;
        private HostMigrationContext _activeMigrationContext;
        private HostMigrationTransportAdapter _runtimeTransportAdapter;
        private PlayerID _cachedLocalPlayer;
        private bool _hasLocalPlayer;
        private bool _hadConnectedClient;
        private bool _wasHost;
        private PlayerID _currentHostPlayer;
        private bool _hasCurrentHostPlayer;
        private uint _currentHostTerm;
        private string _currentSessionId;
        private bool _refreshedTransportTargetDirectoryForServerRole;
        private bool _hasHandoffRequest;
        private HostMigrationHandoffRequest _handoffRequest;
        private HostMigrationHandoffAuthorization _handoffAuthorization;
        private bool _hasHandoffAuthorization;
        private HostMigrationHandoffCommit _handoffCommit;
        private bool _hasHandoffCommit;
        private bool _handoffPivotedToUnclean;

        // The connection went before this player saw COMMIT, and not because the host said it stops.
        private bool _handoffLostBeforeCommit;
        private bool _preservedClientStateForHostMigration;
        private ConnectionState _lastObservedClientState = ConnectionState.Disconnected;
        private uint _nextHandoffRequestId = 1;
        private HostMigrationHandoffRequest _activeHandoffRequest;
        private bool _hasActiveHandoffRequest;
        private bool _activeHandoffSelectedPlayerDeparted;
        private bool _activeHandoffPeerSendFailed;
        private bool _hostHandoffCommitted;
        private HostMigrationHandoffAuthorization _activeHostHandoffAuthorization;
        private bool _hasActiveHostHandoffAuthorization;
        private HostMigrationHandoffRequest _pendingHandoffAcknowledgementRequest;
        private bool _hasPendingHandoffAcknowledgementRequest;
        // Elected players who never came up as host during this migration, the latest last.
        private readonly List<PlayerID> _recoveryExcludedPlayers = new();
        private HostMigrationHostState _serverHostState;
        private bool _hasServerHostState;
        // The last transfer ended before its server said who hosts; what it says later replaces the guess.
        private bool _hostIsPredicted;
        private bool _hostMayBeUp;
        private string _migrationAttemptId;
        private bool _requiresAuthoritativeCompletion;
        private bool _isOutgoingHostHandoff;
        private bool _sessionEnded;
        internal Func<HostMigrationHandoffRequest, bool> handoffAcknowledgementSenderOverride;
        internal Action<HostMigrationHandoffAbort> handoffAbortSenderOverride;
        internal Func<PlayerID, HostMigrationHandoffRequest, bool> handoffPeerSenderOverride;
        internal Func<PlayerID, bool> handoffCandidateConnectionReadinessOverride;
        internal Func<PlayerID, string> handoffCandidateSceneReadinessFailureOverride;
        internal Action<HostMigrationTransportTargetSnapshot> transportTargetDirectoryBroadcastOverride;
        internal Action<PlayerID, HostMigrationTransportTargetSnapshot> transportTargetDirectorySenderOverride;
        internal Func<HostMigrationPlan, CancellationToken, Task<HostMigrationTransitionOutcome>> networkTransitionOverride;
        internal Func<HostMigrationHostingSupport, bool> hostingSupportSenderOverride;
        internal Action<HostMigrationHostingSupportSnapshot> hostingSupportBroadcastOverride;
        internal Action<PlayerID, HostMigrationHostingSupportSnapshot> hostingSupportSnapshotSenderOverride;

        // Tests and the process harness: behave as a browser (WebGL) build.
        internal bool simulateBrowserForTests;
        internal Func<bool> isLocalHostOverride;
        internal Func<bool> migratesAsHostOverride;
        private HostMigrationPlan _pendingHostReadyPlan;
        private NetworkManager _cookieScopeWarnedFor;

        public event Action<HostMigrationPlan> planSelected;
        public event Action<HostMigrationPlan> beforePromote;
        public event Action<HostMigrationPlan> beforeTransfer;
        public event Action<HostMigrationPlan> migrationCompleted;

        /// <summary>On a promoted host: a player from the old session reconnected.</summary>
        public event Action<PlayerID> migrationPlayerReady;

        /// <summary>On a promoted host: a player from the old session is no longer waited for.</summary>
        public event Action<PlayerID> migrationPlayerDeparted;

        /// <summary>On a promoted host: every player from the old session returned or departed.</summary>
        public event Action migrationRosterCompleted;

        /// <summary>
        /// On a promoted host: this peer is fully back as host (<c>NetworkManager.isHost</c> is true and the local
        /// player has its PlayerID again). <see cref="migrationCompleted"/> fires once the promoted server is
        /// listening; with Migrate As Host the local client reconnects and logs in after that, so host-only state
        /// (UI, host checks, anything that reads <c>localPlayer</c>) should wait for this.
        /// Raised right after <see cref="migrationCompleted"/> when the client is already back. Not raised when
        /// the promoted peer runs as a server only.
        /// </summary>
        public event Action<HostMigrationPlan> migrationHostReady;
        public event Action<string> migrationFailed;
        public event Action<string> migrationAborted;

        public HostMigrationPlan lastPlan { get; private set; }

        public bool hasCurrentHostPlayer => _hasCurrentHostPlayer;

        public PlayerID currentHostPlayer => _currentHostPlayer;

        public uint currentHostTerm => _currentHostTerm;

        public string currentSessionId => _currentSessionId ?? string.Empty;

        /// <summary>
        /// On a promoted host: players from the old session that have not reconnected yet. They get
        /// <c>Migration Timeout Seconds</c> to return before PurrNet counts them as departed; confirm a
        /// departure earlier with <see cref="ConfirmHostMigrationPlayerDeparture"/>.
        /// </summary>
        public IReadOnlyList<PlayerID> pendingHostMigrationPlayers =>
            _networkManager ? _networkManager.hostMigrationPendingPlayers : Array.Empty<PlayerID>();

        public bool isHostMigrationRosterPending =>
            _networkManager && _networkManager.isHostMigrationRosterPending;

        /// <summary>
        /// Stops waiting for a player from the old session on a promoted host, for example when the
        /// lobby reports that they left. Returns false when the player was not pending.
        /// </summary>
        public bool ConfirmHostMigrationPlayerDeparture(PlayerID player)
        {
            BindNetworkManager();
            return _networkManager && _networkManager.ConfirmHostMigrationPlayerDeparture(player);
        }

        /// <summary>
        /// True only while this peer is the source of an outgoing graceful host handoff.
        /// Consumers can use this to join an already-running leave operation without treating
        /// an unrelated migration as their own handoff.
        /// </summary>
        public bool isOutgoingHostHandoff => _isOutgoingHostHandoff;

        /// <summary>
        /// Stable application contract included in graceful PREPARE/READY compatibility checks.
        /// Set this to a deterministic identifier that changes whenever migration-relevant
        /// content or configuration becomes incompatible. Leave empty to enforce only the wire
        /// protocol version and otherwise allow best-effort migration between application builds.
        /// </summary>
        public string handoffCompatibilityId
        {
            get => _handoffCompatibilityId;
            set => _handoffCompatibilityId = value?.Trim() ?? string.Empty;
        }

        public string handoffCompatibilityFingerprint =>
            HostMigrationCompatibility.CreateFingerprint(_handoffCompatibilityId);

        /// <summary>
        /// Whether this player may become the host. Turn it off for players that should never host, such as weak
        /// devices. Browser (WebGL) players can host only through the Purr relay: elsewhere they are never elected,
        /// whatever this says. See <see cref="canHost"/>.
        /// </summary>
        public bool allowHosting
        {
            get => _allowHosting;
            set
            {
                if (_allowHosting == value)
                    return;

                _allowHosting = value;
                SendHostingSupportIfChanged();
            }
        }

        /// <summary>
        /// Whether this player can become the host: <see cref="allowHosting"/>, and not a browser unless the
        /// transport adapter routes through a relay.
        /// </summary>
        public bool canHost
        {
            get
            {
                if (!_allowHosting)
                    return false;

                if (!simulateBrowserForTests && Application.platform != RuntimePlatform.WebGLPlayer)
                    return true;

                EnsureTransportAdapter();
                return _transportAdapter && _transportAdapter.canHostFromBrowser;
            }
        }

        public static HostMigrationOrchestrator EnsureConfigured(NetworkManager manager)
        {
            if (!manager)
                throw new ArgumentNullException(nameof(manager));

            var orchestrator = manager.GetComponent<HostMigrationOrchestrator>();
            if (!orchestrator)
                orchestrator = manager.gameObject.AddComponent<HostMigrationOrchestrator>();

            orchestrator.networkManager = manager;
            orchestrator.EnsureTransportAdapter();
            return orchestrator;
        }

        internal NetworkManager networkManager
        {
            get => _networkManager;
            set
            {
                if (_networkManager == value)
                {
                    EnsureTransportAdapter();
                    BindNetworkManager();
                    return;
                }

                UnbindNetworkManager();
                _networkManager = value;
                EnsureTransportAdapter();
                BindNetworkManager();
            }
        }

        internal HostMigrationTransportAdapter transportAdapter
        {
            get => _transportAdapter;
            set
            {
                if (_runtimeTransportAdapter && value != _runtimeTransportAdapter)
                {
                    DestroyRuntimeTransportAdapter();
                    _runtimeTransportAdapter = null;
                }

                _transportAdapter = value;
                RefreshAndPublishTransportTargetDirectory();
            }
        }

        internal HostMigrationStrategy strategy
        {
            get => _strategy;
            set => _strategy = value;
        }

        public bool migrateAutomaticallyOnDisconnect
        {
            get => _migrateAutomaticallyOnDisconnect;
        }

        internal void SetAutomaticDisconnectMigrationForTests(bool enabled)
        {
            _migrateAutomaticallyOnDisconnect = enabled;
        }

        internal bool ignoreClientRequestedDisconnects
        {
            get => _ignoreClientRequestedDisconnects;
            set => _ignoreClientRequestedDisconnects = value;
        }

        internal float migrationDelaySeconds
        {
            get => _migrationDelaySeconds;
            set => _migrationDelaySeconds = Mathf.Max(0f, value);
        }

        internal float migrationTimeoutSeconds
        {
            get => _migrationTimeoutSeconds;
            set => _migrationTimeoutSeconds = Mathf.Max(0.1f, value);
        }

        internal float committedRecoveryTimeoutSeconds
        {
            get => _committedRecoveryTimeoutSeconds;
            set => _committedRecoveryTimeoutSeconds = Mathf.Max(0f, value);
        }

        internal float hostHandoffDisconnectDelaySeconds
        {
            get => hostHandoffTimeoutSeconds;
            set => hostHandoffTimeoutSeconds = value;
        }

        internal float hostHandoffTimeoutSeconds
        {
            get => _hostHandoffTimeoutSeconds;
            set => _hostHandoffTimeoutSeconds = Mathf.Max(0f, value);
        }

        internal bool isPreservingClientStateForHostMigration => _preservedClientStateForHostMigration;
        internal int pendingHostHandoffAcknowledgementCount => _pendingHandoffAcknowledgements.Count;
        internal bool hasPendingHandoffAcknowledgement => _hasPendingHandoffAcknowledgementRequest;
        internal bool activeHandoffSelectedPlayerDeparted => _activeHandoffSelectedPlayerDeparted;
        internal bool hasMatchingHandoffCommitForTests => HasMatchingHandoffCommit();
        internal bool handoffPivotedToUncleanForTests => _handoffPivotedToUnclean;

        public bool isMigrating
        {
            get
            {
                if (_migrationActive || _migrationRoutine != null)
                    return true;

                return HostMigrationNetworkTransition.IsInProgress(_networkManager);
            }
        }

        internal void Reset()
        {
            _networkManager = GetComponent<NetworkManager>();
        }

        private void Awake()
        {
            BindNetworkManager();
            EnsureTransportAdapter();
        }

        private void OnEnable()
        {
            BindNetworkManager();
            EnsureTransportAdapter();

            if (!_migrationStoppedByDeactivation)
                return;

            _migrationStoppedByDeactivation = false;
            const string reason = "Host migration was interrupted because its GameObject was deactivated.";
            if (_hostHandoffCommitted)
                FinishHostHandoffFailure(_activeMigrationPlan, _activeMigrationContext, reason);
            else FinishMigrationFailure(_activeMigrationPlan, _activeMigrationContext, reason);
        }

        private void Start()
        {
            CaptureSnapshot();
        }

        private void Update()
        {
            // All ordinary roster/connection changes are captured by the subscriptions installed
            // in BindNetworkManager. Keep the frame loop as a tiny scheduler only while one of the
            // few genuinely time-based migration operations is pending.
            if (_networkManager && _networkManager.isServer &&
                !_refreshedTransportTargetDirectoryForServerRole)
                RefreshAndPublishTransportTargetDirectory();
            if (_hasPendingHandoffAcknowledgementRequest && !isMigrating)
                TryStartPendingHandoffRequestMigration();
        }

        private void OnDisable()
        {
            // This public ownership signal describes a live operation on this enabled peer.
            // Irreversible relay reconciliation may continue after disable, but callers must
            // no longer treat it as an outgoing handoff they can join.
            _isOutgoingHostHandoff = false;
            _hostMayBeUp = false;

            if (_requiresAuthoritativeCompletion)
            {
                // Disabling a component does not stop its already-running coroutine. Once an
                // activation request may have committed, keep that uncancelled reconciliation
                // alive and retain its descriptor/ready roles; normal teardown would be an
                // unsafe rollback. A disabled NetworkManager/GameObject still owns its own role
                // shutdown and will make the reconciliation task return a terminal fence.
                if (_hostHandoffCommitted)
                {
                    // GameObject deactivation can stop coroutines even though disabling only
                    // the component does not. Start the irreversible role shutdown here too;
                    // the running drain loop will keep retrying whenever Unity leaves it alive.
                    TryStopClientRole();
                    TryStopServerRole();
                }

                // Deactivating the GameObject, unlike disabling the component, stops the coroutine for good.
                // OnEnable ends the migration it left behind.
                _migrationStoppedByDeactivation = isMigrating && !gameObject.activeInHierarchy;
                UnbindNetworkManager();
                return;
            }

            // Nothing is left to retry from the client state, and PurrNet rolls back a frame after the cancel.
            if (HostMigrationNetworkTransition.IsInProgress(_networkManager))
                _networkManager.keepClientStateOnFailedHostMigration = false;

            var abortReason = "Host handoff was aborted because the orchestrator was disabled.";
            var abortHostHandoff = !_hostHandoffCommitted && _hasActiveHandoffRequest;
            var abortClientHandoff = !_hostHandoffCommitted && _hasHandoffRequest &&
                                     !HasMatchingHandoffCommit() && !_handoffPivotedToUnclean;
            var leavingHost = abortClientHandoff ? _handoffRequest.leavingHostPlayer : default;

            if (abortHostHandoff)
                TryBroadcastHandoffAbort(_activeHandoffRequest, abortReason);
            else if (_hostHandoffCommitted && _networkManager)
            {
                // Disabling cannot roll back an exposed grant/COMMIT. Best-effort role shutdown
                // prevents the old host from remaining active after the point of no return.
                TryStopClientRole();
                TryStopServerRole();
            }

            _migrationCancellation?.Cancel();
            _migrationCancellation?.Dispose();
            _migrationCancellation = null;

            if (_preparationWorker != null)
            {
                StopCoroutine(_preparationWorker);
                _preparationWorker = null;
            }

            if (_migrationRoutine != null)
            {
                StopCoroutine(_migrationRoutine);
                _migrationRoutine = null;
            }

            _migrationActive = false;

            CancelAdapterPreparation(_activeMigrationPlan, _activeMigrationContext);
            ClearActiveMigration();
            ReleaseClientStateForHostMigration();
            ClearPendingHandoffAcknowledgement();
            ClearHostHandoffAcknowledgements();
            ClearHandoffRequest();
            ClearHandoffAuthorization();
            ClearHandoffCommit();
            ClearRecoveryExcludedPlayer();

            if (abortClientHandoff)
            {
                UnmarkDepartedPlayer(leavingHost);
                AddCachedPlayer(leavingHost);
                ReportAbort(abortReason);
            }

            if (abortHostHandoff && _hasLocalPlayer)
            {
                UnmarkDepartedPlayer(_cachedLocalPlayer);
                AddCachedPlayer(_cachedLocalPlayer);
            }

            _hostHandoffCommitted = false;
            UnbindNetworkManager();

            if (_runtimeTransportAdapter)
            {
                if (_transportAdapter == _runtimeTransportAdapter)
                    _transportAdapter = null;
                DestroyRuntimeTransportAdapter();
                _runtimeTransportAdapter = null;
            }
        }

        public void BeginMigration()
        {
            BeginMigration(false);
        }

        private bool BeginMigration(bool skipDelay)
        {
            if (!CanBeginMigration())
                return false;

            _migrationActive = true;
            _pendingHostReadyPlan = null;
            WarnIfCookieScopeDropsPlayerIds();
            _migrationAttemptId = Guid.NewGuid().ToString("N");
            _requiresAuthoritativeCompletion = false;
            var routine = StartCoroutine(RunMigration(skipDelay));
            if (_migrationActive)
                _migrationRoutine = routine;
            return _migrationActive;
        }

        public void BeginHostHandoff()
        {
            TryBeginHostHandoff();
        }

        /// <summary>
        /// Starts a graceful handoff to a host-nominated replacement. The nominee must be an
        /// authenticated player in the current server roster and must have finished loading every
        /// public or private network scene assigned to it. Custom/package state readiness remains
        /// an application policy and should be established before calling this method.
        /// </summary>
        public void BeginHostHandoff(PlayerID nominatedPlayer)
        {
            TryBeginHostHandoff(nominatedPlayer);
        }

        public bool TryBeginHostHandoff()
        {
            return TryBeginHostHandoff(false, default);
        }

        /// <summary>
        /// Attempts a graceful handoff to a host-nominated replacement. See
        /// <see cref="TryGetHostHandoffCandidateReadiness"/> for the built-in readiness gate.
        /// </summary>
        public bool TryBeginHostHandoff(PlayerID nominatedPlayer)
        {
            return TryBeginHostHandoff(true, nominatedPlayer);
        }

        private bool TryBeginHostHandoff(bool hasNominatedPlayer, PlayerID nominatedPlayer)
        {
            if (!isActiveAndEnabled || isMigrating)
                return false;

            BindNetworkManager();

            if (!_networkManager)
            {
                ReportFailure("Host handoff cannot start because no NetworkManager is assigned.");
                return false;
            }

            if (!_networkManager.isServer || !_networkManager.isClient)
            {
                ReportFailure("Host handoff can only be started by an active host.");
                return false;
            }

            RefreshAndPublishTransportTargetDirectory();

            var hasPlan = TryCreateHostHandoffPlan(out var plan, out var failure, out var context,
                hasNominatedPlayer, nominatedPlayer);
            if (!hasPlan && _hostHandoffTimeoutSeconds <= 0f)
            {
                ReportFailure(failure);
                return false;
            }

            if (hasPlan)
                lastPlan = plan;
            _migrationActive = true;
            _pendingHostReadyPlan = null;
            _requiresAuthoritativeCompletion = false;
            _isOutgoingHostHandoff = true;
            Coroutine routine;
            try
            {
                routine = hasPlan
                    ? StartCoroutine(RunHostHandoff(plan, context))
                    : StartCoroutine(AwaitPlanThenRunHostHandoff(
                        hasNominatedPlayer, nominatedPlayer, failure));
            }
            catch (Exception e)
            {
                FinishHostHandoffFailure(plan, context,
                    $"Host handoff could not start: {e.Message}");
                return false;
            }

            if (_migrationActive)
                _migrationRoutine = routine;
            return _migrationActive;
        }

        private IEnumerator AwaitPlanThenRunHostHandoff(bool hasNominatedPlayer,
            PlayerID nominatedPlayer, string lastFailure)
        {
            var deadline = Time.realtimeSinceStartup + _hostHandoffTimeoutSeconds;
            while (true)
            {
                yield return null;

                if (!_migrationActive)
                    yield break;

                RefreshAndPublishTransportTargetDirectory();
                if (TryCreateHostHandoffPlan(out var plan, out var attemptFailure, out var context,
                        hasNominatedPlayer, nominatedPlayer))
                {
                    lastPlan = plan;
                    yield return RunHostHandoff(plan, context);
                    yield break;
                }

                lastFailure = attemptFailure ?? lastFailure;
                if (Time.realtimeSinceStartup >= deadline)
                {
                    FinishHostHandoffFailure(null, null, lastFailure);
                    yield break;
                }
            }
        }

        /// <summary>
        /// Checks the facts PurrNet can prove before a graceful handoff: the candidate completed
        /// authentication, remains in the authoritative host roster, and acknowledged loading
        /// every public or private scene assigned to it. Unassigned private scenes are irrelevant.
        /// This does not claim that owner-only, visibility-filtered, or third-party package state
        /// was replicated; games with such state must include that in their nomination policy.
        /// </summary>
        public bool TryGetHostHandoffCandidateReadiness(PlayerID candidate, out string failure)
        {
            BindNetworkManager();
            CaptureSnapshot();

            if (!_networkManager || !_networkManager.isServer || !_networkManager.isClient)
            {
                failure = "Host handoff candidate readiness can only be checked by an active host.";
                return false;
            }

            return TryValidateHostHandoffCandidateReadiness(
                CreateCurrentContext(), candidate, out failure);
        }

        public void SimulateLostHost()
        {
            if (!isActiveAndEnabled || isMigrating)
                return;

            BindNetworkManager();

            if (!_networkManager)
            {
                ReportFailure("Lost host simulation cannot start because no NetworkManager is assigned.");
                return;
            }

            if (_networkManager.isServer)
            {
                ReportFailure("Lost host simulation can only run on a client-only instance. Use Begin Host Handoff on the host.");
                return;
            }

            _hadConnectedClient = true;
            if (!TryMarkCurrentHostDeparted(out var failure))
            {
                ReportFailure(failure);
                return;
            }

            PreserveClientStateForHostMigration();

            if (!BeginMigration(true))
                ReleaseClientStateForHostMigration();
        }

        public bool TryCreatePlan(out HostMigrationPlan plan)
        {
            return TryCreatePlan(out plan, out _);
        }

        internal bool TryCreatePlanForTests(out HostMigrationPlan plan, out string failure)
        {
            return TryCreatePlan(out plan, out failure);
        }

        internal bool TryCreateHostHandoffPlan(out HostMigrationPlan plan)
        {
            return TryCreateHostHandoffPlan(out plan, out _);
        }

        internal bool TryCreateHostHandoffPlan(PlayerID nominatedPlayer,
            out HostMigrationPlan plan, out string failure)
        {
            return TryCreateHostHandoffPlan(out plan, out failure, out _,
                true, nominatedPlayer);
        }

        internal void RecordClientConnectionState(ConnectionState state)
        {
            OnClientConnectionState(state);
        }

        internal void RecordSessionBoundary(ConnectionState state, ConnectionState otherRoleState)
        {
            TrackSessionBoundary(state, otherRoleState);
        }

        internal void RecordTransportDisconnected(Connection conn, DisconnectReason reason, bool asServer)
        {
            if (asServer)
                return;

            OnClientDisconnected(new ClientDisconnectInfo(conn, reason,
                reason == DisconnectReason.ClientRequest));
        }

        internal void RecordClientDisconnected(ClientDisconnectInfo info)
        {
            OnClientDisconnected(info);
        }

        internal void RecordHandoffMessage(PlayerID sender, HostMigrationHandoffRequest request,
            bool asServer)
        {
            OnHandoffRequest(sender, request, asServer);
        }

        internal void RecordHandoffAcknowledgement(PlayerID sender,
            HostMigrationHandoffAcknowledgement acknowledgement, bool asServer)
        {
            OnHandoffAcknowledgement(sender, acknowledgement, asServer);
        }

        internal void RecordPlayerJoined(PlayerID player, bool isReconnect = false, bool asServer = false)
        {
            OnPlayerJoined(player, isReconnect, asServer);
        }

        internal void RecordPlayerLeft(PlayerID player, bool asServer = false)
        {
            OnPlayerLeft(player, asServer);
        }

        internal void RecordLocalPlayer(PlayerID player)
        {
            OnLocalPlayerReceivedId(player);
        }

        internal void RecordHostingSupport(PlayerID sender, bool canHost)
        {
            OnHostingSupport(sender, new HostMigrationHostingSupport(canHost), true);
        }

        internal void RecordHostingSupportSnapshot(params PlayerID[] playersThatCannotHost)
        {
            OnHostingSupportSnapshot(default,
                new HostMigrationHostingSupportSnapshot(playersThatCannotHost), false);
        }

        internal IReadOnlyList<PlayerID> playersThatCannotHost => _playersThatCannotHost;

        internal bool anotherPlayerCanHostForTests => AnotherPlayerCanHost();

        internal void RecordCurrentHost(PlayerID player, uint term = 1,
            string sessionId = null)
        {
            RecordHostState(default,
                new HostMigrationHostState(player, term, sessionId), false);
        }

        internal void RecordHandoffAuthorization(HostMigrationHandoffAuthorization authorization)
        {
            OnHandoffAuthorization(default, authorization, false);
        }

        internal void RecordHandoffAbort(HostMigrationHandoffAbort abort)
        {
            OnHandoffAbort(default, abort, false);
        }

        internal void RecordHandoffCommit(HostMigrationHandoffCommit commit)
        {
            OnHandoffCommit(default, commit, false);
        }

        internal void RecordHandoffRequest(HostMigrationHandoffRequest request)
        {
            request.expectedPlayers = HostMigrationRoster.Normalize(request.expectedPlayers,
                true, request.leavingHostPlayer);
            if (!_hasCurrentHostPlayer)
                RecordAuthoritativeHost(request.leavingHostPlayer,
                    request.nextHostTerm > 0 ? request.nextHostTerm - 1 : 1,
                    false);
            MarkDepartedPlayer(request.leavingHostPlayer);
            _handoffRequest = request;
            _hasHandoffRequest = true;
        }

        // Set once per migration, so pivoting again after COMMIT does not push it back.
        private double _committedRecoveryDeadline = double.NaN;
        private int _migrationRetries;

        private double CommittedRecoveryDeadline()
        {
            if (double.IsNaN(_committedRecoveryDeadline))
            {
                _committedRecoveryDeadline = _committedRecoveryTimeoutSeconds > 0f
                    ? Time.realtimeSinceStartupAsDouble + _committedRecoveryTimeoutSeconds
                    : double.PositiveInfinity;
            }

            return _committedRecoveryDeadline;
        }

        // The first retry comes the next frame; after that the wait doubles up to a second, so a relay that is down
        // is not asked every frame.
        private IEnumerator WaitBeforeRetry()
        {
            var retry = _migrationRetries++;
            if (retry == 0)
            {
                yield return null;
                yield break;
            }

            var seconds = Mathf.Min(0.05f * (1 << Mathf.Min(retry - 1, 5)), 1f);
            var until = Time.realtimeSinceStartupAsDouble + seconds;
            while (Time.realtimeSinceStartupAsDouble < until)
                yield return null;
        }

        private IEnumerator RunMigration(bool skipDelay)
        {
            _committedRecoveryDeadline = double.NaN;
            _migrationRetries = 0;
            var deadline = Time.realtimeSinceStartupAsDouble + _migrationTimeoutSeconds;
            _migrationCancellation?.Dispose();
            _migrationCancellation = new CancellationTokenSource();

            if (!skipDelay && _migrationDelaySeconds > 0f)
            {
                var delayUntil = Time.realtimeSinceStartupAsDouble + _migrationDelaySeconds;
                while (Time.realtimeSinceStartupAsDouble < delayUntil)
                    yield return null;
            }

            var hostMayBeUp = _hostMayBeUp;
            _hostMayBeUp = false;
            // The host said it stops. If that message was lost for the elected player, it only times out later.
            var electedPlayerMayNoticeLate = !hostMayBeUp && !_hasHandoffRequest;
            if (hostMayBeUp && !_hasHandoffRequest && _hasCurrentHostPlayer && _transportAdapter &&
                _transportAdapter.returnToHostSeconds > 0f)
            {
                var returned = new ReturnToHostResult();
                yield return TryReturnToHost(CreateCurrentContext(), deadline, returned);
                if (returned.plan != null)
                {
                    CompleteMigration(returned.plan, returned.plan.hostTerm);
                    yield break;
                }
            }

            var targetHostTerm = GetTargetHostTermForCurrentMigration();
            var handoffReadyPhaseCompleted = false;

        RetryMigrationAttempt:

            if (Time.realtimeSinceStartupAsDouble >= deadline)
            {
                FinishMigrationFailure(null, null, "Host migration timed out before a plan could be selected.");
                yield break;
            }

            HostMigrationPlan plan = null;
            HostMigrationContext context = null;
            string failure = null;
            try
            {
                if (!TryCreatePlan(out plan, out failure, out context))
                {
                    FinishMigrationFailure(plan, context, failure);
                    yield break;
                }
            }
            catch (Exception e)
            {
                FinishMigrationFailure(plan, context, $"Host migration plan selection failed: {e.Message}");
                yield break;
            }

            SetActiveMigration(plan, context);

            var isGracefulHandoff = _hasHandoffRequest && !_handoffPivotedToUnclean &&
                                    !handoffReadyPhaseCompleted;
            if (isGracefulHandoff)
            {
                if (targetHostTerm == 0)
                {
                    FinishMigrationFailure(plan, context,
                        "Host handoff request did not contain a valid next host term.");
                    yield break;
                }

                bool acknowledgementSent;
                try
                {
                    acknowledgementSent = SendPendingHandoffAcknowledgement();
                }
                catch (Exception e)
                {
                    FinishMigrationFailure(plan, context,
                        $"Host handoff acknowledgement could not be sent: {e.Message}");
                    yield break;
                }

                if (!acknowledgementSent)
                {
                    FinishMigrationFailure(plan, context,
                        "Host handoff acknowledgement could not be sent before migration preparation.");
                    yield break;
                }

                // READY is non-destructive. The leaving host sends COMMIT only after every eligible
                // peer is ready, with private authorization sent only to the selected replacement.
                var requiresLocalAuthorization = _handoffRequest.requiresAuthorization &&
                                                 !_handoffPivotedToUnclean &&
                                                 _hasLocalPlayer &&
                                                 _cachedLocalPlayer == _handoffRequest.promotedPlayer;
                while (!_handoffPivotedToUnclean &&
                       (!HasMatchingHandoffCommit() ||
                        (requiresLocalAuthorization && !HasMatchingHandoffAuthorization())) &&
                       Time.realtimeSinceStartupAsDouble < deadline)
                {
                    yield return null;
                }

                if (_handoffPivotedToUnclean)
                {
                    // The host was lost before COMMIT, so this plan may name a player who is gone as well.
                    handoffReadyPhaseCompleted = true;
                    // Or right after COMMIT, which cannot be taken back.
                    if (_requiresAuthoritativeCompletion)
                        deadline = CommittedRecoveryDeadline();
                    CancelAdapterPreparation(plan, context);

                    // As after an ordinary lost connection, try the old host before electing anyone.
                    if (_handoffLostBeforeCommit && !_requiresAuthoritativeCompletion && _hasCurrentHostPlayer &&
                        _transportAdapter && _transportAdapter.returnToHostSeconds > 0f)
                    {
                        var returned = new ReturnToHostResult();
                        yield return TryReturnToHost(CreateCurrentContext(), deadline, returned);
                        if (returned.plan != null)
                        {
                            CompleteMigration(returned.plan, returned.plan.hostTerm);
                            yield break;
                        }
                    }

                    goto RetryMigrationAttempt;
                }

                if (!HasMatchingHandoffCommit())
                {
                    FinishMigrationFailure(plan, context,
                        "Host handoff timed out waiting for the leaving host to commit.");
                    yield break;
                }

                if (!_handoffPivotedToUnclean && requiresLocalAuthorization &&
                    !HasMatchingHandoffAuthorization())
                {
                    // COMMIT may have reached this selected peer even when the following
                    // private-authorization enqueue failed. It is already a distributed point
                    // of no return: discard the missing graceful capability and continue via
                    // relay-authoritative unclean recovery instead of restoring the old host.
                    PivotCommittedHandoffWithoutAuthorization();
                    deadline = CommittedRecoveryDeadline();
                }

                var committedHandoff = !_handoffPivotedToUnclean &&
                                       HasMatchingHandoffCommit();

                // COMMIT is irreversible. Non-selected peers do not hold the one-time grant,
                // so they can immediately enter relay convergence mode: wait for the selected
                // claim to activate, then CAS-recover if its fixed activation lease expires.
                if (!_handoffPivotedToUnclean && _hasLocalPlayer &&
                    _cachedLocalPlayer != _handoffRequest.promotedPlayer)
                    EnterIrreversibleHandoffRecovery();

                context = CreateCurrentContext();
                SetActiveMigration(plan, context);
                handoffReadyPhaseCompleted = true;
                if (committedHandoff || _requiresAuthoritativeCompletion)
                {
                    // The leaving host is now allowed to stop. Transient recovery can no longer
                    // end at the ordinary client deadline without stranding this peer, so retain
                    // ownership until a relay-authoritative winner is ready, a deterministic
                    // local configuration error makes recovery impossible, or the committed
                    // recovery timeout passes.
                    _requiresAuthoritativeCompletion = true;
                    deadline = CommittedRecoveryDeadline();
                }
            }

            var preparation = new HostMigrationPreparationResult();
            IEnumerator preparationRoutine = null;
            string preparationConstructionFailure = null;
            try
            {
                preparationRoutine = plan.shouldPromote
                    ? PreparePromotion(plan, context, preparation)
                    : plan.shouldTransfer
                        ? PrepareTransfer(plan, context, preparation)
                        : null;
            }
            catch (Exception e)
            {
                preparationConstructionFailure =
                    $"Host migration preparation failed: {e.Message}";
            }

            if (preparationConstructionFailure != null)
            {
                if (ShouldRetryPreparationFailure(plan, context,
                        preparationConstructionFailure, out var retryPolicyFailure) &&
                    Time.realtimeSinceStartupAsDouble < deadline)
                {
                    PrepareForMigrationRetry(plan, context, handoffReadyPhaseCompleted, false);
                    yield return WaitBeforeRetry();
                    goto RetryMigrationAttempt;
                }

                FinishMigrationFailure(plan, context,
                    retryPolicyFailure ?? preparationConstructionFailure);
                yield break;
            }

            if (preparationRoutine == null)
            {
                FinishMigrationFailure(plan, context, "Host migration plan did not select a migration action.");
                yield break;
            }

            var preparationExecution = new CoroutineExecutionResult();
            yield return RunEnumeratorBounded(preparationRoutine, deadline,
                "Host migration preparation", preparationExecution);

            if (!preparationExecution.succeeded)
            {
                if (ShouldRetryPreparationFailure(plan, context,
                        preparationExecution.failure, out var retryPolicyFailure) &&
                    Time.realtimeSinceStartupAsDouble < deadline)
                {
                    PrepareForMigrationRetry(plan, context, handoffReadyPhaseCompleted, false);
                    yield return WaitBeforeRetry();
                    goto RetryMigrationAttempt;
                }

                FinishMigrationFailure(plan, context,
                    retryPolicyFailure ?? preparationExecution.failure);
                yield break;
            }

            if (!preparation.succeeded)
            {
                if (ShouldRetryPreparationFailure(plan, context, preparation.failure,
                        out var retryPolicyFailure) &&
                    Time.realtimeSinceStartupAsDouble < deadline)
                {
                    PrepareForMigrationRetry(plan, context, handoffReadyPhaseCompleted, false);
                    yield return WaitBeforeRetry();
                    goto RetryMigrationAttempt;
                }

                FinishMigrationFailure(plan, context, retryPolicyFailure ?? preparation.failure);
                yield break;
            }

            if (!TryResolvePreparedPlan(plan, context, preparation,
                    out plan, out failure))
            {
                if (ShouldRetryPreparationFailure(plan, context, failure,
                        out var retryPolicyFailure) &&
                    Time.realtimeSinceStartupAsDouble < deadline)
                {
                    PrepareForMigrationRetry(plan, context, handoffReadyPhaseCompleted, false);
                    yield return WaitBeforeRetry();
                    goto RetryMigrationAttempt;
                }

                FinishMigrationFailure(plan, context, retryPolicyFailure ?? failure);
                yield break;
            }

            targetHostTerm = plan.hostTerm != 0 ? plan.hostTerm : targetHostTerm;

            lastPlan = plan;
            SetActiveMigration(plan, context);
            if (!TryRaisePlanEvent(planSelected, plan, "planSelected", out failure, out var ended))
            {
                if (!ended)
                    FinishMigrationFailure(plan, context, failure);
                yield break;
            }

            var transitionEvent = plan.shouldPromote ? beforePromote : beforeTransfer;
            var transitionEventName = plan.shouldPromote ? "beforePromote" : "beforeTransfer";
            if (!TryRaisePlanEvent(transitionEvent, plan, transitionEventName, out failure, out ended))
            {
                if (!ended)
                    FinishMigrationFailure(plan, context, failure);
                yield break;
            }

            // A committed recovery's deadline is long; one attempt still gets the ordinary timeout.
            var remainingSeconds = double.IsPositiveInfinity(deadline)
                ? _migrationTimeoutSeconds
                : Mathf.Max(0.1f, (float)(deadline - Time.realtimeSinceStartupAsDouble));
            if (_requiresAuthoritativeCompletion)
                remainingSeconds = Mathf.Min(remainingSeconds, _migrationTimeoutSeconds);
            Task<HostMigrationTransitionOutcome> transitionTask = null;
            string transitionStartFailure = null;
            _hasServerHostState = false;
            try
            {
                transitionTask = StartNetworkTransition(plan, remainingSeconds,
                    _migrationCancellation.Token);
            }
            catch (Exception e)
            {
                transitionStartFailure =
                    $"Host migration transition could not start: {e.Message}";
            }

            if (transitionStartFailure != null)
            {
                if (ShouldRetryPreparationFailure(plan, context, transitionStartFailure,
                        out var retryPolicyFailure) &&
                    Time.realtimeSinceStartupAsDouble < deadline)
                {
                    PrepareForMigrationRetry(plan, context, handoffReadyPhaseCompleted,
                        plan.shouldPromote);
                    yield return WaitBeforeRetry();
                    goto RetryMigrationAttempt;
                }

                FinishMigrationFailure(plan, context,
                    retryPolicyFailure ?? transitionStartFailure);
                yield break;
            }

            // PurrNet's own hostMigrationTimeout bounds the transition, so this deadline is only a
            // backstop: cancel, then keep ownership until PurrNet has rolled back.
            var attemptSeconds = 0f;
            if (plan.transportAdapter)
            {
                if (plan.shouldTransfer)
                {
                    attemptSeconds = plan.transportAdapter.transferAttemptSeconds;
                    if (electedPlayerMayNoticeLate && attemptSeconds > 0f)
                        attemptSeconds += plan.transportAdapter.electedPlayerDelaySeconds;
                    electedPlayerMayNoticeLate = false;
                }
                else if (AnotherPlayerCanHost())
                    attemptSeconds = plan.transportAdapter.promotionAttemptSeconds;
            }

            var gaveUpHosting = false;
            var giveUpAt = attemptSeconds > 0f
                ? Time.realtimeSinceStartupAsDouble + attemptSeconds
                : double.PositiveInfinity;
            while (!transitionTask.IsCompleted &&
                   (double.IsPositiveInfinity(deadline) ||
                    Time.realtimeSinceStartupAsDouble < deadline + TransitionRollbackGraceSeconds))
            {
                // Once connected the host is there, and only the login is slow.
                if (Time.realtimeSinceStartupAsDouble >= giveUpAt &&
                    _networkManager.clientState != ConnectionState.Connected &&
                    !(plan.shouldTransfer && plan.transportAdapter.IsReachingHost(context)))
                {
                    gaveUpHosting = plan.shouldPromote;
                    break;
                }

                yield return null;
            }

            if (!transitionTask.IsCompleted)
            {
                _migrationCancellation.Cancel();
                while (!transitionTask.IsCompleted)
                    yield return null;
            }

            HostMigrationTransitionOutcome transitionResult = default;
            string transitionExecutionFailure = null;
            try
            {
                transitionResult = transitionTask.GetAwaiter().GetResult();
            }
            catch (Exception e)
            {
                transitionExecutionFailure = $"Host migration transition failed: {e.Message}";
            }

            if (transitionExecutionFailure != null)
            {
                FinishMigrationFailure(plan, context, transitionExecutionFailure);
                yield break;
            }

            if (transitionResult.succeeded && plan.shouldTransfer)
            {
                // The plan only predicted the host. The server this client reached says who it really is.
                var hostStateDeadline = Time.realtimeSinceStartupAsDouble + ServerHostStateWaitSeconds;
                while (!_hasServerHostState && _lastObservedClientState == ConnectionState.Connected &&
                       Time.realtimeSinceStartupAsDouble < hostStateDeadline)
                    yield return null;

                if (_lastObservedClientState == ConnectionState.Disconnected)
                {
                    transitionResult = HostMigrationTransitionOutcome.Failure(
                        "The connection to the new host was lost right after the transfer.");
                }
                else if (_hasServerHostState && IsServerOfAnotherMatch(_serverHostState))
                {
                    transitionResult = HostMigrationTransitionOutcome.Failure(
                        $"The transfer reached a server of another match (session '{_serverHostState.sessionId}', " +
                        $"this match is '{_activeMigrationContext?.sessionId}'). The transport found the wrong room.");
                }
                else if (_hasServerHostState && _requiresAuthoritativeCompletion && _hasHandoffRequest &&
                         _serverHostState.hostPlayer == _handoffRequest.leavingHostPlayer)
                {
                    // Committed, so that host is leaving: the nominee has not taken the room over yet.
                    PrepareForMigrationRetry(plan, context, false, false);
                    yield return WaitBeforeRetry();
                    goto RetryMigrationAttempt;
                }
                else if (_hasServerHostState && _serverHostState.hostPlayer != plan.localPlayer &&
                         (_serverHostState.hostPlayer != plan.promotedPlayer ||
                          _serverHostState.term != targetHostTerm))
                {
                    plan = FollowServerHostState(plan, context);
                    targetHostTerm = plan.hostTerm;
                }
            }

            if (!transitionResult.succeeded)
            {
                var retryTransition = false;
                try
                {
                    retryTransition = gaveUpHosting || plan.transportAdapter &&
                                      plan.transportAdapter.ShouldRetryAfterTransitionFailure(
                                          plan, context, transitionResult);
                }
                catch (Exception e)
                {
                    FinishMigrationFailure(plan, context,
                        $"Host migration transition recovery policy failed: {e.Message}");
                    yield break;
                }

                if (retryTransition && Time.realtimeSinceStartupAsDouble < deadline)
                {
                    PrepareForMigrationRetry(plan, context, handoffReadyPhaseCompleted, true);
                    yield return WaitBeforeRetry();
                    goto RetryMigrationAttempt;
                }

                FinishMigrationFailure(plan, context, transitionResult.message);
                yield break;
            }

            CompleteMigration(plan, targetHostTerm);
        }

        private bool AnotherPlayerCanHost()
        {
            foreach (var player in BuildRoster())
            {
                if (player != _cachedLocalPlayer && !player.isServer && !player.isBot &&
                    !IsDepartedPlayer(player) && !IsRecoveryExcludedPlayer(player) &&
                    !_playersThatCannotHost.Contains(player))
                    return true;
            }

            return false;
        }

        private sealed class ReturnToHostResult
        {
            public HostMigrationPlan plan;
        }

        // The transport still points at the old host. If it answers, only this client's connection was lost.
        private IEnumerator TryReturnToHost(HostMigrationContext context, double deadline, ReturnToHostResult result)
        {
            var plan = new HostMigrationPlan(HostMigrationDecision.TransferToServer, _cachedLocalPlayer,
                context.authoritativeHostPlayer, default(HostMigrationTarget).WithSessionId(context.sessionId),
                _transportAdapter, "the connection timed out, the host may still be there",
                context.authoritativeHostTerm, true,
                HostMigrationRoster.Include(context.players, context.authoritativeHostPlayer));
            SetActiveMigration(plan, context);

            _hasServerHostState = false;
            Task<HostMigrationTransitionOutcome> task;
            try
            {
                task = StartNetworkTransition(plan,
                    Mathf.Max(0.1f, (float)(deadline - Time.realtimeSinceStartupAsDouble)),
                    _migrationCancellation.Token);
            }
            catch (Exception e)
            {
                Debug.LogException(e, this);
                yield break;
            }

            var giveUpAt = Time.realtimeSinceStartupAsDouble + _transportAdapter.returnToHostSeconds;
            while (!task.IsCompleted && (Time.realtimeSinceStartupAsDouble < giveUpAt ||
                                         _networkManager.clientState == ConnectionState.Connected))
                yield return null;

            if (!task.IsCompleted)
            {
                _migrationCancellation.Cancel();
                while (!task.IsCompleted)
                    yield return null;
                _migrationCancellation.Dispose();
                _migrationCancellation = new CancellationTokenSource();
            }

            if (task.IsFaulted)
                Debug.LogException(task.Exception, this);
            if (task.Status != TaskStatus.RanToCompletion || !task.Result.succeeded)
                yield break;

            var hostStateDeadline = Time.realtimeSinceStartupAsDouble + ServerHostStateWaitSeconds;
            while (!_hasServerHostState && _lastObservedClientState == ConnectionState.Connected &&
                   Time.realtimeSinceStartupAsDouble < hostStateDeadline)
                yield return null;

            if (_lastObservedClientState == ConnectionState.Connected)
                result.plan = _hasServerHostState ? FollowServerHostState(plan, context) : plan;
        }

        private void CompleteMigration(HostMigrationPlan plan, uint targetHostTerm)
        {
            // Back with the host that was thought gone (a handoff that never committed marks it departed).
            if (plan.isAuthoritativeHostReconnect)
                UnmarkDepartedPlayer(plan.promotedPlayer);
            CompleteClientStatePreservation();
            if (plan.shouldPromote)
                ConfirmKnownDepartures();
            // A PREPARE that the host this player just got back to sent meanwhile is a new handoff, not part of
            // this migration. Keep it: Update starts it once this migration is done, and READY goes out.
            var keepNewerHandoff = _hasHandoffRequest && !_handoffPivotedToUnclean && plan.shouldTransfer &&
                                   _handoffRequest.leavingHostPlayer == plan.promotedPlayer &&
                                   _handoffRequest.nextHostTerm > targetHostTerm;
            CommitSuccessfulMigration(plan, targetHostTerm);
            _hostIsPredicted = plan.shouldTransfer && !_hasServerHostState;
            if (!keepNewerHandoff)
            {
                ClearHandoffRequest();
                ClearHandoffAuthorization();
                ClearHandoffCommit();
                ClearPendingHandoffAcknowledgement();
            }

            CaptureSnapshot();
            FinishMigrationSuccess(plan);
        }

        private HostMigrationPlan FollowServerHostState(HostMigrationPlan plan, HostMigrationContext context)
        {
            var host = _serverHostState.hostPlayer;
            var isReconnect = context.hasAuthoritativeHostPlayer && host == context.authoritativeHostPlayer &&
                              _serverHostState.term == context.authoritativeHostTerm;
            var target = string.IsNullOrWhiteSpace(_serverHostState.sessionId)
                ? plan.target
                : plan.target.WithSessionId(_serverHostState.sessionId);
            var actual = new HostMigrationPlan(HostMigrationDecision.TransferToServer, plan.localPlayer, host,
                target, plan.transportAdapter, $"{plan.reason}; host reported by the server",
                _serverHostState.term, isReconnect, HostMigrationRoster.Include(plan.expectedPlayers, host));

            // Being connected to it settles who hosts, whatever was recorded before.
            _hasCurrentHostPlayer = false;
            lastPlan = actual;
            SetActiveMigration(actual, context);
            return actual;
        }

        private IEnumerator RunHostHandoff(HostMigrationPlan plan, HostMigrationContext context)
        {
            var deadline = Time.realtimeSinceStartupAsDouble + _migrationTimeoutSeconds;
            _hostHandoffCommitted = false;
            SetActiveMigration(plan, context);

            var preparation = new HostMigrationHandoffPreparationResult();
            IEnumerator preparationRoutine;
            try
            {
                preparationRoutine = plan.transportAdapter
                    ? plan.transportAdapter.PrepareHostHandoff(plan, context, preparation)
                    : PrepareDefaultHostHandoff(preparation);
            }
            catch (Exception e)
            {
                FinishHostHandoffFailure(plan, context,
                    $"Host handoff preparation failed: {e.Message}");
                yield break;
            }

            var execution = new CoroutineExecutionResult();
            yield return RunEnumeratorBounded(preparationRoutine, deadline,
                "Host handoff preparation", execution);

            if (!execution.succeeded || !preparation.succeeded)
            {
                FinishHostHandoffFailure(plan, context,
                    execution.succeeded ? preparation.failure : execution.failure);
                yield break;
            }

            if (!TryResolveOutgoingHandoffSession(plan, preparation,
                    out plan, out var failure))
            {
                FinishHostHandoffFailure(plan, context, failure);
                yield break;
            }

            lastPlan = plan;
            SetActiveMigration(plan, context);
            if (!TryRaisePlanEvent(planSelected, plan, "planSelected", out failure, out var ended))
            {
                if (!ended)
                    FinishHostHandoffFailure(plan, context, failure);
                yield break;
            }

            var requestId = NextHandoffRequestId();
            var expectedPlayers = HostMigrationRoster.Normalize(context.players,
                true, _cachedLocalPlayer);
            var request = new HostMigrationHandoffRequest(requestId, _cachedLocalPlayer,
                plan.promotedPlayer, NextHostTerm(), preparation.requiresAuthorization,
                expectedPlayers, HostMigrationCompatibility.ProtocolVersion,
                handoffCompatibilityFingerprint);

            try
            {
                MarkDepartedPlayer(request.leavingHostPlayer);
                StartHostHandoffAcknowledgements(request);
                _networkManager.Send(_networkManager.players, request, Channel.ReliableOrdered);
                FlushTransportSends();
            }
            catch (Exception e)
            {
                FinishHostHandoffFailure(plan, context,
                    $"Host handoff could not be sent: {e.Message}");
                yield break;
            }

            var acknowledgementDeadline = Math.Min(deadline,
                Time.realtimeSinceStartupAsDouble + _hostHandoffTimeoutSeconds);
            while (!_activeHandoffSelectedPlayerDeparted && !_activeHandoffPeerSendFailed &&
                   _pendingHandoffAcknowledgements.Count > 0 &&
                   Time.realtimeSinceStartupAsDouble < acknowledgementDeadline)
                yield return null;

            if (_activeHandoffSelectedPlayerDeparted)
            {
                FinishHostHandoffFailure(plan, context,
                    "Host handoff aborted because the selected replacement host disconnected before commit.");
                yield break;
            }

            if (_activeHandoffPeerSendFailed)
            {
                FinishHostHandoffFailure(plan, context,
                    "Host handoff aborted because a joining peer could not receive the READY request.");
                yield break;
            }

            if (_pendingHandoffAcknowledgements.Count > 0)
            {
                FinishHostHandoffFailure(plan, context,
                    $"Host handoff timed out waiting for {_pendingHandoffAcknowledgements.Count} acknowledgement(s).");
                yield break;
            }

            if (preparation.requiresAuthorization)
            {
                var authorizationPreparation = new HostMigrationHandoffPreparationResult();
                IEnumerator authorizationRoutine;
                try
                {
                    authorizationRoutine = plan.transportAdapter
                        ? plan.transportAdapter.PrepareHostHandoffAuthorization(
                            plan, context, authorizationPreparation)
                        : null;
                }
                catch (Exception e)
                {
                    FinishHostHandoffFailure(plan, context,
                        $"Host handoff authorization failed: {e.Message}");
                    yield break;
                }

                var authorizationExecution = new CoroutineExecutionResult();
                yield return RunEnumeratorBounded(authorizationRoutine, deadline,
                    "Host handoff authorization", authorizationExecution);
                if (!authorizationExecution.succeeded || !authorizationPreparation.succeeded ||
                    !authorizationPreparation.requiresAuthorization)
                {
                    FinishHostHandoffFailure(plan, context,
                        !authorizationExecution.succeeded
                            ? authorizationExecution.failure
                            : authorizationPreparation.failure ??
                              "Host handoff adapter did not return private authorization.");
                    yield break;
                }

                if (!TryValidateHandoffAuthorizationScope(plan, authorizationPreparation,
                        out failure))
                {
                    FinishHostHandoffFailure(plan, context, failure);
                    yield break;
                }

                preparation = authorizationPreparation;
            }

            // Authorization can yield long enough for membership to change. Never cross the
            // point of no return using a READY snapshot taken before that await: a selected
            // departure, failed catch-up send, or newly pending peer must abort cleanly while
            // the private capability is still undisclosed.
            if (!TryValidatePostAuthorizationCommitBarrier(out failure))
            {
                FinishHostHandoffFailure(plan, context, failure);
                yield break;
            }

            string irreversibleSendFailure = null;
            try
            {
                // COMMIT can be delivered to a subset of peers even if SendToAll throws. Cross the
                // point of no return before attempting that fan-out so every later failure follows
                // committed shutdown; ABORT is valid only while no peer could have seen COMMIT.
                _hostHandoffCommitted = true;
                _requiresAuthoritativeCompletion = true;
                _networkManager.Send(_networkManager.players, new HostMigrationHandoffCommit(requestId,
                    request.leavingHostPlayer, request.promotedPlayer, request.nextHostTerm),
                    Channel.ReliableOrdered);
                if (preparation.requiresAuthorization)
                {
                    var authorization = new HostMigrationHandoffAuthorization(requestId,
                        preparation.provider, preparation.payload);
                    _activeHostHandoffAuthorization = authorization;
                    _hasActiveHostHandoffAuthorization = true;
                    _networkManager.Send(request.promotedPlayer, authorization, Channel.ReliableOrdered);
                }

                FlushTransportSends();
            }
            catch (Exception e)
            {
                irreversibleSendFailure =
                    $"Host handoff commit send failed after the point of no return: {e.Message}";
            }

            var shutdown = new CoroutineExecutionResult();
            yield return RunCommittedHostShutdown(deadline, shutdown);
            if (!shutdown.succeeded)
                irreversibleSendFailure ??= shutdown.failure;

            if (!string.IsNullOrWhiteSpace(irreversibleSendFailure))
            {
                FinishHostHandoffFailure(plan, context, irreversibleSendFailure);
                yield break;
            }

            FinishMigrationSuccess(plan);
        }

        private bool TryCreatePlan(out HostMigrationPlan plan, out string failure)
        {
            return TryCreatePlan(out plan, out failure, out _);
        }

        private bool TryCreatePlan(out HostMigrationPlan plan, out string failure,
            out HostMigrationContext context)
        {
            // Peers notice a host lost during a handoff at different points. All of them know the nominee, so keep
            // it while it is still here; electing separately could pick two different hosts.
            var hasForcedPromotedPlayer = _hasHandoffRequest &&
                                          !_handoffRequest.promotedPlayer.isServer &&
                                          (!_handoffPivotedToUnclean || IsNomineeStillEligible());
            var forcedPromotedPlayer = hasForcedPromotedPlayer ? _handoffRequest.promotedPlayer : default;
            var hasExcludedPlayer = _hasHandoffRequest && !_handoffRequest.leavingHostPlayer.isServer;
            var excludedPlayer = hasExcludedPlayer ? _handoffRequest.leavingHostPlayer : default;

            return TryCreatePlan(out plan, out failure, out context,
                hasExcludedPlayer, excludedPlayer,
                hasForcedPromotedPlayer, forcedPromotedPlayer);
        }

        private bool IsNomineeStillEligible()
        {
            var nominee = _handoffRequest.promotedPlayer;
            return !nominee.isBot && HostMigrationRoster.Contains(BuildRoster(), nominee);
        }

        private bool TryCreateHostHandoffPlan(out HostMigrationPlan plan, out string failure)
        {
            return TryCreateHostHandoffPlan(out plan, out failure, out _);
        }

        private bool TryCreateHostHandoffPlan(out HostMigrationPlan plan, out string failure,
            out HostMigrationContext context, bool hasNominatedPlayer = false,
            PlayerID nominatedPlayer = default)
        {
            plan = null;
            context = null;

            BindNetworkManager();
            CaptureSnapshot();

            if (!_networkManager)
            {
                failure = "Host handoff cannot start because no NetworkManager is assigned.";
                return false;
            }

            if (!_hasLocalPlayer)
            {
                failure = "Host handoff cannot start because the local player ID was not cached.";
                return false;
            }

            if (!_hasCurrentHostPlayer || _currentHostPlayer != _cachedLocalPlayer)
            {
                failure = "Host handoff cannot start until the local player is the authoritative current host.";
                return false;
            }

            if (_networkManager.isHostMigrationRosterPending)
            {
                failure = "Host handoff cannot start while players from the previous " +
                          "migration are still reconnecting.";
                return false;
            }

            if (!TryCreatePlan(out plan, out failure, out context,
                    true, _cachedLocalPlayer,
                    hasNominatedPlayer, nominatedPlayer, true))
                return false;

            if (plan.promotedPlayer == _cachedLocalPlayer)
            {
                failure = "Host handoff selected the leaving host as the promoted player.";
                plan = null;
                return false;
            }

            return true;
        }

        private bool TryCreatePlan(out HostMigrationPlan plan, out string failure,
            out HostMigrationContext context,
            bool hasExcludedPlayer, PlayerID excludedPlayer,
            bool hasForcedPromotedPlayer, PlayerID forcedPromotedPlayer,
            bool requireHostHandoffReadiness = false)
        {
            plan = null;
            failure = null;
            context = null;

            BindNetworkManager();

            if (!_networkManager)
            {
                failure = "Host migration cannot start because no NetworkManager is assigned.";
                return false;
            }

            CaptureSnapshot();

            if (!_hasLocalPlayer)
            {
                failure = "Host migration cannot start because the local player ID was not cached.";
                return false;
            }

            context = CreateCurrentContext();

            if (!TrySelectPromotedPlayer(context, hasExcludedPlayer, excludedPlayer,
                    hasForcedPromotedPlayer, forcedPromotedPlayer,
                    requireHostHandoffReadiness,
                    out var promotedPlayer, out failure))
            {
                // An irreversible handoff can outlive every locally cached candidate: the
                // selected replacement may fail and a divergent peer can subsequently become
                // relay-authoritative. Give capable adapters an observation-only transfer pass
                // before declaring failure. The local placeholder is never election authority;
                // the adapter must resolve a real winner, and may claim locally only if the
                // current context still lists the local player as eligible.
                var authorityFailure = failure;
                if ((!context.isHandoffRecovery && _recoveryExcludedPlayers.Count == 0) || !_transportAdapter ||
                    !_transportAdapter.CanHandle(context) ||
                    !_transportAdapter.TryCreateAuthorityResolutionTarget(context,
                        out var authorityTarget, out authorityFailure))
                {
                    if (!string.IsNullOrWhiteSpace(authorityFailure))
                        failure = authorityFailure;
                    return false;
                }

                plan = new HostMigrationPlan(HostMigrationDecision.TransferToServer,
                    _cachedLocalPlayer, _cachedLocalPlayer, authorityTarget, _transportAdapter,
                    "Resolve externally authoritative recovery host",
                    GetTargetHostTermForCurrentMigration(), false, context.players);
                failure = null;
                return true;
            }

            if (promotedPlayer.isServer || promotedPlayer.isBot)
            {
                failure = "Host migration selected an ineligible server or bot player.";
                return false;
            }

            var decision = promotedPlayer == _cachedLocalPlayer
                ? HostMigrationDecision.PromoteToServer
                : HostMigrationDecision.TransferToServer;

            var target = default(HostMigrationTarget);
            if (_transportAdapter)
            {
                if (!_transportAdapter.CanHandle(context))
                {
                    failure = $"Host migration transport adapter '{_transportAdapter.name}' cannot handle the current context.";
                    return false;
                }

                var targetCreated = decision == HostMigrationDecision.PromoteToServer
                    ? _transportAdapter.TryCreatePromotionTarget(context, promotedPlayer, out target, out failure)
                    : _transportAdapter.TryCreateTransferTarget(context, promotedPlayer, out target, out failure);

                if (!targetCreated)
                    return false;
            }

            if (string.IsNullOrWhiteSpace(target.sessionId) &&
                !string.IsNullOrWhiteSpace(context.sessionId))
            {
                // Routing may be prepared externally or already configured by the application.
                // Keep the generated scope unless the adapter supplied a stronger incarnation.
                target = target.isValid
                    ? target.WithSessionId(context.sessionId)
                    : new HostMigrationTarget("session", null, 0, context.sessionId);
            }

            plan = new HostMigrationPlan(decision, _cachedLocalPlayer, promotedPlayer, target, _transportAdapter,
                _strategy ? _strategy.name : "Lowest player ID",
                GetTargetHostTermForCurrentMigration(), false, context.players);
            return true;
        }

        private HostMigrationContext CreateCurrentContext()
        {
            var handoffAuthorization = HasMatchingHandoffAuthorization()
                ? _handoffAuthorization
                : default;
            return new HostMigrationContext(_networkManager, _cachedLocalPlayer, _hasLocalPlayer,
                BuildRoster(), _wasHost,
                _networkManager ? _networkManager.clientState : _lastObservedClientState,
                _networkManager ? _networkManager.serverState : ConnectionState.Disconnected,
                handoffAuthorization, _hasHandoffRequest && !_handoffPivotedToUnclean,
                _currentHostPlayer, _hasCurrentHostPlayer, _migrationAttemptId,
                _hasHandoffRequest,
                _recoveryExcludedPlayers.Count > 0 ? _recoveryExcludedPlayers[^1] : default,
                _recoveryExcludedPlayers.Count > 0,
                _currentSessionId, _transportTargetDirectory.ToArray(), _currentHostTerm,
                isUncommittedHandoffRecovery: _handoffPivotedToUnclean && _handoffLostBeforeCommit &&
                                              !_requiresAuthoritativeCompletion,
                playersThatCannotHost: BuildPlayersThatCannotHost());
        }

        private PlayerID[] BuildRoster()
        {
            if (!_hasHandoffRequest || _handoffRequest.expectedPlayers == null ||
                _handoffRequest.expectedPlayers.Length == 0)
                return BuildPlayerSnapshot();

            if (!_handoffPivotedToUnclean)
                return _handoffRequest.expectedPlayers;

            return Array.FindAll(_handoffRequest.expectedPlayers,
                player => !IsDepartedPlayer(player) && !IsRecoveryExcludedPlayer(player));
        }

        private bool HasMatchingHandoffAuthorization()
        {
            return !_handoffPivotedToUnclean && _hasHandoffRequest && _hasHandoffAuthorization &&
                   _handoffAuthorization.requestId == _handoffRequest.requestId &&
                   _handoffAuthorization.isValid;
        }

        private bool HasMatchingHandoffCommit()
        {
            return !_handoffPivotedToUnclean && _hasHandoffRequest && _hasHandoffCommit &&
                   _handoffCommit.Matches(_handoffRequest);
        }

        private bool RequiresLocalHandoffAuthorization()
        {
            return _hasHandoffRequest && _handoffRequest.requiresAuthorization &&
                   _hasLocalPlayer && _cachedLocalPlayer == _handoffRequest.promotedPlayer;
        }

        private static bool IsSameHandoffRequest(HostMigrationHandoffRequest left,
            HostMigrationHandoffRequest right)
        {
            return left.requestId == right.requestId &&
                   left.leavingHostPlayer == right.leavingHostPlayer &&
                   left.promotedPlayer == right.promotedPlayer &&
                   left.nextHostTerm == right.nextHostTerm &&
                   left.requiresAuthorization == right.requiresAuthorization &&
                   left.protocolVersion == right.protocolVersion &&
                   string.Equals(left.compatibilityFingerprint,
                       right.compatibilityFingerprint, StringComparison.Ordinal) &&
                   HostMigrationRoster.SequenceEqual(left.expectedPlayers,
                       right.expectedPlayers);
        }

        private bool TryValidateHandoffCompatibility(HostMigrationHandoffRequest request,
            out string failure)
        {
            if (request.protocolVersion != HostMigrationCompatibility.ProtocolVersion)
            {
                failure = $"Host handoff protocol {request.protocolVersion} is incompatible " +
                          $"with local protocol {HostMigrationCompatibility.ProtocolVersion}.";
                return false;
            }

            if (!HostMigrationCompatibility.IsValidFingerprint(
                    request.compatibilityFingerprint))
            {
                failure = "Host handoff request contained an invalid compatibility fingerprint.";
                return false;
            }

            if (!string.Equals(request.compatibilityFingerprint,
                    handoffCompatibilityFingerprint, StringComparison.Ordinal))
            {
                failure = "Host handoff explicit application compatibility ID does not match this peer.";
                return false;
            }

            failure = null;
            return true;
        }

        private static bool TryNormalizeHandoffRoster(
            ref HostMigrationHandoffRequest request, out string failure)
        {
            failure = null;
            if (request.expectedPlayers == null || request.expectedPlayers.Length == 0)
            {
                request.expectedPlayers = Array.Empty<PlayerID>();
                return true;
            }

            var originalCount = request.expectedPlayers.Length;
            var normalized = HostMigrationRoster.Normalize(request.expectedPlayers,
                true, request.leavingHostPlayer);
            if (normalized.Length != originalCount ||
                !HostMigrationRoster.Contains(normalized, request.promotedPlayer))
            {
                failure =
                    "Host handoff request contained an invalid expected-player roster.";
                return false;
            }

            request.expectedPlayers = normalized;
            return true;
        }

        private static bool IsKnownBot(HostMigrationContext context, PlayerID player)
        {
            if (context == null)
                return false;

            for (int i = 0; i < context.players.Count; i++)
            {
                var candidate = context.players[i];
                if (candidate.isBot && candidate.id.value == player.id.value)
                    return true;
            }

            return false;
        }

        private static IEnumerator PreparePromotion(HostMigrationPlan plan, HostMigrationContext context,
            HostMigrationPreparationResult result)
        {
            if (!plan.transportAdapter)
            {
                result.Succeed();
                yield break;
            }

            yield return plan.transportAdapter.PreparePromotion(plan, context, result);
        }

        private static IEnumerator PrepareTransfer(HostMigrationPlan plan, HostMigrationContext context,
            HostMigrationPreparationResult result)
        {
            if (!plan.transportAdapter)
            {
                result.Succeed();
                yield break;
            }

            yield return plan.transportAdapter.PrepareTransfer(plan, context, result);
        }

        private bool TryResolvePreparedPlan(HostMigrationPlan preparedPlan, HostMigrationContext context,
            HostMigrationPreparationResult preparation, out HostMigrationPlan resolvedPlan,
            out string failure)
        {
            resolvedPlan = preparedPlan;
            failure = null;

            var playerChanged = preparation.hasResolvedPromotedPlayer &&
                                preparation.resolvedPromotedPlayer != preparedPlan.promotedPlayer;
            var termChanged = preparation.hasResolvedHostTerm &&
                              preparation.resolvedHostTerm != preparedPlan.hostTerm;
            var sessionChanged = preparation.hasResolvedSessionId &&
                                 !string.Equals(preparation.resolvedSessionId,
                                     preparedPlan.target.sessionId, StringComparison.Ordinal);
            if (!playerChanged && !termChanged && !sessionChanged)
                return true;

            var promotedPlayer = preparation.hasResolvedPromotedPlayer
                ? preparation.resolvedPromotedPlayer
                : preparedPlan.promotedPlayer;
            if (promotedPlayer.isServer || promotedPlayer.isBot ||
                IsKnownBot(context, promotedPlayer) ||
                (context.isGracefulHandoff && !context.ContainsEligiblePlayer(promotedPlayer)))
            {
                failure = "Host migration preparation resolved a player that was not an eligible migration peer.";
                return false;
            }

            var hostTerm = preparation.hasResolvedHostTerm
                ? preparation.resolvedHostTerm
                : preparedPlan.hostTerm;
            var reconnectTermIsInvalid = preparation.isAuthoritativeHostReconnect &&
                                         (_currentHostTerm == 0 || hostTerm < _currentHostTerm);
            var migrationTermIsInvalid = !preparation.isAuthoritativeHostReconnect &&
                                         preparedPlan.hostTerm != 0 &&
                                         hostTerm < preparedPlan.hostTerm;
            if (hostTerm == 0 || reconnectTermIsInvalid || migrationTermIsInvalid)
            {
                failure = "Host migration preparation resolved a stale or invalid authoritative host term.";
                return false;
            }

            if (preparation.isAuthoritativeHostReconnect &&
                (!context.hasAuthoritativeHostPlayer ||
                 promotedPlayer != context.authoritativeHostPlayer))
            {
                failure = "Host migration preparation returned a reconnect for a non-authoritative host.";
                return false;
            }

            UnmarkDepartedPlayer(promotedPlayer);
            AddCachedPlayer(promotedPlayer);
            var decision = promotedPlayer == _cachedLocalPlayer
                ? HostMigrationDecision.PromoteToServer
                : HostMigrationDecision.TransferToServer;
            var target = preparedPlan.target;

            if (preparedPlan.transportAdapter && playerChanged)
            {
                var created = decision == HostMigrationDecision.PromoteToServer
                    ? preparedPlan.transportAdapter.TryCreatePromotionTarget(context, promotedPlayer,
                        out target, out failure)
                    : preparedPlan.transportAdapter.TryCreateTransferTarget(context, promotedPlayer,
                        out target, out failure);
                if (!created)
                    return false;
            }

            if (preparation.hasResolvedSessionId)
                target = target.WithSessionId(preparation.resolvedSessionId);

            resolvedPlan = new HostMigrationPlan(decision, preparedPlan.localPlayer,
                promotedPlayer, target, preparedPlan.transportAdapter,
                $"{preparedPlan.reason}; authoritative winner resolved by " +
                $"{preparedPlan.transportAdapter?.name ?? "transport"}", hostTerm,
                preparation.isAuthoritativeHostReconnect,
                HostMigrationRoster.Include(preparedPlan.expectedPlayers, promotedPlayer));
            return true;
        }

        private static IEnumerator PrepareDefaultHostHandoff(HostMigrationHandoffPreparationResult result)
        {
            result.Succeed();
            yield break;
        }

        private Task<HostMigrationTransitionOutcome> StartNetworkTransition(
            HostMigrationPlan plan, float timeoutSeconds, CancellationToken cancellationToken)
        {
            if (networkTransitionOverride != null)
                return networkTransitionOverride(plan, cancellationToken);

            return plan.shouldPromote
                ? HostMigrationNetworkTransition.PromoteAsync(_networkManager, timeoutSeconds,
                    _migrationTimeoutSeconds, cancellationToken)
                : HostMigrationNetworkTransition.TransferAsync(_networkManager, timeoutSeconds,
                    cancellationToken);
        }

        private bool TryResolveOutgoingHandoffSession(HostMigrationPlan plan,
            HostMigrationHandoffPreparationResult preparation,
            out HostMigrationPlan resolvedPlan, out string failure)
        {
            resolvedPlan = plan;
            failure = null;

            var sessionId = preparation.hasResolvedSessionId
                ? preparation.resolvedSessionId
                : plan.target.sessionId;
            if (string.IsNullOrWhiteSpace(sessionId))
                return true;

            var authoritativeTerm = preparation.hasResolvedHostTerm
                ? preparation.resolvedHostTerm
                : _currentHostTerm;
            if (!_hasCurrentHostPlayer || authoritativeTerm == 0 ||
                authoritativeTerm != _currentHostTerm)
            {
                failure =
                    "Host handoff preparation resolved a session for a stale authoritative host term.";
                return false;
            }

            resolvedPlan = new HostMigrationPlan(plan.decision, plan.localPlayer,
                plan.promotedPlayer, plan.target.WithSessionId(sessionId),
                plan.transportAdapter, plan.reason, plan.hostTerm,
                plan.isAuthoritativeHostReconnect, plan.expectedPlayers);
            return true;
        }

        internal bool TryValidateHandoffAuthorizationScope(HostMigrationPlan plan,
            HostMigrationHandoffPreparationResult authorization, out string failure)
        {
            if (plan == null)
            {
                failure = "Host handoff authorization did not have a resolved plan.";
                return false;
            }

            if (authorization == null)
            {
                failure = "Host handoff authorization result was missing.";
                return false;
            }

            var sessionId = plan.target.sessionId;
            var isScoped = !string.IsNullOrWhiteSpace(sessionId);
            if (authorization.hasResolvedSessionId != isScoped ||
                (isScoped && !string.Equals(authorization.resolvedSessionId,
                    sessionId, StringComparison.Ordinal)))
            {
                failure =
                    "Host handoff authorization resolved a different migration session than preflight.";
                return false;
            }

            if (isScoped && (!authorization.hasResolvedHostTerm ||
                             !_hasCurrentHostPlayer || _currentHostTerm == 0 ||
                             authorization.resolvedHostTerm != _currentHostTerm))
            {
                failure =
                    "Host handoff authorization resolved a stale authoritative host term.";
                return false;
            }

            if (!isScoped && authorization.hasResolvedHostTerm &&
                (!_hasCurrentHostPlayer || authorization.resolvedHostTerm != _currentHostTerm))
            {
                failure =
                    "Host handoff authorization resolved a stale authoritative host term.";
                return false;
            }

            failure = null;
            return true;
        }

        private bool TrySelectPromotedPlayer(HostMigrationContext context,
            bool hasExcludedPlayer, PlayerID excludedPlayer,
            bool hasForcedPromotedPlayer, PlayerID forcedPromotedPlayer,
            bool requireHostHandoffReadiness,
            out PlayerID promotedPlayer, out string failure)
        {
            failure = null;

            if (hasForcedPromotedPlayer)
            {
                promotedPlayer = forcedPromotedPlayer;

                if (promotedPlayer.isServer || promotedPlayer.isBot)
                {
                    failure = "Host migration handoff selected an ineligible server or bot player.";
                    return false;
                }

                if (hasExcludedPlayer && promotedPlayer == excludedPlayer)
                {
                    failure = $"Host migration handoff selected excluded player {promotedPlayer}.";
                    return false;
                }

                if (requireHostHandoffReadiness &&
                    !TryValidateHostHandoffCandidateReadiness(
                        context, promotedPlayer, out failure))
                    return false;

                return true;
            }

            // The lowest player ID asset is the built-in selection, which also skips players who are not ready.
            if (_strategy && _strategy is not LowestPlayerIdHostMigrationStrategy)
            {
                if (!_strategy.TrySelectPromotedPlayer(context, out promotedPlayer))
                {
                    failure = "Host migration could not select a promoted player.";
                    return false;
                }

                if (promotedPlayer.isServer || promotedPlayer.isBot)
                {
                    failure = "Host migration strategy selected an ineligible server or bot player.";
                    return false;
                }

                if (hasExcludedPlayer && promotedPlayer == excludedPlayer)
                {
                    failure = $"Host migration selected excluded player {promotedPlayer}.";
                    return false;
                }

                if (!context.ContainsPlayer(promotedPlayer))
                {
                    failure = $"Host migration selected player {promotedPlayer}, but that player was not in the cached player snapshot.";
                    return false;
                }

                if (!context.CanHost(promotedPlayer))
                {
                    failure = $"Host migration strategy '{_strategy.name}' selected player {promotedPlayer}, which " +
                              "cannot host. Skip the players in HostMigrationContext.playersThatCannotHost " +
                              "(check HostMigrationContext.CanHost).";
                    return false;
                }

                if (requireHostHandoffReadiness &&
                    !TryValidateHostHandoffCandidateReadiness(
                        context, promotedPlayer, out failure))
                    return false;

                return true;
            }

            if (TrySelectLowestClientPlayer(context, hasExcludedPlayer, excludedPlayer,
                    requireHostHandoffReadiness, out promotedPlayer, out var readinessFailure,
                    out var playersThatCannotHost))
                return true;

            playersThatCannotHost.Sort((left, right) => left.id.value.CompareTo(right.id.value));
            failure = readinessFailure ??
                      (playersThatCannotHost.Count > 0
                          ? "Host migration found no player that can host. " +
                            $"{string.Join(", ", playersThatCannotHost)} cannot host: browser (WebGL) players can " +
                            "host only through the Purr relay (PurrTransport), and players with Allow Hosting off " +
                            "never host."
                          : "Host migration could not select a promoted player.");
            return false;
        }

        private bool TrySelectLowestClientPlayer(HostMigrationContext context,
            bool hasExcludedPlayer, PlayerID excludedPlayer,
            bool requireHostHandoffReadiness, out PlayerID promotedPlayer,
            out string readinessFailure, out List<PlayerID> playersThatCannotHost)
        {
            promotedPlayer = default;
            readinessFailure = null;
            playersThatCannotHost = new List<PlayerID>();

            if (context == null)
                return false;

            for (int i = 0; i < context.players.Count; i++)
            {
                var player = context.players[i];

                if (player.isServer || player.isBot)
                    continue;

                if (hasExcludedPlayer && player == excludedPlayer)
                    continue;

                if (!context.CanHost(player))
                {
                    playersThatCannotHost.Add(player);
                    continue;
                }

                if (requireHostHandoffReadiness &&
                    !TryValidateHostHandoffCandidateReadiness(
                        context, player, out var candidateFailure))
                {
                    readinessFailure ??= candidateFailure;
                    continue;
                }

                if (promotedPlayer.isServer || player.id.value < promotedPlayer.id.value)
                    promotedPlayer = player;
            }

            return !promotedPlayer.isServer && !promotedPlayer.isBot;
        }

        private bool TryValidateHostHandoffCandidateReadiness(
            HostMigrationContext context, PlayerID candidate, out string failure)
        {
            if (context == null || !context.ContainsEligiblePlayer(candidate))
            {
                failure = $"Host handoff candidate {candidate} is not an authenticated player in the current host roster.";
                return false;
            }

            if (!context.CanHost(candidate))
            {
                failure = $"Host handoff candidate {candidate} cannot host: it is a browser (WebGL) player and the " +
                          "transport has no relay, or it turned Allow Hosting off.";
                return false;
            }

            if (handoffCandidateConnectionReadinessOverride != null)
            {
                if (!handoffCandidateConnectionReadinessOverride(candidate))
                {
                    failure = $"Host handoff candidate {candidate} has no live authenticated " +
                              "server connection.";
                    return false;
                }
            }
            else
            {
                var connectionManager = context.networkManager;
                if (!connectionManager || !connectionManager.isServer ||
                    !connectionManager.TryGetModule(out PlayersManager players, true))
                {
                    failure = "Host handoff candidate connection readiness is unavailable on " +
                              "the current server.";
                    return false;
                }

                if (!players.TryGetConnection(candidate, out _))
                {
                    failure = $"Host handoff candidate {candidate} has no live authenticated " +
                              "server connection.";
                    return false;
                }
            }

            if (handoffCandidateSceneReadinessFailureOverride != null)
            {
                failure = handoffCandidateSceneReadinessFailureOverride(candidate);
                return string.IsNullOrWhiteSpace(failure);
            }

            var manager = context.networkManager;
            if (!manager || !manager.isServer ||
                !manager.TryGetModule(out ScenesModule scenes, true) ||
                !manager.TryGetModule(out ScenePlayersModule scenePlayers, true))
            {
                failure = "Host handoff candidate scene readiness is unavailable on the current server.";
                return false;
            }

            if (IsLoadingPublicScene(scenes.GetPendingOperations()))
            {
                failure = "Host handoff cannot select a replacement while the host is still loading a public scene.";
                return false;
            }

            var authoritativeScenes = scenes.scenes;
            for (var i = 0; i < authoritativeScenes.Count; i++)
            {
                var scene = authoritativeScenes[i];
                if (!scenes.TryGetSceneState(scene, out var state))
                {
                    failure = $"Host handoff cannot inspect authoritative SceneID {scene}.";
                    return false;
                }

                var isAssigned = scenePlayers.IsPlayerInScene(candidate, scene);
                if (!RequiresCandidateSceneReadiness(state.settings.isPublic, isAssigned))
                    continue;

                if (!state.scene.IsValid() || !state.scene.isLoaded)
                {
                    failure = $"Host handoff cannot select a replacement while authoritative SceneID {scene} is not fully loaded on the host.";
                    return false;
                }

                if (!isAssigned)
                {
                    failure = $"Host handoff candidate {candidate} is missing public SceneID {scene}.";
                    return false;
                }

                if (!scenePlayers.IsPlayerLoadedInScene(candidate, scene))
                {
                    failure = $"Host handoff candidate {candidate} has not finished loading authoritative SceneID {scene}.";
                    return false;
                }
            }

            failure = null;
            return true;
        }

        // A scene only joins ScenesModule.scenes once it has loaded, so no candidate can have it yet.
        internal static bool IsLoadingPublicScene(IReadOnlyList<PendingSceneOperation> pending)
        {
            for (var i = 0; i < pending.Count; i++)
            {
                if (pending[i].settings.isPublic)
                    return true;
            }

            return false;
        }

        internal static bool RequiresCandidateSceneReadiness(bool isPublic, bool isAssigned)
        {
            return isPublic || isAssigned;
        }

        private PlayerID[] BuildPlayerSnapshot()
        {
            var players = new List<PlayerID>(_cachedPlayers.Count + 1);

            for (int i = 0; i < _cachedPlayers.Count; i++)
            {
                var player = _cachedPlayers[i];

                if (!IsDepartedPlayer(player) && !IsRecoveryExcludedPlayer(player) &&
                    !Contains(players, player))
                    players.Add(player);
            }

            if (_hasLocalPlayer && !_cachedLocalPlayer.isServer &&
                !IsDepartedPlayer(_cachedLocalPlayer) &&
                !IsRecoveryExcludedPlayer(_cachedLocalPlayer) &&
                !Contains(players, _cachedLocalPlayer))
                players.Add(_cachedLocalPlayer);

            return players.ToArray();
        }

        private void BindNetworkManager()
        {
            if (_boundNetworkManager == _networkManager)
                return;

            UnbindNetworkManager();
            _boundNetworkManager = _networkManager;

            if (!_boundNetworkManager)
                return;

            _boundNetworkManager.onClientConnectionState += OnClientConnectionState;
            _boundNetworkManager.onServerConnectionState += OnServerConnectionState;
            _boundNetworkManager.onClientDisconnected += OnClientDisconnected;
            _boundNetworkManager.onClientStopRequested += OnClientStopRequested;
            _boundNetworkManager.onHostMigrationPlayerReturned += OnHostMigrationPlayerReturned;
            _boundNetworkManager.onHostMigrationPlayerDeparted += OnHostMigrationPlayerDeparted;
            _boundNetworkManager.onHostMigrationRosterSettled += OnHostMigrationRosterSettled;
            _boundNetworkManager.onPlayerJoined += OnPlayerJoined;
            _boundNetworkManager.onPlayerLeft += OnPlayerLeft;
            _boundNetworkManager.onLocalPlayerReceivedID += OnLocalPlayerReceivedId;
            _boundNetworkManager.Subscribe<HostMigrationHandoffRequest>(OnHandoffRequest, false);
            _boundNetworkManager.Subscribe<HostMigrationHandoffAcknowledgement>(OnHandoffAcknowledgement, true);
            _boundNetworkManager.Subscribe<HostMigrationHandoffAuthorization>(OnHandoffAuthorization, false);
            _boundNetworkManager.Subscribe<HostMigrationHandoffAbort>(OnHandoffAbort, false);
            _boundNetworkManager.Subscribe<HostMigrationHandoffCommit>(OnHandoffCommit, false);
            _boundNetworkManager.Subscribe<HostMigrationHostState>(RecordHostState, false);
            _boundNetworkManager.Subscribe<HostMigrationTransportTargetSnapshot>(
                RecordTransportTargetSnapshot, false);
            _boundNetworkManager.Subscribe<HostMigrationHostingSupport>(OnHostingSupport, true);
            _boundNetworkManager.Subscribe<HostMigrationHostingSupportSnapshot>(OnHostingSupportSnapshot, false);

            WarnIfCookieScopeDropsPlayerIds();
            CaptureSnapshot();
        }

        // Promotion and transfer stop the connection; with LiveWithConnection cookies every migrated player then
        // comes back with a new PlayerID, which looks like a late joiner while its old ID times out on the roster.
        private void WarnIfCookieScopeDropsPlayerIds()
        {
            if (!_networkManager || _cookieScopeWarnedFor == _networkManager)
                return;

            if (_networkManager.cookieScope == CookieScope.LiveWithConnection)
            {
                _cookieScopeWarnedFor = _networkManager;
                Debug.LogWarning(
                    $"[HostMigration] NetworkManager '{_networkManager.name}' uses Cookie Scope LiveWithConnection. " +
                    "Host migration reconnects every player, so each one except the new host comes back with a new " +
                    "PlayerID and its old ID waits on the roster until it times out. Use LiveWithProcess or " +
                    "StorePersistently to keep PlayerIDs across a migration.", this);
                return;
            }

            var rules = _networkManager.networkRules;
            if (rules && !rules.ShouldSharePlayerCookiesWithPeers())
            {
                _cookieScopeWarnedFor = _networkManager;
                Debug.LogWarning(
                    $"[HostMigration] NetworkManager '{_networkManager.name}': Share Player Cookies With Peers is " +
                    "off, so the new host cannot recognise returning players. Each one except the new host comes " +
                    "back with a new PlayerID and loses what it owned. Turn it on in Network Rules > Host Migration " +
                    "Rules.", this);
            }
        }

        private void UnbindNetworkManager()
        {
            if (!_boundNetworkManager)
                return;

            _boundNetworkManager.Unsubscribe<HostMigrationHostingSupportSnapshot>(OnHostingSupportSnapshot, false);
            _boundNetworkManager.Unsubscribe<HostMigrationHostingSupport>(OnHostingSupport, true);
            _boundNetworkManager.Unsubscribe<HostMigrationTransportTargetSnapshot>(
                RecordTransportTargetSnapshot, false);
            _boundNetworkManager.Unsubscribe<HostMigrationHostState>(RecordHostState, false);
            _boundNetworkManager.Unsubscribe<HostMigrationHandoffCommit>(OnHandoffCommit, false);
            _boundNetworkManager.Unsubscribe<HostMigrationHandoffAbort>(OnHandoffAbort, false);
            _boundNetworkManager.Unsubscribe<HostMigrationHandoffAuthorization>(OnHandoffAuthorization, false);
            _boundNetworkManager.Unsubscribe<HostMigrationHandoffRequest>(OnHandoffRequest, false);
            _boundNetworkManager.Unsubscribe<HostMigrationHandoffAcknowledgement>(OnHandoffAcknowledgement, true);
            _boundNetworkManager.onClientConnectionState -= OnClientConnectionState;
            _boundNetworkManager.onServerConnectionState -= OnServerConnectionState;
            _boundNetworkManager.onClientDisconnected -= OnClientDisconnected;
            _boundNetworkManager.onClientStopRequested -= OnClientStopRequested;
            _boundNetworkManager.onHostMigrationPlayerReturned -= OnHostMigrationPlayerReturned;
            _boundNetworkManager.onHostMigrationPlayerDeparted -= OnHostMigrationPlayerDeparted;
            _boundNetworkManager.onHostMigrationRosterSettled -= OnHostMigrationRosterSettled;
            _boundNetworkManager.onPlayerJoined -= OnPlayerJoined;
            _boundNetworkManager.onPlayerLeft -= OnPlayerLeft;
            _boundNetworkManager.onLocalPlayerReceivedID -= OnLocalPlayerReceivedId;
            _boundNetworkManager = null;
        }

        // PurrNet's promoted host waits for every player the promoted client still listed, including the host
        // that just left. The orchestrator knows which players departed (the lost or leaving host), so it stops
        // waiting for them right away instead of letting them hold the roster open until the rejoin timeout.
        private void ConfirmKnownDepartures()
        {
            if (!_networkManager || !_networkManager.isHostMigrationRosterPending)
                return;

            var departed = _departedPlayers.ToArray();
            for (int i = 0; i < departed.Length; i++)
            {
                if (_networkManager.IsHostMigrationPlayerPending(departed[i]))
                    _networkManager.ConfirmHostMigrationPlayerDeparture(departed[i]);
            }
        }

        private void OnHostMigrationPlayerReturned(PlayerID player)
        {
            RaisePlayerEvent(migrationPlayerReady, player);
        }

        private void OnHostMigrationPlayerDeparted(PlayerID player)
        {
            RaisePlayerEvent(migrationPlayerDeparted, player);
        }

        private void OnHostMigrationRosterSettled()
        {
            if (migrationRosterCompleted == null)
                return;

            foreach (Action callback in migrationRosterCompleted.GetInvocationList())
            {
                try
                {
                    callback();
                }
                catch (Exception e)
                {
                    Debug.LogException(e, this);
                }
            }
        }

        private void RaisePlayerEvent(Action<PlayerID> handlers, PlayerID player)
        {
            if (handlers == null)
                return;

            foreach (Action<PlayerID> callback in handlers.GetInvocationList())
            {
                try
                {
                    callback(player);
                }
                catch (Exception e)
                {
                    Debug.LogException(e, this);
                }
            }
        }

        private void OnClientConnectionState(ConnectionState state)
        {
            _lastObservedClientState = state;
            TrackSessionBoundary(state, _networkManager ? _networkManager.serverState : ConnectionState.Disconnected);

            if (state == ConnectionState.Connected)
            {
                _hadConnectedClient = true;
                // The transport is settled once connected; a game may have swapped it since Awake.
                EnsureTransportAdapter();
                CaptureSnapshot();
                RaiseHostReadyIfBack();
                return;
            }

            if (state != ConnectionState.Disconnected)
                return;

            _pendingHostReadyPlan = null;

        }

        private void OnServerConnectionState(ConnectionState state)
        {
            TrackSessionBoundary(state, _networkManager ? _networkManager.clientState : ConnectionState.Disconnected);

            if (state == ConnectionState.Connected)
            {
                _refreshedTransportTargetDirectoryForServerRole = false;
                RefreshAndPublishTransportTargetDirectory();
            }
            else if (state == ConnectionState.Disconnected)
            {
                _refreshedTransportTargetDirectoryForServerRole = false;
                _pendingHostReadyPlan = null;
            }
        }

        // Host, term, session id and roster belong to one session. When both roles went offline and a role starts
        // again outside a migration, this peer is joining or hosting a new session: the cached host from the old
        // one would otherwise make a former host treat a later host loss as its own shutdown, and an old term
        // would reject the new session's host state.
        private void TrackSessionBoundary(ConnectionState state, ConnectionState otherRoleState)
        {
            // PurrNet can still report the other role as Disconnecting here (stopping server then client raises
            // client Disconnected while serverState reads Disconnecting), so count that as offline too.
            if (state == ConnectionState.Disconnected)
            {
                if (otherRoleState == ConnectionState.Disconnected || otherRoleState == ConnectionState.Disconnecting)
                    _sessionEnded = true;
                return;
            }

            if (state != ConnectionState.Connecting && state != ConnectionState.Connected)
                return;

            if (!_sessionEnded)
                return;

            _sessionEnded = false;

            if (isMigrating || _preservedClientStateForHostMigration || _requiresAuthoritativeCompletion ||
                _hasHandoffRequest || _hasPendingHandoffAcknowledgementRequest ||
                (_networkManager && _networkManager.isPromotingToServer))
                return;

            ResetSessionState();
        }

        private void ResetSessionState()
        {
            _currentHostPlayer = default;
            _hasCurrentHostPlayer = false;
            _hostIsPredicted = false;
            _currentHostTerm = 0;
            _currentSessionId = null;
            _cachedLocalPlayer = default;
            _hasLocalPlayer = false;
            _hadConnectedClient = false;
            _wasHost = false;
            _cachedPlayers.Clear();
            _departedPlayers.Clear();
            _transportTargetDirectory.Clear();
            _playersThatCannotHost.Clear();
            _toldHostCannotHost = false;
            ClearRecoveryExcludedPlayer();
        }

        private void TryStartAutomaticDisconnectMigration(bool wasLocalRequest)
        {
            if (_networkManager && _networkManager.isServer)
                return;

            if (!_migrateAutomaticallyOnDisconnect || isMigrating || !_hadConnectedClient || !_hasLocalPlayer)
                return;

            if (_ignoreClientRequestedDisconnects && wasLocalRequest)
                return;

            // This peer is the host and its server already stopped (it quit or left the match): its own client
            // losing the connection is the end of its session, not a host loss it can recover from.
            if (_hasCurrentHostPlayer && _currentHostPlayer == _cachedLocalPlayer)
                return;

            if (!TryMarkCurrentHostDeparted(out var failure))
            {
                ReportFailure(failure);
                return;
            }

            PreserveClientStateForHostMigration();

            if (!BeginMigration(false))
                ReleaseClientStateForHostMigration();
        }

        private void OnHandoffRequest(PlayerID sender, HostMigrationHandoffRequest request, bool asServer)
        {
            if (asServer)
                return;

            CaptureSnapshot();

            if (_hasLocalPlayer && _cachedLocalPlayer.isBot)
                return;

            if (_hasLocalPlayer && _cachedLocalPlayer == request.leavingHostPlayer)
                return;

            if (request.leavingHostPlayer.isServer || request.leavingHostPlayer.isBot ||
                request.promotedPlayer.isServer || request.promotedPlayer.isBot ||
                request.nextHostTerm == 0 ||
                request.leavingHostPlayer == request.promotedPlayer)
            {
                ReportFailure("Host handoff request contained invalid host players or term.");
                return;
            }

            if (!TryValidateHandoffCompatibility(request,
                    out var compatibilityFailure))
            {
                ReportFailure(compatibilityFailure);
                return;
            }

            if (!TryNormalizeHandoffRoster(ref request, out var rosterFailure))
            {
                ReportFailure(rosterFailure);
                return;
            }

            // The host picked this player before it heard that it cannot host. Without READY the host stays.
            if (_hasLocalPlayer && request.promotedPlayer == _cachedLocalPlayer && !canHost)
            {
                SendHostingSupport(false);
                ReportFailure($"Host handoff nominated this player ({_cachedLocalPlayer}), but it cannot host: it " +
                              "is a browser (WebGL) player and the transport has no relay, or Allow Hosting is off. " +
                              "The host stays.");
                return;
            }

            if (_hasCurrentHostPlayer && _currentHostPlayer != request.leavingHostPlayer)
            {
                if (request.nextHostTerm > _currentHostTerm + 1)
                {
                    RecordAuthoritativeHost(request.leavingHostPlayer,
                        request.nextHostTerm - 1, false);
                }
                else
                {
                    ReportFailure(
                        $"Host handoff request came from player {request.leavingHostPlayer}, but the authoritative host is {_currentHostPlayer}.");
                    return;
                }
            }

            if (_hasCurrentHostPlayer && request.nextHostTerm <= _currentHostTerm)
            {
                ReportFailure(
                    $"Host handoff request proposed stale host term {request.nextHostTerm}; the current authoritative term is {_currentHostTerm}.");
                return;
            }

            if (!_hasCurrentHostPlayer)
                RecordAuthoritativeHost(request.leavingHostPlayer,
                    request.nextHostTerm > 0 ? request.nextHostTerm - 1 : 1, false);

            // Rejoining clients can receive the same PREPARE while their original migration
            // coroutine is already waiting for COMMIT. READY is idempotent, so respond here;
            // the active coroutine cannot revisit its one-time acknowledgement step.
            if (_migrationActive && _hasHandoffRequest &&
                IsSameHandoffRequest(_handoffRequest, request))
            {
                if (_handoffPivotedToUnclean)
                    return;

                RecordPendingHandoffAcknowledgement(request);
                try
                {
                    SendPendingHandoffAcknowledgement();
                }
                catch (Exception e)
                {
                    Debug.LogException(e, this);
                }

                return;
            }

            if (_hasHandoffAuthorization && _handoffAuthorization.requestId != request.requestId)
                ClearHandoffAuthorization();
            if (_hasHandoffCommit && _handoffCommit.requestId != request.requestId)
                ClearHandoffCommit();

            RecordHandoffRequest(request);
            RecordPendingHandoffAcknowledgement(request);
            PreserveClientStateForHostMigration();
            TryStartPendingHandoffRequestMigration();
        }

        private void OnHandoffAcknowledgement(PlayerID sender,
            HostMigrationHandoffAcknowledgement acknowledgement, bool asServer)
        {
            if (!asServer ||
                !_hasActiveHandoffRequest ||
                !acknowledgement.Matches(_activeHandoffRequest))
                return;

            RemovePendingHandoffAcknowledgement(sender);
        }

        private void OnHandoffAuthorization(PlayerID sender,
            HostMigrationHandoffAuthorization authorization, bool asServer)
        {
            if (asServer || !authorization.isValid)
                return;

            if (!_hasHandoffRequest ||
                authorization.requestId != _handoffRequest.requestId ||
                !_handoffRequest.requiresAuthorization ||
                !_hasLocalPlayer ||
                _cachedLocalPlayer != _handoffRequest.promotedPlayer)
                return;

            _handoffAuthorization = authorization;
            _hasHandoffAuthorization = true;
            TryStartPendingHandoffRequestMigration();
        }

        private void OnHandoffAbort(PlayerID sender, HostMigrationHandoffAbort abort, bool asServer)
        {
            if (asServer || _requiresAuthoritativeCompletion || _handoffPivotedToUnclean ||
                !_hasHandoffRequest || !abort.Matches(_handoffRequest))
                return;

            EndHandoffBeforeCommit(abort.reason);
        }

        private void EndHandoffBeforeCommit(string reason)
        {
            var leavingHost = _handoffRequest.leavingHostPlayer;
            UnmarkDepartedPlayer(leavingHost);
            AddCachedPlayer(leavingHost);
            EndMigration(reason);
        }

        // The stops this component makes itself are not the player leaving.
        private bool _isStoppingRole;

        // With Ignore Client Requested Disconnects off, the same StopClient call first starts a migration.
        private int _migrationStartedByStopFrame = -1;

        private void OnClientStopRequested()
        {
            bool startedByThisStop = _migrationStartedByStopFrame == Time.frameCount;
            _migrationStartedByStopFrame = -1;
            if (!_isStoppingRole && _migrationActive && !_isOutgoingHostHandoff && !startedByThisStop)
                EndMigration("This player left during the host migration.");
        }

        // Counts migrations ended from outside the running coroutine, which keeps running until its next yield.
        private int _migrationRun;

        private void EndMigration(string reason)
        {
            _migrationRun++;
            if (_preparationWorker != null)
            {
                StopCoroutine(_preparationWorker);
                _preparationWorker = null;
            }

            if (_migrationRoutine != null)
            {
                StopCoroutine(_migrationRoutine);
                _migrationRoutine = null;
            }

            CancelAdapterPreparation(_activeMigrationPlan, _activeMigrationContext);
            _migrationCancellation?.Cancel();
            DisposeMigrationCancellation();

            ClearHandoffRequest();
            ClearHandoffAuthorization();
            ClearHandoffCommit();
            ClearPendingHandoffAcknowledgement();
            ClearRecoveryExcludedPlayer();
            ReleaseClientStateForHostMigration();
            // A failed attempt keeps the state itself.
            if (_networkManager && _networkManager.isClientStatePreservedForHostMigration)
                _networkManager.ReleaseClientStateForHostMigration();
            ClearActiveMigration();
            _migrationActive = false;

            ReportAbort(reason);
        }

        private void OnHandoffCommit(PlayerID sender, HostMigrationHandoffCommit commit, bool asServer)
        {
            if (asServer || !_hasHandoffRequest || commit.nextHostTerm == 0 ||
                !commit.Matches(_handoffRequest))
                return;

            _handoffCommit = commit;
            _hasHandoffCommit = true;
            // A reliable COMMIT can be observed by only a subset of peers if the host's later
            // private send or flush fails. From this first observation onward ordinary timeout,
            // disable, and ABORT cleanup must not restore the proposed leaving host.
            _requiresAuthoritativeCompletion = true;
        }

        private void RecordHostState(PlayerID sender, HostMigrationHostState state, bool asServer)
        {
            if (asServer || state.hostPlayer.isServer || state.hostPlayer.isBot || state.term == 0)
                return;

            _serverHostState = state;
            _hasServerHostState = true;

            // A transfer that reached a server of another match (the transport found the wrong room): its host and
            // session are not this match's. The migration sees the mismatch and fails the transfer.
            if (IsServerOfAnotherMatch(state))
                return;

            if (_hostIsPredicted)
            {
                _hostIsPredicted = false;
                _hasCurrentHostPlayer = false;
            }

            RecordAuthoritativeHost(state.hostPlayer, state.term, false, state.sessionId);
        }

        private bool IsServerOfAnotherMatch(HostMigrationHostState state)
        {
            var expected = _activeMigrationContext?.sessionId;
            return _migrationActive && !string.IsNullOrWhiteSpace(expected) &&
                   !string.IsNullOrWhiteSpace(state.sessionId) &&
                   !string.Equals(state.sessionId.Trim(), expected.Trim(), StringComparison.Ordinal);
        }

        // On the host: a player says whether it can host. Every player elects from the list the host sends back.
        private void OnHostingSupport(PlayerID sender, HostMigrationHostingSupport message, bool asServer)
        {
            if (!asServer || sender.isServer || sender.isBot)
                return;

            var index = _playersThatCannotHost.IndexOf(sender);
            if (message.canHost == index < 0)
                return;

            if (message.canHost)
                _playersThatCannotHost.RemoveAt(index);
            else
            {
                _playersThatCannotHost.Add(sender);
                _playersThatCannotHost.Sort((left, right) => left.id.value.CompareTo(right.id.value));
            }

            BroadcastPlayersThatCannotHost();
        }

        // On a player: the host's list of players that cannot host.
        private void OnHostingSupportSnapshot(PlayerID sender, HostMigrationHostingSupportSnapshot snapshot,
            bool asServer)
        {
            // On the host its own list is newer than one it sent to its own client.
            if (asServer || (_networkManager && _networkManager.isServer))
                return;

            _playersThatCannotHost.Clear();
            var players = snapshot.playersThatCannotHost ?? Array.Empty<PlayerID>();
            for (int i = 0; i < players.Length; i++)
            {
                if (!players[i].isServer && !players[i].isBot && !_playersThatCannotHost.Contains(players[i]))
                    _playersThatCannotHost.Add(players[i]);
            }

            _playersThatCannotHost.Sort((left, right) => left.id.value.CompareTo(right.id.value));

            // The host is wrong about this player (an older list, or a message still on its way): say it again.
            if (!_hasLocalPlayer)
                return;

            _toldHostCannotHost = _playersThatCannotHost.Contains(_cachedLocalPlayer);
            var canHostNow = canHost;
            if (_toldHostCannotHost == canHostNow)
                SendHostingSupport(canHostNow);
        }

        private void BroadcastPlayersThatCannotHost()
        {
            try
            {
                var snapshot = new HostMigrationHostingSupportSnapshot(_playersThatCannotHost.ToArray());
                if (hostingSupportBroadcastOverride != null)
                    hostingSupportBroadcastOverride(snapshot);
                else if (_networkManager && _networkManager.isServer)
                    _networkManager.Send(_networkManager.players, snapshot, Channel.ReliableOrdered);
            }
            catch (Exception e)
            {
                Debug.LogException(e, this);
            }
        }

        // Sent even when empty: it replaces whatever the joiner kept from an earlier host.
        private void SendPlayersThatCannotHost(PlayerID player)
        {
            if (player.isServer || player.isBot)
                return;

            try
            {
                var snapshot = new HostMigrationHostingSupportSnapshot(_playersThatCannotHost.ToArray());
                if (hostingSupportSnapshotSenderOverride != null)
                    hostingSupportSnapshotSenderOverride(player, snapshot);
                else if (_networkManager && _networkManager.isServer)
                    _networkManager.Send(player, snapshot, Channel.ReliableOrdered);
            }
            catch (Exception e)
            {
                Debug.LogException(e, this);
            }
        }

        // A player that can host says nothing, so games where everyone can host send no extra message.
        private void TellHostWhetherThisPlayerCanHost()
        {
            _toldHostCannotHost = _hasLocalPlayer && _playersThatCannotHost.Contains(_cachedLocalPlayer);
            if (!canHost)
                SendHostingSupport(false);
            else if (_toldHostCannotHost)
                SendHostingSupport(true);
        }

        private void SendHostingSupportIfChanged()
        {
            var cannotHost = !canHost;
            if (cannotHost != _toldHostCannotHost)
                SendHostingSupport(!cannotHost);
        }

        private void SendHostingSupport(bool canHostNow)
        {
            if (!_hasLocalPlayer)
                return;

            var message = new HostMigrationHostingSupport(canHostNow);
            try
            {
                bool sent;
                if (hostingSupportSenderOverride != null)
                    sent = hostingSupportSenderOverride(message);
                else if (_networkManager && _networkManager.isClient)
                {
                    _networkManager.SendToServer(message, Channel.ReliableOrdered);
                    sent = true;
                }
                else sent = false;

                if (sent)
                    _toldHostCannotHost = !canHostNow;
            }
            catch (Exception e)
            {
                Debug.LogException(e, this);
            }
        }

        // Every player elects from the host's list. This player also leaves itself out when it knows it cannot host,
        // before the host has heard so.
        private PlayerID[] BuildPlayersThatCannotHost()
        {
            if (!_hasLocalPlayer || canHost || _playersThatCannotHost.Contains(_cachedLocalPlayer))
                return _playersThatCannotHost.ToArray();

            var players = new List<PlayerID>(_playersThatCannotHost) { _cachedLocalPlayer };
            players.Sort((left, right) => left.id.value.CompareTo(right.id.value));
            return players.ToArray();
        }

        internal void RecordTransportTargetSnapshot(PlayerID sender,
            HostMigrationTransportTargetSnapshot snapshot, bool asServer)
        {
            if (asServer)
                return;

            var records = snapshot.records ?? Array.Empty<HostMigrationTransportTargetRecord>();
            var normalized = new List<HostMigrationTransportTargetRecord>(records.Length);
            for (int i = 0; i < records.Length; i++)
            {
                var record = records[i];
                if (!record.isValid || ContainsTransportTarget(normalized, record.player))
                    continue;

                normalized.Add(record);
            }

            normalized.Sort((left, right) =>
                left.player.id.value.CompareTo(right.player.id.value));
            ReplaceTransportTargetDirectory(normalized);
        }

        private void OnClientDisconnected(ClientDisconnectInfo info)
        {
            var wasLocalRequest = info.wasLocalRequest;
            if (isMigrating)
            {
                // Leaving or being kicked before COMMIT: the host is still there and goes on without this player.
                if ((wasLocalRequest || info.wasKicked) && _migrationActive && _hasHandoffRequest &&
                    !_handoffPivotedToUnclean && !_requiresAuthoritativeCompletion)
                {
                    EndHandoffBeforeCommit(info.wasKicked
                        ? "The host kicked this player during the host handoff."
                        : "This player left during the host handoff.");
                    return;
                }

                if (info.wasKicked && _migrationActive && !_isOutgoingHostHandoff)
                {
                    EndMigration("The host kicked this player during the host migration.");
                    return;
                }

                if (!wasLocalRequest && _migrationActive &&
                    _hasHandoffRequest &&
                    (!HasMatchingHandoffCommit() ||
                     (RequiresLocalHandoffAuthorization() &&
                      !HasMatchingHandoffAuthorization())) &&
                    !_handoffPivotedToUnclean)
                {
                    // Without COMMIT this may be this player's own connection: the host may have aborted and still
                    // be hosting. A host that stops says so.
                    _handoffLostBeforeCommit = !HasMatchingHandoffCommit() &&
                                               info.reason != DisconnectReason.ServerRequest;
                    PivotGracefulHandoffToUncleanLoss();
                }
                return;
            }

            // The server kicked this client: the host is still there, so this is the end of its session, not a
            // host loss. Taking over would host a second session next to the one that is still running.
            if (info.wasKicked)
                return;

            // A host that stops its server says so. A timeout can also be this client's own connection.
            _hostMayBeUp = info.reason != DisconnectReason.ServerRequest;
            TryStartAutomaticDisconnectMigration(wasLocalRequest);
            _hostMayBeUp &= isMigrating;
            if (wasLocalRequest && isMigrating)
                _migrationStartedByStopFrame = Time.frameCount;
        }

        private void PivotGracefulHandoffToUncleanLoss()
        {
            _lastObservedClientState = ConnectionState.Disconnected;
            EnterIrreversibleHandoffRecovery();
        }

        private void PivotCommittedHandoffWithoutAuthorization()
        {
            _requiresAuthoritativeCompletion = true;
            EnterIrreversibleHandoffRecovery();
        }

        private void EnterIrreversibleHandoffRecovery()
        {
            _handoffPivotedToUnclean = true;
            MarkDepartedPlayer(_handoffRequest.leavingHostPlayer);
            ClearHandoffAuthorization();
            ClearHandoffCommit();
            ClearPendingHandoffAcknowledgement();
        }

        private void OnPlayerJoined(PlayerID player, bool isReconnect, bool asServer)
        {
            UnmarkDepartedPlayer(player);
            AddCachedPlayer(player);
            CaptureSnapshot();

            if (asServer)
            {
                // Publish the connectable directory first on the same reliable ordered stream.
                // A late peer can then resolve PREPARE/COMMIT without a user-managed endpoint race.
                PublishTransportTargetDirectoryToJoiningPlayer(player);
                SendPlayersThatCannotHost(player);

                // A committed late joiner must receive PREPARE/COMMIT before HostState.
                // Otherwise it sees the promoted host first and rejects the catch-up PREPARE
                // as if it came from a stale leaving host.
                if (_hostHandoffCommitted && _hasActiveHandoffRequest)
                {
                    HandleHandoffPlayerJoined(player);
                    SendHostState(player);
                }
                else
                {
                    SendHostState(player);
                    HandleHandoffPlayerJoined(player);
                }
            }
        }

        private void OnPlayerLeft(PlayerID player, bool asServer)
        {
            if (asServer)
            {
                if (_hasActiveHandoffRequest && player == _activeHandoffRequest.promotedPlayer)
                    _activeHandoffSelectedPlayerDeparted = true;
                else RemovePendingHandoffAcknowledgement(player);
            }

            // A promotion ends by dropping the connections it inherited from the old session, which reports every
            // old peer as leaving; they are reconnecting, and PurrNet's roster is waiting for them. The host that
            // was lost or handed off is already marked departed.
            bool droppedByPromotion = asServer && _networkManager && _networkManager.isPromotingToServer;
            // A transfer clears the old roster when the new host accepts the login, and then gets the new one.
            bool clearedByTransfer = !asServer && _networkManager && _networkManager.isTranferingToNewServer;
            if (!droppedByPromotion && !clearedByTransfer)
                MarkDepartedPlayer(player);
            CaptureSnapshot();
            if (asServer)
                RefreshAndPublishTransportTargetDirectory();
        }

        private void OnLocalPlayerReceivedId(PlayerID player)
        {
            UnmarkDepartedPlayer(player);
            _cachedLocalPlayer = player;
            _hasLocalPlayer = !player.isServer;
            AddCachedPlayer(player);
            EnsureCurrentHostFromActiveHost();
            CaptureSnapshot();
            if (_networkManager && _networkManager.isServer)
                RefreshAndPublishTransportTargetDirectory();
            if (_hasLocalPlayer)
                TellHostWhetherThisPlayerCanHost();
            RaiseHostReadyIfBack();
        }

        private void CaptureSnapshot()
        {
            if (!_networkManager)
                return;

            if (_networkManager.isLocalPlayerReady)
            {
                _cachedLocalPlayer = _networkManager.localPlayer;
                _hasLocalPlayer = !_cachedLocalPlayer.isServer;
            }

            EnsureCurrentHostFromActiveHost();

            if (_networkManager.clientState != ConnectionState.Connected &&
                !_networkManager.isLocalPlayerReady)
                return;

            _lastObservedClientState = _networkManager.clientState;
            _hadConnectedClient = true;
            _wasHost = _networkManager.isServer && _networkManager.isClient;

            var players = _networkManager.players;
            if (players == null || players.Count == 0)
                return;

            _cachedPlayers.Clear();
            for (int i = 0; i < players.Count; i++)
            {
                var player = players[i];

                if (!IsDepartedPlayer(player) && !Contains(_cachedPlayers, player))
                    _cachedPlayers.Add(player);
            }

            if (_hasLocalPlayer && !_cachedLocalPlayer.isServer &&
                !IsDepartedPlayer(_cachedLocalPlayer) &&
                !Contains(_cachedPlayers, _cachedLocalPlayer))
                _cachedPlayers.Add(_cachedLocalPlayer);

        }

        private void EnsureCurrentHostFromActiveHost()
        {
            if (_hasCurrentHostPlayer || !_networkManager || !_networkManager.isServer ||
                !_networkManager.isClient || !_hasLocalPlayer)
                return;

            RecordAuthoritativeHost(_cachedLocalPlayer, 1, true,
                EnsureCurrentSessionId());
        }

        private void RecordAuthoritativeHost(PlayerID hostPlayer, uint term, bool publish,
            string sessionId = null)
        {
            if (hostPlayer.isServer || hostPlayer.isBot || term == 0)
                return;

            sessionId = sessionId?.Trim();

            if (_hasCurrentHostPlayer)
            {
                if (term < _currentHostTerm)
                    return;

                if (term == _currentHostTerm && _currentHostPlayer != hostPlayer)
                {
                    Debug.LogWarning(
                        $"Ignored conflicting host migration state for term {term}: " +
                        $"kept {_currentHostPlayer}, rejected {hostPlayer}.", this);
                    return;
                }

                if (term == _currentHostTerm && _currentHostPlayer == hostPlayer)
                {
                    if (string.IsNullOrWhiteSpace(_currentSessionId) &&
                        !string.IsNullOrWhiteSpace(sessionId))
                        _currentSessionId = sessionId;
                    else if (!string.IsNullOrWhiteSpace(sessionId) &&
                             !string.Equals(_currentSessionId, sessionId,
                                 StringComparison.Ordinal))
                        Debug.LogWarning(
                            $"Ignored conflicting host migration session for term {term}.", this);

                    if (publish)
                    {
                        EnsureCurrentSessionId();
                        PublishHostState();
                    }
                    return;
                }
            }

            _currentHostPlayer = hostPlayer;
            _currentHostTerm = term;
            _hasCurrentHostPlayer = true;
            if (!string.IsNullOrWhiteSpace(sessionId))
                _currentSessionId = sessionId;
            else if (publish)
                EnsureCurrentSessionId();
            UnmarkDepartedPlayer(hostPlayer);
            AddCachedPlayer(hostPlayer);

            if (publish)
                PublishHostState();
        }

        private uint NextHostTerm()
        {
            if (!_hasCurrentHostPlayer || _currentHostTerm == 0)
                return 1;

            return _currentHostTerm == uint.MaxValue ? uint.MaxValue : _currentHostTerm + 1;
        }

        private string EnsureCurrentSessionId()
        {
            if (string.IsNullOrWhiteSpace(_currentSessionId))
                _currentSessionId = Guid.NewGuid().ToString("N");

            return _currentSessionId;
        }

        private void CommitHostMigration(HostMigrationPlan plan, uint term = 0)
        {
            if (plan == null || plan.promotedPlayer.isServer || plan.promotedPlayer.isBot)
                return;

            var resolvedSessionId = string.IsNullOrWhiteSpace(plan.target.sessionId)
                ? _currentSessionId
                : plan.target.sessionId;
            if (!string.IsNullOrWhiteSpace(plan.target.sessionId))
            {
                // Adapter preparation can resolve a stronger coordinator incarnation than the
                // generated fallback, including a reconnect to the same host/term.
                _currentSessionId = plan.target.sessionId;
            }
            RecordAuthoritativeHost(plan.promotedPlayer,
                term == 0 ? NextHostTerm() : term, true, resolvedSessionId);
        }

        internal uint GetTargetHostTermForCurrentMigration()
        {
            return _hasHandoffRequest ? _handoffRequest.nextHostTerm : NextHostTerm();
        }

        internal void CommitSuccessfulMigration(HostMigrationPlan plan, uint targetHostTerm)
        {
            CommitHostMigration(plan, targetHostTerm);
        }

        private void PublishHostState()
        {
            if (!_networkManager || !_networkManager.isServer || !_hasCurrentHostPlayer)
                return;

            try
            {
                _networkManager.Send(_networkManager.players, new HostMigrationHostState(
                        _currentHostPlayer, _currentHostTerm, EnsureCurrentSessionId()),
                    Channel.ReliableOrdered);
            }
            catch (Exception e)
            {
                Debug.LogException(e, this);
            }
        }

        private void SendHostState(PlayerID player)
        {
            if (!_networkManager || !_networkManager.isServer || !_hasCurrentHostPlayer || player.isServer)
                return;

            // Until this peer's own promotion is recorded it would name the old host. Everyone gets it then.
            if (_migrationActive && _activeMigrationPlan is { shouldPromote: true } &&
                _currentHostPlayer != _cachedLocalPlayer)
                return;

            try
            {
                _networkManager.Send(player,
                    new HostMigrationHostState(_currentHostPlayer, _currentHostTerm,
                        EnsureCurrentSessionId()),
                    Channel.ReliableOrdered);
            }
            catch (Exception e)
            {
                Debug.LogException(e, this);
            }
        }

        private void PublishTransportTargetDirectoryToJoiningPlayer(PlayerID player)
        {
            // A changed directory was just sent to every player, including this one. Only use a
            // targeted catch-up when refresh found the current non-empty snapshot unchanged (or
            // when its broadcast failed).
            if (!RefreshAndPublishTransportTargetDirectory())
                SendTransportTargetDirectory(player);
        }

        private bool RefreshAndPublishTransportTargetDirectory()
        {
            if (!_networkManager || !_networkManager.isServer)
                return false;

            // A transport can be assigned or swapped after this component's Awake. Resolve its
            // zero-configuration adapter on this cold event path rather than polling every frame.
            EnsureTransportAdapter();

            // The transport can report a connected listener one frame before PurrNet has
            // finished installing its server modules. Keep this best-effort publication
            // pending until SendToAll has a broadcaster instead of surfacing startup as an
            // exceptional migration failure.
            if (transportTargetDirectoryBroadcastOverride == null &&
                !_networkManager.HasModule<PlayersBroadcaster>(true))
                return false;

            var players = BuildTransportTargetPlayerSnapshot();
            var refreshedRecords = new List<HostMigrationTransportTargetRecord>();
            var context = _transportAdapter ? CreateCurrentContext() : null;
            for (int i = 0; i < players.Length; i++)
            {
                var player = players[i];
                if (player.isServer || player.isBot)
                    continue;

                if (_transportAdapter)
                {
                    try
                    {
                        if (_transportAdapter.TryGetAdvertisedTransportTarget(
                                context, player, out var target) && target.isValid)
                        {
                            refreshedRecords.Add(
                                new HostMigrationTransportTargetRecord(player, target));
                        }
                    }
                    catch (Exception e)
                    {
                        Debug.LogException(e, this);
                    }
                }

            }

            var records = MergeTransportTargetDirectory(players,
                _transportTargetDirectory, refreshedRecords);

            records.Sort((left, right) =>
                left.player.id.value.CompareTo(right.player.id.value));
            var previousDirectoryWasNonEmpty = _transportTargetDirectory.Count > 0;
            var changed = !TransportTargetDirectoriesEqual(
                _transportTargetDirectory, records);
            if (changed)
                ReplaceTransportTargetDirectory(records);

            if (!changed && _refreshedTransportTargetDirectoryForServerRole)
                return false;

            // Satisfy the cold-start latch even when there is nothing useful to send. Later
            // adapter/roster events still refresh immediately, without polling an empty
            // directory every frame.
            _refreshedTransportTargetDirectoryForServerRole = true;
            if (_transportTargetDirectory.Count == 0 && !previousDirectoryWasNonEmpty)
                return false;

            try
            {
                var snapshot = new HostMigrationTransportTargetSnapshot(
                    _transportTargetDirectory.ToArray());
                if (transportTargetDirectoryBroadcastOverride != null)
                    transportTargetDirectoryBroadcastOverride(snapshot);
                // Player addresses: never to a connection that has not logged in, as SendToAll would.
                else _networkManager.Send(_networkManager.players, snapshot, Channel.ReliableOrdered);
                return true;
            }
            catch (Exception e)
            {
                Debug.LogException(e, this);
                return false;
            }
        }

        private void SendTransportTargetDirectory(PlayerID player)
        {
            if (!_networkManager || !_networkManager.isServer || player.isServer ||
                _transportTargetDirectory.Count == 0)
                return;

            try
            {
                var snapshot = new HostMigrationTransportTargetSnapshot(
                    _transportTargetDirectory.ToArray());
                if (transportTargetDirectorySenderOverride != null)
                    transportTargetDirectorySenderOverride(player, snapshot);
                else _networkManager.Send(player, snapshot, Channel.ReliableOrdered);
            }
            catch (Exception e)
            {
                Debug.LogException(e, this);
            }
        }

        private void ReplaceTransportTargetDirectory(
            IReadOnlyList<HostMigrationTransportTargetRecord> records)
        {
            _transportTargetDirectory.Clear();
            if (records == null)
                return;

            for (int i = 0; i < records.Count; i++)
                _transportTargetDirectory.Add(records[i]);
        }

        private static bool ContainsTransportTarget(
            IReadOnlyList<HostMigrationTransportTargetRecord> records, PlayerID player)
        {
            for (int i = 0; i < records.Count; i++)
            {
                if (records[i].player == player)
                    return true;
            }

            return false;
        }

        private PlayerID[] BuildTransportTargetPlayerSnapshot()
        {
            var players = new List<PlayerID>(BuildPlayerSnapshot());
            if (_hasHandoffRequest)
                AddTransportTargetPlayers(players, _handoffRequest.expectedPlayers);
            if (_activeMigrationPlan != null)
                AddTransportTargetPlayers(players, _activeMigrationPlan.expectedPlayers);
            return players.ToArray();
        }

        private void AddTransportTargetPlayers(List<PlayerID> players,
            IReadOnlyList<PlayerID> candidates)
        {
            if (candidates == null)
                return;

            for (int i = 0; i < candidates.Count; i++)
            {
                var player = candidates[i];
                if (player.isServer || player.isBot || IsDepartedPlayer(player) ||
                    Contains(players, player))
                    continue;
                players.Add(player);
            }
        }

        private static bool TryGetTransportTargetRecord(
            IReadOnlyList<HostMigrationTransportTargetRecord> records, PlayerID player,
            out HostMigrationTransportTargetRecord record)
        {
            for (int i = 0; i < records.Count; i++)
            {
                if (records[i].player != player)
                    continue;
                record = records[i];
                return true;
            }

            record = default;
            return false;
        }

        internal static List<HostMigrationTransportTargetRecord>
            MergeTransportTargetDirectory(IReadOnlyList<PlayerID> players,
                IReadOnlyList<HostMigrationTransportTargetRecord> retainedRecords,
                IReadOnlyList<HostMigrationTransportTargetRecord> refreshedRecords)
        {
            var merged = new List<HostMigrationTransportTargetRecord>(players?.Count ?? 0);
            if (players == null)
                return merged;

            for (int i = 0; i < players.Count; i++)
            {
                var player = players[i];
                if (player.isServer || player.isBot || ContainsTransportTarget(merged, player))
                    continue;

                if (refreshedRecords != null && TryGetTransportTargetRecord(
                        refreshedRecords, player, out var refreshed) && refreshed.isValid)
                {
                    merged.Add(refreshed);
                    continue;
                }

                // Promotion can start before retained peers reconnect. Keep their last
                // healthy-host routes until a fresh connection replaces them or an explicit
                // roster/departure update removes them.
                if (retainedRecords != null && TryGetTransportTargetRecord(
                        retainedRecords, player, out var retained) && retained.isValid)
                    merged.Add(retained);
            }

            return merged;
        }

        private static bool TransportTargetDirectoriesEqual(
            IReadOnlyList<HostMigrationTransportTargetRecord> left,
            IReadOnlyList<HostMigrationTransportTargetRecord> right)
        {
            if (left.Count != right.Count)
                return false;

            for (int i = 0; i < left.Count; i++)
            {
                var leftRecord = left[i];
                var rightRecord = right[i];
                if (leftRecord.player != rightRecord.player ||
                    !string.Equals(leftRecord.provider, rightRecord.provider,
                        StringComparison.Ordinal) ||
                    !string.Equals(leftRecord.address, rightRecord.address,
                        StringComparison.Ordinal) ||
                    leftRecord.port != rightRecord.port ||
                    !string.Equals(leftRecord.sessionId, rightRecord.sessionId,
                        StringComparison.Ordinal) ||
                    !string.Equals(leftRecord.payload, rightRecord.payload,
                        StringComparison.Ordinal))
                    return false;
            }

            return true;
        }

        private void AddCachedPlayer(PlayerID player)
        {
            if (player.isServer || IsDepartedPlayer(player) || Contains(_cachedPlayers, player))
                return;

            _cachedPlayers.Add(player);
        }

        private void RemoveCachedPlayer(PlayerID player)
        {
            if (player.isServer)
                return;

            for (int i = _cachedPlayers.Count - 1; i >= 0; i--)
            {
                if (_cachedPlayers[i] == player)
                    _cachedPlayers.RemoveAt(i);
            }
        }

        private bool TryMarkCurrentHostDeparted(out string failure)
        {
            failure = null;

            if (!_hasCurrentHostPlayer || _currentHostPlayer.isServer)
            {
                failure = "Host migration cannot start because the authoritative host player was not received before disconnect.";
                return false;
            }

            if (_hasLocalPlayer && _currentHostPlayer == _cachedLocalPlayer)
            {
                failure = "Host migration cannot start because the local player is still recorded as the authoritative host.";
                return false;
            }

            MarkDepartedPlayer(_currentHostPlayer);
            return true;
        }

        private void MarkDepartedPlayer(PlayerID player)
        {
            if (player.isServer)
                return;

            RemoveCachedPlayer(player);

            if (!Contains(_departedPlayers, player))
                _departedPlayers.Add(player);
        }

        private void UnmarkDepartedPlayer(PlayerID player)
        {
            if (player.isServer)
                return;

            for (int i = _departedPlayers.Count - 1; i >= 0; i--)
            {
                if (_departedPlayers[i] == player)
                    _departedPlayers.RemoveAt(i);
            }
        }

        private bool IsDepartedPlayer(PlayerID player)
        {
            return !player.isServer && Contains(_departedPlayers, player);
        }

        private bool IsRecoveryExcludedPlayer(PlayerID player)
        {
            return _recoveryExcludedPlayers.Contains(player);
        }

        private void ExcludeFailedRecoveryCandidate(PlayerID player)
        {
            if (player.isServer || player.isBot)
                return;

            _recoveryExcludedPlayers.Remove(player);
            _recoveryExcludedPlayers.Add(player);
        }

        private void ClearRecoveryExcludedPlayer()
        {
            _recoveryExcludedPlayers.Clear();
        }

        private void ClearHandoffRequest()
        {
            _handoffRequest = default;
            _hasHandoffRequest = false;
            _handoffPivotedToUnclean = false;
            _handoffLostBeforeCommit = false;
        }

        private void ClearHandoffAuthorization()
        {
            _handoffAuthorization = default;
            _hasHandoffAuthorization = false;
        }

        private void ClearHandoffCommit()
        {
            _handoffCommit = default;
            _hasHandoffCommit = false;
        }

        private void RecordPendingHandoffAcknowledgement(HostMigrationHandoffRequest request)
        {
            _pendingHandoffAcknowledgementRequest = request;
            _hasPendingHandoffAcknowledgementRequest = true;
        }

        private void ClearPendingHandoffAcknowledgement()
        {
            _pendingHandoffAcknowledgementRequest = default;
            _hasPendingHandoffAcknowledgementRequest = false;
        }

        internal void StartHostHandoffAcknowledgements(HostMigrationHandoffRequest request)
        {
            _pendingHandoffAcknowledgements.Clear();
            _activeHandoffRequest = request;
            _hasActiveHandoffRequest = true;
            _activeHandoffSelectedPlayerDeparted = false;
            _activeHandoffPeerSendFailed = false;
            _activeHostHandoffAuthorization = default;
            _hasActiveHostHandoffAuthorization = false;

            for (int i = 0; i < _cachedPlayers.Count; i++)
            {
                var player = _cachedPlayers[i];

                if (player.isServer || player.isBot ||
                    player == request.leavingHostPlayer ||
                    IsDepartedPlayer(player) ||
                    Contains(_pendingHandoffAcknowledgements, player))
                    continue;

                _pendingHandoffAcknowledgements.Add(player);
            }
        }

        internal bool TryValidatePostAuthorizationCommitBarrier(out string failure)
        {
            string compatibilityFailure = null;
            if (!_hasActiveHandoffRequest ||
                !TryValidateHandoffCompatibility(_activeHandoffRequest,
                    out compatibilityFailure))
            {
                failure = "Host handoff aborted before commit because its compatibility " +
                          $"contract is no longer valid: {compatibilityFailure}";
                return false;
            }

            if (_activeHandoffSelectedPlayerDeparted)
            {
                failure =
                    "Host handoff aborted because the selected replacement host disconnected during authorization.";
                return false;
            }

            if (_activeHandoffPeerSendFailed)
            {
                failure =
                    "Host handoff aborted because a joining peer could not receive the READY request during authorization.";
                return false;
            }

            if (!TryValidateHostHandoffCandidateReadiness(
                    CreateCurrentContext(), _activeHandoffRequest.promotedPlayer,
                    out var readinessFailure))
            {
                failure = "Host handoff aborted because the selected replacement is no longer " +
                          $"ready: {readinessFailure}";
                return false;
            }

            if (_pendingHandoffAcknowledgements.Count > 0)
            {
                failure =
                    "Host handoff aborted because membership changed before commit and not every peer was READY.";
                return false;
            }

            failure = null;
            return true;
        }

        private void HandleHandoffPlayerJoined(PlayerID player)
        {
            if (!_hasActiveHandoffRequest || player.isServer || player.isBot ||
                player == _activeHandoffRequest.leavingHostPlayer)
                return;

            try
            {
                if (handoffPeerSenderOverride != null)
                {
                    if (!handoffPeerSenderOverride(player, _activeHandoffRequest))
                        throw new InvalidOperationException("The handoff peer sender rejected the request.");

                    if (!_hostHandoffCommitted &&
                        !Contains(_pendingHandoffAcknowledgements, player))
                        _pendingHandoffAcknowledgements.Add(player);
                    return;
                }

                _networkManager.Send(player, _activeHandoffRequest, Channel.ReliableOrdered);

                if (_hostHandoffCommitted)
                {
                    var commit = new HostMigrationHandoffCommit(_activeHandoffRequest.requestId,
                        _activeHandoffRequest.leavingHostPlayer,
                        _activeHandoffRequest.promotedPlayer,
                        _activeHandoffRequest.nextHostTerm);
                    _networkManager.Send(player, commit, Channel.ReliableOrdered);

                    if (player == _activeHandoffRequest.promotedPlayer &&
                        _hasActiveHostHandoffAuthorization)
                        _networkManager.Send(player, _activeHostHandoffAuthorization,
                            Channel.ReliableOrdered);
                }
                else if (!Contains(_pendingHandoffAcknowledgements, player))
                {
                    _pendingHandoffAcknowledgements.Add(player);
                }

                FlushTransportSends();
            }
            catch (Exception e)
            {
                if (!_hostHandoffCommitted)
                    _activeHandoffPeerSendFailed = true;
                Debug.LogException(e, this);
            }
        }

        private void ClearHostHandoffAcknowledgements()
        {
            _pendingHandoffAcknowledgements.Clear();
            _activeHandoffRequest = default;
            _hasActiveHandoffRequest = false;
            _activeHandoffSelectedPlayerDeparted = false;
            _activeHandoffPeerSendFailed = false;
            _activeHostHandoffAuthorization = default;
            _hasActiveHostHandoffAuthorization = false;
        }

        private void RemovePendingHandoffAcknowledgement(PlayerID player)
        {
            if (!_hasActiveHandoffRequest)
                return;

            for (int i = _pendingHandoffAcknowledgements.Count - 1; i >= 0; i--)
            {
                if (_pendingHandoffAcknowledgements[i] == player)
                    _pendingHandoffAcknowledgements.RemoveAt(i);
            }
        }

        private bool SendHandoffAcknowledgement(HostMigrationHandoffRequest request)
        {
            if (handoffAcknowledgementSenderOverride != null)
                return handoffAcknowledgementSenderOverride(request);

            if (!_networkManager ||
                !_networkManager.isClient ||
                _networkManager.clientState != ConnectionState.Connected)
                return false;

            _networkManager.SendToServer(new HostMigrationHandoffAcknowledgement(request.requestId,
                request.leavingHostPlayer, request.promotedPlayer, request.protocolVersion,
                request.compatibilityFingerprint), Channel.ReliableOrdered);
            FlushTransportSends();
            return true;
        }

        private bool SendPendingHandoffAcknowledgement()
        {
            if (!_hasPendingHandoffAcknowledgementRequest)
                return false;

            var request = _pendingHandoffAcknowledgementRequest;
            if (!SendHandoffAcknowledgement(request))
                return false;

            ClearPendingHandoffAcknowledgement();
            return true;
        }

        private void FlushTransportSends()
        {
            var transport = _networkManager ? _networkManager.rawTransport ?? _networkManager.currentTransport : null;
            transport?.SendMessages(Time.unscaledDeltaTime);
        }

        private void TryBroadcastHandoffAbort(HostMigrationHandoffRequest request, string reason)
        {
            var abort = new HostMigrationHandoffAbort(request.requestId,
                request.leavingHostPlayer, request.promotedPlayer, reason);
            try
            {
                if (handoffAbortSenderOverride != null)
                {
                    handoffAbortSenderOverride(abort);
                    return;
                }

                if (!_networkManager || !_networkManager.isServer)
                    return;

                _networkManager.Send(_networkManager.players, abort, Channel.ReliableOrdered);
                FlushTransportSends();
            }
            catch (Exception e)
            {
                Debug.LogException(e, this);
            }
        }

        private bool TryStartPendingHandoffRequestMigration()
        {
            if (!_hasPendingHandoffAcknowledgementRequest || isMigrating)
                return false;

            PreserveClientStateForHostMigration();
            return BeginMigration(true);
        }

        private bool CanBeginMigration()
        {
            if (!isActiveAndEnabled || isMigrating)
                return false;

            BindNetworkManager();

            return !HostMigrationNetworkTransition.IsInProgress(_networkManager) &&
                   _lastObservedClientState != ConnectionState.Connecting &&
                   _lastObservedClientState != ConnectionState.Disconnecting &&
                   (!_networkManager ||
                    (_networkManager.clientState != ConnectionState.Connecting &&
                     _networkManager.clientState != ConnectionState.Disconnecting));
        }

        private uint NextHandoffRequestId()
        {
            if (_nextHandoffRequestId == 0)
                _nextHandoffRequestId = 1;

            return _nextHandoffRequestId++;
        }

        private void PreserveClientStateForHostMigration()
        {
            if (_preservedClientStateForHostMigration || !_networkManager)
                return;

            _networkManager.PreserveClientStateForHostMigration();
            _preservedClientStateForHostMigration = true;
        }

        private void CompleteClientStatePreservation()
        {
            _preservedClientStateForHostMigration = false;
        }

        private void ReleaseClientStateForHostMigration()
        {
            if (!_preservedClientStateForHostMigration)
                return;

            if (_networkManager)
                _networkManager.ReleaseClientStateForHostMigration();

            _preservedClientStateForHostMigration = false;
        }

        private void EnsureTransportAdapter()
        {
            if (!_networkManager)
                return;

            // An adapter the game assigned is the game's choice; only the zero-configuration one follows the transport.
            if (_transportAdapter && _transportAdapter != _runtimeTransportAdapter)
                return;

            var transport = _networkManager.rawTransport ?? _networkManager.currentTransport;
            Type wanted = null;
            if (transport is PurrTransport)
                wanted = typeof(PurrTransportRelayHostMigrationAdapter);
            else if (transport is IHostMigrationPeerEndpointTransport peerTransport &&
                     peerTransport.supportsPeerHostMigration)
                wanted = typeof(PeerEndpointHostMigrationTransportAdapter);

            if (_runtimeTransportAdapter && _runtimeTransportAdapter.GetType() == wanted)
            {
                _transportAdapter = _runtimeTransportAdapter;
                return;
            }

            // Games pick their transport at runtime (relay in the editor, Steam or UDP in builds): drop the adapter
            // made for the previous one.
            if (_runtimeTransportAdapter)
            {
                if (_transportAdapter == _runtimeTransportAdapter)
                    _transportAdapter = null;
                DestroyRuntimeTransportAdapter();
                _runtimeTransportAdapter = null;
            }

            if (wanted == null)
                return;

            _runtimeTransportAdapter = (HostMigrationTransportAdapter)ScriptableObject.CreateInstance(wanted);

            _runtimeTransportAdapter.hideFlags = HideFlags.HideAndDontSave;
            _transportAdapter = _runtimeTransportAdapter;
        }

        private void DestroyRuntimeTransportAdapter()
        {
            if (!_runtimeTransportAdapter)
                return;

            if (Application.isPlaying)
                Destroy(_runtimeTransportAdapter);
            else DestroyImmediate(_runtimeTransportAdapter);
        }

        private IEnumerator RunEnumeratorSafely(IEnumerator routine, double deadline,
            string operation, CoroutineExecutionResult result)
        {
            if (routine == null)
            {
                result.Fail($"{operation} did not return a coroutine.");
                yield break;
            }

            var stack = new Stack<IEnumerator>();
            stack.Push(routine);

            try
            {
                while (stack.Count > 0)
                {
                    if (Time.realtimeSinceStartupAsDouble >= deadline)
                    {
                        result.Fail($"{operation} timed out after {_migrationTimeoutSeconds:0.###} seconds.");
                        yield break;
                    }

                    var currentRoutine = stack.Peek();
                    bool movedNext;
                    object current = null;
                    try
                    {
                        movedNext = currentRoutine.MoveNext();
                        if (movedNext)
                            current = currentRoutine.Current;
                    }
                    catch (Exception e)
                    {
                        result.Fail($"{operation} failed: {e.Message}");
                        yield break;
                    }

                    if (!movedNext)
                    {
                        DisposeEnumerator(stack.Pop());
                        continue;
                    }

                    if (current is IEnumerator nested && current is not CustomYieldInstruction)
                    {
                        stack.Push(nested);
                        continue;
                    }

                    yield return current;
                }

                result.Succeed();
            }
            finally
            {
                DisposeEnumerators(stack);
            }
        }

        private IEnumerator RunCommittedHostShutdown(double claimDeadline,
            CoroutineExecutionResult result)
        {
            if (!_networkManager)
            {
                result.Succeed();
                yield break;
            }

            TryStopClientRole();

            // Give the authorized relay claim the remainder of the migration window to fence the
            // old server. Client stop is retried without prematurely stopping the relay host.
            var nextClientStopAttempt = Time.realtimeSinceStartupAsDouble + 0.25d;
            bool waitForClaim = _transportAdapter && _transportAdapter.keepsLeavingHostServerUntilClaimed;
            while (waitForClaim && _networkManager.serverState != ConnectionState.Disconnected &&
                   Time.realtimeSinceStartupAsDouble < claimDeadline)
            {
                if (Time.realtimeSinceStartupAsDouble >= nextClientStopAttempt)
                {
                    TryStopClientRole();
                    nextClientStopAttempt = Time.realtimeSinceStartupAsDouble + 0.25d;
                }

                yield return null;
            }

            var shutdownDeadline = Time.realtimeSinceStartupAsDouble + RoleShutdownGraceSeconds;
            var nextStopAttempt = 0d;
            while ((_networkManager.clientState != ConnectionState.Disconnected ||
                    _networkManager.serverState != ConnectionState.Disconnected) &&
                   Time.realtimeSinceStartupAsDouble < shutdownDeadline)
            {
                if (Time.realtimeSinceStartupAsDouble >= nextStopAttempt)
                {
                    TryStopClientRole();
                    TryStopServerRole();
                    nextStopAttempt = Time.realtimeSinceStartupAsDouble + 0.25d;
                }

                yield return null;
            }

            var exceededShutdownGrace =
                _networkManager.clientState != ConnectionState.Disconnected ||
                _networkManager.serverState != ConnectionState.Disconnected;

            // COMMIT cannot return to an idle host. If normal role teardown exceeds its bounded
            // grace period, stay in a terminal draining state and keep making idempotent stop
            // requests until PurrNet confirms both roles are gone. This may outlive the caller's
            // handoff timeout, just like indeterminate activation reconciliation.
            while (_networkManager &&
                   (_networkManager.clientState != ConnectionState.Disconnected ||
                    _networkManager.serverState != ConnectionState.Disconnected))
            {
                TryStopClientRole();
                TryStopServerRole();
                yield return new WaitForSecondsRealtime(0.25f);
            }

            if (exceededShutdownGrace)
                result.Fail("Host handoff exceeded its shutdown grace period before the leaving host roles stopped.");
            else result.Succeed();
        }

        private void TryStopClientRole()
        {
            if (!_networkManager || _networkManager.clientState == ConnectionState.Disconnected)
                return;

            _isStoppingRole = true;
            try
            {
                _networkManager.StopClient();
            }
            catch (Exception e)
            {
                Debug.LogException(e, this);
            }
            finally
            {
                _isStoppingRole = false;
            }
        }

        private void TryStopServerRole()
        {
            if (!_networkManager || _networkManager.serverState == ConnectionState.Disconnected)
                return;

            try
            {
                _networkManager.StopServer();
            }
            catch (Exception e)
            {
                Debug.LogException(e, this);
            }
        }

        private IEnumerator RunEnumeratorBounded(IEnumerator routine, double deadline,
            string operation, CoroutineExecutionResult result)
        {
            _preparationWorker = StartCoroutine(RunEnumeratorSafely(routine, deadline, operation, result));
            while (!result.finished && Time.realtimeSinceStartupAsDouble < deadline)
                yield return null;

            if (result.finished)
            {
                _preparationWorker = null;
                yield break;
            }

            if (_preparationWorker != null)
                StopCoroutine(_preparationWorker);

            _preparationWorker = null;

            result.Fail($"{operation} timed out after {_migrationTimeoutSeconds:0.###} seconds.");
        }

        private static void DisposeEnumerators(Stack<IEnumerator> stack)
        {
            while (stack.Count > 0)
                DisposeEnumerator(stack.Pop());
        }

        private static void DisposeEnumerator(IEnumerator routine)
        {
            if (routine is not IDisposable disposable)
                return;

            try
            {
                disposable.Dispose();
            }
            catch
            {
                // Cleanup must continue even if a third-party enumerator has a broken Dispose implementation.
            }
        }

        private void FinishMigrationFailure(HostMigrationPlan plan, HostMigrationContext context, string reason)
        {
            var restoreLeavingHost = _hasHandoffRequest && !_handoffPivotedToUnclean &&
                                     !HasMatchingHandoffCommit();
            var leavingHost = restoreLeavingHost ? _handoffRequest.leavingHostPlayer : default;
            _migrationCancellation?.Cancel();
            CancelAdapterPreparation(plan, context);
            ClearHandoffRequest();
            ClearHandoffAuthorization();
            ClearHandoffCommit();
            ClearPendingHandoffAcknowledgement();
            ClearRecoveryExcludedPlayer();
            ReleaseClientStateForHostMigration();
            // A failed transition keeps the state itself, also for a BeginMigration() that never asked for it.
            if (_networkManager && _networkManager.isClientStatePreservedForHostMigration)
                _networkManager.ReleaseClientStateForHostMigration();

            if (restoreLeavingHost)
            {
                UnmarkDepartedPlayer(leavingHost);
                AddCachedPlayer(leavingHost);
            }

            DisposeMigrationCancellation();
            ClearActiveMigration();
            _migrationActive = false;
            _migrationRoutine = null;
            ReportFailure(reason);
        }

        private void FinishHostHandoffFailure(HostMigrationPlan plan, HostMigrationContext context, string reason)
        {
            if (!_hostHandoffCommitted && _hasActiveHandoffRequest)
                TryBroadcastHandoffAbort(_activeHandoffRequest, reason);

            CancelAdapterPreparation(plan, context);
            ClearHostHandoffAcknowledgements();
            ClearHandoffRequest();
            ClearHandoffAuthorization();
            ClearHandoffCommit();
            ClearRecoveryExcludedPlayer();

            if (!_hostHandoffCommitted && _hasLocalPlayer)
            {
                UnmarkDepartedPlayer(_cachedLocalPlayer);
                AddCachedPlayer(_cachedLocalPlayer);
            }

            _hostHandoffCommitted = false;
            ClearActiveMigration();
            _migrationActive = false;
            _migrationRoutine = null;
            ReportFailure(reason);
        }

        private void FinishMigrationSuccess(HostMigrationPlan plan)
        {
            DisposeMigrationCancellation();
            ClearHostHandoffAcknowledgements();
            ClearRecoveryExcludedPlayer();
            _hostHandoffCommitted = false;
            ClearActiveMigration();
            _migrationActive = false;
            _migrationRoutine = null;

            RaisePlanNotification(migrationCompleted, plan);
            TrackPromotedHostReady(plan);
        }

        // With Migrate As Host, PurrNet starts the promoted peer's client after the server listens, so isHost is
        // still false when migrationCompleted fires. Report the moment the local client is back and logged in:
        // the client transport reaches Connected (isHost true) before the login gives it a PlayerID.
        internal void TrackPromotedHostReady(HostMigrationPlan plan)
        {
            _pendingHostReadyPlan = null;
            if (plan == null || !plan.shouldPromote)
                return;

            if (IsLocalHostReady())
            {
                RaisePlanNotification(migrationHostReady, plan);
                return;
            }

            if (MigratesAsHost())
                _pendingHostReadyPlan = plan;
        }

        private void RaiseHostReadyIfBack()
        {
            if (_pendingHostReadyPlan == null || !IsLocalHostReady())
                return;

            var plan = _pendingHostReadyPlan;
            _pendingHostReadyPlan = null;
            RaisePlanNotification(migrationHostReady, plan);
        }

        private bool IsLocalHostReady()
        {
            if (isLocalHostOverride != null)
                return isLocalHostOverride();
            return _networkManager && _networkManager.isHost && _networkManager.isLocalPlayerReady;
        }

        private bool MigratesAsHost()
        {
            if (migratesAsHostOverride != null)
                return migratesAsHostOverride();
            return _networkManager && _networkManager.networkRules &&
                   _networkManager.networkRules.ShouldMigrateAsHost();
        }

        private void RaisePlanNotification(Action<HostMigrationPlan> handlers, HostMigrationPlan plan)
        {
            if (handlers == null)
                return;

            foreach (Action<HostMigrationPlan> callback in handlers.GetInvocationList())
            {
                try
                {
                    callback(plan);
                }
                catch (Exception e)
                {
                    Debug.LogException(e, this);
                }
            }
        }

        private void DisposeMigrationCancellation()
        {
            _migrationCancellation?.Dispose();
            _migrationCancellation = null;
        }

        private void SetActiveMigration(HostMigrationPlan plan, HostMigrationContext context)
        {
            _activeMigrationPlan = plan;
            _activeMigrationContext = context;
        }

        private void ClearActiveMigration()
        {
            _activeMigrationPlan = null;
            _activeMigrationContext = null;
            _migrationAttemptId = null;
            _requiresAuthoritativeCompletion = false;
            _isOutgoingHostHandoff = false;
        }

        private bool ShouldRetryPreparationFailure(HostMigrationPlan plan,
            HostMigrationContext context, string failure, out string policyFailure)
        {
            policyFailure = null;
            if (plan == null || !plan.transportAdapter)
                return false;

            try
            {
                if (context != null && context.isHandoffRecovery &&
                    plan.transportAdapter.ShouldPivotCommittedHandoffAfterPreparationFailure(
                        plan, context, failure))
                {
                    // COMMIT is already externally observable. A stale/expired private grant
                    // cannot turn that distributed decision back into an ordinary terminal
                    // failure; discard it and resolve the relay's current phase as unclean
                    // recovery under the same authoritative migration ownership.
                    EnterIrreversibleHandoffRecovery();
                    return true;
                }

                return plan.transportAdapter.ShouldRetryAfterPreparationFailure(
                    plan, context, failure);
            }
            catch (Exception e)
            {
                policyFailure =
                    $"Host migration preparation recovery policy failed: {e.Message}";
                return false;
            }
        }

        private void PrepareForMigrationRetry(HostMigrationPlan plan,
            HostMigrationContext context, bool handoffReadyPhaseCompleted,
            bool excludePromotedPlayer)
        {
            CancelAdapterPreparation(plan, context);
            if (excludePromotedPlayer && plan != null)
                ExcludeFailedRecoveryCandidate(plan.promotedPlayer);
            if (_hasHandoffRequest && handoffReadyPhaseCompleted)
                EnterIrreversibleHandoffRecovery();

            if (_migrationCancellation?.IsCancellationRequested == true)
            {
                _migrationCancellation.Dispose();
                _migrationCancellation = new CancellationTokenSource();
            }
        }

        private void CancelAdapterPreparation(HostMigrationPlan plan, HostMigrationContext context)
        {
            if (plan == null || !plan.transportAdapter)
                return;

            try
            {
                plan.transportAdapter.CancelPreparation(plan, context);
            }
            catch (Exception e)
            {
                Debug.LogException(e, this);
            }
        }

        // ended: a callback ended this migration itself (the player left), so the caller stops without reporting more.
        private bool TryRaisePlanEvent(Action<HostMigrationPlan> handlers, HostMigrationPlan plan,
            string eventName, out string failure, out bool ended)
        {
            failure = null;
            ended = false;
            if (handlers == null)
                return true;

            var run = _migrationRun;
            foreach (Action<HostMigrationPlan> callback in handlers.GetInvocationList())
            {
                try
                {
                    callback(plan);
                }
                catch (Exception e)
                {
                    failure ??= $"Host migration {eventName} callback failed: {e.Message}";
                    Debug.LogException(e, this);
                }

                if (run != _migrationRun || !_migrationActive)
                {
                    ended = true;
                    return false;
                }
            }

            return failure == null;
        }

        private void ReportFailure(string reason)
        {
            if (string.IsNullOrWhiteSpace(reason))
                reason = "Host migration failed.";

            Debug.LogWarning(reason, this);
            if (migrationFailed == null)
                return;

            foreach (Action<string> callback in migrationFailed.GetInvocationList())
            {
                try
                {
                    callback(reason);
                }
                catch (Exception e)
                {
                    Debug.LogException(e, this);
                }
            }
        }

        private void ReportAbort(string reason)
        {
            if (string.IsNullOrWhiteSpace(reason))
                reason = "Host handoff was aborted by the leaving host.";

            if (migrationAborted == null)
                return;

            foreach (Action<string> callback in migrationAborted.GetInvocationList())
            {
                try
                {
                    callback(reason);
                }
                catch (Exception e)
                {
                    Debug.LogException(e, this);
                }
            }
        }

        private static bool Contains(List<PlayerID> players, PlayerID player)
        {
            for (int i = 0; i < players.Count; i++)
            {
                if (players[i] == player)
                    return true;
            }

            return false;
        }

        private sealed class CoroutineExecutionResult
        {
            public bool succeeded { get; private set; }

            public string failure { get; private set; }

            public bool finished { get; private set; }

            public void Succeed()
            {
                succeeded = true;
                failure = null;
                finished = true;
            }

            public void Fail(string reason)
            {
                succeeded = false;
                failure = string.IsNullOrWhiteSpace(reason) ? "Host migration operation failed." : reason;
                finished = true;
            }
        }
    }
}
