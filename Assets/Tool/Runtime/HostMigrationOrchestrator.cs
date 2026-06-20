using System;
using System.Collections;
using System.Collections.Generic;
using PurrNet.Transports;
using UnityEngine;

namespace PurrNet.HostMigration
{
    [DisallowMultipleComponent]
    [AddComponentMenu("PurrNet/Host Migration/Host Migration Orchestrator")]
    public sealed class HostMigrationOrchestrator : MonoBehaviour
    {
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
        [SerializeField, Min(0f)] private float _hostHandoffDisconnectDelaySeconds = 0.5f;

        private readonly List<PlayerID> _cachedPlayers = new List<PlayerID>();
        private readonly List<PlayerID> _departedPlayers = new List<PlayerID>();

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
        private bool _preservedClientStateForHostMigration;
        private ConnectionState _lastObservedClientState = ConnectionState.Disconnected;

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
            get => _hostHandoffDisconnectDelaySeconds;
            set => _hostHandoffDisconnectDelaySeconds = Mathf.Max(0f, value);
        }

        internal bool isWaitingForTransferReconnect => _waitingForTransferReconnect;
        internal bool isPreservingClientStateForHostMigration => _preservedClientStateForHostMigration;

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
            UnbindTransport();
            UnbindNetworkManager();
        }

        public void BeginMigration()
        {
            BeginMigration(false);
        }

        private bool BeginMigration(bool skipDelay)
        {
            if (!isActiveAndEnabled || isMigrating)
                return false;

            BindNetworkManager();

            if (_waitingForTransferReconnect ||
                _lastObservedClientState == ConnectionState.Connecting ||
                (_networkManager && _networkManager.clientState == ConnectionState.Connecting))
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

            var request = new HostMigrationHandoffRequest(_cachedLocalPlayer, plan.promotedPlayer);
            MarkDepartedPlayer(request.leavingHostPlayer);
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

        internal void RecordTransferReconnectStarted()
        {
            StartTransferReconnect();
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
                    ReleaseClientStateForHostMigration();
                    ReportFailure(preparation.failure);
                    _migrationRoutine = null;
                    yield break;
                }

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
                    ReleaseClientStateForHostMigration();
                    ReportFailure(preparation.failure);
                    _migrationRoutine = null;
                    yield break;
                }

                StartTransferReconnect();
                RaiseBeforeTransfer(plan);
                CompleteClientStatePreservation();
                _networkManager.TransferToNewServer();
            }
            else
            {
                ReleaseClientStateForHostMigration();
                ReportFailure("Host migration plan did not select a migration action.");
            }

            _migrationRoutine = null;
        }

        private IEnumerator RunHostHandoff()
        {
            if (_hostHandoffDisconnectDelaySeconds > 0f)
                yield return new WaitForSecondsRealtime(_hostHandoffDisconnectDelaySeconds);

            if (_networkManager)
            {
                _networkManager.StopClient();
                _networkManager.StopServer();
            }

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

                if (!context.ContainsPlayer(promotedPlayer))
                {
                    failure = $"Host migration handoff selected player {promotedPlayer}, but that player was not in the cached player snapshot.";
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

            BindTransport();
            CaptureSnapshot();
        }

        private void UnbindNetworkManager()
        {
            UnbindTransport();

            if (!_boundNetworkManager)
                return;

            _boundNetworkManager.Unsubscribe<HostMigrationHandoffRequest>(OnHandoffRequest, false);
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
                _transferReconnectObservedStateChange = true;

            if (state == ConnectionState.Connected)
            {
                _hadConnectedClient = true;
                _hasLastClientDisconnectReason = false;
                CaptureSnapshot();
                return;
            }

            if (state != ConnectionState.Disconnected)
                return;

            if (_waitingForTransferReconnect)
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
            PreserveClientStateForHostMigration();

            if (!BeginMigration(false))
                ReleaseClientStateForHostMigration();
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
            MarkDepartedPlayer(player);
            CaptureSnapshot();
        }

        private void OnLocalPlayerReceivedId(PlayerID player)
        {
            UnmarkDepartedPlayer(player);
            CompleteTransferReconnectIfReady();
            _cachedLocalPlayer = player;
            _hasLocalPlayer = !player.isServer;
            AddCachedPlayer(player);
            CaptureSnapshot();
        }

        private void CaptureSnapshot()
        {
            if (!_networkManager)
                return;

            if (_networkManager.isLocalPlayerReady)
            {
                CompleteTransferReconnectIfReady();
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

        private void StartTransferReconnect()
        {
            _waitingForTransferReconnect = true;
            _transferReconnectObservedStateChange = false;
        }

        private void CompleteTransferReconnectIfReady()
        {
            if (!_waitingForTransferReconnect)
                return;

            if (!_transferReconnectObservedStateChange)
                return;

            _waitingForTransferReconnect = false;
            _transferReconnectObservedStateChange = false;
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
