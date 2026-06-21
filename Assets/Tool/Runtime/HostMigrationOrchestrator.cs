using System;
using System.Collections;
using System.Collections.Generic;
using PurrNet.Transports;
using UnityEngine;
using UnityEngine.Serialization;

namespace PurrNet.HostMigration
{
    [DisallowMultipleComponent]
    [AddComponentMenu("PurrNet/Host Migration/Host Migration Orchestrator")]
    public sealed class HostMigrationOrchestrator : MonoBehaviour
    {
        private const float DefaultTransferReconnectStableSeconds = 0.5f;
        private const float DefaultTransferReconnectTimeoutSeconds = 15f;

        [SerializeField] private NetworkManager _networkManager;
        [HostMigrationOptional("When empty, the lowest connected client player ID is selected.")]
        [SerializeField] private HostMigrationStrategy _strategy;
        [HostMigrationOptional("When empty, PurrNet promotion or transfer is called without transport preparation.")]
        [SerializeField] private HostMigrationTransportAdapter _transportAdapter;

        [Header("Automation")]
        [SerializeField] private bool _migrateAutomaticallyOnDisconnect = true;
        [SerializeField] private bool _ignoreClientRequestedDisconnects = true;
        [SerializeField, Min(0f)] private float _migrationDelaySeconds = 0.25f;

        [Header("Host Handoff")]
        [FormerlySerializedAs("_hostHandoffDisconnectDelaySeconds")]
        [SerializeField, Min(0f)] private float _hostHandoffTimeoutSeconds = 2f;

        private readonly List<PlayerID> _cachedPlayers = new List<PlayerID>();
        private readonly List<PlayerID> _departedPlayers = new List<PlayerID>();
        private readonly List<PlayerID> _pendingHandoffAcknowledgements = new List<PlayerID>();

        private NetworkManager _boundNetworkManager;
        private ITransport _boundTransport;
        private Coroutine _migrationRoutine;
        private PlayerID _cachedLocalPlayer;
        private bool _hasLocalPlayer;
        private bool _hadConnectedClient;
        private bool _wasHost;
        private bool _hasLastClientDisconnectReason;
        private DisconnectReason _lastClientDisconnectReason;
        private bool _hasHandoffRequest;
        private HostMigrationHandoffRequest _handoffRequest;
        private bool _waitingForTransferReconnect;
        private bool _transferReconnectObservedStateChange;
        private PlayerID _expectedTransferReconnectPromotedPlayer;
        private bool _hasExpectedTransferReconnectPromotedPlayer;
        private double _transferReconnectStableSince = -1d;
        private double _transferReconnectTimeoutAt;
        private float _transferReconnectStableSeconds = DefaultTransferReconnectStableSeconds;
        private float _transferReconnectTimeoutSeconds = DefaultTransferReconnectTimeoutSeconds;
        private bool _preservedClientStateForHostMigration;
        private ConnectionState _lastObservedClientState = ConnectionState.Disconnected;
        private uint _nextHandoffRequestId = 1;
        private HostMigrationHandoffRequest _activeHandoffRequest;
        private bool _hasActiveHandoffRequest;
        private HostMigrationHandoffRequest _pendingHandoffAcknowledgementRequest;
        private bool _hasPendingHandoffAcknowledgementRequest;

        public event Action<HostMigrationPlan> planSelected;
        public event Action<HostMigrationPlan> beforePromote;
        public event Action<HostMigrationPlan> beforeTransfer;
        public event Action<string> migrationFailed;

        public HostMigrationPlan lastPlan { get; private set; }

        internal NetworkManager networkManager
        {
            get => _networkManager;
            set
            {
                if (_networkManager == value)
                    return;

                UnbindNetworkManager();
                _networkManager = value;
                BindNetworkManager();
            }
        }

        internal HostMigrationTransportAdapter transportAdapter
        {
            get => _transportAdapter;
            set => _transportAdapter = value;
        }

