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

        [Header("Host Handoff")]
        [FormerlySerializedAs("_hostHandoffDisconnectDelaySeconds")]
        [SerializeField, Min(0f)] private float _hostHandoffTimeoutSeconds = 2f;
        [SerializeField, Tooltip("Optional stable build/configuration identifier included in graceful " +
                                 "PREPARE/READY. Leave empty for protocol-only best-effort compatibility.")]
        private string _handoffCompatibilityId;

        private readonly List<PlayerID> _cachedPlayers = new List<PlayerID>();
        private readonly List<PlayerID> _departedPlayers = new List<PlayerID>();
        private readonly List<PlayerID> _pendingHandoffAcknowledgements = new List<PlayerID>();
        private readonly List<HostMigrationTransportTargetRecord> _transportTargetDirectory = new();

        private NetworkManager _boundNetworkManager;
        private Coroutine _migrationRoutine;
        private bool _migrationActive;
        private Coroutine _preparationWorker;
        private CancellationTokenSource _migrationCancellation;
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
        private PlayerID _recoveryExcludedPlayer;
        private bool _hasRecoveryExcludedPlayer;
        private string _migrationAttemptId;
        private bool _requiresAuthoritativeCompletion;
        private bool _isOutgoingHostHandoff;
        private HostMigrationTransitionOptions _reportedCompletedRoster;
        private bool _hasReportedCompletedRoster;
        private HostMigrationTransitionOptions _pendingRosterCleanupTransition;
        private double _pendingRosterCleanupDeadline;
        internal Func<HostMigrationHandoffRequest, bool> handoffAcknowledgementSenderOverride;
        internal Action<HostMigrationHandoffAbort> handoffAbortSenderOverride;
        internal Func<PlayerID, HostMigrationHandoffRequest, bool> handoffPeerSenderOverride;
        internal Func<PlayerID, bool> handoffCandidateConnectionReadinessOverride;
        internal Func<PlayerID, string> handoffCandidateSceneReadinessFailureOverride;
        internal Action<HostMigrationTransportTargetSnapshot> transportTargetDirectoryBroadcastOverride;
        internal Action<PlayerID, HostMigrationTransportTargetSnapshot> transportTargetDirectorySenderOverride;

        public event Action<HostMigrationPlan> planSelected;
        public event Action<HostMigrationPlan> beforePromote;
        public event Action<HostMigrationPlan> beforeTransfer;
        public event Action<HostMigrationPlan> migrationCompleted;
        public event Action<PlayerID, HostMigrationTransitionOptions> migrationPlayerReady;
        public event Action<HostMigrationTransitionOptions> migrationRosterCompleted;
        public event Action<string> migrationFailed;
        public event Action<string> migrationAborted;

        public HostMigrationPlan lastPlan { get; private set; }

        public bool hasCurrentHostPlayer => _hasCurrentHostPlayer;

        public PlayerID currentHostPlayer => _currentHostPlayer;

        public uint currentHostTerm => _currentHostTerm;

        public string currentSessionId => _currentSessionId ?? string.Empty;

        /// <summary>
        /// Expected players whose migration readiness is still unresolved. A promoted host gives
        /// them one migration-timeout grace period to reconnect, then treats the remaining peers
        /// as departed. Coordinators may confirm departures earlier through the APIs below.
        /// </summary>
        public IReadOnlyList<PlayerID> pendingHostMigrationPlayers =>
            _networkManager ? _networkManager.pendingHostMigrationPlayers : Array.Empty<PlayerID>();

        public bool isHostMigrationRosterPending => pendingHostMigrationPlayers.Count > 0;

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

                return _networkManager && _networkManager.isHostMigrationTransitionInProgress;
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
            if (_pendingRosterCleanupTransition.canReconcile)
                TryFinalizeExpiredHostMigrationRoster();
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

                UnbindNetworkManager();
                return;
            }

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

        /// <summary>
        /// Applies a coordinator-confirmed departure to the promoted server's retained roster.
        /// The session and host term are an exact fence; stale decisions are ignored by PurrNet.
        /// </summary>
        public bool ConfirmHostMigrationPlayerDeparture(PlayerID player,
            string sessionId, uint hostTerm)
        {
            BindNetworkManager();
            if (!_networkManager)
                throw new InvalidOperationException(
                    "A NetworkManager is required to confirm a host-migration departure.");

            var transition = new HostMigrationTransitionOptions(sessionId, hostTerm);
            var confirmed = _networkManager.ConfirmHostMigrationPlayerDeparture(player, transition);
            if (confirmed)
                TryReportHostMigrationRosterCompleted(_networkManager.hostMigrationSession);
            return confirmed;
        }

        public bool ConfirmHostMigrationPlayerDeparture(PlayerID player,
            HostMigrationPlan plan)
        {
            if (plan == null)
                throw new ArgumentNullException(nameof(plan));

            return ConfirmHostMigrationPlayerDeparture(player,
                plan.target.sessionId, plan.hostTerm);
        }

        /// <summary>
        /// Reconciles the original expected roster with a coordinator-authoritative active list.
        /// Post-promotion joins are never removed by this operation.
        /// </summary>
        public int FinalizeHostMigrationRoster(string sessionId, uint hostTerm,
            IReadOnlyList<PlayerID> activePlayers)
        {
            if (activePlayers == null)
                throw new ArgumentNullException(nameof(activePlayers));

            BindNetworkManager();
            if (!_networkManager)
                throw new InvalidOperationException(
                    "A NetworkManager is required to finalize a host-migration roster.");

            var transition = new HostMigrationTransitionOptions(sessionId, hostTerm);
            var removed = _networkManager.FinalizeHostMigrationRoster(transition, activePlayers);
            TryReportHostMigrationRosterCompleted(_networkManager.hostMigrationSession);
            return removed;
        }

        public int FinalizeHostMigrationRoster(HostMigrationPlan plan,
            IReadOnlyList<PlayerID> activePlayers)
        {
            if (plan == null)
                throw new ArgumentNullException(nameof(plan));

            return FinalizeHostMigrationRoster(plan.target.sessionId,
                plan.hostTerm, activePlayers);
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

        private IEnumerator RunMigration(bool skipDelay)
        {
            var deadline = Time.realtimeSinceStartupAsDouble + _migrationTimeoutSeconds;
            _migrationCancellation?.Dispose();
            _migrationCancellation = new CancellationTokenSource();

            if (!skipDelay && _migrationDelaySeconds > 0f)
            {
                var delayUntil = Time.realtimeSinceStartupAsDouble + _migrationDelaySeconds;
                while (Time.realtimeSinceStartupAsDouble < delayUntil)
                    yield return null;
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

                if (!_handoffPivotedToUnclean && !HasMatchingHandoffCommit())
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
                    deadline = double.PositiveInfinity;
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
                    // ownership until a relay-authoritative winner is ready or a deterministic
                    // local configuration error makes recovery impossible.
                    _requiresAuthoritativeCompletion = true;
                    deadline = double.PositiveInfinity;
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
                    yield return null;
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
                    yield return null;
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
                    yield return null;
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
                    yield return null;
                    goto RetryMigrationAttempt;
                }

                FinishMigrationFailure(plan, context, retryPolicyFailure ?? failure);
                yield break;
            }

            targetHostTerm = plan.hostTerm != 0 ? plan.hostTerm : targetHostTerm;

            lastPlan = plan;
            SetActiveMigration(plan, context);
            if (!TryRaisePlanEvent(planSelected, plan, "planSelected", out failure))
            {
                FinishMigrationFailure(plan, context, failure);
                yield break;
            }

            var transitionEvent = plan.shouldPromote ? beforePromote : beforeTransfer;
            var transitionEventName = plan.shouldPromote ? "beforePromote" : "beforeTransfer";
            if (!TryRaisePlanEvent(transitionEvent, plan, transitionEventName, out failure))
            {
                FinishMigrationFailure(plan, context, failure);
                yield break;
            }

            var remainingSeconds = double.IsPositiveInfinity(deadline)
                ? _migrationTimeoutSeconds
                : Mathf.Max(0.1f, (float)(deadline - Time.realtimeSinceStartupAsDouble));
            Task<HostMigrationTransitionResult> transitionTask = null;
            string transitionStartFailure = null;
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
                    yield return null;
                    goto RetryMigrationAttempt;
                }

                FinishMigrationFailure(plan, context,
                    retryPolicyFailure ?? transitionStartFailure);
                yield break;
            }

            while (!transitionTask.IsCompleted &&
                   (double.IsPositiveInfinity(deadline) ||
                    Time.realtimeSinceStartupAsDouble < deadline))
                yield return null;

            var orchestratorTimedOut = false;
            if (!transitionTask.IsCompleted)
            {
                orchestratorTimedOut = true;
                _migrationCancellation.Cancel();
                var rollbackDeadline = Time.realtimeSinceStartupAsDouble + TransitionRollbackGraceSeconds;
                while (!transitionTask.IsCompleted &&
                       Time.realtimeSinceStartupAsDouble < rollbackDeadline)
                    yield return null;

                if (!transitionTask.IsCompleted)
                {
                    // The task may still authenticate, activate, or roll back roles. Retain
                    // exclusive migration ownership until it produces a typed outcome; clearing
                    // state here would allow a second transition to overlap an unknown first one.
                    _requiresAuthoritativeCompletion = true;
                    while (!transitionTask.IsCompleted)
                        yield return null;
                }
            }

            HostMigrationTransitionResult transitionResult = default;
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
                if (ShouldRetryPreparationFailure(plan, context, transitionExecutionFailure,
                        out var retryPolicyFailure) &&
                    Time.realtimeSinceStartupAsDouble < deadline)
                {
                    PrepareForMigrationRetry(plan, context, handoffReadyPhaseCompleted,
                        plan.shouldPromote);
                    while (_networkManager &&
                           _networkManager.isHostMigrationTransitionInProgress &&
                           Time.realtimeSinceStartupAsDouble < deadline)
                        yield return null;

                    if (Time.realtimeSinceStartupAsDouble < deadline &&
                        (!_networkManager || !_networkManager.isHostMigrationTransitionInProgress))
                    {
                        yield return null;
                        goto RetryMigrationAttempt;
                    }
                }

                FinishMigrationFailure(plan, context,
                    retryPolicyFailure ?? transitionExecutionFailure);
                yield break;
            }

            if (orchestratorTimedOut && !transitionResult.succeeded &&
                transitionResult.status != HostMigrationTransitionStatus.Indeterminate)
            {
                FinishMigrationFailure(plan, context,
                    $"Host migration transition timed out after {_migrationTimeoutSeconds:0.###} seconds.");
                yield break;
            }

            if (transitionResult.status == HostMigrationTransitionStatus.Indeterminate)
            {
                // A dispatched activation is a distributed point of no return: cancelling or
                // rolling back locally can kill the authoritative host after the relay already
                // committed it. PurrNet preserves the fully-ready roles and exact descriptor;
                // replay activation in bounded uncancelled batches after the caller's expired
                // deadline. Each batch rechecks the preserved role graph; the relay eventually
                // proves exact success or a terminal fence, then we either commit or re-elect.
                _requiresAuthoritativeCompletion = true;
                deadline = double.PositiveInfinity;
                while (transitionResult.status == HostMigrationTransitionStatus.Indeterminate)
                {
                    while (_networkManager &&
                           _networkManager.isHostMigrationTransitionInProgress)
                        yield return null;

                    Task<HostMigrationTransitionResult> reconciliationTask = null;
                    try
                    {
                        reconciliationTask = StartPromotionTransition(plan,
                            _migrationTimeoutSeconds, CancellationToken.None);
                    }
                    catch (Exception e)
                    {
                        Debug.LogException(e, this);
                    }

                    if (reconciliationTask == null)
                    {
                        yield return null;
                        continue;
                    }

                    while (!reconciliationTask.IsCompleted)
                        yield return null;

                    var reconciliationCompleted = false;
                    try
                    {
                        transitionResult = reconciliationTask.GetAwaiter().GetResult();
                        reconciliationCompleted = true;
                    }
                    catch (Exception e)
                    {
                        Debug.LogException(e, this);
                    }

                    if (!reconciliationCompleted)
                        yield return null;
                }
            }

            if (!transitionResult.succeeded)
            {
                var retryTransition = false;
                try
                {
                    retryTransition = plan.transportAdapter &&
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
                    PrepareForMigrationRetry(plan, context, handoffReadyPhaseCompleted,
                        plan.shouldPromote, false);

                    // PurrNet's task normally completes after rollback. Keep the migration
                    // active until its public lifecycle guard also drops so the next adapter
                    // resolution cannot overlap deferred module cleanup.
                    while (_networkManager &&
                           _networkManager.isHostMigrationTransitionInProgress &&
                           Time.realtimeSinceStartupAsDouble < deadline)
                        yield return null;

                    if (Time.realtimeSinceStartupAsDouble < deadline &&
                        (!_networkManager || !_networkManager.isHostMigrationTransitionInProgress))
                    {
                        yield return null;
                        goto RetryMigrationAttempt;
                    }
                }

                FinishMigrationFailure(plan, context, transitionResult.message);
                yield break;
            }

            CompleteClientStatePreservation();
            CommitSuccessfulMigration(plan, targetHostTerm);
            ClearHandoffRequest();
            ClearHandoffAuthorization();
            ClearHandoffCommit();
            ClearPendingHandoffAcknowledgement();
            CaptureSnapshot();
            FinishMigrationSuccess(plan);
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

            if (!TryConfigureOutgoingHostMigrationSession(plan, preparation,
                    out plan, out var failure))
            {
                FinishHostHandoffFailure(plan, context, failure);
                yield break;
            }

            lastPlan = plan;
            SetActiveMigration(plan, context);
            if (!TryRaisePlanEvent(planSelected, plan, "planSelected", out failure))
            {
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
                _networkManager.SendToAll(request, Channel.ReliableOrdered);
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
                _networkManager.SendToAll(new HostMigrationHandoffCommit(requestId,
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
            var hasForcedPromotedPlayer = _hasHandoffRequest && !_handoffPivotedToUnclean &&
                                          !_handoffRequest.promotedPlayer.isServer;
            var forcedPromotedPlayer = hasForcedPromotedPlayer ? _handoffRequest.promotedPlayer : default;
            var hasExcludedPlayer = _hasHandoffRequest && !_handoffRequest.leavingHostPlayer.isServer;
            var excludedPlayer = hasExcludedPlayer ? _handoffRequest.leavingHostPlayer : default;

            return TryCreatePlan(out plan, out failure, out context,
                hasExcludedPlayer, excludedPlayer,
                hasForcedPromotedPlayer, forcedPromotedPlayer);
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
                failure = "Host handoff cannot start while retained players from the previous " +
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
                if ((!context.isHandoffRecovery && !_hasRecoveryExcludedPlayer) || !_transportAdapter ||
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
            var players = _hasHandoffRequest && _handoffRequest.expectedPlayers != null &&
                          _handoffRequest.expectedPlayers.Length > 0
                ? _handoffRequest.expectedPlayers
                : BuildPlayerSnapshot();
            return new HostMigrationContext(_networkManager, _cachedLocalPlayer, _hasLocalPlayer,
                players, _wasHost,
                _networkManager ? _networkManager.clientState : _lastObservedClientState,
                _networkManager ? _networkManager.serverState : ConnectionState.Disconnected,
                handoffAuthorization, _hasHandoffRequest && !_handoffPivotedToUnclean,
                _currentHostPlayer, _hasCurrentHostPlayer, _migrationAttemptId,
                _hasHandoffRequest, _recoveryExcludedPlayer, _hasRecoveryExcludedPlayer,
                _currentSessionId, _transportTargetDirectory.ToArray());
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

        private Task<HostMigrationTransitionResult> StartNetworkTransition(
            HostMigrationPlan plan, float timeoutSeconds, CancellationToken cancellationToken)
        {
            return plan.shouldPromote
                ? StartPromotionTransition(plan, timeoutSeconds, cancellationToken)
                : StartTransferTransition(plan, timeoutSeconds, cancellationToken);
        }

        private Task<HostMigrationTransitionResult> StartPromotionTransition(
            HostMigrationPlan plan, float timeoutSeconds, CancellationToken cancellationToken)
        {
            var options = new HostMigrationTransitionOptions(plan.target.sessionId,
                plan.hostTerm, plan.expectedPlayers);
            return !plan.isAuthoritativeHostReconnect && options.canReconcile
                ? _networkManager.PromoteToServerAsync(options, timeoutSeconds,
                    cancellationToken)
                : _networkManager.PromoteToServerAsync(timeoutSeconds, cancellationToken);
        }

        private Task<HostMigrationTransitionResult> StartTransferTransition(
            HostMigrationPlan plan, float timeoutSeconds, CancellationToken cancellationToken)
        {
            var options = new HostMigrationTransitionOptions(plan.target.sessionId,
                plan.hostTerm, plan.expectedPlayers);
            return !plan.isAuthoritativeHostReconnect && options.canReconcile
                ? _networkManager.TransferToNewServerAsync(options, timeoutSeconds,
                    cancellationToken)
                : _networkManager.TransferToNewServerAsync(timeoutSeconds, cancellationToken);
        }

        private bool TryConfigureOutgoingHostMigrationSession(HostMigrationPlan plan,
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

            var options = new HostMigrationTransitionOptions(sessionId, authoritativeTerm,
                plan.expectedPlayers);
            if (!options.canReconcile)
            {
                failure =
                    "Host handoff preparation returned an invalid migration session descriptor.";
                return false;
            }

            try
            {
                _networkManager.ConfigureHostMigrationSession(options);
            }
            catch (Exception e)
            {
                failure = $"Host migration session could not be configured: {e.Message}";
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

            if (_strategy)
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

                if (requireHostHandoffReadiness &&
                    !TryValidateHostHandoffCandidateReadiness(
                        context, promotedPlayer, out failure))
                    return false;

                return true;
            }

            if (TrySelectLowestClientPlayer(context, hasExcludedPlayer, excludedPlayer,
                    requireHostHandoffReadiness, out promotedPlayer, out var readinessFailure))
                return true;

            failure = readinessFailure ?? "Host migration could not select a promoted player.";
            return false;
        }

        private bool TrySelectLowestClientPlayer(HostMigrationContext context,
            bool hasExcludedPlayer, PlayerID excludedPlayer,
            bool requireHostHandoffReadiness, out PlayerID promotedPlayer,
            out string readinessFailure)
        {
            promotedPlayer = default;
            readinessFailure = null;

            if (context == null)
                return false;

            for (int i = 0; i < context.players.Count; i++)
            {
                var player = context.players[i];

                if (player.isServer || player.isBot)
                    continue;

                if (hasExcludedPlayer && player == excludedPlayer)
                    continue;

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
            _boundNetworkManager.onPlayerJoined += OnPlayerJoined;
            _boundNetworkManager.onPlayerLeft += OnPlayerLeft;
            _boundNetworkManager.onLocalPlayerReceivedID += OnLocalPlayerReceivedId;
            _boundNetworkManager.onHostMigrationPlayerReady += OnHostMigrationPlayerReady;
            _boundNetworkManager.Subscribe<HostMigrationHandoffRequest>(OnHandoffRequest, false);
            _boundNetworkManager.Subscribe<HostMigrationHandoffAcknowledgement>(OnHandoffAcknowledgement, true);
            _boundNetworkManager.Subscribe<HostMigrationHandoffAuthorization>(OnHandoffAuthorization, false);
            _boundNetworkManager.Subscribe<HostMigrationHandoffAbort>(OnHandoffAbort, false);
            _boundNetworkManager.Subscribe<HostMigrationHandoffCommit>(OnHandoffCommit, false);
            _boundNetworkManager.Subscribe<HostMigrationHostState>(RecordHostState, false);
            _boundNetworkManager.Subscribe<HostMigrationTransportTargetSnapshot>(
                RecordTransportTargetSnapshot, false);

            CaptureSnapshot();
        }

        private void UnbindNetworkManager()
        {
            if (!_boundNetworkManager)
                return;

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
            _boundNetworkManager.onPlayerJoined -= OnPlayerJoined;
            _boundNetworkManager.onPlayerLeft -= OnPlayerLeft;
            _boundNetworkManager.onLocalPlayerReceivedID -= OnLocalPlayerReceivedId;
            _boundNetworkManager.onHostMigrationPlayerReady -= OnHostMigrationPlayerReady;
            _boundNetworkManager = null;
        }

        private void OnClientConnectionState(ConnectionState state)
        {
            _lastObservedClientState = state;

            if (state == ConnectionState.Connected)
            {
                _hadConnectedClient = true;
                CaptureSnapshot();
                return;
            }

            if (state != ConnectionState.Disconnected)
                return;

        }

        private void OnServerConnectionState(ConnectionState state)
        {
            if (state == ConnectionState.Connected)
            {
                _refreshedTransportTargetDirectoryForServerRole = false;
                RefreshAndPublishTransportTargetDirectory();
            }
            else if (state == ConnectionState.Disconnected)
            {
                _refreshedTransportTargetDirectoryForServerRole = false;
            }
        }

        private void TryStartAutomaticDisconnectMigration(ClientDisconnectInfo disconnectInfo)
        {
            if (_networkManager && _networkManager.isServer)
                return;

            if (!_migrateAutomaticallyOnDisconnect || isMigrating || !_hadConnectedClient || !_hasLocalPlayer)
                return;

            if (_ignoreClientRequestedDisconnects && disconnectInfo.wasLocalRequest)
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

            var leavingHost = _handoffRequest.leavingHostPlayer;
            UnmarkDepartedPlayer(leavingHost);
            AddCachedPlayer(leavingHost);

            ClearHandoffRequest();
            ClearHandoffAuthorization();
            ClearHandoffCommit();
            ClearPendingHandoffAcknowledgement();
            ReleaseClientStateForHostMigration();
            ClearActiveMigration();
            _migrationActive = false;

            ReportAbort(abort.reason);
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

            RecordAuthoritativeHost(state.hostPlayer, state.term, false, state.sessionId);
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
            if (isMigrating)
            {
                if (!info.wasLocalRequest && _migrationActive &&
                    _hasHandoffRequest &&
                    (!HasMatchingHandoffCommit() ||
                     (RequiresLocalHandoffAuthorization() &&
                      !HasMatchingHandoffAuthorization())) &&
                    !_handoffPivotedToUnclean)
                    PivotGracefulHandoffToUncleanLoss();
                return;
            }

            TryStartAutomaticDisconnectMigration(info);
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

            MarkDepartedPlayer(player);
            CaptureSnapshot();
            if (asServer)
                RefreshAndPublishTransportTargetDirectory();
            if (_networkManager)
                TryReportHostMigrationRosterCompleted(_networkManager.hostMigrationSession);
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
        }

        private void OnHostMigrationPlayerReady(PlayerID player,
            HostMigrationTransitionOptions transition)
        {
            if (migrationPlayerReady != null)
            {
                foreach (Action<PlayerID, HostMigrationTransitionOptions> callback in
                         migrationPlayerReady.GetInvocationList())
                {
                    try
                    {
                        callback(player, transition);
                    }
                    catch (Exception e)
                    {
                        Debug.LogException(e, this);
                    }
                }
            }

            TryReportHostMigrationRosterCompleted(transition);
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
                _networkManager.SendToAll(new HostMigrationHostState(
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
            // PurrTransport directory every frame.
            _refreshedTransportTargetDirectoryForServerRole = true;
            if (_transportTargetDirectory.Count == 0 && !previousDirectoryWasNonEmpty)
                return false;

            try
            {
                var snapshot = new HostMigrationTransportTargetSnapshot(
                    _transportTargetDirectory.ToArray());
                if (transportTargetDirectoryBroadcastOverride != null)
                    transportTargetDirectoryBroadcastOverride(snapshot);
                else _networkManager.SendToAll(snapshot, Channel.ReliableOrdered);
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
            return _hasRecoveryExcludedPlayer && player == _recoveryExcludedPlayer;
        }

        private void ExcludeFailedRecoveryCandidate(PlayerID player)
        {
            if (player.isServer || player.isBot)
                return;

            _recoveryExcludedPlayer = player;
            _hasRecoveryExcludedPlayer = true;
        }

        private void ClearRecoveryExcludedPlayer()
        {
            _recoveryExcludedPlayer = default;
            _hasRecoveryExcludedPlayer = false;
        }

        private void ClearHandoffRequest()
        {
            _handoffRequest = default;
            _hasHandoffRequest = false;
            _handoffPivotedToUnclean = false;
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

                _networkManager.SendToAll(abort, Channel.ReliableOrdered);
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

            return (!_networkManager || !_networkManager.isHostMigrationTransitionInProgress) &&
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
            if (_transportAdapter || !_networkManager)
                return;

            var transport = _networkManager.rawTransport ?? _networkManager.currentTransport;
            if (transport is PurrTransport)
                _runtimeTransportAdapter = ScriptableObject.CreateInstance<PurrTransportRelayHostMigrationAdapter>();
            else if (transport is IHostMigrationPeerEndpointTransport peerTransport &&
                     peerTransport.supportsPeerHostMigration)
                _runtimeTransportAdapter = ScriptableObject.CreateInstance<PeerEndpointHostMigrationTransportAdapter>();
            else
                return;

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
            while (_networkManager.serverState != ConnectionState.Disconnected &&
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

            try
            {
                _networkManager.StopClient();
            }
            catch (Exception e)
            {
                Debug.LogException(e, this);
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

            if (_networkManager)
            {
                ArmPendingHostMigrationRosterCleanup(plan);
                TryReportHostMigrationRosterCompleted(_networkManager.hostMigrationSession);
            }

            if (migrationCompleted == null)
                return;

            foreach (Action<HostMigrationPlan> callback in migrationCompleted.GetInvocationList())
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

        private void ArmPendingHostMigrationRosterCleanup(HostMigrationPlan plan)
        {
            _pendingRosterCleanupTransition = default;
            _pendingRosterCleanupDeadline = 0d;

            if (plan == null || !plan.shouldPromote || !_networkManager ||
                !_networkManager.isServer || !_networkManager.isHostMigrationRosterPending)
                return;

            var transition = _networkManager.hostMigrationSession;
            if (!transition.canReconcile)
                return;

            _pendingRosterCleanupTransition = transition;
            _pendingRosterCleanupDeadline = Time.realtimeSinceStartupAsDouble +
                                            _migrationTimeoutSeconds;
        }

        private void TryFinalizeExpiredHostMigrationRoster()
        {
            var transition = _pendingRosterCleanupTransition;
            if (!transition.canReconcile)
                return;

            if (!_networkManager || !_networkManager.isServer ||
                transition != _networkManager.hostMigrationSession)
            {
                _pendingRosterCleanupTransition = default;
                _pendingRosterCleanupDeadline = 0d;
                return;
            }

            var pending = _networkManager.pendingHostMigrationPlayers;
            if (pending.Count == 0)
            {
                _pendingRosterCleanupTransition = default;
                _pendingRosterCleanupDeadline = 0d;
                TryReportHostMigrationRosterCompleted(transition);
                return;
            }

            if (Time.realtimeSinceStartupAsDouble < _pendingRosterCleanupDeadline)
                return;

            var departed = new PlayerID[pending.Count];
            for (var i = 0; i < pending.Count; i++)
                departed[i] = pending[i];

            _pendingRosterCleanupTransition = default;
            _pendingRosterCleanupDeadline = 0d;

            var removed = 0;
            for (var i = 0; i < departed.Length; i++)
            {
                if (_networkManager.ConfirmHostMigrationPlayerDeparture(
                        departed[i], transition))
                    removed++;
            }

            if (removed > 0)
            {
                Debug.LogWarning(
                    $"Host migration {transition} continued without {removed} peer(s) that " +
                    $"did not reconnect within {_migrationTimeoutSeconds:0.###} seconds. " +
                    "Their retained player state was reconciled as departed.", this);
            }

            TryReportHostMigrationRosterCompleted(transition);
        }

        private void TryReportHostMigrationRosterCompleted(
            HostMigrationTransitionOptions transition)
        {
            if (!_networkManager || !_networkManager.isServer || !transition.canReconcile ||
                transition != _networkManager.hostMigrationSession ||
                !_hasCurrentHostPlayer || _currentHostTerm != transition.epoch ||
                _networkManager.isHostMigrationRosterPending ||
                (_hasReportedCompletedRoster && _reportedCompletedRoster == transition))
                return;

            _reportedCompletedRoster = transition;
            _hasReportedCompletedRoster = true;

            if (migrationRosterCompleted == null)
                return;

            foreach (Action<HostMigrationTransitionOptions> callback in
                     migrationRosterCompleted.GetInvocationList())
            {
                try
                {
                    callback(transition);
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
            bool excludeLocalPromoter, bool preserveAdapterPreparation = false)
        {
            if (!preserveAdapterPreparation)
                CancelAdapterPreparation(plan, context);
            if (excludeLocalPromoter && plan != null)
                ExcludeFailedRecoveryCandidate(plan.localPlayer);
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

        private bool TryRaisePlanEvent(Action<HostMigrationPlan> handlers, HostMigrationPlan plan,
            string eventName, out string failure)
        {
            failure = null;
            if (handlers == null)
                return true;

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
