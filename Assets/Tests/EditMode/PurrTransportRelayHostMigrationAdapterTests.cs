using System;
using System.Collections;
using System.Collections.Generic;
using System.Net;
using System.Text;
using System.Threading.Tasks;
using NUnit.Framework;
using PurrNet.Transports;
using UnityEngine;
using UnityEngine.Networking;
using UnityEngine.TestTools;

namespace PurrNet.HostMigration.Tests
{
    public sealed class PurrTransportRelayHostMigrationAdapterTests
    {
        [Test]
        public void BuildRelayUrlNormalizesSlash()
        {
            Assert.AreEqual("https://relay.example/migration/current",
                PurrTransportRelayHostMigrationAdapter.BuildRelayUrl("https://relay.example", "migration/current"));
            Assert.AreEqual("https://relay.example/migration/current",
                PurrTransportRelayHostMigrationAdapter.BuildRelayUrl("https://relay.example/", "/migration/current"));
        }

        [Test]
        public void PlayerIdHeaderUsesNumericId()
        {
            Assert.AreEqual("27",
                PurrTransportRelayHostMigrationAdapter.PlayerIdToHeader(HostMigrationContextFactory.Player(27)));
        }

        [Test]
        public void TryParseRelayMigrationJoinInfoReadsRelayFields()
        {
            Assert.IsTrue(PurrTransportRelayHostMigrationAdapter.TryParseRelayMigrationJoinInfo(
                "{\"secret\":\"old-secret\",\"generation\":4,\"roomName\":\"room-before\",\"promotedPlayerId\":\"5\"}",
                out var info,
                out var failure), failure);

            Assert.AreEqual("old-secret", info.secret);
            Assert.AreEqual(4, info.generation);
            Assert.AreEqual("room-before", info.roomName);
            Assert.AreEqual("5", info.promotedPlayerId);
        }

        [Test]
        public void TryParseRelayMigrationJoinInfoFailsOnEmptyBody()
        {
            Assert.IsFalse(PurrTransportRelayHostMigrationAdapter.TryParseRelayMigrationJoinInfo(
                string.Empty, out var info, out var failure));

            Assert.IsNull(info);
            StringAssert.Contains("empty", failure);
        }

        [UnityTest]
        public IEnumerator LoopbackRelayServerReturnsJsonToUnityWebRequest()
        {
            using var server = new LoopbackRelayServer(
                Response.Json("{\"secret\":\"old-secret\",\"roomName\":\"room-after\",\"generation\":1,\"promotedPlayerId\":\"5\"}"));
            using var request = UnityWebRequest.Get(server.url + "/migration/current");
            request.useHttpContinue = false;
            request.SetRequestHeader("Cache-Control", "no-cache");
            request.SetRequestHeader("name", "room-before");

            yield return request.SendWebRequest();

            Assert.AreEqual(UnityWebRequest.Result.Success, request.result, request.error);
            Assert.AreEqual("{\"secret\":\"old-secret\",\"roomName\":\"room-after\",\"generation\":1,\"promotedPlayerId\":\"5\"}",
                request.downloadHandler.text);
            Assert.AreEqual("room-before", server.requests[0].headers["name"]);
            Assert.IsTrue(PurrTransportRelayHostMigrationAdapter.TryParseRelayMigrationJoinInfo(
                request.downloadHandler.text, out var info, out var failure), failure);
            Assert.AreEqual("old-secret", info.secret);
            Assert.AreEqual(1, info.generation);
            Assert.AreEqual("5", info.promotedPlayerId);
        }

