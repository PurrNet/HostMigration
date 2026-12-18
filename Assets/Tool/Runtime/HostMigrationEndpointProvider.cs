using System.Collections;
using PurrNet.Modules;
using PurrNet.Transports;
using UnityEngine;

namespace PurrNet.HostMigration
{
    public sealed class HostMigrationPreparationResult
    {
        public bool succeeded { get; private set; }

        public string failure { get; private set; }

        public bool hasResolvedPromotedPlayer { get; private set; }

        public PlayerID resolvedPromotedPlayer { get; private set; }

        public bool hasResolvedHostTerm { get; private set; }

        public uint resolvedHostTerm { get; private set; }

        public bool hasResolvedSessionId { get; private set; }

        public string resolvedSessionId { get; private set; }

        public bool isAuthoritativeHostReconnect { get; private set; }

        public void Succeed()
        {
            succeeded = true;
            failure = null;
            hasResolvedPromotedPlayer = false;
            resolvedPromotedPlayer = default;
            hasResolvedHostTerm = false;
            resolvedHostTerm = 0;
            hasResolvedSessionId = false;
            resolvedSessionId = null;
            isAuthoritativeHostReconnect = false;
        }

        /// <summary>
        /// Completes preparation while reporting the authoritative winner selected by a
        /// fenced external coordinator. The adapter must already be prepared for that winner.
        /// </summary>
        public void SucceedWithResolvedPromotedPlayer(PlayerID promotedPlayer, uint hostTerm = 0,
            string sessionId = null)
        {
            if (promotedPlayer.isServer || promotedPlayer.isBot)
            {
                Fail("Host migration preparation resolved an ineligible server or bot player.");
                return;
            }

            succeeded = true;
            failure = null;
            hasResolvedPromotedPlayer = true;
            resolvedPromotedPlayer = promotedPlayer;
            hasResolvedHostTerm = hostTerm != 0;
            resolvedHostTerm = hostTerm;
            hasResolvedSessionId = !string.IsNullOrWhiteSpace(sessionId);
            resolvedSessionId = hasResolvedSessionId ? sessionId : null;
            isAuthoritativeHostReconnect = false;
        }

        public void SucceedWithAuthoritativeHostReconnect(PlayerID hostPlayer, uint hostTerm,
            string sessionId = null)
        {
            if (hostPlayer.isServer || hostPlayer.isBot || hostTerm == 0)
            {
                Fail("Host migration preparation resolved an invalid authoritative host reconnect.");
                return;
            }

            succeeded = true;
            failure = null;
            hasResolvedPromotedPlayer = true;
            resolvedPromotedPlayer = hostPlayer;
            hasResolvedHostTerm = true;
            resolvedHostTerm = hostTerm;
            hasResolvedSessionId = !string.IsNullOrWhiteSpace(sessionId);
            resolvedSessionId = hasResolvedSessionId ? sessionId : null;
            isAuthoritativeHostReconnect = true;
        }

        public void Fail(string reason)
        {
            succeeded = false;
            failure = string.IsNullOrWhiteSpace(reason) ? "Host migration preparation failed." : reason;
            hasResolvedPromotedPlayer = false;
            resolvedPromotedPlayer = default;
            hasResolvedHostTerm = false;
            resolvedHostTerm = 0;
            hasResolvedSessionId = false;
            resolvedSessionId = null;
            isAuthoritativeHostReconnect = false;
        }
    }

    public sealed class HostMigrationHandoffPreparationResult
    {
        public bool succeeded { get; private set; }

        public bool requiresAuthorization { get; private set; }

        public string provider { get; private set; }

        public string payload { get; private set; }

        public string failure { get; private set; }

        public bool hasResolvedSessionId { get; private set; }

        public string resolvedSessionId { get; private set; }

        public bool hasResolvedHostTerm { get; private set; }

        public uint resolvedHostTerm { get; private set; }

        public void Succeed()
        {
            succeeded = true;
            requiresAuthorization = false;
            provider = null;
            payload = null;
            failure = null;
            ClearResolvedSession();
        }

        public void SucceedWithAuthorization(string authorizationProvider,
            string authorizationPayload, string sessionId = null, uint hostTerm = 0)
        {
            if (string.IsNullOrWhiteSpace(authorizationProvider) ||
                string.IsNullOrWhiteSpace(authorizationPayload))
            {
                Fail("Host migration handoff authorization was empty.");
                return;
            }

            succeeded = true;
            requiresAuthorization = true;
            provider = authorizationProvider;
            payload = authorizationPayload;
            failure = null;
            SetResolvedSession(sessionId, hostTerm);
        }

