using System.Collections;
using PurrNet.Transports;
using UnityEngine;

namespace PurrNet.HostMigration.Tests.PlayMode
{
    public sealed class HostMigrationProcessTransportAdapter : HostMigrationTransportAdapter
    {
        public override bool CanHandle(HostMigrationContext context)
        {
            return TryGetTransport(context, out _);
        }

        public override bool TryCreatePromotionTarget(HostMigrationContext context, PlayerID promotedPlayer,
            out HostMigrationTarget target, out string failure)
        {
            return TryCreateTarget(promotedPlayer, out target, out failure);
        }

        public override bool TryCreateTransferTarget(HostMigrationContext context, PlayerID promotedPlayer,
            out HostMigrationTarget target, out string failure)
        {
            return TryCreateTarget(promotedPlayer, out target, out failure);
        }

        public override IEnumerator PreparePromotion(HostMigrationPlan plan, HostMigrationContext context,
            HostMigrationPreparationResult result)
        {
            if (!TryApplyTarget(context, plan.target, out var failure))
            {
                result.Fail(failure);
                yield break;
            }

            result.Succeed();
        }

        public override IEnumerator PrepareTransfer(HostMigrationPlan plan, HostMigrationContext context,
            HostMigrationPreparationResult result)
        {
            if (!TryApplyTarget(context, plan.target, out var failure))
            {
                result.Fail(failure);
                yield break;
            }

            result.Succeed();
        }

        private static bool TryCreateTarget(PlayerID promotedPlayer,
            out HostMigrationTarget target, out string failure)
        {
            target = default;
            failure = null;

            if (!HostMigrationProcessArgs.TryLoad(out var args, out failure))
                return false;

            if (!TryResolvePort(args, promotedPlayer, out var port, out failure))
                return false;

            target = new HostMigrationTarget("process-udp", args.host, port);
            return true;
        }

        private static bool TryApplyTarget(HostMigrationContext context, HostMigrationTarget target,
            out string failure)
        {
            failure = null;

            if (!TryGetTransport(context, out var transport))
            {
                failure = "Host migration process adapter requires UDPTransport.";
                return false;
            }

            if (!target.hasDirectEndpoint)
            {
                failure = "Host migration process adapter requires a direct endpoint target.";
                return false;
            }

            transport.address = target.endpoint.address;
            transport.serverPort = target.endpoint.port;
            return true;
        }

        private static bool TryGetTransport(HostMigrationContext context, out UDPTransport transport)
        {
            transport = null;

            if (context?.networkManager == null)
                return false;

            transport = context.networkManager.transport as UDPTransport;
            return transport;
        }

        private static bool TryResolvePort(HostMigrationProcessArgs args, PlayerID player,
            out ushort port, out string failure)
        {
            port = 0;
            failure = null;

            if (player.isServer || player.id.value == 0)
            {
                failure = $"Cannot resolve process port for invalid promoted player {player}.";
                return false;
            }

            var resolved = args.port + player.id.value - 1;
            if (resolved > ushort.MaxValue)
            {
                failure = $"Cannot resolve process port for player {player}; base port {args.port} is too high.";
                return false;
            }

            port = (ushort)resolved;
            return true;
        }
    }
}