        [Test]
        public void TryCreatePromotionTargetUsesPurrTransportRoom()
        {
            var rig = PurrTransportRig.Create();
            var adapter = ScriptableObject.CreateInstance<PurrTransportRelayHostMigrationAdapter>();
            try
            {
                rig.transport.masterServer = "https://relay.example/";
                rig.transport.roomName = "room-123";

                var context = rig.CreateContext(HostMigrationContextFactory.Player(5));
                Assert.IsTrue(adapter.TryCreatePromotionTarget(context, context.localPlayer,
                    out var target, out var failure), failure);

                Assert.AreEqual("purrtransport", target.provider);
                Assert.AreEqual("room-123", target.sessionId);
                StringAssert.Contains("\"masterServer\":\"https://relay.example/\"", target.payloadJson);
                StringAssert.Contains("\"roomName\":\"room-123\"", target.payloadJson);
                StringAssert.Contains("\"promotedPlayerId\":\"5\"", target.payloadJson);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(adapter);
                rig.Destroy();
            }
        }

        [Test]
        public void TryCreatePromotionTargetFailsWithoutRoomName()
        {
            var rig = PurrTransportRig.Create();
            var adapter = ScriptableObject.CreateInstance<PurrTransportRelayHostMigrationAdapter>();
            try
            {
                rig.transport.masterServer = "https://relay.example/";
                rig.transport.roomName = null;

                var context = rig.CreateContext(HostMigrationContextFactory.Player(5));
                Assert.IsFalse(adapter.TryCreatePromotionTarget(context, context.localPlayer,
                    out _, out var failure));

                StringAssert.Contains("room name", failure);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(adapter);
                rig.Destroy();
            }
        }

        [UnityTest]
        public IEnumerator PrepareTransferSucceedsWhenRelayClaimMatchesPromotedPlayer()
        {
            var rig = PurrTransportRig.Create();
            var adapter = ScriptableObject.CreateInstance<PurrTransportRelayHostMigrationAdapter>();
            using var server = new LoopbackRelayServer(
                Response.Json("{\"roomName\":\"room-after\",\"generation\":1,\"promotedPlayerId\":\"5\"}"));
            try
            {
                adapter.requestRetryCount = 1;
                adapter.requestRetryDelaySeconds = 0f;
                rig.transport.masterServer = server.url;
                rig.transport.roomName = "room-before";

                var localPlayer = HostMigrationContextFactory.Player(9);
                var promotedPlayer = HostMigrationContextFactory.Player(5);
                var plan = new HostMigrationPlan(
                    HostMigrationDecision.TransferToServer,
                    localPlayer,
                    promotedPlayer,
                    default,
                    adapter,
                    "test");
                var result = new HostMigrationPreparationResult();

                var routine = RunNested(adapter.PrepareTransfer(plan, rig.CreateContext(localPlayer), result));
                while (routine.MoveNext())
                    yield return routine.Current;

                Assert.IsTrue(result.succeeded, DescribeFailure(result.failure, server));
                Assert.AreEqual("room-after", rig.transport.roomName);
                Assert.AreEqual(1, server.requests.Count);
                Assert.AreEqual("/migration/current", server.requests[0].path);
                Assert.AreEqual("room-before", server.requests[0].headers["name"]);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(adapter);
                rig.Destroy();
            }
        }

        [UnityTest]
        public IEnumerator PrepareTransferRetriesUntilRelayClaimMatchesPromotedPlayer()
        {
            var rig = PurrTransportRig.Create();
            var adapter = ScriptableObject.CreateInstance<PurrTransportRelayHostMigrationAdapter>();
            using var server = new LoopbackRelayServer(
                Response.Json("{\"roomName\":\"room-before\",\"generation\":0,\"promotedPlayerId\":\"\"}"),
                Response.Json("{\"roomName\":\"room-after\",\"generation\":1,\"promotedPlayerId\":\"5\"}"));
            try
            {
                adapter.requestRetryCount = 2;
                adapter.requestRetryDelaySeconds = 0f;
                rig.transport.masterServer = server.url;
                rig.transport.roomName = "room-before";

                var localPlayer = HostMigrationContextFactory.Player(9);
                var promotedPlayer = HostMigrationContextFactory.Player(5);
                var plan = new HostMigrationPlan(
                    HostMigrationDecision.TransferToServer,
                    localPlayer,
                    promotedPlayer,
                    default,
                    adapter,
                    "test");
                var result = new HostMigrationPreparationResult();

                var routine = RunNested(adapter.PrepareTransfer(plan, rig.CreateContext(localPlayer), result));
                while (routine.MoveNext())
                    yield return routine.Current;

                Assert.IsTrue(result.succeeded, DescribeFailure(result.failure, server));
                Assert.AreEqual(2, server.requests.Count);
                Assert.AreEqual("/migration/current", server.requests[0].path);
                Assert.AreEqual("/migration/current", server.requests[1].path);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(adapter);
                rig.Destroy();
            }
        }

