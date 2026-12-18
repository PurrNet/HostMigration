using System;
using System.Collections;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using PurrNet.Transports;
using UnityEngine;

namespace PurrNet.HostMigration
{
    /// <summary>
    /// Host migration for PurrTransport relay rooms.
    /// <para>Lost host: the elected peer claims the room with the generation PurrTransport saw when it joined. The
    /// relay accepts that claim once it has noticed the host is gone, rotates the room secrets, and the next
    /// <see cref="NetworkManager.PromoteToServer"/> hosts the room. A peer that loses the claim race transfers to the
    /// winner instead.</para>
    /// <para>Graceful handoff: the leaving host asks the relay for a one-use authorization bound to the nominee and
    /// the orchestrator sends it only to that player, who claims with it while the old host is still connected.</para>
    /// <para>Transferring peers need nothing relay-specific: PurrTransport fetches fresh join details on every
    /// reconnect attempt.</para>
    /// </summary>
    [CreateAssetMenu(menuName = "PurrNet/Host Migration/PurrTransport Relay Adapter")]
    public sealed class PurrTransportRelayHostMigrationAdapter : HostMigrationTransportAdapter
    {
        internal const string ProviderName = "purrtransport";

        internal const string GenerationMismatch = "generation_mismatch";
        internal const string HostConnected = "host_connected";
        internal const string InvalidHostSecret = "invalid_host_secret";
        internal const string InvalidSecret = "invalid_secret";

        // How long a lost-host claim keeps retrying while the relay still sees the old host connected.
        private const double HostConnectedRetrySeconds = 15d;

        // After this long the old host is not lost, this peer's own connection was.
        private const double ReconnectToConnectedHostSeconds = 5d;

        // The relay settles who hosts, so peers that give up at different times still end up with one host.
        internal override float transferAttemptSeconds => 12f;

        // An elected player that stalls gives up before the others give up on it, then claims again: a lost claim
        // names the player that took the room meanwhile, and it transfers there instead of failing.
        internal override float promotionAttemptSeconds => 10f;

        // The relay let this peer in and it is trying a direct connection, which ends on the relay at the latest.
        internal override bool IsReachingHost(HostMigrationContext context)
        {
            return TryGetPurrTransport(context, out var transport) &&
                   transport.clientSessionLink == PurrTransport.SessionLink.Resolving;
        }

        [SerializeField, Min(0f), Tooltip("Delay between claim attempts while the relay has not noticed the lost host.")]
        private float _claimRetryDelaySeconds = 1f;

        // A later generation learned from a refused claim, per transport, until PurrTransport learns it itself.
        private readonly ConditionalWeakTable<PurrTransport, GenerationBox> _observedGenerations = new();

        private readonly ConditionalWeakTable<PurrTransport, CancellationTokenSource> _claimCancellations = new();

        // Transports whose credential refresh failed for a moment; the next claim refreshes first.
        private readonly ConditionalWeakTable<PurrTransport, object> _pendingRefreshes = new();

        // When the latest migration attempt first saw host_connected, per transport.
        private readonly ConditionalWeakTable<PurrTransport, HostConnectedAttempt> _hostConnectedAttempts = new();

        internal Func<PurrTransport, Task<MigrationJoinInfo>> stateReaderOverride;
        internal Func<PurrTransport, PlayerID, int?, string, Task<MigrationJoinInfo>> claimOverride;
        internal Func<PurrTransport, PlayerID, Task<string>> authorizeOverride;
        internal Func<PurrTransport, Task> refreshOverride;
        internal CancellationToken lastClaimToken;
        internal Func<PurrTransport, int?> generationOverride;
        internal Func<double> clockOverride;

        internal float claimRetryDelaySeconds
        {
            get => _claimRetryDelaySeconds;
            set => _claimRetryDelaySeconds = Mathf.Max(0f, value);
        }

        private sealed class GenerationBox
        {
            public int generation;
        }

