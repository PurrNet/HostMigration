using System;
using System.Collections;
using PurrNet.Packing;
using PurrNet.Transports;
using UnityEngine;
using UnityEngine.Networking;

namespace PurrNet.HostMigration
{
    [CreateAssetMenu(menuName = "PurrNet/Host Migration/PurrTransport Relay Adapter")]
    public sealed class PurrTransportRelayHostMigrationAdapter : HostMigrationTransportAdapter
    {
        private const string ProviderName = "purrtransport";

        [SerializeField, Min(1)] private int _requestRetryCount = 10;
        [SerializeField, Min(0f)] private float _requestRetryDelaySeconds = 3f;
        [SerializeField, Min(0.1f)] private float _requestTimeoutSeconds = 10f;

        internal int requestRetryCount
        {
            get => _requestRetryCount;
            set => _requestRetryCount = Mathf.Max(1, value);
        }

        internal float requestRetryDelaySeconds
        {
            get => _requestRetryDelaySeconds;
            set => _requestRetryDelaySeconds = Mathf.Max(0f, value);
        }

        internal float requestTimeoutSeconds
        {
            get => _requestTimeoutSeconds;
            set => _requestTimeoutSeconds = Mathf.Max(0.1f, value);
        }

        public override bool CanHandle(HostMigrationContext context)
        {
            return TryGetPurrTransport(context, out _);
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

        public override bool TryCreateAuthorityResolutionTarget(HostMigrationContext context,
            out HostMigrationTarget target, out string failure)
        {
            // The promoted-player field is only a syntactically valid placeholder here.
            // PrepareTransfer first observes /current and may claim only when the local player
            // remains explicitly eligible in the recovery snapshot.
            return TryCreateTarget(context, context.localPlayer, out target, out failure);
        }

        public override IEnumerator PreparePromotion(HostMigrationPlan plan, HostMigrationContext context,
            HostMigrationPreparationResult result)
        {
            if (!TryGetPurrTransport(context, out var transport))
            {
                result.Fail("PurrTransport relay migration requires NetworkManager.transport to be a PurrTransport.");
                yield break;
            }

            if (!TryGetRelayRoom(transport, out var masterServer, out var roomName, out var failure))
            {
                result.Fail(failure);
                yield break;
            }

            if (!transport.TryGetMigrationClientCredential(out var credential))
            {
                result.Fail("PurrTransport relay migration could not read the current client credential.");
                yield break;
            }

            RelayMigrationJoinInfo current = null;
            yield return RequestCurrent(masterServer, roomName, credential, response => current = response,
                reason => failure = reason);

            if (!string.IsNullOrWhiteSpace(failure))
            {
                result.Fail(failure);
                yield break;
            }

            if (current == null || string.IsNullOrWhiteSpace(current.incarnation))
            {
                result.Fail("PurrTransport relay migration current state did not return a room incarnation.");
                yield break;
            }

            if (TryPrepareAuthoritativeHostReconnect(transport, current, context, roomName,
                    result))
                yield break;
            if (TryGetActiveRelayWinner(current, context, out var activeWinner) &&
                activeWinner != plan.localPlayer)
            {
                PrepareTransportTransfer(transport, roomName);
                result.SucceedWithResolvedPromotedPlayer(activeWinner, RelayHostTerm(current),
                    current.incarnation);
                yield break;
            }

            RelayMigrationAuthorization authorization = null;
            var claimCurrent = current;
            if (context.handoffAuthorization.isValid)
            {
                if (!string.Equals(context.handoffAuthorization.provider, ProviderName,
                        StringComparison.OrdinalIgnoreCase) ||
                    !TryParseRelayMigrationAuthorization(context.handoffAuthorization.payload,
                        out authorization, out failure))
                {
                    result.Fail(string.IsNullOrWhiteSpace(failure)
                        ? "PurrTransport relay migration received authorization for a different provider."
                        : failure);
                    yield break;
                }


                if (authorization != null && current.generation > authorization.generation &&
                    string.Equals(current.incarnation, authorization.incarnation,
                        StringComparison.Ordinal))
                {
                    if (current.generation == authorization.generation + 1 &&
                        TryGetRelayPromotedPlayer(current, out var replayWinner) &&
                        replayWinner == plan.localPlayer)
                    {
                        // Reconstruct the pre-claim fence for an exact idempotent replay across
                        // an orchestrator transition retry. The relay owns whether that fixed
                        // lease is still pending, active, or expired.
                        claimCurrent = new RelayMigrationJoinInfo
                        {
                            incarnation = authorization.incarnation,
                            generation = authorization.generation
                        };
                    }
                    else
                    {
                        // A later generation superseded the one-time graceful grant. Any
                        // recovery claim now fences against current state without that grant.
                        authorization = null;
                    }
                }

                if (authorization != null &&
                    !ValidateAuthorization(authorization, claimCurrent, plan.promotedPlayer,
                        authorization.claimId, out failure))
                {
                    result.Fail(failure);
                    yield break;
                }
            }

            RelayMigrationJoinInfo claim = null;
            var claimId = authorization != null && !string.IsNullOrWhiteSpace(authorization.claimId)
                ? authorization.claimId
                : BuildClaimId(context, "promotion", claimCurrent.generation);
            for (int attempt = 0; attempt < _requestRetryCount; attempt++)
            {
                failure = null;
                yield return ClaimMigration(masterServer, roomName, credential, claimCurrent, authorization,
                    plan.promotedPlayer, claimId,
                    response => claim = response, reason => failure = reason);

                if (string.IsNullOrWhiteSpace(failure) && claim != null)
                {
                    if (TryPrepareTransportHostMigration(transport, claim, claimCurrent,
                            masterServer, roomName, claimId, plan.localPlayer,
                            out var preparationFailure))
                    {
                        result.SucceedWithResolvedPromotedPlayer(plan.localPlayer,
                            RelayHostTerm(claim), claim.incarnation);
                        yield break;
                    }

                    // A claim may have committed even when its response is incomplete. Observe
                    // relay phase and replay the same claim ID instead of inventing credentials
                    // or abandoning an irreversible reservation.
                    failure = preparationFailure;
                }

                RelayMigrationJoinInfo observed = null;
                yield return RequestCurrent(masterServer, roomName, credential,
                    response => observed = response, _ => { });
                if (TryGetActiveRelayWinner(observed, context, out var winner) &&
                    winner != plan.localPlayer)
                {
                    PrepareTransportTransfer(transport, roomName);
                    result.SucceedWithResolvedPromotedPlayer(winner, RelayHostTerm(observed),
                        observed.incarnation);
                    yield break;
                }

                if (IsRelayClaimAvailable(observed) &&
                    observed.generation > claimCurrent.generation)
                {
                    claimCurrent = observed;
                    authorization = null;
                    claimId = BuildClaimId(context, "promotion", claimCurrent.generation);
                }

                var retryWhileRelayObservesOldHost = !context.isGracefulHandoff &&
                                                     IsLiveHostGrantRequired(failure);
                if (attempt + 1 >= _requestRetryCount ||
                    (!ShouldRetryRelayFailure(failure) && !retryWhileRelayObservesOldHost))
                {
                    result.Fail(string.IsNullOrWhiteSpace(failure)
                        ? "PurrTransport relay migration claim did not complete."
                        : failure);
                    yield break;
                }

                if (_requestRetryDelaySeconds > 0f)
                    yield return new WaitForSecondsRealtime(_requestRetryDelaySeconds);
            }

            result.Fail(string.IsNullOrWhiteSpace(failure)
                ? "PurrTransport relay migration claim did not complete."
                : failure);
        }

        public override IEnumerator PrepareTransfer(HostMigrationPlan plan, HostMigrationContext context,
            HostMigrationPreparationResult result)
        {
            if (!TryGetPurrTransport(context, out var transport))
            {
                result.Fail("PurrTransport relay migration requires NetworkManager.transport to be a PurrTransport.");
                yield break;
            }

            if (!TryGetRelayRoom(transport, out var masterServer, out var roomName, out var failure))
            {
                result.Fail(failure);
                yield break;
            }

            if (!transport.TryGetMigrationClientCredential(out var credential))
            {
                result.Fail("PurrTransport relay migration could not read the current client credential.");
                yield break;
            }

            var lastFailure = string.Empty;
            RelayMigrationJoinInfo baseline = null;

            for (int attempt = 0; attempt < _requestRetryCount; attempt++)
            {
                RelayMigrationJoinInfo current = null;
                failure = null;
                yield return RequestCurrent(masterServer, roomName, credential, response => current = response,
                    reason => failure = reason);

                if (baseline == null && current != null)
                    baseline = current;

                if (TryPrepareAuthoritativeHostReconnect(transport, current, context, roomName,
                        result))
                    yield break;

                if (string.IsNullOrWhiteSpace(failure) &&
                    TryGetActiveRelayWinner(current, context, out var winner))
                {
                    PrepareTransportTransfer(transport, roomName);
                    result.SucceedWithResolvedPromotedPlayer(winner, RelayHostTerm(current),
                        current.incarnation);
                    yield break;
                }

                if (!context.isGracefulHandoff && string.IsNullOrWhiteSpace(failure) &&
                    IsRelayClaimAvailable(current))
                    break;

                if (IsRelayClaimPending(current))
                    lastFailure = "PurrTransport relay migration is waiting for the claimed host to activate.";

                if (!string.IsNullOrWhiteSpace(failure))
                    lastFailure = failure;

                if (attempt + 1 < _requestRetryCount && _requestRetryDelaySeconds > 0f)
                    yield return new WaitForSecondsRealtime(_requestRetryDelaySeconds);
            }

            if (!context.isGracefulHandoff && baseline != null)
            {
                var canFallbackClaim = context.ContainsEligiblePlayer(plan.localPlayer);

                RelayMigrationJoinInfo current = null;
                failure = null;
                yield return RequestCurrent(masterServer, roomName, credential,
                    response => current = response, reason => failure = reason);

                // Exclusion prevents a failed promoter from reclaiming its exact reservation in
                // a tight loop. Once the relay authoritatively exposes that generation as
                // vacant/expired, a sole surviving excluded client may advance the next fenced
                // generation. This preserves liveness without overriding another eligible peer.
                if (!canFallbackClaim && string.IsNullOrWhiteSpace(failure) &&
                    CanExcludedLocalAdvanceVacantGeneration(context, plan, current))
                    canFallbackClaim = true;

                if (string.IsNullOrWhiteSpace(failure) &&
                    TryGetActiveRelayWinner(current, context, out var observedWinner))
                {
                    PrepareTransportTransfer(transport, roomName);
                    result.SucceedWithResolvedPromotedPlayer(observedWinner, RelayHostTerm(current),
                        current.incarnation);
                    yield break;
                }

                // A different peer may claim during the stagger. Wait for its activation lease
                // rather than transferring to a merely reserved winner or racing its valid claim.
                for (int attempt = 0;
                     string.IsNullOrWhiteSpace(failure) && current != null &&
                     !IsRelayClaimAvailable(current) && attempt < _requestRetryCount;
                     attempt++)
                {
                    lastFailure = IsRelayClaimPending(current)
                        ? "PurrTransport relay migration is waiting for the claimed host to activate."
                        : "PurrTransport relay migration is waiting for the previous host to leave.";
                    if (_requestRetryDelaySeconds > 0f)
                        yield return new WaitForSecondsRealtime(_requestRetryDelaySeconds);

                    yield return RequestCurrent(masterServer, roomName, credential,
                        response => current = response, reason => failure = reason);
                    if (string.IsNullOrWhiteSpace(failure) &&
                        TryGetActiveRelayWinner(current, context, out observedWinner))
                    {
                        PrepareTransportTransfer(transport, roomName);
                        result.SucceedWithResolvedPromotedPlayer(observedWinner,
                            RelayHostTerm(current), current.incarnation);
                        yield break;
                    }
                }

                // The second observation can still be pending and become vacant inside the
                // lease-wait loop. Re-evaluate generation-scoped exclusion against the final
                // authoritative phase rather than only the pre-wait snapshot.
                if (!canFallbackClaim && string.IsNullOrWhiteSpace(failure) &&
                    CanExcludedLocalAdvanceVacantGeneration(context, plan, current))
                    canFallbackClaim = true;

                if (string.IsNullOrWhiteSpace(failure) && current != null && canFallbackClaim &&
                    IsRelayClaimAvailable(current))
                {
                    var fallbackClaimId = BuildClaimId(context, "fallback", current.generation);
                    for (int attempt = 0; attempt < _requestRetryCount; attempt++)
                    {
                        RelayMigrationJoinInfo fallbackClaim = null;
                        string claimFailure = null;
                        yield return ClaimMigration(masterServer, roomName, credential, current, null,
                            plan.localPlayer, fallbackClaimId,
                            response => fallbackClaim = response, reason => claimFailure = reason);

                        if (fallbackClaim != null && string.IsNullOrWhiteSpace(claimFailure) &&
                            TryPrepareTransportHostMigration(transport, fallbackClaim, current,
                                masterServer, roomName, fallbackClaimId, plan.localPlayer,
                                out failure))
                        {
                            result.SucceedWithResolvedPromotedPlayer(plan.localPlayer,
                                RelayHostTerm(fallbackClaim), fallbackClaim.incarnation);
                            yield break;
                        }

                        RelayMigrationJoinInfo winnerState = null;
                        yield return RequestCurrent(masterServer, roomName, credential,
                            response => winnerState = response, _ => { });
                        var hasObservedWinner = TryGetRelayWinner(winnerState, context,
                            out observedWinner);
                        if (IsRelayHostActive(winnerState) &&
                            hasObservedWinner && observedWinner != plan.localPlayer)
                        {
                            PrepareTransportTransfer(transport, roomName);
                            result.SucceedWithResolvedPromotedPlayer(observedWinner,
                                RelayHostTerm(winnerState), winnerState.incarnation);
                            yield break;
                        }

                        var rotatedClaim = IsRelayClaimAvailable(winnerState) &&
                                           winnerState.generation > current.generation;
                        if (rotatedClaim)
                        {
                            // A fixed activation lease expired. Fence against the newly observed
                            // generation with a new idempotency key; an expired exact replay must
                            // never renew or resurrect the prior reservation.
                            current = winnerState;
                            fallbackClaimId = BuildClaimId(context, "fallback", current.generation);
                        }

                        lastFailure = hasObservedWinner && observedWinner == plan.localPlayer &&
                                      !rotatedClaim
                            ? "PurrTransport relay fallback claim committed; retrying its idempotent response."
                            : IsRelayClaimPending(winnerState)
                                ? "PurrTransport relay migration is waiting for the claimed host to activate."
                                : claimFailure;

                        if (attempt + 1 < _requestRetryCount && _requestRetryDelaySeconds > 0f)
                            yield return new WaitForSecondsRealtime(_requestRetryDelaySeconds);
                    }
                }
            }

            result.Fail(string.IsNullOrWhiteSpace(lastFailure)
                ? "PurrTransport relay migration did not resolve an authoritative replacement host."
                : lastFailure);
        }

        public override IEnumerator PrepareHostHandoff(HostMigrationPlan plan, HostMigrationContext context,
            HostMigrationHandoffPreparationResult result)
        {
            if (!TryGetPurrTransport(context, out var transport))
            {
                result.Fail("PurrTransport relay migration requires NetworkManager.transport to be a PurrTransport.");
                yield break;
            }

            if (!TryGetRelayRoom(transport, out var masterServer, out var roomName,
                    out var failure))
            {
                result.Fail(failure);
                yield break;
            }

            if (!transport.TryGetMigrationHostCredential(out var credential))
            {
                result.Fail("PurrTransport relay handoff could not read the current host credential.");
                yield break;
            }

            RelayMigrationJoinInfo current = null;
            yield return RequestCurrent(masterServer, roomName, credential,
                response => current = response, reason => failure = reason);
            if (!string.IsNullOrWhiteSpace(failure))
            {
                result.Fail(failure);
                yield break;
            }

            if (!IsRelayHostActive(current) ||
                string.IsNullOrWhiteSpace(current.incarnation))
            {
                result.Fail(
                    "PurrTransport relay handoff could not resolve the active room incarnation.");
                yield break;
            }

            result.SucceedRequiringAuthorization(ProviderName, current.incarnation,
                RelayHostTerm(current));
        }

        public override IEnumerator PrepareHostHandoffAuthorization(HostMigrationPlan plan,
            HostMigrationContext context, HostMigrationHandoffPreparationResult result)
        {
            if (!TryGetPurrTransport(context, out var transport))
            {
                result.Fail("PurrTransport relay migration requires NetworkManager.transport to be a PurrTransport.");
                yield break;
            }

            if (!TryGetRelayRoom(transport, out var masterServer, out var roomName, out var failure))
            {
                result.Fail(failure);
                yield break;
            }

            if (!transport.TryGetMigrationHostCredential(out var credential))
            {
                result.Fail("PurrTransport relay handoff could not read the current host credential.");
                yield break;
            }

            RelayMigrationJoinInfo current = null;
            yield return RequestCurrent(masterServer, roomName, credential, response => current = response,
                reason => failure = reason);

            if (!string.IsNullOrWhiteSpace(failure))
            {
                result.Fail(failure);
                yield break;
            }

            if (current == null || string.IsNullOrWhiteSpace(current.incarnation))
            {
                result.Fail("PurrTransport relay migration current state did not return a room incarnation.");
                yield break;
            }

            RelayMigrationAuthorization authorization = null;
            var claimId = Guid.NewGuid().ToString("N");
            yield return AuthorizeMigration(masterServer, roomName, credential, current,
                plan.promotedPlayer, claimId,
                response => authorization = response, reason => failure = reason);

            if (!string.IsNullOrWhiteSpace(failure))
            {
                result.Fail(failure);
                yield break;
            }

            if (authorization != null && string.IsNullOrWhiteSpace(authorization.claimId))
                authorization.claimId = claimId;

            if (!ValidateAuthorization(authorization, current, plan.promotedPlayer, claimId, out failure))
            {
                result.Fail(failure);
                yield break;
            }

            result.SucceedWithAuthorization(ProviderName, JsonUtility.ToJson(authorization),
                current.incarnation, RelayHostTerm(current));
        }

        public override void CancelPreparation(HostMigrationPlan plan, HostMigrationContext context)
        {
            if (TryGetPurrTransport(context, out var transport))
                transport.CancelPreparedHostMigration();
        }

        public override bool ShouldRetryAfterTransitionFailure(HostMigrationPlan plan,
            HostMigrationContext context, HostMigrationTransitionResult transitionResult)
        {
            // Invalid state/cancellation/concurrent-transition results are deterministic local
            // lifecycle errors. Failed or timed-out readiness can follow a relay claim, so a
            // committed handoff must re-resolve relay phase while it retains authoritative
            // ownership, even when that safe reconciliation outlives the caller's deadline.
            return transitionResult.status == HostMigrationTransitionStatus.Failed ||
                   transitionResult.status == HostMigrationTransitionStatus.TimedOut ||
                   transitionResult.status == HostMigrationTransitionStatus.Indeterminate;
        }

        public override bool ShouldRetryAfterPreparationFailure(HostMigrationPlan plan,
            HostMigrationContext context, string failure)
        {
            if (string.IsNullOrWhiteSpace(failure))
                return true;

            if (failure.IndexOf("requires NetworkManager.transport", StringComparison.OrdinalIgnoreCase) >= 0 ||
                failure.IndexOf("room name", StringComparison.OrdinalIgnoreCase) >= 0 ||
                failure.IndexOf("could not read the current client credential", StringComparison.OrdinalIgnoreCase) >= 0 ||
                failure.IndexOf("different provider", StringComparison.OrdinalIgnoreCase) >= 0 ||
                failure.IndexOf("authorization returned", StringComparison.OrdinalIgnoreCase) >= 0)
                return false;

            // Relay availability, pending/expired phase, ambiguous claim responses, and endpoint
            // response loss are retried with the context's stable migration correlation ID.
            return ShouldRetryRelayFailure(failure);
        }

        public override bool ShouldPivotCommittedHandoffAfterPreparationFailure(
            HostMigrationPlan plan, HostMigrationContext context, string failure)
        {
            if (!context.isHandoffRecovery || string.IsNullOrWhiteSpace(failure))
                return false;

            return HasRelayErrorCode(failure,
                "migration_grant_required",
                "migration_grant_invalid",
                "migration_grant_expired",
                "migration_claim_id_conflict",
                "incarnation_mismatch",
                "incarnation_changed",
                "generation_mismatch");
        }

        private bool TryCreateTarget(HostMigrationContext context, PlayerID promotedPlayer,
            out HostMigrationTarget target, out string failure)
        {
            target = default;
            failure = null;

            if (!TryGetPurrTransport(context, out var transport))
            {
                failure = "PurrTransport relay migration requires NetworkManager.transport to be a PurrTransport.";
                return false;
            }

            if (!TryGetRelayRoom(transport, out var masterServer, out var roomName, out failure))
                return false;

            var payload = new PurrTransportMigrationTargetPayload
            {
                masterServer = masterServer,
                roomName = roomName,
                promotedPlayerId = PlayerIdToHeader(promotedPlayer)
            };

            // Room names can be reused. Orchestration may attach its generated fallback scope;
            // preparation replaces it with the relay's exact incarnation before transition.
            target = new HostMigrationTarget(ProviderName, null, 0, null,
                JsonUtility.ToJson(payload));
            return true;
        }

        private static bool TryGetPurrTransport(HostMigrationContext context, out PurrTransport transport)
        {
            transport = null;

            if (context?.networkManager == null)
                return false;

            transport = context.networkManager.transport as PurrTransport;
            return transport != null;
        }

        private bool TryGetRelayRoom(PurrTransport transport,
            out string masterServer, out string roomName, out string failure)
        {
            masterServer = transport ? transport.masterServer : null;
            roomName = transport ? transport.roomName : null;
            failure = null;

            if (string.IsNullOrWhiteSpace(masterServer))
            {
                failure = "PurrTransport relay migration requires a master server URL.";
                return false;
            }

            if (!TryValidateMasterServerUrl(masterServer, out failure))
                return false;
            masterServer = masterServer.Trim();

            if (string.IsNullOrWhiteSpace(roomName))
            {
                failure = "PurrTransport relay migration requires a room name.";
                return false;
            }

            return true;
        }

        internal static bool TryValidateMasterServerUrl(string value, out string failure)
        {
            failure = null;
            if (!Uri.TryCreate(value?.Trim(), UriKind.Absolute, out var uri) ||
                string.IsNullOrWhiteSpace(uri.Host) ||
                !string.IsNullOrEmpty(uri.Query) ||
                !string.IsNullOrEmpty(uri.Fragment))
            {
                failure = "PurrTransport relay migration requires a valid absolute master server URL without a query or fragment.";
                return false;
            }

            if (string.Equals(uri.Scheme, Uri.UriSchemeHttps,
                    StringComparison.OrdinalIgnoreCase) ||
                string.Equals(uri.Scheme, Uri.UriSchemeHttp,
                    StringComparison.OrdinalIgnoreCase))
                return true;

            failure = "PurrTransport relay migration requires an HTTP or HTTPS master server URL.";
            return false;
        }

        private static bool TryPrepareTransportHostMigration(PurrTransport transport,
            RelayMigrationJoinInfo claim, RelayMigrationJoinInfo claimBase,
            string masterServer, string fallbackRoomName,
            string expectedClaimId, PlayerID promotedPlayer, out string failure)
        {
            failure = null;

            if (claim == null)
            {
                failure = "PurrTransport relay migration claim response was empty.";
                return false;
            }

            if (!TryValidateClaimConnectionCapability(claim, out failure))
                return false;

            if (!TryValidateRelayResponseRoom(claim, fallbackRoomName, out failure))
                return false;

            if (claimBase == null || string.IsNullOrWhiteSpace(claimBase.incarnation) ||
                claimBase.generation < 0 ||
                !string.Equals(claim.incarnation, claimBase.incarnation, StringComparison.Ordinal) ||
                claim.generation != claimBase.generation + 1 ||
                !IsRelayClaimPending(claim) ||
                string.IsNullOrWhiteSpace(claim.fencingToken) ||
                string.IsNullOrWhiteSpace(claim.activationExpiresAt) ||
                string.IsNullOrWhiteSpace(claim.claimId) ||
                !string.Equals(claim.claimId, expectedClaimId, StringComparison.Ordinal) ||
                !string.Equals(claim.promotedPlayerId, PlayerIdToHeader(promotedPlayer),
                    StringComparison.Ordinal))
            {
                failure =
                    "PurrTransport relay migration claim did not return a matching activation fence.";
                return false;
            }

            var server = new RelayServer
            {
                host = claim.host,
                region = transport.region,
                webSocketsPort = claim.port,
                udpPortV2 = claim.udpPortV2
            };

            var joinInfo = new HostJoinInfo
            {
                ssl = claim.ssl,
                secret = claim.secret,
                port = claim.port,
                udpPortV2 = claim.udpPortV2
            };

            var resolvedRoomName = fallbackRoomName;
            var activation = new PurrTransport.HostMigrationActivationRequest
            {
                masterServer = masterServer,
                roomName = resolvedRoomName,
                incarnation = claim.incarnation,
                generation = claim.generation,
                claimId = claim.claimId,
                fencingToken = claim.fencingToken,
                promotedPlayerId = claim.promotedPlayerId,
                activationExpiresAt = claim.activationExpiresAt
            };
            if (!activation.isValid)
            {
                failure = "PurrTransport relay migration claim returned an invalid activation request.";
                return false;
            }

            transport.PrepareHostMigration(server, joinInfo, resolvedRoomName, activation);
            return true;
        }

        internal static bool TryValidateClaimConnectionCapability(
            RelayMigrationJoinInfo claim, out string failure)
        {
            failure = null;
            if (claim == null)
            {
                failure = "PurrTransport relay migration claim response was empty.";
                return false;
            }

            if (string.IsNullOrWhiteSpace(claim.secret))
                failure = "PurrTransport relay migration claim did not return a host secret.";
            else if (string.IsNullOrWhiteSpace(claim.host))
                failure = "PurrTransport relay migration claim did not return a relay host.";
            else if (!IsValidNetworkPort(claim.port))
                failure = "PurrTransport relay migration claim returned an invalid relay TCP/WebSocket port.";
            else if (!IsValidNetworkPort(claim.udpPortV2))
                failure = "PurrTransport relay migration claim returned an invalid relay UDP-v2 port.";

            return failure == null;
        }

        private static bool IsValidNetworkPort(int port)
        {
            return port >= 1 && port <= ushort.MaxValue;
        }

        internal static bool TryValidateRelayResponseRoom(RelayMigrationJoinInfo response,
            string requestedRoomName, out string failure)
        {
            failure = null;
            if (response == null)
            {
                failure = "PurrTransport relay migration response was empty.";
                return false;
            }

            if (!string.IsNullOrWhiteSpace(response.roomName) &&
                !string.Equals(response.roomName, requestedRoomName, StringComparison.Ordinal))
            {
                failure = "PurrTransport relay migration response returned a different room name.";
                return false;
            }

            return true;
        }

        private static void PrepareTransportTransfer(PurrTransport transport,
            string requestedRoomName)
        {
            transport.roomName = requestedRoomName;
        }

        private static bool TryGetRelayWinner(RelayMigrationJoinInfo state,
            HostMigrationContext context, out PlayerID winner)
        {
            if (!TryGetRelayPromotedPlayer(state, out winner))
                return false;

            if ((context.hasAuthoritativeHostPlayer && winner == context.authoritativeHostPlayer) ||
                IsKnownBot(context, winner))
                return false;

            // Graceful handoff stays bound to a known peer selected by the old host. During
            // unclean recovery, divergent client snapshots are expected; the authenticated
            // relay generation is the convergence authority even when a loser did not cache
            // the winning peer before disconnect.
            return !context.isGracefulHandoff || context.ContainsEligiblePlayer(winner);
        }

        private static bool TryGetRelayPromotedPlayer(RelayMigrationJoinInfo state,
            out PlayerID player)
        {
            player = default;
            if (state == null || state.generation < 0 ||
                string.IsNullOrWhiteSpace(state.incarnation) ||
                !ulong.TryParse(state.promotedPlayerId, out var value) || value == 0)
                return false;

            player = new PlayerID(new PackedULong(value), false);
            return true;
        }

        private static bool TryPrepareAuthoritativeHostReconnect(PurrTransport transport,
            RelayMigrationJoinInfo state, HostMigrationContext context, string roomName,
            HostMigrationPreparationResult result)
        {
            if (!IsRelayHostActive(state) || !context.hasAuthoritativeHostPlayer ||
                context.isHandoffRecovery)
                return false;

            PlayerID relayHost;
            if (!TryGetRelayPromotedPlayer(state, out relayHost))
            {
                // The initial room generation predates migration and has no promoted ID. Its
                // authenticated active socket corroborates the orchestrator's reliable host
                // state, so a lone client loss reconnects without starting generation 1.
                if (state.generation != 0 ||
                    !string.IsNullOrWhiteSpace(state.promotedPlayerId))
                    return false;
                relayHost = context.authoritativeHostPlayer;
            }

            if (relayHost != context.authoritativeHostPlayer || relayHost.isServer ||
                relayHost.isBot || IsKnownBot(context, relayHost))
                return false;

            PrepareTransportTransfer(transport, roomName);
            result.SucceedWithAuthoritativeHostReconnect(relayHost, RelayHostTerm(state),
                state.incarnation);
            return true;
        }

        private static bool TryGetActiveRelayWinner(RelayMigrationJoinInfo state,
            HostMigrationContext context, out PlayerID winner)
        {
            if (!IsRelayHostActive(state))
            {
                winner = default;
                return false;
            }

            return TryGetRelayWinner(state, context, out winner);
        }

        private static bool IsRelayClaimAvailable(RelayMigrationJoinInfo state)
        {
            if (state == null)
                return false;

            if (!string.IsNullOrWhiteSpace(state.hostPhase))
                return string.Equals(state.hostPhase, "vacant", StringComparison.OrdinalIgnoreCase) ||
                       string.Equals(state.hostPhase, "expired", StringComparison.OrdinalIgnoreCase);

            // Compatibility with relays that expose only the boolean phase projection.
            return !state.hostActive && !state.claimPending;
        }

        private static bool IsRelayHostActive(RelayMigrationJoinInfo state)
        {
            if (state == null)
                return false;

            if (!string.IsNullOrWhiteSpace(state.hostPhase))
                return string.Equals(state.hostPhase, "active", StringComparison.OrdinalIgnoreCase);

            return state.hostActive;
        }

        private static bool IsRelayClaimPending(RelayMigrationJoinInfo state)
        {
            if (state == null)
                return false;

            if (!string.IsNullOrWhiteSpace(state.hostPhase))
                return string.Equals(state.hostPhase, "pending", StringComparison.OrdinalIgnoreCase);

            return state.claimPending;
        }

        private static bool CanExcludedLocalAdvanceVacantGeneration(
            HostMigrationContext context, HostMigrationPlan plan,
            RelayMigrationJoinInfo current)
        {
            if (!context.isLocalRecoveryCandidateExcluded ||
                plan.localPlayer.isServer || plan.localPlayer.isBot ||
                plan.hostTerm == 0 ||
                !IsRelayClaimAvailable(current) ||
                RelayHostTerm(current) < plan.hostTerm)
                return false;

            for (int i = 0; i < context.players.Count; i++)
            {
                var player = context.players[i];
                if (!player.isServer && !player.isBot && player != plan.localPlayer)
                    return false;
            }

            return true;
        }

        private static uint RelayHostTerm(RelayMigrationJoinInfo state)
        {
            if (state == null || state.generation < 0)
                return 0;

            var term = (ulong)(uint)state.generation + 1UL;
            return term > uint.MaxValue ? uint.MaxValue : (uint)term;
        }

        private static string BuildClaimId(HostMigrationContext context, string phase,
            int expectedGeneration)
        {
            var attemptId = context != null &&
                            !string.IsNullOrWhiteSpace(context.migrationAttemptId)
                ? context.migrationAttemptId
                : Guid.NewGuid().ToString("N");
            return $"{attemptId}-{phase}-{Mathf.Max(0, expectedGeneration)}";
        }

        private static bool IsKnownBot(HostMigrationContext context, PlayerID player)
        {
            for (int i = 0; i < context.players.Count; i++)
            {
                var candidate = context.players[i];
                if (candidate.isBot && candidate.id.value == player.id.value)
                    return true;
            }

            return false;
        }

        private IEnumerator RequestCurrent(string masterServer, string roomName, string credential,
            Action<RelayMigrationJoinInfo> onSuccess, Action<string> onFailure)
        {
            var url = BuildRelayUrl(masterServer, "migration/current");

            yield return SendRelayRequest(url, request =>
            {
                request.SetRequestHeader("name", roomName);
                request.SetRequestHeader("migration_secret", credential);
            }, response =>
            {
                if (TryValidateRelayResponseRoom(response, roomName, out var failure))
                    onSuccess?.Invoke(response);
                else onFailure?.Invoke(failure);
            }, onFailure);
        }

        private IEnumerator ClaimMigration(string masterServer, string roomName,
            string credential, RelayMigrationJoinInfo current,
            RelayMigrationAuthorization authorization, PlayerID promotedPlayer,
            string claimId,
            Action<RelayMigrationJoinInfo> onSuccess, Action<string> onFailure)
        {
            if (current == null || string.IsNullOrWhiteSpace(current.incarnation))
            {
                onFailure?.Invoke("PurrTransport relay migration current state did not return a room incarnation.");
                yield break;
            }

            var url = BuildRelayUrl(masterServer, "migration/claim");
            var promotedPlayerId = PlayerIdToHeader(promotedPlayer);

            yield return SendRelayRequest(url, request =>
            {
                request.SetRequestHeader("name", roomName);
                request.SetRequestHeader("migration_secret", credential);
                request.SetRequestHeader("incarnation", current.incarnation);
                request.SetRequestHeader("expected_generation", current.generation.ToString());
                request.SetRequestHeader("promoted_player_id", promotedPlayerId);
                request.SetRequestHeader("migration_claim_id", claimId);

                if (authorization != null && !string.IsNullOrWhiteSpace(authorization.grant))
                    request.SetRequestHeader("migration_grant", authorization.grant);
            }, response =>
            {
                if (TryValidateRelayResponseRoom(response, roomName, out var failure))
                    onSuccess?.Invoke(response);
                else onFailure?.Invoke(failure);
            }, onFailure, UnityWebRequest.kHttpVerbPOST);
        }

        private IEnumerator AuthorizeMigration(string masterServer, string roomName,
            string credential, RelayMigrationJoinInfo current, PlayerID promotedPlayer,
            string claimId,
            Action<RelayMigrationAuthorization> onSuccess, Action<string> onFailure)
        {
            var url = BuildRelayUrl(masterServer, "migration/authorize");
            var promotedPlayerId = PlayerIdToHeader(promotedPlayer);

            yield return SendRelayRequest(url, request =>
            {
                request.SetRequestHeader("name", roomName);
                request.SetRequestHeader("migration_secret", credential);
                request.SetRequestHeader("incarnation", current.incarnation);
                request.SetRequestHeader("expected_generation", current.generation.ToString());
                request.SetRequestHeader("promoted_player_id", promotedPlayerId);
                request.SetRequestHeader("migration_claim_id", claimId);
            }, text =>
            {
                if (TryParseRelayMigrationAuthorization(text, out var authorization, out var failure))
                    onSuccess?.Invoke(authorization);
                else onFailure?.Invoke(failure);
            }, onFailure, UnityWebRequest.kHttpVerbPOST);
        }

        private IEnumerator SendRelayRequest(string url, Action<UnityWebRequest> configure,
            Action<RelayMigrationJoinInfo> onSuccess, Action<string> onFailure,
            string method = UnityWebRequest.kHttpVerbGET)
        {
            yield return SendRelayRequest(url, configure, text =>
            {
                if (TryParseRelayMigrationJoinInfo(text, out var response, out var failure))
                    onSuccess?.Invoke(response);
                else onFailure?.Invoke(failure);
            }, onFailure, method);
        }

        private IEnumerator SendRelayRequest(string url, Action<UnityWebRequest> configure,
            Action<string> onSuccess, Action<string> onFailure,
            string method = UnityWebRequest.kHttpVerbGET)
        {
            using (var request = UnityWebRequest.Get(url))
            {
                request.method = method;
                request.useHttpContinue = false;
                request.timeout = Mathf.Max(1, Mathf.CeilToInt(_requestTimeoutSeconds));
                request.SetRequestHeader("Cache-Control", "no-cache");

                try
                {
                    configure?.Invoke(request);
                }
                catch (Exception e)
                {
                    onFailure?.Invoke($"Could not configure PurrTransport relay migration request: {e.Message}");
                    yield break;
                }

                yield return request.SendWebRequest();

                var text = request.downloadHandler?.text;
                if (request.result != UnityWebRequest.Result.Success)
                {
                    onFailure?.Invoke(string.IsNullOrWhiteSpace(text) ? request.error : text);
                    yield break;
                }

                try
                {
                    onSuccess?.Invoke(text);
                }
                catch (Exception e)
                {
                    onFailure?.Invoke($"Invalid PurrTransport relay migration response: {e.Message}");
                }
            }
        }

        internal static bool TryParseRelayMigrationJoinInfo(string text,
            out RelayMigrationJoinInfo response, out string failure)
        {
            response = null;
            failure = null;

            if (string.IsNullOrWhiteSpace(text))
            {
                failure = "PurrTransport relay migration response was empty.";
                return false;
            }

            response = JsonUtility.FromJson<RelayMigrationJoinInfo>(text);
            if (response != null)
                return true;

            failure = "PurrTransport relay migration response could not be parsed.";
            return false;
        }

        internal static bool TryParseRelayMigrationAuthorization(string text,
            out RelayMigrationAuthorization response, out string failure)
        {
            response = null;
            failure = null;

            if (string.IsNullOrWhiteSpace(text))
            {
                failure = "PurrTransport relay migration authorization response was empty.";
                return false;
            }

            response = JsonUtility.FromJson<RelayMigrationAuthorization>(text);
            if (response != null)
                return true;

            failure = "PurrTransport relay migration authorization response could not be parsed.";
            return false;
        }

        private static bool ValidateAuthorization(RelayMigrationAuthorization authorization,
            RelayMigrationJoinInfo current, PlayerID promotedPlayer, string expectedClaimId,
            out string failure)
        {
            failure = null;

            if (authorization == null || string.IsNullOrWhiteSpace(authorization.grant))
                failure = "PurrTransport relay migration authorization did not return a grant.";
            else if (!string.Equals(authorization.incarnation, current.incarnation, StringComparison.Ordinal))
                failure = "PurrTransport relay migration authorization returned a different room incarnation.";
            else if (authorization.generation != current.generation)
                failure = "PurrTransport relay migration authorization returned a different generation.";
            else if (!string.Equals(authorization.promotedPlayerId, PlayerIdToHeader(promotedPlayer),
                         StringComparison.Ordinal))
                failure = "PurrTransport relay migration authorization returned a different promoted player.";
            else if (string.IsNullOrWhiteSpace(authorization.claimId) ||
                     !string.Equals(authorization.claimId, expectedClaimId, StringComparison.Ordinal))
                failure = "PurrTransport relay migration authorization returned a different claim ID.";

            return failure == null;
        }

        private static bool ShouldRetryRelayFailure(string failure)
        {
            if (string.IsNullOrWhiteSpace(failure))
                return true;

            try
            {
                var response = JsonUtility.FromJson<RelayMigrationError>(failure);
                if (response != null && (!string.IsNullOrWhiteSpace(response.code) ||
                                         !string.IsNullOrWhiteSpace(response.error)))
                    return response.retryable;
            }
            catch
            {
                // Network-layer failures are safe to retry with the same idempotency key.
            }

            return true;
        }

        private static bool IsLiveHostGrantRequired(string failure)
        {
            if (string.IsNullOrWhiteSpace(failure))
                return false;

            try
            {
                var response = JsonUtility.FromJson<RelayMigrationError>(failure);
                return response != null &&
                       string.Equals(response.code, "migration_grant_required",
                           StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        private static bool HasRelayErrorCode(string failure, params string[] expectedCodes)
        {
            try
            {
                var response = JsonUtility.FromJson<RelayMigrationError>(failure);
                if (response == null || string.IsNullOrWhiteSpace(response.code))
                    return false;

                for (int i = 0; i < expectedCodes.Length; i++)
                {
                    if (string.Equals(response.code, expectedCodes[i],
                            StringComparison.OrdinalIgnoreCase))
                        return true;
                }
            }
            catch
            {
                // Plain network and parser failures follow the ordinary retry policy.
            }

            return false;
        }

        internal static string BuildRelayUrl(string masterServer, string path)
        {
            if (string.IsNullOrWhiteSpace(masterServer))
                return path;

            if (!masterServer.EndsWith("/"))
                masterServer += "/";

            return masterServer + path.TrimStart('/');
        }

        internal static string PlayerIdToHeader(PlayerID player)
        {
            return player.id.value.ToString();
        }

        [Serializable]
        internal sealed class RelayMigrationJoinInfo
        {
            public bool ssl;
            public string secret;
            public string host;
            public int port;
            public int udpPort;
            public int udpPortV2;
            public string roomName;
            public string incarnation;
            public int generation;
            public string fencingToken;
            public string promotedPlayerId;
            public string claimedAt;
            public bool hostActive;
            public bool claimPending;
            public string hostPhase;
            public string activationExpiresAt;
            public string claimId;
            public bool replayed;
        }

        [Serializable]
        internal sealed class RelayMigrationAuthorization
        {
            public string grant;
            public string incarnation;
            public int generation;
            public string promotedPlayerId;
            public string expiresAt;
            public string claimId;
        }

        [Serializable]
        private sealed class RelayMigrationError
        {
            public string code;
            public string error;
            public bool retryable;
        }

        [Serializable]
        private struct PurrTransportMigrationTargetPayload
        {
            public string masterServer;
            public string roomName;
            public string promotedPlayerId;
        }
    }
}
