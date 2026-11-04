using System;
using System.Threading;
using System.Threading.Tasks;
using PurrNet.Transports;
using UnityEngine;

namespace PurrNet.HostMigration
{
    public enum HostMigrationTransitionStatus
    {
        Succeeded,
        Failed,
        TimedOut,
        Cancelled
    }

    /// <summary>
    /// Outcome of one PurrNet promotion or transfer driven by the orchestrator.
    /// </summary>
    public readonly struct HostMigrationTransitionOutcome
    {
        public HostMigrationTransitionOutcome(HostMigrationTransitionStatus status, string message)
        {
            this.status = status;
            this.message = message ?? string.Empty;
        }

        public HostMigrationTransitionStatus status { get; }

        public string message { get; }

        public bool succeeded => status == HostMigrationTransitionStatus.Succeeded;

        public static HostMigrationTransitionOutcome Success(string message) =>
            new HostMigrationTransitionOutcome(HostMigrationTransitionStatus.Succeeded, message);

        public static HostMigrationTransitionOutcome Failure(string message) =>
            new HostMigrationTransitionOutcome(HostMigrationTransitionStatus.Failed, message);

        public override string ToString() => $"{status}: {message}";
    }

    /// <summary>
    /// Awaitable wrapper around PurrNet's fire-and-forget <see cref="NetworkManager.PromoteToServer"/> and
    /// <see cref="NetworkManager.TransferToNewServer"/>. PurrNet owns the retries and the rollback; this only bounds
    /// them with <see cref="NetworkManager.hostMigrationTimeout"/>, forwards cancellation to
    /// <see cref="NetworkManager.CancelHostMigration"/>, and reads the result from the connection state once
    /// PurrNet's in-progress flag clears.
    /// </summary>
    internal static class HostMigrationNetworkTransition
    {
        // Bound for waiting on PurrNet's rollback to take both roles down after a failed attempt.
        private const double RollbackWaitSeconds = 6d;

        public static bool IsInProgress(NetworkManager manager)
        {
            return manager && (manager.isPromotingToServer || manager.isTranferingToNewServer);
        }

        /// <param name="rejoinTimeoutSeconds">How long the promoted host waits for the old session's players
        /// (<see cref="NetworkManager.hostMigrationRejoinTimeout"/>).</param>
        public static Task<HostMigrationTransitionOutcome> PromoteAsync(NetworkManager manager,
            float timeoutSeconds, float rejoinTimeoutSeconds, CancellationToken cancellationToken)
        {
            if (manager)
                manager.hostMigrationRejoinTimeout = rejoinTimeoutSeconds;
            return RunAsync(manager, true, timeoutSeconds, cancellationToken);
        }

        public static Task<HostMigrationTransitionOutcome> TransferAsync(NetworkManager manager,
            float timeoutSeconds, CancellationToken cancellationToken)
        {
            return RunAsync(manager, false, timeoutSeconds, cancellationToken);
        }

        private static async Task<HostMigrationTransitionOutcome> RunAsync(NetworkManager manager,
            bool promote, float timeoutSeconds, CancellationToken cancellationToken)
        {
            var operation = promote ? "Promotion to server" : "Transfer to the new server";

            if (!manager)
                return HostMigrationTransitionOutcome.Failure($"{operation} needs a NetworkManager.");

            if (!manager.transport)
                return HostMigrationTransitionOutcome.Failure($"{operation} needs a transport on the NetworkManager.");

            if (IsInProgress(manager))
                return HostMigrationTransitionOutcome.Failure(
                    $"{operation} cannot start while another PurrNet host migration is running.");

            if (promote && manager.serverState != ConnectionState.Disconnected)
                return HostMigrationTransitionOutcome.Failure(
                    $"{operation} cannot start because the local server is {manager.serverState}.");

            if (cancellationToken.IsCancellationRequested)
                return new HostMigrationTransitionOutcome(HostMigrationTransitionStatus.Cancelled,
                    $"{operation} was cancelled before it started.");

            var previousTimeout = manager.hostMigrationTimeout;
            var previousKeepClientState = manager.keepClientStateOnFailedHostMigration;
            var startedAt = Time.realtimeSinceStartupAsDouble;
            var cancelled = false;
            manager.hostMigrationTimeout = Mathf.Max(0.1f, timeoutSeconds);
            // A failed attempt keeps the client world, so the orchestrator can retry from it. The
            // orchestrator releases it with ReleaseClientStateForHostMigration when it gives up.
            manager.keepClientStateOnFailedHostMigration = true;

            using (cancellationToken.Register(() =>
                   {
                       cancelled = true;
                       if (manager && IsInProgress(manager))
                           manager.CancelHostMigration();
                   }))
            {
                try
                {
                    if (promote)
                        manager.PromoteToServer();
                    else manager.TransferToNewServer();

                    while (manager && (promote ? manager.isPromotingToServer : manager.isTranferingToNewServer))
                        await Task.Yield();
                }
                finally
                {
                    if (manager)
                    {
                        manager.hostMigrationTimeout = previousTimeout;
                        manager.keepClientStateOnFailedHostMigration = previousKeepClientState;
                    }
                }
            }

            if (!manager)
                return HostMigrationTransitionOutcome.Failure($"{operation} lost its NetworkManager.");

            if (promote ? IsPromoted(manager) : IsTransferred(manager))
                return HostMigrationTransitionOutcome.Success(promote
                    ? "The local peer is now the server."
                    : "Connected to the new server with a ready local player.");

            // A failed attempt is being rolled back by PurrNet, which stops both roles. Wait until neither is
            // still up; the next attempt waits for a full disconnect itself.
            var rollbackUntil = Time.realtimeSinceStartupAsDouble + RollbackWaitSeconds;
            while (manager && Time.realtimeSinceStartupAsDouble < rollbackUntil &&
                   (IsUp(manager.clientState) || IsUp(manager.serverState)))
                await Task.Yield();

            if (cancelled || cancellationToken.IsCancellationRequested)
                return new HostMigrationTransitionOutcome(HostMigrationTransitionStatus.Cancelled,
                    $"{operation} was cancelled.");

            if (Time.realtimeSinceStartupAsDouble - startedAt >= timeoutSeconds)
                return new HostMigrationTransitionOutcome(HostMigrationTransitionStatus.TimedOut,
                    $"{operation} timed out after {timeoutSeconds:0.###} seconds.");

            return HostMigrationTransitionOutcome.Failure($"{operation} failed.");
        }

        private static bool IsUp(ConnectionState state)
        {
            return state == ConnectionState.Connected || state == ConnectionState.Connecting;
        }

        private static bool IsPromoted(NetworkManager manager)
        {
            return manager.serverState == ConnectionState.Connected;
        }

        private static bool IsTransferred(NetworkManager manager)
        {
            return manager.clientState == ConnectionState.Connected && manager.isLocalPlayerReady;
        }
    }
}