        private sealed class HostConnectedAttempt
        {
            public string attemptId;
            public double since;
        }

        // The host only connects out to the relay, which a browser can do.
        public override bool canHostFromBrowser => true;

        public override bool CanHandle(HostMigrationContext context)
        {
            return TryGetPurrTransport(context, out _);
        }

        public override bool TryCreatePromotionTarget(HostMigrationContext context,
            PlayerID promotedPlayer, out HostMigrationTarget target, out string failure)
        {
            return TryCreateTarget(context, out target, out failure);
        }

        public override bool TryCreateTransferTarget(HostMigrationContext context,
            PlayerID promotedPlayer, out HostMigrationTarget target, out string failure)
        {
            return TryCreateTarget(context, out target, out failure);
        }

        public override IEnumerator PreparePromotion(HostMigrationPlan plan, HostMigrationContext context,
            HostMigrationPreparationResult result)
        {
            if (!TryGetPurrTransport(context, out var transport))
            {
                result.Fail("PurrTransport relay migration requires NetworkManager.transport to be a PurrTransport.");
                yield break;
            }

            var authorization = GetHandoffAuthorization(context);

            if (_pendingRefreshes.TryGetValue(transport, out _))
            {
                var refreshTask = Refresh(transport);
                while (!refreshTask.IsCompleted)
                    yield return null;

                if (!TryGetResult(refreshTask, out _, out var refreshFailure))
                {
                    if (!IsTransientRelayFailure(refreshFailure))
                        _pendingRefreshes.Remove(transport);
                    result.Fail("PurrTransport relay migration could not refresh its room credentials: " +
                                refreshFailure);
                    yield break;
                }

                _pendingRefreshes.Remove(transport);
            }

            var expectedGeneration = GetGeneration(transport);
            if (!expectedGeneration.HasValue)
            {
                // The relay did not report a generation when this peer joined (an older relay). Reading it now still
                // fences peers that claim at the same time, but not one that already claimed.
                var stateTask = ReadState(transport);
                while (!stateTask.IsCompleted)
                    yield return null;

                if (!TryGetResult(stateTask, out var state, out var stateFailure))
                {
                    result.Fail($"PurrTransport relay migration could not read the room state: {stateFailure}");
                    yield break;
                }

                expectedGeneration = state.generation;
            }

            var claimTask = Claim(transport, plan.localPlayer, expectedGeneration, authorization);
            while (!claimTask.IsCompleted)
                yield return null;

            if (TryGetResult(claimTask, out _, out var claimFailure))
            {
                ForgetAttempt(context);
                result.Succeed();
                yield break;
            }

            var code = ClassifyClaimFailure(claimTask);
            if (code == GenerationMismatch || code == InvalidSecret)
            {
                // Someone claimed first. If the relay names another player, transfer to it. The relay checks the
                // secret before the generation, and a claim rotates it, so losing the race usually reads as a bad secret.
                MigrationJoinInfo current;
                var stopReadingAt = Now() + HostConnectedRetrySeconds;
                while (true)
                {
                    var currentTask = ReadState(transport);
                    while (!currentTask.IsCompleted)
                        yield return null;

                    if (TryGetResult(currentTask, out current, out var stateFailure))
                        break;

                    if (!IsTransientRelayFailure(stateFailure))
                    {
                        result.Fail($"PurrTransport relay migration could not read the room state: {stateFailure}");
                        yield break;
                    }

                    // A handoff has no time limit here, so drop its authorization and claim without it.
                    if (authorization != null && Now() >= stopReadingAt)
                    {
                        result.Fail(FormatClaimFailure(code, claimFailure));
                        yield break;
                    }

                    // Not another claim: the refusal moved PurrTransport to the current generation, so nobody could
                    // tell a lost race from a wrong secret afterwards.
                    var readAgainAt = Now() + _claimRetryDelaySeconds;
                    do yield return null;
                    while (Now() < readAgainAt);
                }

                RecordObservedGeneration(transport, current.generation);
                if (TryResolveRelayWinner(current, expectedGeneration.Value, context, out var winner) &&
                    winner != plan.localPlayer && !IsGone(context, winner))
                {
                    ForgetAttempt(context);
                    result.SucceedWithResolvedPromotedPlayer(winner);
                    yield break;
                }

                if (code == InvalidSecret && current.generation > expectedGeneration.Value)
                {
                    // Nobody to transfer to: this peer joined before the last claim. Claim again with fresh secrets.
                    var refreshTask = Refresh(transport);
                    while (!refreshTask.IsCompleted)
                        yield return null;

                    if (TryGetResult(refreshTask, out _, out var refreshFailure))
                        code = GenerationMismatch;
                    else if (IsTransientRelayFailure(refreshFailure))
                    {
                        // The next attempt refreshes first: by then the generation is known, and the stale secret
                        // alone would read as a wrong one.
                        _pendingRefreshes.AddOrUpdate(transport, new object());
                        result.Fail("PurrTransport relay migration could not refresh its room credentials: " +
                                    refreshFailure);
                        yield break;
                    }
                }
            }
            else if (code == HostConnected && authorization == null)
            {
                var currentTask = ReadState(transport);
                while (!currentTask.IsCompleted)
                    yield return null;

                if (TryGetResult(currentTask, out var current, out _) &&
                    TryResolveRelayWinner(current, -1, context, out var connectedHost) &&
                    connectedHost != plan.localPlayer && !IsLostHost(context, connectedHost))
                {
                    ForgetAttempt(context);
                    result.SucceedWithResolvedPromotedPlayer(connectedHost);
                    yield break;
                }

                if ((!context.isHandoffRecovery || context.isUncommittedHandoffRecovery) &&
                    context.hasAuthoritativeHostPlayer && context.authoritativeHostTerm > 0 &&
                    TryGetHostConnectedSince(context, out var since) &&
                    Now() - since >= ReconnectToConnectedHostSeconds)
                {
                    // Only this peer lost its connection.
                    ForgetAttempt(context);
                    result.SucceedWithAuthoritativeHostReconnect(context.authoritativeHostPlayer,
                        context.authoritativeHostTerm, plan.target.sessionId);
                    yield break;
                }

                // The relay has not noticed the host loss yet; space out the retries.
                var until = Now() + _claimRetryDelaySeconds;
                while (Now() < until)
                    yield return null;
            }

            result.Fail(FormatClaimFailure(code, claimFailure));
        }