        public void SucceedRequiringAuthorization(string authorizationProvider,
            string sessionId = null, uint hostTerm = 0)
        {
            if (string.IsNullOrWhiteSpace(authorizationProvider))
            {
                Fail("Host migration handoff authorization provider was empty.");
                return;
            }

            succeeded = true;
            requiresAuthorization = true;
            provider = authorizationProvider;
            payload = null;
            failure = null;
            SetResolvedSession(sessionId, hostTerm);
        }

        public void Fail(string reason)
        {
            succeeded = false;
            requiresAuthorization = false;
            provider = null;
            payload = null;
            ClearResolvedSession();
            failure = string.IsNullOrWhiteSpace(reason)
                ? "Host migration handoff preparation failed."
                : reason;
        }

        private void SetResolvedSession(string sessionId, uint hostTerm)
        {
            hasResolvedSessionId = !string.IsNullOrWhiteSpace(sessionId);
            resolvedSessionId = hasResolvedSessionId ? sessionId : null;
            hasResolvedHostTerm = hostTerm != 0;
            resolvedHostTerm = hostTerm;
        }

        private void ClearResolvedSession()
        {
            hasResolvedSessionId = false;
            resolvedSessionId = null;
            hasResolvedHostTerm = false;
            resolvedHostTerm = 0;
        }
    }

    public abstract class HostMigrationEndpointProvider : ScriptableObject
    {
        public abstract bool TryGetEndpoint(HostMigrationContext context, PlayerID promotedPlayer,
            out HostMigrationEndpoint endpoint);

        /// <summary>
        /// Optionally supplies an externally authoritative session incarnation shared by every
        /// peer. When absent, HostMigration uses the original host's generated session scope.
        /// </summary>
        public virtual bool TryGetMigrationSessionId(HostMigrationContext context,
            PlayerID promotedPlayer, out string sessionId)
        {
            sessionId = null;
            return false;
        }
    }

    public abstract class HostMigrationTransportAdapter : ScriptableObject
    {
        /// <summary>
        /// Whether a host that committed a handoff keeps its server running for the rest of the migration window,
        /// until the replacement has taken over. A relay room closes when its host leaves, so its adapter keeps the
        /// server until the authorized claim fences it. Adapters whose peers reconnect to the new host's own address
        /// return false: the old server stops right away instead of serving peers that are leaving it.
        /// </summary>
        public virtual bool keepsLeavingHostServerUntilClaimed => true;

        /// <summary>
        /// Whether a player in a browser (WebGL) can host through this adapter. A browser cannot accept connections,
        /// so it can host only when the transport routes every connection through a relay. When false, browser
        /// players are never elected.
        /// </summary>
        public virtual bool canHostFromBrowser => false;

        public abstract bool CanHandle(HostMigrationContext context);

        public abstract bool TryCreatePromotionTarget(HostMigrationContext context,
            PlayerID promotedPlayer, out HostMigrationTarget target, out string failure);

        public abstract bool TryCreateTransferTarget(HostMigrationContext context,
            PlayerID promotedPlayer, out HostMigrationTarget target, out string failure);

        /// <summary>
        /// Returns non-secret, peer-connectable data that the healthy host should replicate for
        /// unclean recovery. This is a pure snapshot hook: it must not reserve, claim, publish,
        /// or otherwise mutate transport state. Provider-specific data remains opaque.
        /// </summary>
        public virtual bool TryGetAdvertisedTransportTarget(HostMigrationContext context,
            PlayerID player, out HostMigrationTarget target)
        {
            target = default;
            return false;
        }

        /// <summary>
        /// Creates an observation-only transfer target when an irreversible recovery has no
        /// locally eligible election candidate. Returning true promises that PrepareTransfer
        /// can resolve an externally authoritative active winner without treating the plan's
        /// placeholder promoted player as authority or claiming on its behalf.
        /// </summary>
        public virtual bool TryCreateAuthorityResolutionTarget(HostMigrationContext context,
            out HostMigrationTarget target, out string failure)
        {
            target = default;
            failure = "The host migration adapter cannot resolve an authoritative host without a local candidate.";
            return false;
        }

        public virtual bool TryPreparePromotion(HostMigrationPlan plan, out string failure)
        {
            failure = null;
            return true;
        }

        public virtual bool TryPrepareTransfer(HostMigrationPlan plan, out string failure)
        {
            failure = null;
            return true;
        }