        internal HostMigrationStrategy strategy
        {
            get => _strategy;
            set => _strategy = value;
        }

        internal bool migrateAutomaticallyOnDisconnect
        {
            get => _migrateAutomaticallyOnDisconnect;
            set => _migrateAutomaticallyOnDisconnect = value;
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

        internal bool isWaitingForTransferReconnect => _waitingForTransferReconnect;
        internal bool isPreservingClientStateForHostMigration => _preservedClientStateForHostMigration;
        internal int pendingHostHandoffAcknowledgementCount => _pendingHandoffAcknowledgements.Count;
        internal bool hasPendingHandoffAcknowledgement => _hasPendingHandoffAcknowledgementRequest;

        internal float transferReconnectStableSeconds
        {
            get => _transferReconnectStableSeconds;
            set => _transferReconnectStableSeconds = Mathf.Max(0f, value);
        }

        internal float transferReconnectTimeoutSeconds
        {
            get => _transferReconnectTimeoutSeconds;
            set => _transferReconnectTimeoutSeconds = Mathf.Max(0f, value);
        }

        public bool isMigrating
        {
            get
            {
                if (_migrationRoutine != null)
                    return true;

                return _networkManager &&
                       (_networkManager.isPromotingToServer || _networkManager.isTranferingToNewServer);
            }
        }

        internal void Reset()
        {
            _networkManager = GetComponent<NetworkManager>();
        }

        private void Awake()
        {
            BindNetworkManager();
        }

        private void OnEnable()
        {
            BindNetworkManager();
        }

        private void Start()
        {
            CaptureSnapshot();
        }

        private void Update()
        {
            BindNetworkManager();
            BindTransport();
            UpdateTransferReconnectWait();
            TryStartPendingHandoffRequestMigration();

            if (_networkManager && _networkManager.clientState == ConnectionState.Connected)
                CaptureSnapshot();
        }

        private void OnDisable()
        {
            if (_migrationRoutine != null)
            {
                StopCoroutine(_migrationRoutine);
                _migrationRoutine = null;
            }

            ReleaseClientStateForHostMigration();
            ClearPendingHandoffAcknowledgement();
            UnbindTransport();
            UnbindNetworkManager();
        }

        public void BeginMigration()
        {
            BeginMigration(false);
        }

        private bool BeginMigration(bool skipDelay)
        {
            if (!CanBeginMigration())
                return false;

            _migrationRoutine = StartCoroutine(RunMigration(skipDelay));
            return true;
        }

        public void BeginHostHandoff()
        {
            if (!isActiveAndEnabled || isMigrating)
                return;

            BindNetworkManager();

            if (!_networkManager)
            {
                ReportFailure("Host handoff cannot start because no NetworkManager is assigned.");
                return;
            }

            if (!_networkManager.isServer || !_networkManager.isClient)
            {
                ReportFailure("Host handoff can only be started by an active host.");
                return;
            }

            if (!TryCreateHostHandoffPlan(out var plan, out var failure))
            {
                ReportFailure(failure);
                return;
            }

            lastPlan = plan;
            RaisePlanSelected(plan);

            var request = new HostMigrationHandoffRequest(NextHandoffRequestId(), _cachedLocalPlayer,
                plan.promotedPlayer);
            MarkDepartedPlayer(request.leavingHostPlayer);
            StartHostHandoffAcknowledgements(request);
            _networkManager.SendToAll(request, Channel.ReliableOrdered);

            _migrationRoutine = StartCoroutine(RunHostHandoff());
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
            _lastClientDisconnectReason = DisconnectReason.ServerRequest;
            _hasLastClientDisconnectReason = true;
            MarkPresumedHostLocalPlayerDeparted();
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

        internal void RecordClientConnectionState(ConnectionState state)
        {
            OnClientConnectionState(state);
        }

        internal void RecordTransportDisconnected(Connection conn, DisconnectReason reason, bool asServer)
        {
            OnTransportDisconnected(conn, reason, asServer);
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

        internal void RecordTransferReconnectStarted()
        {
            StartTransferReconnect();
        }

        internal void RecordTransferReconnectStarted(PlayerID promotedPlayer)
        {
            StartTransferReconnect(promotedPlayer);
        }

        internal void RecordTransferReconnectTick()
        {
            UpdateTransferReconnectWait();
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

        internal void RecordHandoffRequest(HostMigrationHandoffRequest request)
        {
            MarkDepartedPlayer(request.leavingHostPlayer);
            _handoffRequest = request;
            _hasHandoffRequest = true;
        }

        private IEnumerator RunMigration(bool skipDelay)
        {
            if (!skipDelay && _migrationDelaySeconds > 0f)
                yield return new WaitForSecondsRealtime(_migrationDelaySeconds);

            if (!TryCreatePlan(out var plan, out var failure, out var context))
            {
                ClearHandoffRequest();
                ClearPendingHandoffAcknowledgement();
                ReleaseClientStateForHostMigration();
                ReportFailure(failure);
                _migrationRoutine = null;
                yield break;
            }

            ClearHandoffRequest();
            lastPlan = plan;
            RaisePlanSelected(plan);

            if (plan.shouldPromote)
            {
                var preparation = new HostMigrationPreparationResult();
                var routine = PreparePromotion(plan, context, preparation);
                while (routine.MoveNext())
                    yield return routine.Current;

                if (!preparation.succeeded)
                {
                    ClearPendingHandoffAcknowledgement();
                    ReleaseClientStateForHostMigration();
                    ReportFailure(preparation.failure);
                    _migrationRoutine = null;
                    yield break;
                }

                if (SendPendingHandoffAcknowledgement())
                    yield return null;

                RaiseBeforePromote(plan);
                CompleteClientStatePreservation();
                _networkManager.PromoteToServer();
            }
            else if (plan.shouldTransfer)
            {
                var preparation = new HostMigrationPreparationResult();
                var routine = PrepareTransfer(plan, context, preparation);
                while (routine.MoveNext())
                    yield return routine.Current;

                if (!preparation.succeeded)
                {
                    ClearPendingHandoffAcknowledgement();
                    ReleaseClientStateForHostMigration();
                    ReportFailure(preparation.failure);
                    _migrationRoutine = null;
                    yield break;
                }

                StartTransferReconnect(plan.promotedPlayer);
                if (SendPendingHandoffAcknowledgement())
                    yield return null;

                RaiseBeforeTransfer(plan);
                CompleteClientStatePreservation();
                _networkManager.TransferToNewServer();
            }
            else
            {
                ClearPendingHandoffAcknowledgement();
                ReleaseClientStateForHostMigration();
                ReportFailure("Host migration plan did not select a migration action.");
            }

            _migrationRoutine = null;
        }

        private IEnumerator RunHostHandoff()
        {
            var timeoutAt = Time.unscaledTimeAsDouble + _hostHandoffTimeoutSeconds;
            while (_pendingHandoffAcknowledgements.Count > 0 &&
                   Time.unscaledTimeAsDouble < timeoutAt)
                yield return null;

            if (_pendingHandoffAcknowledgements.Count > 0)
                Debug.LogWarning(
                    $"Host handoff timed out waiting for {_pendingHandoffAcknowledgements.Count} acknowledgement(s).",
                    this);

            if (_networkManager)
            {
                _networkManager.StopClient();
                _networkManager.StopServer();
            }

            ClearHostHandoffAcknowledgements();
            _migrationRoutine = null;
        }

        private bool TryCreatePlan(out HostMigrationPlan plan, out string failure)
        {
            return TryCreatePlan(out plan, out failure, out _);
        }

        private bool TryCreatePlan(out HostMigrationPlan plan, out string failure,
            out HostMigrationContext context)
        {
            var hasForcedPromotedPlayer = _hasHandoffRequest && !_handoffRequest.promotedPlayer.isServer;
            var forcedPromotedPlayer = hasForcedPromotedPlayer ? _handoffRequest.promotedPlayer : default;
            var hasExcludedPlayer = _hasHandoffRequest && !_handoffRequest.leavingHostPlayer.isServer;
            var excludedPlayer = hasExcludedPlayer ? _handoffRequest.leavingHostPlayer : default;

            return TryCreatePlan(out plan, out failure, out context,
                hasExcludedPlayer, excludedPlayer,
                hasForcedPromotedPlayer, forcedPromotedPlayer);
        }

        private bool TryCreateHostHandoffPlan(out HostMigrationPlan plan, out string failure)
        {
            plan = null;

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

            if (!TryCreatePlan(out plan, out failure, out _,
                    true, _cachedLocalPlayer,
                    false, default))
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
            bool hasForcedPromotedPlayer, PlayerID forcedPromotedPlayer)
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

            var players = BuildPlayerSnapshot();
            context = new HostMigrationContext(_networkManager, _cachedLocalPlayer, _hasLocalPlayer,
                players, _wasHost, _networkManager.clientState, _networkManager.serverState);

            if (!TrySelectPromotedPlayer(context, hasExcludedPlayer, excludedPlayer,
                    hasForcedPromotedPlayer, forcedPromotedPlayer,
                    out var promotedPlayer, out failure))
                return false;

            if (promotedPlayer.isServer)
            {
                failure = "Host migration selected the server pseudo-player instead of a client.";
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

            plan = new HostMigrationPlan(decision, _cachedLocalPlayer, promotedPlayer, target, _transportAdapter,
                _strategy ? _strategy.name : "Lowest player ID");
            return true;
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

        private bool TrySelectPromotedPlayer(HostMigrationContext context,
            bool hasExcludedPlayer, PlayerID excludedPlayer,
            bool hasForcedPromotedPlayer, PlayerID forcedPromotedPlayer,
            out PlayerID promotedPlayer, out string failure)
        {
            failure = null;

            if (hasForcedPromotedPlayer)
            {
                promotedPlayer = forcedPromotedPlayer;

                if (promotedPlayer.isServer)
                {
                    failure = "Host migration handoff selected the server pseudo-player instead of a client.";
                    return false;
                }

                if (hasExcludedPlayer && promotedPlayer == excludedPlayer)
                {
                    failure = $"Host migration handoff selected excluded player {promotedPlayer}.";
                    return false;
                }

                return true;
            }

            if (_strategy)
            {
                if (!_strategy.TrySelectPromotedPlayer(context, out promotedPlayer))
                {
                    failure = "Host migration could not select a promoted player.";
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

                return true;
            }

            if (TrySelectLowestClientPlayer(context, hasExcludedPlayer, excludedPlayer, out promotedPlayer))
                return true;

            failure = "Host migration could not select a promoted player.";
            return false;
        }

        private static bool TrySelectLowestClientPlayer(HostMigrationContext context,
            bool hasExcludedPlayer, PlayerID excludedPlayer, out PlayerID promotedPlayer)
        {
            promotedPlayer = default;

            if (context == null)
                return false;

            for (int i = 0; i < context.players.Count; i++)
            {
                var player = context.players[i];

                if (player.isServer)
                    continue;

                if (hasExcludedPlayer && player == excludedPlayer)
                    continue;

                if (promotedPlayer.isServer || player.id.value < promotedPlayer.id.value)
                    promotedPlayer = player;
            }

            return !promotedPlayer.isServer;
        }

        private PlayerID[] BuildPlayerSnapshot()
        {
            var players = new List<PlayerID>(_cachedPlayers.Count + 1);

            for (int i = 0; i < _cachedPlayers.Count; i++)
            {
                var player = _cachedPlayers[i];

                if (!IsDepartedPlayer(player) && !Contains(players, player))
                    players.Add(player);
            }

            if (_hasLocalPlayer && !_cachedLocalPlayer.isServer &&
                !IsDepartedPlayer(_cachedLocalPlayer) &&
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
            _boundNetworkManager.onPlayerJoined += OnPlayerJoined;
            _boundNetworkManager.onPlayerLeft += OnPlayerLeft;
            _boundNetworkManager.onLocalPlayerReceivedID += OnLocalPlayerReceivedId;
            _boundNetworkManager.Subscribe<HostMigrationHandoffRequest>(OnHandoffRequest, false);
            _boundNetworkManager.Subscribe<HostMigrationHandoffAcknowledgement>(OnHandoffAcknowledgement, true);

            BindTransport();
            CaptureSnapshot();
        }

        private void UnbindNetworkManager()
        {
            UnbindTransport();

            if (!_boundNetworkManager)
                return;

            _boundNetworkManager.Unsubscribe<HostMigrationHandoffRequest>(OnHandoffRequest, false);
            _boundNetworkManager.Unsubscribe<HostMigrationHandoffAcknowledgement>(OnHandoffAcknowledgement, true);
            _boundNetworkManager.onClientConnectionState -= OnClientConnectionState;
            _boundNetworkManager.onPlayerJoined -= OnPlayerJoined;
            _boundNetworkManager.onPlayerLeft -= OnPlayerLeft;
            _boundNetworkManager.onLocalPlayerReceivedID -= OnLocalPlayerReceivedId;
            _boundNetworkManager = null;
        }

        private void BindTransport()
        {
            if (!_networkManager)
                return;

            var transport = _networkManager.rawTransport ?? _networkManager.currentTransport;
            if (_boundTransport == transport)
                return;

            UnbindTransport();
            _boundTransport = transport;

            if (_boundTransport != null)
                _boundTransport.onDisconnected += OnTransportDisconnected;
        }

        private void UnbindTransport()
        {
            if (_boundTransport == null)
                return;

            _boundTransport.onDisconnected -= OnTransportDisconnected;
            _boundTransport = null;
        }

        private void OnClientConnectionState(ConnectionState state)
        {
            _lastObservedClientState = state;

            if (_waitingForTransferReconnect && state != ConnectionState.Connected)
            {
                _transferReconnectObservedStateChange = true;
                _transferReconnectStableSince = -1d;
            }

            if (state == ConnectionState.Connected)
            {
                _hadConnectedClient = true;
                _hasLastClientDisconnectReason = false;
                CaptureSnapshot();
                UpdateTransferReconnectWait();
                return;
            }

            if (state != ConnectionState.Disconnected)
                return;

            if (_waitingForTransferReconnect)
                return;

            TryStartAutomaticDisconnectMigration();
        }

        private void TryStartAutomaticDisconnectMigration()
        {
            if (_networkManager && _networkManager.isServer)
                return;

            if (!_migrateAutomaticallyOnDisconnect || isMigrating || !_hadConnectedClient || !_hasLocalPlayer)
                return;

            if (_ignoreClientRequestedDisconnects &&
                _hasLastClientDisconnectReason &&
                _lastClientDisconnectReason == DisconnectReason.ClientRequest)
                return;

            MarkPresumedHostLocalPlayerDeparted();
            PreserveClientStateForHostMigration();

            if (!BeginMigration(true))
                ReleaseClientStateForHostMigration();
        }

        private void OnHandoffRequest(PlayerID sender, HostMigrationHandoffRequest request, bool asServer)
        {
            if (asServer)
                return;

            CaptureSnapshot();

            if (_hasLocalPlayer && _cachedLocalPlayer == request.leavingHostPlayer)
                return;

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
                acknowledgement.requestId != _activeHandoffRequest.requestId ||
                acknowledgement.leavingHostPlayer != _activeHandoffRequest.leavingHostPlayer ||
                acknowledgement.promotedPlayer != _activeHandoffRequest.promotedPlayer)
                return;

            RemovePendingHandoffAcknowledgement(sender);
        }

        private void OnTransportDisconnected(Connection conn, DisconnectReason reason, bool asServer)
        {
            if (asServer)
                return;

            _lastClientDisconnectReason = reason;
            _hasLastClientDisconnectReason = true;
        }

        private void OnPlayerJoined(PlayerID player, bool isReconnect, bool asServer)
        {
            UnmarkDepartedPlayer(player);
            AddCachedPlayer(player);
            CaptureSnapshot();
        }

        private void OnPlayerLeft(PlayerID player, bool asServer)
        {
            if (asServer)
                RemovePendingHandoffAcknowledgement(player);

            MarkDepartedPlayer(player);
            CaptureSnapshot();
        }

        private void OnLocalPlayerReceivedId(PlayerID player)
        {
            UnmarkDepartedPlayer(player);
            _cachedLocalPlayer = player;
            _hasLocalPlayer = !player.isServer;
            AddCachedPlayer(player);
            UpdateTransferReconnectWait();
            CaptureSnapshot();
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

            if (_networkManager.clientState != ConnectionState.Connected &&
                !_networkManager.isLocalPlayerReady)
                return;

            _lastObservedClientState = _networkManager.clientState;
            _hadConnectedClient = true;
            _wasHost = _networkManager.isServer && _networkManager.isClient;

            var players = _networkManager.players;
            if (players == null || players.Count == 0)
            {
                UpdateTransferReconnectWait();
                return;
            }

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

            UpdateTransferReconnectWait();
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

        private void MarkPresumedHostLocalPlayerDeparted()
        {
            if (!TryGetPresumedHostLocalPlayer(out var player))
                return;

            MarkDepartedPlayer(player);
        }

        private bool TryGetPresumedHostLocalPlayer(out PlayerID player)
        {
            player = default;

            if (!_hasLocalPlayer)
                return false;

            for (int i = 0; i < _cachedPlayers.Count; i++)
            {
                var candidate = _cachedPlayers[i];

                if (candidate.isServer ||
                    candidate == _cachedLocalPlayer ||
                    candidate.id.value >= _cachedLocalPlayer.id.value ||
                    IsDepartedPlayer(candidate))
                    continue;

                if (player.isServer || candidate.id.value < player.id.value)
                    player = candidate;
            }

            return !player.isServer;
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

        private void ClearHandoffRequest()
        {
            _handoffRequest = default;
            _hasHandoffRequest = false;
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

            for (int i = 0; i < _cachedPlayers.Count; i++)
            {
                var player = _cachedPlayers[i];

                if (player.isServer ||
                    player == request.leavingHostPlayer ||
                    IsDepartedPlayer(player) ||
                    Contains(_pendingHandoffAcknowledgements, player))
                    continue;

                _pendingHandoffAcknowledgements.Add(player);
            }
        }

        private void ClearHostHandoffAcknowledgements()
        {
            _pendingHandoffAcknowledgements.Clear();
            _activeHandoffRequest = default;
            _hasActiveHandoffRequest = false;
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

        private void SendHandoffAcknowledgement(HostMigrationHandoffRequest request)
        {
            if (!_networkManager ||
                !_networkManager.isClient ||
                _networkManager.clientState != ConnectionState.Connected)
                return;

            _networkManager.SendToServer(new HostMigrationHandoffAcknowledgement(request.requestId,
                request.leavingHostPlayer, request.promotedPlayer), Channel.ReliableOrdered);
            FlushTransportSends();
        }

        private bool SendPendingHandoffAcknowledgement()
        {
            if (!_hasPendingHandoffAcknowledgementRequest)
                return false;

            var request = _pendingHandoffAcknowledgementRequest;
            ClearPendingHandoffAcknowledgement();

            if (!_networkManager ||
                !_networkManager.isClient ||
                _networkManager.clientState != ConnectionState.Connected)
                return false;

            SendHandoffAcknowledgement(request);
            return true;
        }

        private void FlushTransportSends()
        {
            var transport = _networkManager ? _networkManager.rawTransport ?? _networkManager.currentTransport : null;
            transport?.SendMessages(Time.unscaledDeltaTime);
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

            return !_waitingForTransferReconnect &&
                   _lastObservedClientState != ConnectionState.Connecting &&
                   (!_networkManager || _networkManager.clientState != ConnectionState.Connecting);
        }

        private uint NextHandoffRequestId()
        {
            if (_nextHandoffRequestId == 0)
                _nextHandoffRequestId = 1;

            return _nextHandoffRequestId++;
        }

        private void StartTransferReconnect()
        {
            StartTransferReconnect(default);
        }

        private void StartTransferReconnect(PlayerID promotedPlayer)
        {
            _waitingForTransferReconnect = true;
            _transferReconnectObservedStateChange = false;
            _expectedTransferReconnectPromotedPlayer = promotedPlayer;
            _hasExpectedTransferReconnectPromotedPlayer = !promotedPlayer.isServer;
            _transferReconnectStableSince = -1d;
            _transferReconnectTimeoutAt = Time.unscaledTimeAsDouble + _transferReconnectTimeoutSeconds;
        }

        private void UpdateTransferReconnectWait()
        {
            if (!_waitingForTransferReconnect)
                return;

            if (HasSettledTransferReconnectSnapshot())
            {
                if (_transferReconnectStableSince < 0d)
                    _transferReconnectStableSince = Time.unscaledTimeAsDouble;

                if (Time.unscaledTimeAsDouble - _transferReconnectStableSince < _transferReconnectStableSeconds)
                    return;

                ClearTransferReconnectWait();
                TryStartPendingHandoffRequestMigration();
                return;
            }

            _transferReconnectStableSince = -1d;

            if (Time.unscaledTimeAsDouble < _transferReconnectTimeoutAt)
                return;

            ClearTransferReconnectWait();
            TryStartPendingHandoffRequestMigration();

            if (_lastObservedClientState == ConnectionState.Disconnected)
                TryStartAutomaticDisconnectMigration();
        }

        private bool HasSettledTransferReconnectSnapshot()
        {
            if (!_transferReconnectObservedStateChange ||
                _lastObservedClientState != ConnectionState.Connected ||
                !_hasLocalPlayer)
                return false;

            return !_hasExpectedTransferReconnectPromotedPlayer ||
                   Contains(_cachedPlayers, _expectedTransferReconnectPromotedPlayer) ||
                   IsDepartedPlayer(_expectedTransferReconnectPromotedPlayer);
        }

        private void ClearTransferReconnectWait()
        {
            _waitingForTransferReconnect = false;
            _transferReconnectObservedStateChange = false;
            _hasExpectedTransferReconnectPromotedPlayer = false;
            _expectedTransferReconnectPromotedPlayer = default;
            _transferReconnectStableSince = -1d;
            _transferReconnectTimeoutAt = 0d;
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

        private void RaisePlanSelected(HostMigrationPlan plan)
        {
            planSelected?.Invoke(plan);
        }

        private void RaiseBeforePromote(HostMigrationPlan plan)
        {
            beforePromote?.Invoke(plan);
        }

        private void RaiseBeforeTransfer(HostMigrationPlan plan)
        {
            beforeTransfer?.Invoke(plan);
        }

        private void ReportFailure(string reason)
        {
            if (string.IsNullOrWhiteSpace(reason))
                reason = "Host migration failed.";

            Debug.LogWarning(reason, this);
            migrationFailed?.Invoke(reason);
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
    }
}