        public override IEnumerator PrepareTransfer(HostMigrationPlan plan, HostMigrationContext context,
            HostMigrationPreparationResult result)
        {
            // TransferToNewServer keeps reconnecting; PurrTransport fetches the rotated room secret on each attempt,
            // so the first attempt after the winner's claim and promotion succeeds.
            if (TryGetPurrTransport(context, out _))
                result.Succeed();
            else
                result.Fail("PurrTransport relay migration requires NetworkManager.transport to be a PurrTransport.");
            yield break;
        }

        public override IEnumerator PrepareHostHandoff(HostMigrationPlan plan, HostMigrationContext context,
            HostMigrationHandoffPreparationResult result)
        {
            if (TryGetPurrTransport(context, out _))
                result.SucceedRequiringAuthorization(ProviderName);
            else
                result.Fail("PurrTransport relay handoff requires NetworkManager.transport to be a PurrTransport.");
            yield break;
        }

        public override IEnumerator PrepareHostHandoffAuthorization(HostMigrationPlan plan,
            HostMigrationContext context, HostMigrationHandoffPreparationResult result)
        {
            if (!TryGetPurrTransport(context, out var transport))
            {
                result.Fail("PurrTransport relay handoff requires NetworkManager.transport to be a PurrTransport.");
                yield break;
            }

            var authorizeTask = Authorize(transport, plan.promotedPlayer);
            while (!authorizeTask.IsCompleted)
                yield return null;

            if (!TryGetResult(authorizeTask, out var token, out var failure) || string.IsNullOrWhiteSpace(token))
            {
                var code = RejectionCode(authorizeTask);
                result.Fail("PurrTransport relay handoff authorization failed" +
                            (code != null ? $" [{code}]" : string.Empty) + ": " +
                            (failure ?? "the relay returned no authorization.") +
                            (code == null ? " Relay handoffs need a PurrLay relay with /migration/authorize." : string.Empty));
                yield break;
            }

            // Same session and term as the preflight, so the orchestrator accepts it for this handoff.
            result.SucceedWithAuthorization(ProviderName, token, plan.target.sessionId,
                context.authoritativeHostTerm);
        }