        [UnityTest]
        public IEnumerator PrepareTransferIgnoresStaleAndWrongClaimsUntilCorrectClaim()
        {
            var rig = PurrTransportRig.Create();
            var adapter = ScriptableObject.CreateInstance<PurrTransportRelayHostMigrationAdapter>();
            using var server = new LoopbackRelayServer(
                Response.Json("{\"roomName\":\"room-before\",\"generation\":0,\"promotedPlayerId\":\"5\"}"),
                Response.Json("{\"roomName\":\"wrong-room\",\"generation\":1,\"promotedPlayerId\":\"7\"}"),
                Response.Json("{\"roomName\":\"room-after\",\"generation\":2,\"promotedPlayerId\":\"5\"}"));
            try
            {
                adapter.requestRetryCount = 3;
                adapter.requestRetryDelaySeconds = 0f;
                rig.transport.masterServer = server.url;
                rig.transport.roomName = "room-before";

                var localPlayer = HostMigrationContextFactory.Player(9);
                var promotedPlayer = HostMigrationContextFactory.Player(5);
                var plan = new HostMigrationPlan(
                    HostMigrationDecision.TransferToServer,
                    localPlayer,
                    promotedPlayer,
                    default,
                    adapter,
                    "test");
                var result = new HostMigrationPreparationResult();

                var routine = RunNested(adapter.PrepareTransfer(plan, rig.CreateContext(localPlayer), result));
                while (routine.MoveNext())
                    yield return routine.Current;

                Assert.IsTrue(result.succeeded, DescribeFailure(result.failure, server));
                Assert.AreEqual("room-after", rig.transport.roomName);
                Assert.AreEqual(3, server.requests.Count);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(adapter);
                rig.Destroy();
            }
        }

        [UnityTest]
        public IEnumerator PrepareTransferFailsOnHttpErrorBody()
        {
            var rig = PurrTransportRig.Create();
            var adapter = ScriptableObject.CreateInstance<PurrTransportRelayHostMigrationAdapter>();
            using var server = new LoopbackRelayServer(Response.Status(503, "relay unavailable"));
            try
            {
                adapter.requestRetryCount = 1;
                adapter.requestRetryDelaySeconds = 0f;
                rig.transport.masterServer = server.url;
                rig.transport.roomName = "room-before";

                var localPlayer = HostMigrationContextFactory.Player(9);
                var promotedPlayer = HostMigrationContextFactory.Player(5);
                var plan = new HostMigrationPlan(
                    HostMigrationDecision.TransferToServer,
                    localPlayer,
                    promotedPlayer,
                    default,
                    adapter,
                    "test");
                var result = new HostMigrationPreparationResult();

                var routine = RunNested(adapter.PrepareTransfer(plan, rig.CreateContext(localPlayer), result));
                while (routine.MoveNext())
                    yield return routine.Current;

                Assert.IsFalse(result.succeeded);
                StringAssert.Contains("relay unavailable", result.failure);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(adapter);
                rig.Destroy();
            }
        }

