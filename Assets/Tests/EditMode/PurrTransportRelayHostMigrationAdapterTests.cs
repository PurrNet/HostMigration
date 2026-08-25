using System;
using System.Collections;
using System.Collections.Generic;
using System.Net;
using System.Reflection;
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
        public void MasterServerUrlAcceptsHttpAndHttpsWithoutQueryOrFragment()
        {
            Assert.IsTrue(PurrTransportRelayHostMigrationAdapter.TryValidateMasterServerUrl(
                "https://relay.example", out var failure), failure);
            Assert.IsTrue(PurrTransportRelayHostMigrationAdapter.TryValidateMasterServerUrl(
                "http://127.0.0.1:8080", out failure), failure);
            Assert.IsTrue(PurrTransportRelayHostMigrationAdapter.TryValidateMasterServerUrl(
                "http://relay.example", out failure), failure);
            Assert.IsFalse(PurrTransportRelayHostMigrationAdapter.TryValidateMasterServerUrl(
                "https://relay.example?redirect=elsewhere", out failure));
            Assert.IsFalse(PurrTransportRelayHostMigrationAdapter.TryValidateMasterServerUrl(
                "ftp://relay.example", out failure));
        }

        [Test]
        public void ClaimConnectionCapabilityAcceptsCompleteEndpoint()
        {
            var claim = new PurrTransportRelayHostMigrationAdapter.RelayMigrationJoinInfo
            {
                host = "relay.example",
                secret = "host-secret",
                port = 443,
                udpPortV2 = 7777
            };

            Assert.IsTrue(PurrTransportRelayHostMigrationAdapter
                .TryValidateClaimConnectionCapability(claim, out var failure));
            Assert.IsNull(failure);
        }

        [TestCase("", "host-secret", 443, 7777, "relay host")]
        [TestCase("   ", "host-secret", 443, 7777, "relay host")]
        [TestCase("relay.example", "", 443, 7777, "host secret")]
        [TestCase("relay.example", "   ", 443, 7777, "host secret")]
        [TestCase("relay.example", "host-secret", 0, 7777, "TCP/WebSocket")]
        [TestCase("relay.example", "host-secret", -1, 7777, "TCP/WebSocket")]
        [TestCase("relay.example", "host-secret", 65536, 7777, "TCP/WebSocket")]
        [TestCase("relay.example", "host-secret", 443, 0, "UDP-v2")]
        [TestCase("relay.example", "host-secret", 443, -1, "UDP-v2")]
        [TestCase("relay.example", "host-secret", 443, 65536, "UDP-v2")]
        public void ClaimConnectionCapabilityRejectsIncompleteEndpoint(string host, string secret,
            int port, int udpPortV2, string expectedFailure)
        {
            var claim = new PurrTransportRelayHostMigrationAdapter.RelayMigrationJoinInfo
            {
                host = host,
                secret = secret,
                port = port,
                udpPortV2 = udpPortV2
            };

            Assert.IsFalse(PurrTransportRelayHostMigrationAdapter
                .TryValidateClaimConnectionCapability(claim, out var failure));
            StringAssert.Contains(expectedFailure, failure);
        }

        [TestCase(null)]
        [TestCase("")]
        [TestCase("   ")]
        [TestCase("room-before")]
        public void RelayResponseRoomAcceptsOmittedOrExactName(string responseRoomName)
        {
            var response = new PurrTransportRelayHostMigrationAdapter.RelayMigrationJoinInfo
            {
                roomName = responseRoomName
            };

            Assert.IsTrue(PurrTransportRelayHostMigrationAdapter.TryValidateRelayResponseRoom(
                response, "room-before", out var failure));
            Assert.IsNull(failure);
        }

        [Test]
        public void RelayResponseRoomRejectsDifferentNameOrdinally()
        {
            var response = new PurrTransportRelayHostMigrationAdapter.RelayMigrationJoinInfo
            {
                roomName = "Room-Before"
            };

            Assert.IsFalse(PurrTransportRelayHostMigrationAdapter.TryValidateRelayResponseRoom(
                response, "room-before", out var failure));
            StringAssert.Contains("different room name", failure);
        }

        [Test]
        public void RelayAdapterRetriesTimedOutAndIndeterminateTransitions()
        {
            var adapter = ScriptableObject.CreateInstance<PurrTransportRelayHostMigrationAdapter>();
            try
            {
                Assert.IsTrue(adapter.ShouldRetryAfterTransitionFailure(null, null,
                    CreateTransitionResult(HostMigrationTransitionStatus.TimedOut)));
                Assert.IsTrue(adapter.ShouldRetryAfterTransitionFailure(null, null,
                    CreateTransitionResult(HostMigrationTransitionStatus.Indeterminate)));
                Assert.IsFalse(adapter.ShouldRetryAfterTransitionFailure(null, null,
                    CreateTransitionResult(HostMigrationTransitionStatus.Cancelled)));
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(adapter);
            }
        }

        [Test]
        public void CommittedGracefulGrantFailurePivotsOnlyForAuthorizationFenceErrors()
        {
            var rig = PurrTransportRig.Create();
            var adapter = ScriptableObject.CreateInstance<PurrTransportRelayHostMigrationAdapter>();
            try
            {
                var localPlayer = HostMigrationContextFactory.Player(5);
                var context = new HostMigrationContext(rig.networkManager, localPlayer, true,
                    new[] { localPlayer }, false, ConnectionState.Connected,
                    ConnectionState.Disconnected,
                    new HostMigrationHandoffAuthorization(42, "purrtransport", "grant"),
                    true, HostMigrationContextFactory.Player(1), true,
                    "committed-attempt", true);
                var plan = new HostMigrationPlan(HostMigrationDecision.PromoteToServer,
                    localPlayer, localPlayer, default, adapter, "committed graceful", 2);

                Assert.IsTrue(adapter.ShouldPivotCommittedHandoffAfterPreparationFailure(
                    plan, context,
                    "{\"code\":\"migration_grant_expired\",\"error\":\"expired\",\"retryable\":false}"));
                Assert.IsTrue(adapter.ShouldPivotCommittedHandoffAfterPreparationFailure(
                    plan, context,
                    "{\"code\":\"generation_mismatch\",\"error\":\"superseded\",\"retryable\":false}"));
                Assert.IsFalse(adapter.ShouldPivotCommittedHandoffAfterPreparationFailure(
                    plan, context,
                    "{\"code\":\"invalid_client_credential\",\"error\":\"bad config\",\"retryable\":false}"));
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(adapter);
                rig.Destroy();
            }
        }

        [Test]
        public void CancelPreparationClearsPendingActivationAfterSocketPreparationIsConsumed()
        {
            var rig = PurrTransportRig.Create();
            var adapter = ScriptableObject.CreateInstance<PurrTransportRelayHostMigrationAdapter>();
            try
            {
                var localPlayer = HostMigrationContextFactory.Player(5);
                var context = rig.CreateContext(localPlayer);
                var plan = new HostMigrationPlan(HostMigrationDecision.PromoteToServer,
                    localPlayer, localPlayer, default, adapter, "cancel test");
                rig.transport.PrepareHostMigration(default, new HostJoinInfo
                {
                    secret = "host-secret"
                }, "room", new PurrTransport.HostMigrationActivationRequest
                {
                    masterServer = "https://relay.example/",
                    roomName = "room",
                    incarnation = "incarnation",
                    generation = 1,
                    claimId = "claim",
                    fencingToken = "fence",
                    promotedPlayerId = "5",
                    activationExpiresAt = "2000-01-01T00:00:00Z"
                });

                Assert.IsTrue(rig.transport.hasPendingHostMigrationActivation);
                adapter.CancelPreparation(plan, context);
                Assert.IsFalse(rig.transport.hasPendingHostMigrationActivation);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(adapter);
                rig.Destroy();
            }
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
                Assert.IsNull(target.sessionId,
                    "A reusable room name must not enable scene reconciliation.");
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
                Response.Json("{\"roomName\":\"room-before\",\"incarnation\":\"room-v1\",\"generation\":1,\"promotedPlayerId\":\"5\",\"hostPhase\":\"active\"}"));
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
                Assert.IsTrue(result.hasResolvedSessionId);
                Assert.AreEqual("room-v1", result.resolvedSessionId);
                Assert.AreEqual("room-before", rig.transport.roomName);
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
        public IEnumerator InitialActiveHostIsResolvedAsReconnectWithoutGenerationClaim()
        {
            var rig = PurrTransportRig.Create();
            var adapter = ScriptableObject.CreateInstance<PurrTransportRelayHostMigrationAdapter>();
            using var server = new LoopbackRelayServer(
                Response.Json("{\"roomName\":\"room-before\",\"incarnation\":\"room-v1\",\"generation\":0,\"promotedPlayerId\":null,\"hostPhase\":\"active\"}"));
            try
            {
                adapter.requestRetryCount = 1;
                adapter.requestRetryDelaySeconds = 0f;
                rig.transport.masterServer = server.url;
                rig.transport.roomName = "room-before";

                var localPlayer = HostMigrationContextFactory.Player(5);
                var plan = new HostMigrationPlan(HostMigrationDecision.PromoteToServer,
                    localPlayer, localPlayer, default, adapter, "test", 2);
                var result = new HostMigrationPreparationResult();
                var routine = RunNested(adapter.PreparePromotion(
                    plan, rig.CreateContext(localPlayer), result));
                while (routine.MoveNext())
                    yield return routine.Current;

                Assert.IsTrue(result.succeeded, DescribeFailure(result.failure, server));
                Assert.IsTrue(result.isAuthoritativeHostReconnect);
                Assert.AreEqual(HostMigrationContextFactory.Player(1),
                    result.resolvedPromotedPlayer);
                Assert.AreEqual(1u, result.resolvedHostTerm);
                Assert.AreEqual("room-v1", result.resolvedSessionId);
                Assert.AreEqual(1, server.requests.Count,
                    "An active incumbent must not receive a migration claim.");
                Assert.AreEqual("room-before", rig.transport.roomName);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(adapter);
                rig.Destroy();
            }
        }

        [UnityTest]
        public IEnumerator PostMigrationActiveIncumbentIsResolvedAsSameTermReconnect()
        {
            var rig = PurrTransportRig.Create();
            var adapter = ScriptableObject.CreateInstance<PurrTransportRelayHostMigrationAdapter>();
            using var server = new LoopbackRelayServer(
                Response.Json("{\"roomName\":\"room-before\",\"incarnation\":\"room-v1\",\"generation\":3,\"promotedPlayerId\":\"1\",\"hostPhase\":\"active\"}"));
            try
            {
                adapter.requestRetryCount = 1;
                adapter.requestRetryDelaySeconds = 0f;
                rig.transport.masterServer = server.url;
                rig.transport.roomName = "room-before";

                var localPlayer = HostMigrationContextFactory.Player(9);
                var plannedPlayer = HostMigrationContextFactory.Player(5);
                var plan = new HostMigrationPlan(HostMigrationDecision.TransferToServer,
                    localPlayer, plannedPlayer, default, adapter, "test", 5);
                var result = new HostMigrationPreparationResult();
                var routine = RunNested(adapter.PrepareTransfer(
                    plan, rig.CreateContext(localPlayer), result));
                while (routine.MoveNext())
                    yield return routine.Current;

                Assert.IsTrue(result.succeeded, DescribeFailure(result.failure, server));
                Assert.IsTrue(result.isAuthoritativeHostReconnect);
                Assert.AreEqual(HostMigrationContextFactory.Player(1),
                    result.resolvedPromotedPlayer);
                Assert.AreEqual(4u, result.resolvedHostTerm);
                Assert.AreEqual("room-v1", result.resolvedSessionId);
                Assert.AreEqual(1, server.requests.Count);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(adapter);
                rig.Destroy();
            }
        }

        [UnityTest]
        public IEnumerator CommittedHandoffDoesNotReconnectToStillActiveLeavingHost()
        {
            var rig = PurrTransportRig.Create();
            var adapter = ScriptableObject.CreateInstance<PurrTransportRelayHostMigrationAdapter>();
            using var server = new LoopbackRelayServer(
                Response.Json("{\"roomName\":\"room-old\",\"incarnation\":\"room-v1\",\"generation\":0,\"promotedPlayerId\":null,\"hostPhase\":\"active\"}"),
                Response.Json("{\"roomName\":\"room-old\",\"incarnation\":\"room-v1\",\"generation\":1,\"promotedPlayerId\":\"5\",\"hostPhase\":\"pending\"}"),
                Response.Json("{\"roomName\":\"room-old\",\"incarnation\":\"room-v1\",\"generation\":1,\"promotedPlayerId\":\"5\",\"hostPhase\":\"active\"}"));
            try
            {
                adapter.requestRetryCount = 2;
                adapter.requestRetryDelaySeconds = 0f;
                rig.transport.masterServer = server.url;
                rig.transport.roomName = "room-old";

                var localPlayer = HostMigrationContextFactory.Player(7);
                var promotedPlayer = HostMigrationContextFactory.Player(5);
                var plan = new HostMigrationPlan(HostMigrationDecision.TransferToServer,
                    localPlayer, promotedPlayer, default, adapter, "committed handoff", 2);
                var result = new HostMigrationPreparationResult();
                var routine = RunNested(adapter.PrepareTransfer(plan,
                    rig.CreateHandoffRecoveryContext(localPlayer), result));
                while (routine.MoveNext())
                    yield return routine.Current;

                Assert.IsTrue(result.succeeded, DescribeFailure(result.failure, server));
                Assert.IsFalse(result.isAuthoritativeHostReconnect);
                Assert.AreEqual(promotedPlayer, result.resolvedPromotedPlayer);
                Assert.AreEqual("room-old", rig.transport.roomName);
                Assert.AreEqual(3, server.requests.Count,
                    "The adapter must wait past the old active host before transferring.");
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(adapter);
                rig.Destroy();
            }
        }

        [UnityTest]
        public IEnumerator PromotionPlanImmediatelyAdoptsAlreadyActiveDifferentWinner()
        {
            var rig = PurrTransportRig.Create();
            var adapter = ScriptableObject.CreateInstance<PurrTransportRelayHostMigrationAdapter>();
            using var server = new LoopbackRelayServer(
                Response.Json("{\"roomName\":\"room-before\",\"incarnation\":\"room-v1\",\"generation\":2,\"promotedPlayerId\":\"7\",\"hostPhase\":\"active\"}"));
            try
            {
                adapter.requestRetryCount = 1;
                adapter.requestRetryDelaySeconds = 0f;
                rig.transport.masterServer = server.url;
                rig.transport.roomName = "room-before";

                var localPlayer = HostMigrationContextFactory.Player(5);
                var plan = new HostMigrationPlan(HostMigrationDecision.PromoteToServer,
                    localPlayer, localPlayer, default, adapter, "test", 2);
                var result = new HostMigrationPreparationResult();
                var routine = RunNested(adapter.PreparePromotion(
                    plan, rig.CreateContext(localPlayer), result));
                while (routine.MoveNext())
                    yield return routine.Current;

                Assert.IsTrue(result.succeeded, DescribeFailure(result.failure, server));
                Assert.IsFalse(result.isAuthoritativeHostReconnect);
                Assert.AreEqual(HostMigrationContextFactory.Player(7),
                    result.resolvedPromotedPlayer);
                Assert.AreEqual(3u, result.resolvedHostTerm);
                Assert.AreEqual(1, server.requests.Count);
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
                Response.Json("{\"roomName\":\"room-before\",\"incarnation\":\"room-v1\",\"generation\":0,\"promotedPlayerId\":\"\",\"hostPhase\":\"pending\"}"),
                Response.Json("{\"roomName\":\"room-before\",\"incarnation\":\"room-v1\",\"generation\":1,\"promotedPlayerId\":\"5\",\"hostPhase\":\"active\"}"));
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
        public IEnumerator PrepareTransferRejectsMismatchedRoomBeforeAcceptingActiveWinner()
        {
            var rig = PurrTransportRig.Create();
            var adapter = ScriptableObject.CreateInstance<PurrTransportRelayHostMigrationAdapter>();
            using var server = new LoopbackRelayServer(
                Response.Json("{\"roomName\":\"room-before\",\"incarnation\":\"room-v1\",\"generation\":0,\"promotedPlayerId\":\"5\",\"hostPhase\":\"pending\"}"),
                Response.Json("{\"roomName\":\"wrong-room\",\"incarnation\":\"room-v1\",\"generation\":1,\"promotedPlayerId\":\"7\",\"hostPhase\":\"active\"}"),
                Response.Json("{\"roomName\":\"room-before\",\"incarnation\":\"room-v1\",\"generation\":2,\"promotedPlayerId\":\"5\",\"hostPhase\":\"active\"}"));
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
                Assert.AreEqual("room-before", rig.transport.roomName);
                Assert.AreEqual(3, server.requests.Count,
                    "A mismatched authenticated response must be ignored without mutating the transport.");
                Assert.IsTrue(result.hasResolvedPromotedPlayer);
                Assert.AreEqual(HostMigrationContextFactory.Player(5), result.resolvedPromotedPlayer);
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
        public IEnumerator PrepareTransferAcceptsEligibleDifferentPromotedPlayer()
        {
            var rig = PurrTransportRig.Create();
            var adapter = ScriptableObject.CreateInstance<PurrTransportRelayHostMigrationAdapter>();
            using var server = new LoopbackRelayServer(
                Response.Json("{\"roomName\":\"room-before\",\"incarnation\":\"room-v1\",\"generation\":1,\"promotedPlayerId\":\"7\",\"hostPhase\":\"active\"}"));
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
                Assert.IsTrue(result.hasResolvedPromotedPlayer);
                Assert.AreEqual(HostMigrationContextFactory.Player(7), result.resolvedPromotedPlayer);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(adapter);
                rig.Destroy();
            }
        }

        [UnityTest]
        public IEnumerator UncleanTransferAcceptsRelayWinnerMissingFromDivergentSnapshot()
        {
            var rig = PurrTransportRig.Create();
            var adapter = ScriptableObject.CreateInstance<PurrTransportRelayHostMigrationAdapter>();
            using var server = new LoopbackRelayServer(
                Response.Json("{\"roomName\":\"room-before\",\"incarnation\":\"room-v1\",\"generation\":2,\"promotedPlayerId\":\"7\",\"hostPhase\":\"active\"}"));
            try
            {
                adapter.requestRetryCount = 1;
                adapter.requestRetryDelaySeconds = 0f;
                rig.transport.masterServer = server.url;
                rig.transport.roomName = "room-before";

                var localPlayer = HostMigrationContextFactory.Player(9);
                var plannedPlayer = HostMigrationContextFactory.Player(5);
                var plan = new HostMigrationPlan(
                    HostMigrationDecision.TransferToServer,
                    localPlayer,
                    plannedPlayer,
                    default,
                    adapter,
                    "test");
                var context = new HostMigrationContext(rig.networkManager, localPlayer, true,
                    new[] { localPlayer, plannedPlayer }, false,
                    ConnectionState.Connected, ConnectionState.Disconnected,
                    default, false, HostMigrationContextFactory.Player(1), true);
                var result = new HostMigrationPreparationResult();

                var routine = RunNested(adapter.PrepareTransfer(plan, context, result));
                while (routine.MoveNext())
                    yield return routine.Current;

                Assert.IsTrue(result.succeeded, DescribeFailure(result.failure, server));
                Assert.IsTrue(result.hasResolvedPromotedPlayer);
                Assert.AreEqual(HostMigrationContextFactory.Player(7),
                    result.resolvedPromotedPlayer);
                Assert.AreEqual("room-before", rig.transport.roomName);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(adapter);
                rig.Destroy();
            }
        }

        [UnityTest]
        public IEnumerator TransferWaitsForPendingWinnerAndUsesItOnlyAfterActivation()
        {
            var rig = PurrTransportRig.Create();
            var adapter = ScriptableObject.CreateInstance<PurrTransportRelayHostMigrationAdapter>();
            using var server = new LoopbackRelayServer(
                Response.Json("{\"roomName\":\"room-before\",\"incarnation\":\"room-v1\",\"generation\":1,\"promotedPlayerId\":\"5\",\"hostPhase\":\"pending\",\"activationExpiresAt\":\"2030-01-01T00:00:00Z\"}"),
                Response.Json("{\"roomName\":\"room-before\",\"incarnation\":\"room-v1\",\"generation\":1,\"promotedPlayerId\":\"5\",\"hostPhase\":\"active\"}"));
            try
            {
                adapter.requestRetryCount = 2;
                adapter.requestRetryDelaySeconds = 0f;
                rig.transport.masterServer = server.url;
                rig.transport.roomName = "room-before";
                var localPlayer = HostMigrationContextFactory.Player(9);
                var promotedPlayer = HostMigrationContextFactory.Player(5);
                var plan = new HostMigrationPlan(HostMigrationDecision.TransferToServer,
                    localPlayer, promotedPlayer, default, adapter, "test", 2);
                var result = new HostMigrationPreparationResult();

                var routine = RunNested(adapter.PrepareTransfer(
                    plan, rig.CreateContext(localPlayer), result));
                while (routine.MoveNext())
                    yield return routine.Current;

                Assert.IsTrue(result.succeeded, DescribeFailure(result.failure, server));
                Assert.AreEqual(promotedPlayer, result.resolvedPromotedPlayer);
                Assert.AreEqual(2u, result.resolvedHostTerm);
                Assert.AreEqual(2, server.requests.Count);
                Assert.IsTrue(server.requests.TrueForAll(
                    request => request.path == "/migration/current"),
                    "A pending reservation must not be treated as a connectable host or raced by a claim.");
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(adapter);
                rig.Destroy();
            }
        }

        [UnityTest]
        public IEnumerator ExpiredPendingWinnerIsReclaimedAtNextGeneration()
        {
            var rig = PurrTransportRig.Create();
            var adapter = ScriptableObject.CreateInstance<PurrTransportRelayHostMigrationAdapter>();
            using var server = new LoopbackRelayServer(
                Response.Json("{\"roomName\":\"room-before\",\"incarnation\":\"room-v1\",\"generation\":1,\"promotedPlayerId\":\"5\",\"hostPhase\":\"pending\"}"),
                Response.Json("{\"roomName\":\"room-before\",\"incarnation\":\"room-v1\",\"generation\":1,\"promotedPlayerId\":\"5\",\"hostPhase\":\"expired\"}"),
                Response.Json("{\"roomName\":\"room-before\",\"incarnation\":\"room-v1\",\"generation\":1,\"promotedPlayerId\":\"5\",\"hostPhase\":\"expired\"}"),
                Response.Json("{\"secret\":\"new-secret\",\"host\":\"relay.example\",\"port\":443,\"udpPortV2\":7777,\"roomName\":\"room-before\",\"incarnation\":\"room-v1\",\"generation\":2,\"promotedPlayerId\":\"9\",\"hostPhase\":\"pending\",\"fencingToken\":\"fence-2\",\"activationExpiresAt\":\"2030-01-01T00:00:00Z\",\"claimId\":\"__CLAIM_ID__\"}"));
            try
            {
                adapter.requestRetryCount = 2;
                adapter.requestRetryDelaySeconds = 0f;
                rig.transport.masterServer = server.url;
                rig.transport.roomName = "room-before";
                var localPlayer = HostMigrationContextFactory.Player(9);
                var promotedPlayer = HostMigrationContextFactory.Player(5);
                var plan = new HostMigrationPlan(HostMigrationDecision.TransferToServer,
                    localPlayer, promotedPlayer, default, adapter, "test", 2);
                var result = new HostMigrationPreparationResult();

                var routine = RunNested(adapter.PrepareTransfer(
                    plan, rig.CreateContext(localPlayer), result));
                while (routine.MoveNext())
                    yield return routine.Current;

                Assert.IsTrue(result.succeeded, DescribeFailure(result.failure, server));
                Assert.AreEqual(localPlayer, result.resolvedPromotedPlayer);
                Assert.AreEqual(3u, result.resolvedHostTerm);
                Assert.AreEqual("/migration/claim", server.requests[3].path);
                Assert.AreEqual("1", server.requests[3].headers["expected_generation"]);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(adapter);
                rig.Destroy();
            }
        }

        [UnityTest]
        public IEnumerator SoleExcludedPromoterCanAdvanceAfterFailedGenerationBecomesVacant()
        {
            var rig = PurrTransportRig.Create();
            var adapter = ScriptableObject.CreateInstance<PurrTransportRelayHostMigrationAdapter>();
            using var server = new LoopbackRelayServer(
                Response.Json("{\"roomName\":\"room-before\",\"incarnation\":\"room-v1\",\"generation\":1,\"promotedPlayerId\":\"9\",\"hostPhase\":\"vacant\"}"),
                Response.Json("{\"roomName\":\"room-before\",\"incarnation\":\"room-v1\",\"generation\":1,\"promotedPlayerId\":\"9\",\"hostPhase\":\"vacant\"}"),
                Response.Json("{\"secret\":\"new-secret\",\"host\":\"relay.example\",\"port\":443,\"udpPortV2\":7777,\"roomName\":\"room-before\",\"incarnation\":\"room-v1\",\"generation\":2,\"promotedPlayerId\":\"9\",\"hostPhase\":\"pending\",\"fencingToken\":\"fence-2\",\"activationExpiresAt\":\"2030-01-01T00:00:00Z\",\"claimId\":\"__CLAIM_ID__\"}"));
            try
            {
                adapter.requestRetryCount = 1;
                adapter.requestRetryDelaySeconds = 0f;
                rig.transport.masterServer = server.url;
                rig.transport.roomName = "room-before";
                var localPlayer = HostMigrationContextFactory.Player(9);
                var context = new HostMigrationContext(rig.networkManager, localPlayer, true,
                    Array.Empty<PlayerID>(), false, ConnectionState.Disconnected,
                    ConnectionState.Disconnected, default, false,
                    HostMigrationContextFactory.Player(1), true, "sole-survivor",
                    false, localPlayer, true);
                var plan = new HostMigrationPlan(HostMigrationDecision.TransferToServer,
                    localPlayer, localPlayer, default, adapter,
                    "observe after failed generation", 2);
                var result = new HostMigrationPreparationResult();

                var routine = RunNested(adapter.PrepareTransfer(plan, context, result));
                while (routine.MoveNext())
                    yield return routine.Current;

                Assert.IsTrue(result.succeeded, DescribeFailure(result.failure, server));
                Assert.AreEqual(localPlayer, result.resolvedPromotedPlayer);
                Assert.AreEqual(3u, result.resolvedHostTerm);
                Assert.AreEqual(3, server.requests.Count);
                Assert.AreEqual("/migration/claim", server.requests[2].path);
                Assert.AreEqual("1", server.requests[2].headers["expected_generation"]);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(adapter);
                rig.Destroy();
            }
        }

        [UnityTest]
        public IEnumerator ExcludedPromoterCannotReclaimBeforeFailedGenerationIsObserved()
        {
            var rig = PurrTransportRig.Create();
            var adapter = ScriptableObject.CreateInstance<PurrTransportRelayHostMigrationAdapter>();
            using var server = new LoopbackRelayServer(
                Response.Json("{\"roomName\":\"room-before\",\"incarnation\":\"room-v1\",\"generation\":0,\"hostPhase\":\"vacant\"}"),
                Response.Json("{\"roomName\":\"room-before\",\"incarnation\":\"room-v1\",\"generation\":0,\"hostPhase\":\"vacant\"}"));
            try
            {
                adapter.requestRetryCount = 1;
                adapter.requestRetryDelaySeconds = 0f;
                rig.transport.masterServer = server.url;
                rig.transport.roomName = "room-before";
                var localPlayer = HostMigrationContextFactory.Player(9);
                var context = new HostMigrationContext(rig.networkManager, localPlayer, true,
                    Array.Empty<PlayerID>(), false, ConnectionState.Disconnected,
                    ConnectionState.Disconnected, default, false,
                    HostMigrationContextFactory.Player(1), true, "same-generation",
                    false, localPlayer, true);
                var plan = new HostMigrationPlan(HostMigrationDecision.TransferToServer,
                    localPlayer, localPlayer, default, adapter,
                    "observe same generation", 2);
                var result = new HostMigrationPreparationResult();

                var routine = RunNested(adapter.PrepareTransfer(plan, context, result));
                while (routine.MoveNext())
                    yield return routine.Current;

                Assert.IsFalse(result.succeeded);
                Assert.AreEqual(2, server.requests.Count);
                Assert.IsTrue(server.requests.TrueForAll(
                    request => request.path == "/migration/current"));
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(adapter);
                rig.Destroy();
            }
        }

        [UnityTest]
        public IEnumerator SoleExcludedPromoterRechecksVacancyAfterPendingLeaseWait()
        {
            var rig = PurrTransportRig.Create();
            var adapter = ScriptableObject.CreateInstance<PurrTransportRelayHostMigrationAdapter>();
            using var server = new LoopbackRelayServer(
                Response.Json("{\"roomName\":\"room-before\",\"incarnation\":\"room-v1\",\"generation\":1,\"promotedPlayerId\":\"9\",\"hostPhase\":\"pending\"}"),
                Response.Json("{\"roomName\":\"room-before\",\"incarnation\":\"room-v1\",\"generation\":1,\"promotedPlayerId\":\"9\",\"hostPhase\":\"pending\"}"),
                Response.Json("{\"roomName\":\"room-before\",\"incarnation\":\"room-v1\",\"generation\":1,\"promotedPlayerId\":\"9\",\"hostPhase\":\"vacant\"}"),
                Response.Json("{\"secret\":\"new-secret\",\"host\":\"relay.example\",\"port\":443,\"udpPortV2\":7777,\"roomName\":\"room-before\",\"incarnation\":\"room-v1\",\"generation\":2,\"promotedPlayerId\":\"9\",\"hostPhase\":\"pending\",\"fencingToken\":\"fence-2\",\"activationExpiresAt\":\"2030-01-01T00:00:00Z\",\"claimId\":\"__CLAIM_ID__\"}"));
            try
            {
                adapter.requestRetryCount = 1;
                adapter.requestRetryDelaySeconds = 0f;
                rig.transport.masterServer = server.url;
                rig.transport.roomName = "room-before";
                var localPlayer = HostMigrationContextFactory.Player(9);
                var context = new HostMigrationContext(rig.networkManager, localPlayer, true,
                    Array.Empty<PlayerID>(), false, ConnectionState.Disconnected,
                    ConnectionState.Disconnected, default, false,
                    HostMigrationContextFactory.Player(1), true, "lease-expired",
                    false, localPlayer, true);
                var plan = new HostMigrationPlan(HostMigrationDecision.TransferToServer,
                    localPlayer, localPlayer, default, adapter,
                    "observe pending failed generation", 2);
                var result = new HostMigrationPreparationResult();

                var routine = RunNested(adapter.PrepareTransfer(plan, context, result));
                while (routine.MoveNext())
                    yield return routine.Current;

                Assert.IsTrue(result.succeeded, DescribeFailure(result.failure, server));
                Assert.AreEqual(4, server.requests.Count);
                Assert.AreEqual("/migration/claim", server.requests[3].path);
                Assert.AreEqual("1", server.requests[3].headers["expected_generation"]);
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
                Response.Json("{\"incarnation\":\"room-v1\",\"generation\":4,\"roomName\":\"room-before\"}"),
                Response.Status(409, "migration generation mismatch"),
                Response.Json("{\"incarnation\":\"room-v1\",\"generation\":4,\"roomName\":\"room-before\",\"hostPhase\":\"vacant\"}"));
            try
            {
                adapter.requestRetryCount = 1;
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
                Assert.AreEqual(3, server.requests.Count);
                Assert.AreEqual("/migration/claim", server.requests[1].path);
                Assert.AreEqual("4", server.requests[1].headers["expected_generation"]);
                Assert.AreEqual("5", server.requests[1].headers["promoted_player_id"]);
                Assert.IsFalse(string.IsNullOrWhiteSpace(server.requests[1].headers["migration_claim_id"]));
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(adapter);
                rig.Destroy();
            }
        }

        [UnityTest]
        public IEnumerator HostHandoffIssuesFreshPrivateGrantOnlyInPostReadyAuthorizationPhase()
        {
            var rig = PurrTransportRig.Create();
            var adapter = ScriptableObject.CreateInstance<PurrTransportRelayHostMigrationAdapter>();
            using var server = new LoopbackRelayServer(
                Response.Json("{\"incarnation\":\"room-v1\",\"generation\":4,\"roomName\":\"room-before\",\"hostPhase\":\"active\"}"),
                Response.Json("{\"incarnation\":\"room-v1\",\"generation\":4,\"roomName\":\"room-before\",\"hostPhase\":\"active\"}"),
                Response.Json("{\"grant\":\"one-time-grant\",\"incarnation\":\"room-v1\",\"generation\":4,\"promotedPlayerId\":\"5\",\"expiresAt\":\"2030-01-01T00:00:00Z\"}"));
            try
            {
                adapter.requestRetryCount = 1;
                adapter.requestRetryDelaySeconds = 0f;
                rig.transport.masterServer = server.url;
                rig.transport.roomName = "room-before";
                var localHost = HostMigrationContextFactory.Player(1);
                var promotedPlayer = HostMigrationContextFactory.Player(5);
                var plan = new HostMigrationPlan(HostMigrationDecision.TransferToServer,
                    localHost, promotedPlayer, default, adapter, "test");
                var result = new HostMigrationHandoffPreparationResult();

                var routine = RunNested(adapter.PrepareHostHandoff(plan,
                    rig.CreateContext(localHost), result));
                while (routine.MoveNext())
                    yield return routine.Current;

                Assert.IsTrue(result.succeeded, DescribeFailure(result.failure, server));
                Assert.IsTrue(result.requiresAuthorization);
                Assert.AreEqual("purrtransport", result.provider);
                Assert.IsNull(result.payload);
                Assert.AreEqual("room-v1", result.resolvedSessionId);
                Assert.AreEqual(5u, result.resolvedHostTerm);
                Assert.AreEqual(1, server.requests.Count,
                    "Preflight resolves scope but must not start the grant TTL before READY.");

                result = new HostMigrationHandoffPreparationResult();
                routine = RunNested(adapter.PrepareHostHandoffAuthorization(plan,
                    rig.CreateContext(localHost), result));
                while (routine.MoveNext())
                    yield return routine.Current;

                Assert.IsTrue(result.succeeded, DescribeFailure(result.failure, server));
                StringAssert.Contains("one-time-grant", result.payload);
                Assert.AreEqual(3, server.requests.Count);
                Assert.AreEqual("/migration/current", server.requests[1].path);
                Assert.AreEqual("GET", server.requests[1].method);
                Assert.AreEqual("host-secret", server.requests[1].headers["migration_secret"]);
                Assert.AreEqual("/migration/authorize", server.requests[2].path);
                Assert.AreEqual("POST", server.requests[2].method);
                Assert.LessOrEqual(server.requests[2].contentLength, 0,
                    "Relay authorization uses headers with an empty request body.");
                Assert.AreEqual("host-secret", server.requests[2].headers["migration_secret"]);
                Assert.AreEqual("room-v1", server.requests[2].headers["incarnation"]);
                Assert.AreEqual("4", server.requests[2].headers["expected_generation"]);
                Assert.AreEqual("5", server.requests[2].headers["promoted_player_id"]);
                Assert.IsFalse(string.IsNullOrWhiteSpace(server.requests[2].headers["migration_claim_id"]));
                StringAssert.Contains(server.requests[2].headers["migration_claim_id"], result.payload);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(adapter);
                rig.Destroy();
            }
        }

        [UnityTest]
        public IEnumerator PreparePromotionClaimsWithClientCredentialAndPrivateGrant()
        {
            var rig = PurrTransportRig.Create();
            var adapter = ScriptableObject.CreateInstance<PurrTransportRelayHostMigrationAdapter>();
            using var server = new LoopbackRelayServer(
                Response.Json("{\"incarnation\":\"room-v1\",\"generation\":4,\"roomName\":\"room-before\"}"),
                Response.Json("{\"secret\":\"new-host-secret\",\"host\":\"relay.example\",\"port\":443,\"udpPortV2\":7777,\"roomName\":\"room-before\",\"incarnation\":\"room-v1\",\"generation\":5,\"promotedPlayerId\":\"5\",\"hostPhase\":\"pending\",\"fencingToken\":\"fence-5\",\"activationExpiresAt\":\"2030-01-01T00:00:00Z\",\"claimId\":\"handoff-claim-42\"}"));
            try
            {
                rig.transport.masterServer = server.url;
                rig.transport.roomName = "room-before";
                var localPlayer = HostMigrationContextFactory.Player(5);
                var authorizationPayload =
                    "{\"grant\":\"one-time-grant\",\"incarnation\":\"room-v1\",\"generation\":4,\"promotedPlayerId\":\"5\",\"claimId\":\"handoff-claim-42\"}";
                var authorization = new HostMigrationHandoffAuthorization(42,
                    "purrtransport", authorizationPayload);
                var plan = new HostMigrationPlan(HostMigrationDecision.PromoteToServer,
                    localPlayer, localPlayer, default, adapter, "test");
                var result = new HostMigrationPreparationResult();

                var routine = RunNested(adapter.PreparePromotion(plan,
                    rig.CreateContext(localPlayer, authorization), result));
                while (routine.MoveNext())
                    yield return routine.Current;

                Assert.IsTrue(result.succeeded, DescribeFailure(result.failure, server));
                Assert.IsTrue(rig.transport.hasPendingHostMigrationActivation);
                Assert.IsTrue(rig.transport.TryGetPreparedHostMigrationActivation(
                    out var activation));
                Assert.AreEqual("client-secret", server.requests[0].headers["migration_secret"]);
                Assert.AreEqual("client-secret", server.requests[1].headers["migration_secret"]);
                Assert.AreEqual("one-time-grant", server.requests[1].headers["migration_grant"]);
                Assert.AreEqual("handoff-claim-42", server.requests[1].headers["migration_claim_id"]);
                Assert.AreEqual("room-v1", server.requests[1].headers["incarnation"]);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(adapter);
                rig.Destroy();
            }
        }

        [UnityTest]
        public IEnumerator PreparePromotionRetriesRetryableClaimWithStableIdempotencyKey()
        {
            var rig = PurrTransportRig.Create();
            var adapter = ScriptableObject.CreateInstance<PurrTransportRelayHostMigrationAdapter>();
            using var server = new LoopbackRelayServer(
                Response.Json("{\"incarnation\":\"room-v1\",\"generation\":4,\"roomName\":\"room-before\"}"),
                Response.Status(503, "{\"code\":\"relay_unavailable\",\"error\":\"retry\",\"retryable\":true}"),
                Response.Json("{\"incarnation\":\"room-v1\",\"generation\":5,\"roomName\":\"room-before\",\"promotedPlayerId\":\"5\",\"hostPhase\":\"pending\"}"),
                Response.Json("{\"secret\":\"new-secret\",\"host\":\"relay.example\",\"port\":443,\"udpPortV2\":7777,\"roomName\":\"room-before\",\"incarnation\":\"room-v1\",\"generation\":5,\"promotedPlayerId\":\"5\",\"hostPhase\":\"pending\",\"fencingToken\":\"fence-5\",\"activationExpiresAt\":\"2030-01-01T00:00:00Z\",\"claimId\":\"__CLAIM_ID__\"}"));
            try
            {
                adapter.requestRetryCount = 2;
                adapter.requestRetryDelaySeconds = 0f;
                rig.transport.masterServer = server.url;
                rig.transport.roomName = "room-before";
                var localPlayer = HostMigrationContextFactory.Player(5);
                var plan = new HostMigrationPlan(HostMigrationDecision.PromoteToServer,
                    localPlayer, localPlayer, default, adapter, "test");
                var result = new HostMigrationPreparationResult();

                var routine = RunNested(adapter.PreparePromotion(plan,
                    rig.CreateContext(localPlayer), result));
                while (routine.MoveNext())
                    yield return routine.Current;

                Assert.IsTrue(result.succeeded, DescribeFailure(result.failure, server));
                Assert.AreEqual(4, server.requests.Count);
                var firstClaimId = server.requests[1].headers["migration_claim_id"];
                Assert.IsFalse(string.IsNullOrWhiteSpace(firstClaimId));
                Assert.AreEqual(firstClaimId, server.requests[3].headers["migration_claim_id"]);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(adapter);
                rig.Destroy();
            }
        }

        [UnityTest]
        public IEnumerator PreparePromotionReplaysMalformedClaimCapabilityWithSameIdempotencyKey()
        {
            var rig = PurrTransportRig.Create();
            var adapter = ScriptableObject.CreateInstance<PurrTransportRelayHostMigrationAdapter>();
            using var server = new LoopbackRelayServer(
                Response.Json("{\"incarnation\":\"room-v1\",\"generation\":4,\"roomName\":\"room-before\"}"),
                Response.Json("{\"secret\":\"new-secret\",\"host\":\"relay.example\",\"port\":0,\"udpPortV2\":7777,\"roomName\":\"room-before\",\"incarnation\":\"room-v1\",\"generation\":5,\"promotedPlayerId\":\"5\",\"hostPhase\":\"pending\",\"fencingToken\":\"fence-5\",\"activationExpiresAt\":\"2030-01-01T00:00:00Z\",\"claimId\":\"__CLAIM_ID__\"}"),
                Response.Json("{\"incarnation\":\"room-v1\",\"generation\":5,\"roomName\":\"room-before\",\"promotedPlayerId\":\"5\",\"hostPhase\":\"pending\"}"),
                Response.Json("{\"secret\":\"new-secret\",\"host\":\"relay.example\",\"port\":443,\"udpPortV2\":7777,\"roomName\":\"room-before\",\"incarnation\":\"room-v1\",\"generation\":5,\"promotedPlayerId\":\"5\",\"hostPhase\":\"pending\",\"fencingToken\":\"fence-5\",\"activationExpiresAt\":\"2030-01-01T00:00:00Z\",\"claimId\":\"__CLAIM_ID__\"}"));
            try
            {
                adapter.requestRetryCount = 2;
                adapter.requestRetryDelaySeconds = 0f;
                rig.transport.masterServer = server.url;
                rig.transport.roomName = "room-before";
                var localPlayer = HostMigrationContextFactory.Player(5);
                var plan = new HostMigrationPlan(HostMigrationDecision.PromoteToServer,
                    localPlayer, localPlayer, default, adapter, "test");
                var result = new HostMigrationPreparationResult();

                var routine = RunNested(adapter.PreparePromotion(plan,
                    rig.CreateContext(localPlayer), result));
                while (routine.MoveNext())
                    yield return routine.Current;

                Assert.IsTrue(result.succeeded, DescribeFailure(result.failure, server));
                Assert.IsTrue(rig.transport.hasPendingHostMigrationActivation);
                Assert.AreEqual(4, server.requests.Count);
                Assert.AreEqual("/migration/claim", server.requests[1].path);
                Assert.AreEqual("/migration/current", server.requests[2].path);
                Assert.AreEqual("/migration/claim", server.requests[3].path);
                Assert.AreEqual(server.requests[1].headers["migration_claim_id"],
                    server.requests[3].headers["migration_claim_id"]);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(adapter);
                rig.Destroy();
            }
        }

        [UnityTest]
        public IEnumerator PreparePromotionReplaysClaimWhoseRoomDoesNotMatchRequest()
        {
            var rig = PurrTransportRig.Create();
            var adapter = ScriptableObject.CreateInstance<PurrTransportRelayHostMigrationAdapter>();
            using var server = new LoopbackRelayServer(
                Response.Json("{\"incarnation\":\"room-v1\",\"generation\":4,\"roomName\":\"room-before\"}"),
                Response.Json("{\"secret\":\"new-secret\",\"host\":\"relay.example\",\"port\":443,\"udpPortV2\":7777,\"roomName\":\"wrong-room\",\"incarnation\":\"room-v1\",\"generation\":5,\"promotedPlayerId\":\"5\",\"hostPhase\":\"pending\",\"fencingToken\":\"fence-5\",\"activationExpiresAt\":\"2030-01-01T00:00:00Z\",\"claimId\":\"__CLAIM_ID__\"}"),
                Response.Json("{\"incarnation\":\"room-v1\",\"generation\":5,\"roomName\":\"room-before\",\"promotedPlayerId\":\"5\",\"hostPhase\":\"pending\"}"),
                Response.Json("{\"secret\":\"new-secret\",\"host\":\"relay.example\",\"port\":443,\"udpPortV2\":7777,\"roomName\":\"room-before\",\"incarnation\":\"room-v1\",\"generation\":5,\"promotedPlayerId\":\"5\",\"hostPhase\":\"pending\",\"fencingToken\":\"fence-5\",\"activationExpiresAt\":\"2030-01-01T00:00:00Z\",\"claimId\":\"__CLAIM_ID__\"}"));
            try
            {
                adapter.requestRetryCount = 2;
                adapter.requestRetryDelaySeconds = 0f;
                rig.transport.masterServer = server.url;
                rig.transport.roomName = "room-before";
                var localPlayer = HostMigrationContextFactory.Player(5);
                var plan = new HostMigrationPlan(HostMigrationDecision.PromoteToServer,
                    localPlayer, localPlayer, default, adapter, "test");
                var result = new HostMigrationPreparationResult();

                var routine = RunNested(adapter.PreparePromotion(plan,
                    rig.CreateContext(localPlayer), result));
                while (routine.MoveNext())
                    yield return routine.Current;

                Assert.IsTrue(result.succeeded, DescribeFailure(result.failure, server));
                Assert.IsTrue(rig.transport.hasPendingHostMigrationActivation);
                Assert.AreEqual("room-before", rig.transport.roomName);
                Assert.AreEqual(4, server.requests.Count);
                Assert.AreEqual(server.requests[1].headers["migration_claim_id"],
                    server.requests[3].headers["migration_claim_id"],
                    "A cross-room response is ambiguous and must replay the same committed claim.");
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
                "{\"secret\":\"\",\"host\":\"relay.example\",\"port\":443,\"udpPortV2\":7777,\"roomName\":\"room-before\",\"incarnation\":\"room-v1\",\"generation\":5,\"promotedPlayerId\":\"5\",\"hostPhase\":\"pending\",\"fencingToken\":\"fence-5\",\"activationExpiresAt\":\"2030-01-01T00:00:00Z\",\"claimId\":\"__CLAIM_ID__\"}",
                "host secret");
            while (missingSecret.MoveNext())
                yield return missingSecret.Current;

            var missingHost = RunPreparePromotionClaimFailure(
                "{\"secret\":\"new-secret\",\"host\":\"\",\"port\":443,\"udpPortV2\":7777,\"roomName\":\"room-before\",\"incarnation\":\"room-v1\",\"generation\":5,\"promotedPlayerId\":\"5\",\"hostPhase\":\"pending\",\"fencingToken\":\"fence-5\",\"activationExpiresAt\":\"2030-01-01T00:00:00Z\",\"claimId\":\"__CLAIM_ID__\"}",
                "relay host");
            while (missingHost.MoveNext())
                yield return missingHost.Current;
        }

        [UnityTest]
        public IEnumerator PreparePromotionRejectsMismatchedOrNonPendingActivationFence()
        {
            var wrongIncarnation = RunPreparePromotionClaimFailure(
                "{\"secret\":\"new-secret\",\"host\":\"relay.example\",\"port\":443,\"udpPortV2\":7777,\"roomName\":\"room-before\",\"incarnation\":\"room-v2\",\"generation\":5,\"promotedPlayerId\":\"5\",\"hostPhase\":\"pending\",\"fencingToken\":\"fence-5\",\"activationExpiresAt\":\"2030-01-01T00:00:00Z\",\"claimId\":\"__CLAIM_ID__\"}",
                "matching activation fence");
            while (wrongIncarnation.MoveNext())
                yield return wrongIncarnation.Current;

            var skippedGeneration = RunPreparePromotionClaimFailure(
                "{\"secret\":\"new-secret\",\"host\":\"relay.example\",\"port\":443,\"udpPortV2\":7777,\"roomName\":\"room-before\",\"incarnation\":\"room-v1\",\"generation\":6,\"promotedPlayerId\":\"5\",\"hostPhase\":\"pending\",\"fencingToken\":\"fence-6\",\"activationExpiresAt\":\"2030-01-01T00:00:00Z\",\"claimId\":\"__CLAIM_ID__\"}",
                "matching activation fence");
            while (skippedGeneration.MoveNext())
                yield return skippedGeneration.Current;

            var alreadyActive = RunPreparePromotionClaimFailure(
                "{\"secret\":\"new-secret\",\"host\":\"relay.example\",\"port\":443,\"udpPortV2\":7777,\"roomName\":\"room-before\",\"incarnation\":\"room-v1\",\"generation\":5,\"promotedPlayerId\":\"5\",\"hostPhase\":\"active\",\"fencingToken\":\"fence-5\",\"activationExpiresAt\":\"2030-01-01T00:00:00Z\",\"claimId\":\"__CLAIM_ID__\"}",
                "matching activation fence");
            while (alreadyActive.MoveNext())
                yield return alreadyActive.Current;

            var wrongPlayer = RunPreparePromotionClaimFailure(
                "{\"secret\":\"new-secret\",\"host\":\"relay.example\",\"port\":443,\"udpPortV2\":7777,\"roomName\":\"room-before\",\"incarnation\":\"room-v1\",\"generation\":5,\"promotedPlayerId\":\"6\",\"hostPhase\":\"pending\",\"fencingToken\":\"fence-5\",\"activationExpiresAt\":\"2030-01-01T00:00:00Z\",\"claimId\":\"__CLAIM_ID__\"}",
                "matching activation fence");
            while (wrongPlayer.MoveNext())
                yield return wrongPlayer.Current;
        }

        [UnityTest]
        public IEnumerator PreparePromotionClaimsCurrentGenerationForPromotedPlayer()
        {
            var rig = PurrTransportRig.Create();
            var adapter = ScriptableObject.CreateInstance<PurrTransportRelayHostMigrationAdapter>();
            using var server = new LoopbackRelayServer(
                Response.Json("{\"incarnation\":\"room-v1\",\"generation\":4,\"roomName\":\"room-before\"}"),
                Response.Json("{\"secret\":\"new-secret\",\"host\":\"relay.example\",\"port\":443,\"udpPortV2\":7777,\"roomName\":\"room-before\",\"incarnation\":\"room-v1\",\"generation\":5,\"promotedPlayerId\":\"5\",\"hostPhase\":\"pending\",\"fencingToken\":\"fence-5\",\"activationExpiresAt\":\"2030-01-01T00:00:00Z\",\"claimId\":\"__CLAIM_ID__\"}"));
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
                Assert.IsTrue(rig.transport.hasPendingHostMigrationActivation);
                Assert.AreEqual(2, server.requests.Count);
                Assert.AreEqual("/migration/current", server.requests[0].path);
                Assert.AreEqual("GET", server.requests[0].method);
                Assert.AreEqual("room-before", server.requests[0].headers["name"]);
                Assert.AreEqual("client-secret", server.requests[0].headers["migration_secret"]);
                Assert.AreEqual("/migration/claim", server.requests[1].path);
                Assert.AreEqual("POST", server.requests[1].method);
                Assert.LessOrEqual(server.requests[1].contentLength, 0,
                    "Relay claim uses headers with an empty request body.");
                Assert.AreEqual("room-before", server.requests[1].headers["name"]);
                Assert.AreEqual("client-secret", server.requests[1].headers["migration_secret"]);
                Assert.AreEqual("room-v1", server.requests[1].headers["incarnation"]);
                Assert.AreEqual("4", server.requests[1].headers["expected_generation"]);
                Assert.AreEqual("5", server.requests[1].headers["promoted_player_id"]);
                Assert.IsFalse(string.IsNullOrWhiteSpace(server.requests[1].headers["migration_claim_id"]));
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
                Response.Json("{\"incarnation\":\"room-v1\",\"generation\":4,\"roomName\":\"room-before\"}"),
                Response.Json(claimBody));
            try
            {
                adapter.requestRetryCount = 1;
                adapter.requestRetryDelaySeconds = 0f;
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
                Assert.IsFalse(rig.transport.hasPendingHostMigrationActivation);
                Assert.AreEqual(2, server.requests.Count);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(adapter);
                rig.Destroy();
            }
        }

        private static HostMigrationTransitionResult CreateTransitionResult(
            HostMigrationTransitionStatus status)
        {
            var constructor = typeof(HostMigrationTransitionResult).GetConstructor(
                BindingFlags.Instance | BindingFlags.NonPublic, null,
                new[] { typeof(HostMigrationTransitionStatus), typeof(string), typeof(Exception) }, null);
            Assert.IsNotNull(constructor);
            return (HostMigrationTransitionResult)constructor.Invoke(
                new object[] { status, null, null });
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
                SetPrivateField(transport, "_clientJoinInfo", new ClientJoinInfo
                {
                    secret = "client-secret"
                });
                SetPrivateField(transport, "_hostJoinInfo", new HostJoinInfo
                {
                    secret = "host-secret"
                });
                return new PurrTransportRig(gameObject, networkManager, transport);
            }

            public HostMigrationContext CreateContext(PlayerID localPlayer)
            {
                return new HostMigrationContext(networkManager, localPlayer, true,
                    new[]
                    {
                        localPlayer,
                        HostMigrationContextFactory.Player(5),
                        HostMigrationContextFactory.Player(7)
                    }, false, ConnectionState.Connected, ConnectionState.Disconnected,
                    default, false, HostMigrationContextFactory.Player(1), true);
            }

            public HostMigrationContext CreateContext(PlayerID localPlayer,
                HostMigrationHandoffAuthorization authorization)
            {
                return new HostMigrationContext(networkManager, localPlayer, true,
                    new[]
                    {
                        localPlayer,
                        HostMigrationContextFactory.Player(5),
                        HostMigrationContextFactory.Player(7)
                    }, false, ConnectionState.Connected,
                    ConnectionState.Disconnected, authorization, true,
                    HostMigrationContextFactory.Player(1), true);
            }

            public HostMigrationContext CreateHandoffRecoveryContext(PlayerID localPlayer)
            {
                return new HostMigrationContext(networkManager, localPlayer, true,
                    new[]
                    {
                        localPlayer,
                        HostMigrationContextFactory.Player(5),
                        HostMigrationContextFactory.Player(7)
                    }, false, ConnectionState.Connected, ConnectionState.Disconnected,
                    default, false, HostMigrationContextFactory.Player(1), true,
                    "handoff-attempt", true);
            }

            public void Destroy()
            {
                UnityEngine.Object.DestroyImmediate(_gameObject);
            }

            private static void SetPrivateField<T>(PurrTransport transport, string fieldName, T value)
            {
                var field = typeof(PurrTransport).GetField(fieldName,
                    BindingFlags.Instance | BindingFlags.NonPublic);
                Assert.IsNotNull(field, $"PurrTransport field {fieldName} was not found.");
                field.SetValue(transport, value);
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

                    var captured = ReadRequest(context.Request);
                    requests.Add(captured);
                    var response = _responses[i];
                    if (response.body != null && response.body.Contains("__CLAIM_ID__") &&
                        captured.headers.TryGetValue("migration_claim_id", out var claimId))
                        response.body = response.body.Replace("__CLAIM_ID__", claimId);
                    responseBodies.Add(response.body);
                    await WriteResponse(context.Response, response);
                }
            }

            private static Request ReadRequest(HttpListenerRequest request)
            {
                var captured = new Request
                {
                    path = request.Url != null ? request.Url.AbsolutePath : string.Empty,
                    method = request.HttpMethod,
                    contentLength = request.ContentLength64,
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
            public string method;
            public long contentLength;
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
