using System;
using System.Collections;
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
        [SerializeField, Min(0f)] private float _requestRetryDelaySeconds = 0.5f;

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

            RelayMigrationJoinInfo current = null;
            yield return RequestCurrent(masterServer, roomName, response => current = response,
                reason => failure = reason);

            if (!string.IsNullOrWhiteSpace(failure))
            {
                result.Fail(failure);
                yield break;
            }

            if (current == null || string.IsNullOrWhiteSpace(current.secret))
            {
                result.Fail("PurrTransport relay migration current host did not return a migration secret.");
                yield break;
            }

            RelayMigrationJoinInfo claim = null;
            yield return ClaimMigration(masterServer, roomName, current, plan.promotedPlayer,
                response => claim = response, reason => failure = reason);

            if (!string.IsNullOrWhiteSpace(failure))
            {
                result.Fail(failure);
                yield break;
            }

            if (!TryPrepareTransportHostMigration(transport, claim, roomName, out failure))
            {
                result.Fail(failure);
                yield break;
            }

            result.Succeed();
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

            var promotedPlayerId = PlayerIdToHeader(plan.promotedPlayer);
            var lastFailure = string.Empty;

            for (int attempt = 0; attempt < _requestRetryCount; attempt++)
            {
                RelayMigrationJoinInfo current = null;
                failure = null;
                yield return RequestCurrent(masterServer, roomName, response => current = response,
                    reason => failure = reason);

                if (string.IsNullOrWhiteSpace(failure) &&
                    current != null &&
                    current.generation > 0 &&
                    string.Equals(current.promotedPlayerId, promotedPlayerId, StringComparison.Ordinal))
                {
                    transport.roomName = string.IsNullOrWhiteSpace(current.roomName) ? roomName : current.roomName;
                    result.Succeed();
                    yield break;
                }

                if (!string.IsNullOrWhiteSpace(failure))
                    lastFailure = failure;

                if (attempt + 1 < _requestRetryCount && _requestRetryDelaySeconds > 0f)
                    yield return new WaitForSecondsRealtime(_requestRetryDelaySeconds);
            }

            result.Fail(string.IsNullOrWhiteSpace(lastFailure)
                ? $"PurrTransport relay migration did not observe a claim for player {plan.promotedPlayer}."
                : lastFailure);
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

            target = new HostMigrationTarget(ProviderName, null, 0, roomName, JsonUtility.ToJson(payload));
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

        private static bool TryGetRelayRoom(PurrTransport transport,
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

            if (string.IsNullOrWhiteSpace(roomName))
            {
                failure = "PurrTransport relay migration requires a room name.";
                return false;
            }

            return true;
        }

        private static bool TryPrepareTransportHostMigration(PurrTransport transport,
            RelayMigrationJoinInfo claim, string fallbackRoomName, out string failure)
        {
            failure = null;

            if (string.IsNullOrWhiteSpace(claim.secret))
            {
                failure = "PurrTransport relay migration claim did not return a host secret.";
                return false;
            }

            if (string.IsNullOrWhiteSpace(claim.host))
            {
                failure = "PurrTransport relay migration claim did not return a relay host.";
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

            transport.PrepareHostMigration(server, joinInfo,
                string.IsNullOrWhiteSpace(claim.roomName) ? fallbackRoomName : claim.roomName);
            return true;
        }

        private IEnumerator RequestCurrent(string masterServer, string roomName,
            Action<RelayMigrationJoinInfo> onSuccess, Action<string> onFailure)
        {
            var url = BuildRelayUrl(masterServer, "migration/current");

            yield return SendRelayRequest(url, request =>
            {
                request.SetRequestHeader("name", roomName);
            }, onSuccess, onFailure);
        }

        private IEnumerator ClaimMigration(string masterServer, string roomName,
            RelayMigrationJoinInfo current, PlayerID promotedPlayer,
            Action<RelayMigrationJoinInfo> onSuccess, Action<string> onFailure)
        {
            if (current == null || string.IsNullOrWhiteSpace(current.secret))
            {
                onFailure?.Invoke("PurrTransport relay migration current host did not return a migration secret.");
                yield break;
            }

            var url = BuildRelayUrl(masterServer, "migration/claim");
            var promotedPlayerId = PlayerIdToHeader(promotedPlayer);

            yield return SendRelayRequest(url, request =>
            {
                request.SetRequestHeader("name", roomName);
                request.SetRequestHeader("migration_secret", current.secret);
                request.SetRequestHeader("expected_generation", current.generation.ToString());
                request.SetRequestHeader("promoted_player_id", promotedPlayerId);
            }, onSuccess, onFailure);
        }

        private static IEnumerator SendRelayRequest(string url, Action<UnityWebRequest> configure,
            Action<RelayMigrationJoinInfo> onSuccess, Action<string> onFailure)
        {
            var request = UnityWebRequest.Get(url);
            request.useHttpContinue = false;
            request.SetRequestHeader("Cache-Control", "no-cache");
            configure?.Invoke(request);

            yield return request.SendWebRequest();

            var text = request.downloadHandler?.text;
            if (request.result != UnityWebRequest.Result.Success)
            {
                onFailure?.Invoke(string.IsNullOrWhiteSpace(text) ? request.error : text);
                request.Dispose();
                yield break;
            }

            try
            {
                if (TryParseRelayMigrationJoinInfo(text, out var response, out var failure))
                    onSuccess?.Invoke(response);
                else onFailure?.Invoke(failure);
            }
            catch (Exception e)
            {
                onFailure?.Invoke($"Invalid PurrTransport relay migration response: {e.Message}");
            }
            finally
            {
                request.Dispose();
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
            public int generation;
            public string fencingToken;
            public string promotedPlayerId;
            public string claimedAt;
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