        public virtual IEnumerator PreparePromotion(HostMigrationPlan plan, HostMigrationContext context,
            HostMigrationPreparationResult result)
        {
            if (TryPreparePromotion(plan, out var failure))
                result.Succeed();
            else result.Fail(failure);

            yield break;
        }

        public virtual IEnumerator PrepareTransfer(HostMigrationPlan plan, HostMigrationContext context,
            HostMigrationPreparationResult result)
        {
            if (TryPrepareTransfer(plan, out var failure))
                result.Succeed();
            else result.Fail(failure);

            yield break;
        }

        /// <summary>
        /// Performs non-secret preflight before a graceful selection is broadcast. An adapter
        /// can request a later authorization phase, but must not issue or expose the capability
        /// here because the handoff can still abort while peers are becoming READY.
        /// </summary>
        public virtual IEnumerator PrepareHostHandoff(HostMigrationPlan plan, HostMigrationContext context,
            HostMigrationHandoffPreparationResult result)
        {
            result.Succeed();
            yield break;
        }

        /// <summary>
        /// Issues short-lived private authorization after every peer has acknowledged READY and
        /// immediately before the orchestrator sends COMMIT. Adapters that request authorization
        /// from PrepareHostHandoff must override this method.
        /// </summary>
        public virtual IEnumerator PrepareHostHandoffAuthorization(HostMigrationPlan plan,
            HostMigrationContext context, HostMigrationHandoffPreparationResult result)
        {
            result.Fail("Host migration adapter requested authorization but did not implement issuance.");
            yield break;
        }

        /// <summary>
        /// Rolls back adapter state prepared for a migration that did not complete.
        /// </summary>
        public virtual void CancelPreparation(HostMigrationPlan plan, HostMigrationContext context)
        {
        }

        /// <summary>
        /// Returns true only for transition failures that can safely re-enter adapter resolution.
        /// Retries stay under the configured migration deadline. PurrNet stops both roles after a
        /// failed promotion or transfer, so a retry starts from a fully disconnected peer.
        /// </summary>
        public virtual bool ShouldRetryAfterTransitionFailure(HostMigrationPlan plan,
            HostMigrationContext context, HostMigrationTransitionOutcome transitionResult)
        {
            return false;
        }

        /// <summary>
        /// How long a transfer waits for the elected host to come up before it fails, so another player can be
        /// elected. 0 waits for the whole migration timeout.
        /// </summary>
        internal virtual float transferAttemptSeconds => 0f;

        /// <summary>
        /// How long an elected player tries to start its server before it leaves hosting to the next player. Shorter
        /// than <see cref="transferAttemptSeconds"/>, or it could start hosting after the others moved on. 0 tries
        /// for the whole migration timeout.
        /// </summary>
        internal virtual float promotionAttemptSeconds => 0f;

        /// <summary>
        /// How much later than this peer the elected player can notice that the host stopped, when the message that
        /// says so reached only this peer. The first transfer waits this much longer.
        /// </summary>
        internal virtual float electedPlayerDelaySeconds => 0f;

        /// <summary>
        /// True while the transport has reached the new host and is only finishing the connection, so the attempt is
        /// not given up.
        /// </summary>
        internal virtual bool IsReachingHost(HostMigrationContext context) => false;

        /// <summary>
        /// How long a client whose connection timed out tries the old host again before anyone is elected. For
        /// transports where nothing else can tell a lost host from a lost connection. 0 elects right away.
        /// </summary>
        internal virtual float returnToHostSeconds => 0f;

        /// <summary>
        /// Returns true for transient preparation failures that can safely be resolved again
        /// with the same migration-attempt correlation ID. Ordinary recovery remains under the
        /// configured deadline; irreversible distributed recovery may continue beyond it.
        /// </summary>
        public virtual bool ShouldRetryAfterPreparationFailure(HostMigrationPlan plan,
            HostMigrationContext context, string failure)
        {
            return false;
        }

        /// <summary>
        /// Returns true when a preparation failure means a previously accepted graceful
        /// authorization can no longer be used, but the post-COMMIT migration must continue as
        /// unclean authoritative recovery. Deterministic local configuration failures should
        /// return false.
        /// </summary>
        public virtual bool ShouldPivotCommittedHandoffAfterPreparationFailure(
            HostMigrationPlan plan, HostMigrationContext context, string failure)
        {
            return false;
        }

    }

    [CreateAssetMenu(menuName = "PurrNet/Host Migration/Direct Endpoint Transport Adapter")]
    public sealed class DirectEndpointHostMigrationTransportAdapter : HostMigrationTransportAdapter
    {
        [SerializeField] private HostMigrationEndpointProvider _endpointProvider;
        [SerializeField] private bool _requireEndpointForTransfer;