        public override void CancelPreparation(HostMigrationPlan plan, HostMigrationContext context)
        {
            if (!TryGetPurrTransport(context, out var transport))
                return;

            // Otherwise a claim the relay answers later would still change the room the next StartServer opens.
            if (_claimCancellations.TryGetValue(transport, out var cancellation))
            {
                _claimCancellations.Remove(transport);
                cancellation.Cancel();
            }

            transport.CancelPreparedHostMigration();
        }

        /// <summary>
        /// The elected player never came up. Another claim is safe: the relay refuses it if a host is there after all.
        /// </summary>
        public override bool ShouldRetryAfterTransitionFailure(HostMigrationPlan plan,
            HostMigrationContext context, HostMigrationTransitionOutcome transitionResult)
        {
            return plan != null && plan.shouldTransfer;
        }

        public override bool ShouldRetryAfterPreparationFailure(HostMigrationPlan plan,
            HostMigrationContext context, string failure)
        {
            var code = ParseFailureCode(failure);
            if (code == HostConnected)
            {
                // A lost host can stay connected on the relay for a few seconds; a handoff claim with a valid
                // authorization never gets here (see ShouldPivotCommittedHandoffAfterPreparationFailure).
                if (!TryGetPurrTransport(context, out var transport))
                    return false;

                // After COMMIT the leaving host can stay for its whole migration timeout, but it does leave. Without
                // COMMIT it may have aborted, so it is treated like an ordinary lost connection.
                if (context.isHandoffRecovery && !context.isUncommittedHandoffRecovery)
                    return true;

                if (!TryGetHostConnectedSince(context, out var since))
                {
                    since = Now();
                    var attempt = _hostConnectedAttempts.GetOrCreateValue(transport);
                    attempt.attemptId = AttemptKey(context);
                    attempt.since = since;
                }

                if (Now() - since < HostConnectedRetrySeconds)
                    return true;

                ForgetAttempt(context);
                return false;
            }

            return IsTransientRelayFailure(failure);
        }

        public override bool ShouldPivotCommittedHandoffAfterPreparationFailure(
            HostMigrationPlan plan, HostMigrationContext context, string failure)
        {
            // With a handoff authorization, both codes mean the authorization was missing, used or expired.
            // The old host is leaving after COMMIT anyway, so continue as a lost-host claim without it.
            return context != null && context.handoffAuthorization.isValid &&
                   ParseFailureCode(failure) is HostConnected or InvalidSecret;
        }

        /// <summary>
        /// A failed claim is worth retrying unless the relay rejected this peer itself or the room is gone.
        /// Coded refusals decide first; the message checks cover relays that predate the codes.
        /// </summary>
        internal static bool IsTransientRelayFailure(string failure)
        {
            if (string.IsNullOrWhiteSpace(failure))
                return true;

            switch (ParseFailureCode(failure))
            {
                case InvalidHostSecret:
                case InvalidSecret:
                    return false;
                case GenerationMismatch:
                case HostConnected:
                    return true;
            }

            return failure.IndexOf("requires NetworkManager.transport", StringComparison.OrdinalIgnoreCase) < 0 &&
                   failure.IndexOf("never joined a relay room", StringComparison.OrdinalIgnoreCase) < 0 &&
                   failure.IndexOf("Invalid migration secret", StringComparison.OrdinalIgnoreCase) < 0 &&
                   failure.IndexOf("Room not found", StringComparison.OrdinalIgnoreCase) < 0;
        }