        [UnityTest]
        public IEnumerator PrepareTransferFailsWhenRelayClaimTargetsDifferentPromotedPlayer()
        {
            var rig = PurrTransportRig.Create();
            var adapter = ScriptableObject.CreateInstance<PurrTransportRelayHostMigrationAdapter>();
            using var server = new LoopbackRelayServer(
                Response.Json("{\"roomName\":\"room-after\",\"generation\":1,\"promotedPlayerId\":\"7\"}"));
            try
            {
                adapter.requestRetryCount = 1;
                adapter.requestRetryDelaySeconds = 0f;
                rig.transport.masterServer = server.url;
                rig.transport.roomName = "room-before";

                var localPlayer = HostMigrationContextFactory.Player(9);
                var promotedPlayer = HostMigrationContextFactory.Player(5);
                var plan = new HostMigrationPlan(
                    HostMigrationDecision.TransferToServer,
                    localPlayer,
                    promotedPlayer,
                    default,
                    adapter,
                    "test");
                var result = new HostMigrationPreparationResult();

                var routine = RunNested(adapter.PrepareTransfer(plan, rig.CreateContext(localPlayer), result));
                while (routine.MoveNext())
                    yield return routine.Current;

                Assert.IsFalse(result.succeeded);
                StringAssert.Contains("player 005", result.failure);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(adapter);
                rig.Destroy();
            }
        }

        [UnityTest]
        public IEnumerator PreparePromotionFailsOnClaimConflictBody()
        {
            var rig = PurrTransportRig.Create();
            var adapter = ScriptableObject.CreateInstance<PurrTransportRelayHostMigrationAdapter>();
            using var server = new LoopbackRelayServer(
                Response.Json("{\"secret\":\"old-secret\",\"generation\":4,\"roomName\":\"room-before\"}"),
                Response.Status(409, "migration generation mismatch"));
            try
            {
                rig.transport.masterServer = server.url;
                rig.transport.roomName = "room-before";

                var localPlayer = HostMigrationContextFactory.Player(5);
                var plan = new HostMigrationPlan(
                    HostMigrationDecision.PromoteToServer,
                    localPlayer,
                    localPlayer,
                    default,
                    adapter,
                    "test");
                var result = new HostMigrationPreparationResult();

                var routine = RunNested(adapter.PreparePromotion(plan, rig.CreateContext(localPlayer), result));
                while (routine.MoveNext())
                    yield return routine.Current;

                Assert.IsFalse(result.succeeded);
                StringAssert.Contains("generation mismatch", result.failure);
                Assert.AreEqual(2, server.requests.Count);
                Assert.AreEqual("/migration/claim", server.requests[1].path);
                Assert.AreEqual("4", server.requests[1].headers["expected_generation"]);
                Assert.AreEqual("5", server.requests[1].headers["promoted_player_id"]);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(adapter);
                rig.Destroy();
            }
        }

        [UnityTest]
        public IEnumerator PreparePromotionFailsWhenClaimOmitsSecretOrHost()
        {
            var missingSecret = RunPreparePromotionClaimFailure(
                "{\"secret\":\"\",\"host\":\"relay.example\",\"port\":443,\"udpPortV2\":7777,\"roomName\":\"room-after\",\"generation\":5,\"promotedPlayerId\":\"5\"}",
                "host secret");
            while (missingSecret.MoveNext())
                yield return missingSecret.Current;

            var missingHost = RunPreparePromotionClaimFailure(
                "{\"secret\":\"new-secret\",\"host\":\"\",\"port\":443,\"udpPortV2\":7777,\"roomName\":\"room-after\",\"generation\":5,\"promotedPlayerId\":\"5\"}",
                "relay host");
            while (missingHost.MoveNext())
                yield return missingHost.Current;
        }