        internal HostMigrationEndpointProvider endpointProvider
        {
            get => _endpointProvider;
            set => _endpointProvider = value;
        }

        internal bool requireEndpointForTransfer
        {
            get => _requireEndpointForTransfer;
            set => _requireEndpointForTransfer = value;
        }

        public override bool keepsLeavingHostServerUntilClaimed => false;

        public override bool CanHandle(HostMigrationContext context)
        {
            return true;
        }

        public override bool TryCreatePromotionTarget(HostMigrationContext context,
            PlayerID promotedPlayer, out HostMigrationTarget target, out string failure)
        {
            target = default;
            failure = null;

            TryCreateDirectTarget(context, promotedPlayer, out target);

            return true;
        }

        public override bool TryCreateTransferTarget(HostMigrationContext context,
            PlayerID promotedPlayer, out HostMigrationTarget target, out string failure)
        {
            target = default;
            failure = null;

            if (TryCreateDirectTarget(context, promotedPlayer, out target) &&
                target.hasDirectEndpoint)
            {
                return true;
            }

            if (!_requireEndpointForTransfer)
                return true;

            failure = $"Host migration selected player {promotedPlayer}, but no direct endpoint was available.";
            return false;
        }

        public override bool TryGetAdvertisedTransportTarget(HostMigrationContext context,
            PlayerID player, out HostMigrationTarget target)
        {
            if (!TryGetEndpoint(context, player, out var endpoint))
            {
                target = default;
                return false;
            }

            string sessionId = null;
            if (!_endpointProvider ||
                !_endpointProvider.TryGetMigrationSessionId(context, player, out sessionId) ||
                string.IsNullOrWhiteSpace(sessionId))
                sessionId = context?.sessionId;

            target = HostMigrationTarget.FromEndpoint(endpoint, "direct", sessionId);
            return true;
        }

        private bool TryGetEndpoint(HostMigrationContext context, PlayerID promotedPlayer,
            out HostMigrationEndpoint endpoint)
        {
            endpoint = default;

            if (!_endpointProvider)
                return false;

            return _endpointProvider.TryGetEndpoint(context, promotedPlayer, out endpoint) &&
                   endpoint.isValid;
        }

        private bool TryCreateDirectTarget(HostMigrationContext context,
            PlayerID promotedPlayer, out HostMigrationTarget target)
        {
            var hasProviderTarget = TryCreateProviderTarget(context, promotedPlayer, out target);
            if (hasProviderTarget && target.hasDirectEndpoint)
                return true;

            // The provider only knows the session: use the endpoint the host advertised for this player.
            if (context != null && context.TryGetTransportTarget(promotedPlayer, out var advertised) &&
                string.Equals(advertised.provider, "direct", System.StringComparison.Ordinal))
            {
                target = hasProviderTarget ? advertised.WithSessionId(target.sessionId) : advertised;
                return true;
            }

            return hasProviderTarget;
        }

        private bool TryCreateProviderTarget(HostMigrationContext context,
            PlayerID promotedPlayer, out HostMigrationTarget target)
        {
            var hasEndpoint = TryGetEndpoint(context, promotedPlayer, out var endpoint);
            string sessionId = null;
            var hasSessionId = _endpointProvider &&
                               _endpointProvider.TryGetMigrationSessionId(context,
                                   promotedPlayer, out sessionId) &&
                               !string.IsNullOrWhiteSpace(sessionId);

            if (!hasSessionId && !string.IsNullOrWhiteSpace(context?.sessionId))
            {
                sessionId = context.sessionId;
                hasSessionId = true;
            }

            target = hasEndpoint || hasSessionId
                ? HostMigrationTarget.FromEndpoint(endpoint, "direct",
                    hasSessionId ? sessionId : null)
                : default;
            return target.isValid;
        }
    }

    /// <summary>
    /// Zero-configuration adapter for transports that can extract and apply their own opaque
    /// peer route. HostMigration owns PlayerID mapping and snapshot replication; the transport
    /// remains the sole owner of address semantics.
    /// </summary>
    internal sealed class PeerEndpointHostMigrationTransportAdapter : HostMigrationTransportAdapter
    {
        private const string Provider = "peer";

        // Peers reconnect to the new host's own route; nothing needs the old server once COMMIT is out.
        public override bool keepsLeavingHostServerUntilClaimed => false;