        /// <summary>
        /// Reads who won the room after <paramref name="expectedGeneration"/>. Only a later generation with a
        /// promoted player that is a human player of this match counts.
        /// </summary>
        internal static bool TryResolveRelayWinner(MigrationJoinInfo state, int expectedGeneration,
            HostMigrationContext context, out PlayerID winner)
        {
            winner = default;
            if (context == null || state.generation <= expectedGeneration ||
                !ulong.TryParse(state.promotedPlayerId, out var id) || id == 0)
                return false;

            for (int i = 0; i < context.players.Count; i++)
            {
                var player = context.players[i];
                if (PurrTransport.RelayPlayerId(player) != state.promotedPlayerId)
                    continue;

                if (player.isBot)
                    return false;

                winner = player;
                return true;
            }

            if (context.hasAuthoritativeHostPlayer &&
                PurrTransport.RelayPlayerId(context.authoritativeHostPlayer) == state.promotedPlayerId)
            {
                winner = context.authoritativeHostPlayer;
                return true;
            }

            // The room's join credentials are enough to claim it, so the winner may not be in this match at all.
            // Following it would hand the match to them; the claim fails instead.
            return false;
        }

        internal static string ParseFailureCode(string failure)
        {
            if (string.IsNullOrEmpty(failure))
                return null;

            var start = failure.IndexOf('[');
            var end = start < 0 ? -1 : failure.IndexOf(']', start + 1);
            return end > start + 1 ? failure.Substring(start + 1, end - start - 1) : null;
        }

        private static string FormatClaimFailure(string code, string message)
        {
            return "PurrTransport relay migration claim failed" +
                   (code != null ? $" [{code}]" : string.Empty) + $": {message}";
        }

        // The relay's code, or for relays that predate codes, the code their message corresponds to.
        private static string ClassifyClaimFailure(Task task)
        {
            var code = RejectionCode(task);
            if (code != null)
                return code;

            var message = task.Exception?.GetBaseException().Message;
            if (message != null && message.IndexOf("generation mismatch", StringComparison.OrdinalIgnoreCase) >= 0)
                return GenerationMismatch;
            return null;
        }

        private static string RejectionCode(Task task)
        {
            return task.IsFaulted && task.Exception?.GetBaseException() is RelayMigrationRejectedException rejected &&
                   !string.IsNullOrWhiteSpace(rejected.code)
                ? rejected.code
                : null;
        }

        private static string GetHandoffAuthorization(HostMigrationContext context)
        {
            var authorization = context.handoffAuthorization;
            return authorization.isValid &&
                   string.Equals(authorization.provider, ProviderName, StringComparison.Ordinal)
                ? authorization.payload
                : null;
        }

        private int? GetGeneration(PurrTransport transport)
        {
            var known = generationOverride != null ? generationOverride(transport) : transport.migrationGeneration;
            if (_observedGenerations.TryGetValue(transport, out var observed) &&
                (!known.HasValue || observed.generation > known.Value))
                return observed.generation;
            return known;
        }

        private void RecordObservedGeneration(PurrTransport transport, int generation)
        {
            _observedGenerations.GetOrCreateValue(transport).generation = generation;
        }

        private void ForgetAttempt(HostMigrationContext context)
        {
            if (TryGetHostConnectedSince(context, out _) && TryGetPurrTransport(context, out var transport))
                _hostConnectedAttempts.Remove(transport);
        }