        [UnityTest]
        public IEnumerator PreparePromotionClaimsCurrentGenerationForPromotedPlayer()
        {
            var rig = PurrTransportRig.Create();
            var adapter = ScriptableObject.CreateInstance<PurrTransportRelayHostMigrationAdapter>();
            using var server = new LoopbackRelayServer(
                Response.Json("{\"secret\":\"old-secret\",\"generation\":4,\"roomName\":\"room-before\"}"),
                Response.Json("{\"secret\":\"new-secret\",\"host\":\"relay.example\",\"port\":443,\"udpPortV2\":7777,\"roomName\":\"room-after\",\"generation\":5,\"promotedPlayerId\":\"5\"}"));
            try
            {
                rig.transport.masterServer = server.url;
                rig.transport.roomName = "room-before";

                var localPlayer = HostMigrationContextFactory.Player(5);
                var plan = new HostMigrationPlan(
                    HostMigrationDecision.PromoteToServer,
                    localPlayer,
                    localPlayer,
                    default,
                    adapter,
                    "test");
                var result = new HostMigrationPreparationResult();

                var routine = RunNested(adapter.PreparePromotion(plan, rig.CreateContext(localPlayer), result));
                while (routine.MoveNext())
                    yield return routine.Current;

                Assert.IsTrue(result.succeeded, DescribeFailure(result.failure, server));
                Assert.AreEqual(2, server.requests.Count);
                Assert.AreEqual("/migration/current", server.requests[0].path);
                Assert.AreEqual("room-before", server.requests[0].headers["name"]);
                Assert.AreEqual("/migration/claim", server.requests[1].path);
                Assert.AreEqual("room-before", server.requests[1].headers["name"]);
                Assert.AreEqual("old-secret", server.requests[1].headers["migration_secret"]);
                Assert.AreEqual("4", server.requests[1].headers["expected_generation"]);
                Assert.AreEqual("5", server.requests[1].headers["promoted_player_id"]);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(adapter);
                rig.Destroy();
            }
        }

        private static IEnumerator RunPreparePromotionClaimFailure(string claimBody, string expectedFailure)
        {
            var rig = PurrTransportRig.Create();
            var adapter = ScriptableObject.CreateInstance<PurrTransportRelayHostMigrationAdapter>();
            using var server = new LoopbackRelayServer(
                Response.Json("{\"secret\":\"old-secret\",\"generation\":4,\"roomName\":\"room-before\"}"),
                Response.Json(claimBody));
            try
            {
                rig.transport.masterServer = server.url;
                rig.transport.roomName = "room-before";

                var localPlayer = HostMigrationContextFactory.Player(5);
                var plan = new HostMigrationPlan(
                    HostMigrationDecision.PromoteToServer,
                    localPlayer,
                    localPlayer,
                    default,
                    adapter,
                    "test");
                var result = new HostMigrationPreparationResult();

                var routine = RunNested(adapter.PreparePromotion(plan, rig.CreateContext(localPlayer), result));
                while (routine.MoveNext())
                    yield return routine.Current;

                Assert.IsFalse(result.succeeded, DescribeFailure(result.failure, server));
                StringAssert.Contains(expectedFailure, result.failure, DescribeFailure(result.failure, server));
                Assert.AreEqual(2, server.requests.Count);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(adapter);
                rig.Destroy();
            }
        }

        private sealed class PurrTransportRig
        {
            private readonly GameObject _gameObject;

            public readonly NetworkManager networkManager;
            public readonly PurrTransport transport;

            private PurrTransportRig(GameObject gameObject, NetworkManager networkManager,
                PurrTransport transport)
            {
                _gameObject = gameObject;
                this.networkManager = networkManager;
                this.transport = transport;
            }

            public static PurrTransportRig Create()
            {
                var gameObject = new GameObject("PurrTransportRelayHostMigrationAdapterTests");
                var networkManager = gameObject.AddComponent<NetworkManager>();
                var transport = gameObject.AddComponent<PurrTransport>();
                networkManager.transport = transport;
                return new PurrTransportRig(gameObject, networkManager, transport);
            }

            public HostMigrationContext CreateContext(PlayerID localPlayer)
            {
                return new HostMigrationContext(networkManager, localPlayer, true,
                    new[] { localPlayer }, false, ConnectionState.Connected, ConnectionState.Disconnected);
            }

            public void Destroy()
            {
                UnityEngine.Object.DestroyImmediate(_gameObject);
            }
        }