        // The player elected next waits as long as this before it hosts, so everyone gives up at about the same time.
        internal override float transferAttemptSeconds => 8f;

        internal override float promotionAttemptSeconds => 5f;

        // UDP times out after 5 seconds by default, and then that player tries the old host first.
        internal override float electedPlayerDelaySeconds => 5f + returnToHostSeconds;

        internal override float returnToHostSeconds => 5f;

        public override bool CanHandle(HostMigrationContext context)
        {
            return TryGetPeerTransport(context, out _);
        }

        public override bool ShouldRetryAfterTransitionFailure(HostMigrationPlan plan,
            HostMigrationContext context, HostMigrationTransitionOutcome transitionResult)
        {
            return plan != null && plan.shouldTransfer;
        }

        public override bool TryCreatePromotionTarget(HostMigrationContext context,
            PlayerID promotedPlayer, out HostMigrationTarget target, out string failure)
        {
            return TryCreateTarget(context, promotedPlayer, out target, out failure);
        }

        public override bool TryCreateTransferTarget(HostMigrationContext context,
            PlayerID promotedPlayer, out HostMigrationTarget target, out string failure)
        {
            return TryCreateTarget(context, promotedPlayer, out target, out failure);
        }

        public override bool TryGetAdvertisedTransportTarget(HostMigrationContext context,
            PlayerID player, out HostMigrationTarget target)
        {
            target = default;
            if (!TryGetPeerTransport(context, out var transport) ||
                context?.networkManager == null ||
                !context.networkManager.TryGetModule(out PlayersManager players, true) ||
                !players.TryGetConnection(player, out var connection) ||
                !transport.TryGetPeerMigrationEndpoint(connection, out var endpoint) ||
                !endpoint.isValid)
                return false;

            target = new HostMigrationTarget(Provider, endpoint.address, endpoint.port,
                context.sessionId);
            return true;
        }

        private static bool TryCreateTarget(HostMigrationContext context,
            PlayerID promotedPlayer, out HostMigrationTarget target, out string failure)
        {
            failure = null;
            if (!TryGetPeerTransport(context, out _))
            {
                target = default;
                failure = "The active transport no longer supports peer host-migration endpoints.";
                return false;
            }

            if (context != null &&
                context.TryGetTransportTarget(promotedPlayer, out target) &&
                string.Equals(target.provider, Provider, System.StringComparison.Ordinal))
            {
                if (string.IsNullOrWhiteSpace(target.sessionId) &&
                    !string.IsNullOrWhiteSpace(context.sessionId))
                    target = target.WithSessionId(context.sessionId);
                return true;
            }

            // Best effort: promotion can use a transport-native self route, while an empty
            // transfer route still carries the session scope for scene/package reconciliation.
            target = new HostMigrationTarget(Provider, null, 0, context?.sessionId);
            return true;
        }

        public override IEnumerator PreparePromotion(HostMigrationPlan plan,
            HostMigrationContext context, HostMigrationPreparationResult result)
        {
            Prepare(plan, context, true, result);
            yield break;
        }

        public override IEnumerator PrepareTransfer(HostMigrationPlan plan,
            HostMigrationContext context, HostMigrationPreparationResult result)
        {
            Prepare(plan, context, false, result);
            yield break;
        }

        private static void Prepare(HostMigrationPlan plan, HostMigrationContext context,
            bool isPromotion, HostMigrationPreparationResult result)
        {
            if (!TryGetPeerTransport(context, out var transport))
            {
                result.Fail("The active transport no longer supports peer host-migration endpoints.");
                return;
            }

            var endpoint = plan.target.hasAddress
                ? new PeerMigrationEndpoint(plan.target.address, plan.target.port)
                : default;
            if (!isPromotion && !endpoint.isValid)
            {
                // No stale route is better than inventing one. The application may already
                // have configured discovery/lobby routing, so let the normal transition make
                // the best-effort connection attempt with the transport's current state.
                result.Succeed();
                return;
            }

            if (transport.TryPreparePeerMigrationEndpoint(endpoint, isPromotion, out var failure))
                result.Succeed();
            else
                result.Fail(failure);
        }

        private static bool TryGetPeerTransport(HostMigrationContext context,
            out IHostMigrationPeerEndpointTransport transport)
        {
            transport = null;
            var manager = context?.networkManager;
            if (!manager)
                return false;

            transport = (manager.rawTransport ?? manager.currentTransport) as
                IHostMigrationPeerEndpointTransport;
            return transport != null && transport.supportsPeerHostMigration;
        }
    }
}
