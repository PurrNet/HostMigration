using System.Collections;
using UnityEngine;

namespace PurrNet.HostMigration
{
    public sealed class HostMigrationPreparationResult
    {
        public bool succeeded { get; private set; }

        public string failure { get; private set; }

        public void Succeed()
        {
            succeeded = true;
            failure = null;
        }

        public void Fail(string reason)
        {
            succeeded = false;
            failure = string.IsNullOrWhiteSpace(reason) ? "Host migration preparation failed." : reason;
        }
    }

    public abstract class HostMigrationEndpointProvider : ScriptableObject
    {
        public abstract bool TryGetEndpoint(HostMigrationContext context, PlayerID promotedPlayer,
            out HostMigrationEndpoint endpoint);
    }

    public abstract class HostMigrationTransportAdapter : ScriptableObject
    {
        public abstract bool CanHandle(HostMigrationContext context);

        public abstract bool TryCreatePromotionTarget(HostMigrationContext context,
            PlayerID promotedPlayer, out HostMigrationTarget target, out string failure);

        public abstract bool TryCreateTransferTarget(HostMigrationContext context,
            PlayerID promotedPlayer, out HostMigrationTarget target, out string failure);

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

        public override bool CanHandle(HostMigrationContext context)
        {
            return true;
        }

        public override bool TryCreatePromotionTarget(HostMigrationContext context,
            PlayerID promotedPlayer, out HostMigrationTarget target, out string failure)
        {
            target = default;
            failure = null;

            if (TryGetEndpoint(context, promotedPlayer, out var endpoint))
                target = HostMigrationTarget.FromEndpoint(endpoint);

            return true;
        }

        public override bool TryCreateTransferTarget(HostMigrationContext context,
            PlayerID promotedPlayer, out HostMigrationTarget target, out string failure)
        {
            target = default;
            failure = null;

            if (TryGetEndpoint(context, promotedPlayer, out var endpoint))
            {
                target = HostMigrationTarget.FromEndpoint(endpoint);
                return true;
            }

            if (!_requireEndpointForTransfer)
                return true;

            failure = $"Host migration selected player {promotedPlayer}, but no direct endpoint was available.";
            return false;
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
    }
}