        private static IEnumerator RunNested(IEnumerator routine)
        {
            var stack = new Stack<IEnumerator>();
            stack.Push(routine);

            while (stack.Count > 0)
            {
                var current = stack.Peek();
                if (!current.MoveNext())
                {
                    stack.Pop();
                    continue;
                }

                if (current.Current is IEnumerator nested &&
                    current.Current is not YieldInstruction &&
                    current.Current is not CustomYieldInstruction)
                {
                    stack.Push(nested);
                    continue;
                }

                yield return current.Current;
            }
        }

        private sealed class LoopbackRelayServer : IDisposable
        {
            private readonly HttpListener _listener;
            private readonly Response[] _responses;
            private readonly Task _task;

            public readonly List<Request> requests = new List<Request>();
            public readonly List<string> responseBodies = new List<string>();
            public readonly string url;

            public LoopbackRelayServer(params Response[] responses)
            {
                _responses = responses;
                var port = ReservePort();
                url = $"http://127.0.0.1:{port}";

                _listener = new HttpListener();
                _listener.Prefixes.Add(url + "/");
                _listener.Start();

                _task = Task.Run(AcceptRequests);
            }

            public void Dispose()
            {
                _listener.Stop();

                try
                {
                    _task.Wait(TimeSpan.FromSeconds(1));
                }
                catch
                {
                    // The listener is intentionally stopped during teardown.
                }
            }

            private async Task AcceptRequests()
            {
                for (int i = 0; i < _responses.Length; i++)
                {
                    var context = await _listener.GetContextAsync();

                    requests.Add(ReadRequest(context.Request));
                    responseBodies.Add(_responses[i].body);
                    await WriteResponse(context.Response, _responses[i]);
                }
            }

            private static Request ReadRequest(HttpListenerRequest request)
            {
                var captured = new Request
                {
                    path = request.Url != null ? request.Url.AbsolutePath : string.Empty,
                    headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                };

                foreach (var key in request.Headers.AllKeys)
                {
                    if (string.IsNullOrEmpty(key))
                        continue;

                    captured.headers[key] = request.Headers[key];
                }

                return captured;
            }

            private static async Task WriteResponse(HttpListenerResponse response, Response data)
            {
                var body = Encoding.UTF8.GetBytes(data.body ?? string.Empty);
                response.StatusCode = data.statusCode;
                response.ContentType = "application/json";
                response.ContentLength64 = body.Length;
                await response.OutputStream.WriteAsync(body, 0, body.Length);
                response.Close();
            }

            private static int ReservePort()
            {
                var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
                try
                {
                    listener.Start();
                    return ((IPEndPoint)listener.LocalEndpoint).Port;
                }
                finally
                {
                    listener.Stop();
                }
            }
        }

        private struct Request
        {
            public string path;
            public Dictionary<string, string> headers;
        }

        private static string DescribeFailure(string failure, LoopbackRelayServer server)
        {
            var builder = new StringBuilder();
            builder.Append(failure);
            builder.Append(" requests=");
            builder.Append(server.requests.Count);
            builder.Append(" responses=");
            builder.Append(server.responseBodies.Count);

            for (int i = 0; i < server.requests.Count; i++)
            {
                builder.Append(" [");
                builder.Append(i);
                builder.Append(":");
                builder.Append(server.requests[i].path);
                builder.Append("]");
            }

            for (int i = 0; i < server.responseBodies.Count; i++)
            {
                builder.Append(" body");
                builder.Append(i);
                builder.Append("=");
                builder.Append(server.responseBodies[i]);
            }

            return builder.ToString();
        }

        private struct Response
        {
            public int statusCode;
            public string body;

            public static Response Json(string body)
            {
                return new Response
                {
                    statusCode = 200,
                    body = body
                };
            }

            public static Response Status(int statusCode, string body)
            {
                return new Response
                {
                    statusCode = statusCode,
                    body = body
                };
            }
        }
    }
}