        private bool TryGetHostConnectedSince(HostMigrationContext context, out double since)
        {
            since = 0d;
            if (!TryGetPurrTransport(context, out var transport) ||
                !_hostConnectedAttempts.TryGetValue(transport, out var attempt) ||
                attempt.attemptId != AttemptKey(context))
                return false;

            since = attempt.since;
            return true;
        }

        private static string AttemptKey(HostMigrationContext context) => context?.migrationAttemptId ?? string.Empty;

        private static bool IsLostHost(HostMigrationContext context, PlayerID player)
        {
            return context.hasAuthoritativeHostPlayer && context.authoritativeHostPlayer == player;
        }

        private static bool IsGone(HostMigrationContext context, PlayerID player)
        {
            return IsLostHost(context, player) ||
                   (context.hasRecoveryExcludedPlayer && context.recoveryExcludedPlayer == player);
        }

        private double Now() => clockOverride != null ? clockOverride() : Time.realtimeSinceStartupAsDouble;

        private bool TryCreateTarget(HostMigrationContext context, out HostMigrationTarget target,
            out string failure)
        {
            target = default;
            failure = null;

            if (!TryGetPurrTransport(context, out var transport))
            {
                failure = "PurrTransport relay migration requires NetworkManager.transport to be a PurrTransport.";
                return false;
            }

            if (string.IsNullOrWhiteSpace(transport.relayRoomName))
            {
                failure = "PurrTransport relay migration requires a room name.";
                return false;
            }

            target = new HostMigrationTarget(ProviderName, transport.relayRoomName, 0, context.sessionId);
            return true;
        }

        private Task<MigrationJoinInfo> ReadState(PurrTransport transport)
        {
            return Run(() => stateReaderOverride != null
                ? stateReaderOverride(transport)
                : transport.GetHostMigrationStateAsync());
        }

        private Task<MigrationJoinInfo> Claim(PurrTransport transport, PlayerID player, int? expectedGeneration,
            string authorization)
        {
            var cancellation = new CancellationTokenSource();
            _claimCancellations.Remove(transport);
            _claimCancellations.Add(transport, cancellation);
            lastClaimToken = cancellation.Token;

            return Run(() => claimOverride != null
                ? claimOverride(transport, player, expectedGeneration, authorization)
                : transport.ClaimHostMigrationAsync(player, expectedGeneration, authorization, cancellation.Token));
        }

        private Task<bool> Refresh(PurrTransport transport)
        {
            return Run(async () =>
            {
                await (refreshOverride != null
                    ? refreshOverride(transport)
                    : transport.RefreshHostMigrationCredentialsAsync(lastClaimToken));
                return true;
            });
        }

        private Task<string> Authorize(PurrTransport transport, PlayerID player)
        {
            return Run(() => authorizeOverride != null
                ? authorizeOverride(transport, player)
                : transport.AuthorizeHostMigrationAsync(player));
        }

        // Turns a synchronous throw into a faulted task so every failure takes the same path.
        private static Task<T> Run<T>(Func<Task<T>> start)
        {
            try
            {
                return start() ?? Task.FromException<T>(new InvalidOperationException("No task was returned."));
            }
            catch (Exception e)
            {
                return Task.FromException<T>(e);
            }
        }

        private static bool TryGetResult<T>(Task<T> task, out T value, out string failure)
        {
            if (task.IsCanceled)
            {
                value = default;
                failure = "the request was cancelled.";
                return false;
            }

            if (task.IsFaulted)
            {
                value = default;
                failure = task.Exception?.GetBaseException().Message ?? "unknown error.";
                return false;
            }

            value = task.Result;
            failure = null;
            return true;
        }

        private static bool TryGetPurrTransport(HostMigrationContext context, out PurrTransport transport)
        {
            transport = null;
            var manager = context?.networkManager;
            if (!manager)
                return false;

            transport = manager.transport as PurrTransport;
            return transport;
        }
    }
}
