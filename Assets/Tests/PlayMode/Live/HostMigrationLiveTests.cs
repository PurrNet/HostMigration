using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using NUnit.Framework;
using PurrNet.Modules;
using PurrNet.Transports;
using UnityEngine;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;

namespace PurrNet.HostMigration.Tests.Live
{
    /// <summary>Several players in one editor, connected over UDP on this machine.</summary>
    public class HostMigrationLiveTests
    {
        private const ushort Port = 27451;

        private readonly List<Object> _created = new List<Object>();
        private readonly List<NetworkManager> _managers = new List<NetworkManager>();
        private UDPTransport _stranger;

        [UnityTearDown]
        public IEnumerator TearDown()
        {
            if (_stranger)
                _stranger.Disconnect();

            foreach (var manager in _managers)
            {
                manager.GetComponent<HostMigrationOrchestrator>().enabled = false;
                manager.StopClient();
                manager.StopServer();
            }

            for (int i = 0; i < 20; i++)
                yield return null;

            for (int i = _created.Count - 1; i >= 0; i--)
            {
                if (_created[i])
                    Object.DestroyImmediate(_created[i]);
            }

            _created.Clear();
            _managers.Clear();
            _stranger = null;
        }

        private static IEnumerator WaitUntil(Func<bool> condition, float timeout = 10f)
        {
            var deadline = Time.realtimeSinceStartupAsDouble + timeout;
            while (!condition() && Time.realtimeSinceStartupAsDouble < deadline)
                yield return null;
        }

        // Every manager shares this process and so its cookie: only one client per test can keep its player id.
        private NetworkManager CreatePlayer(string name, CookieScope cookies = CookieScope.LiveWithConnection)
        {
            var go = new GameObject(name);
            go.SetActive(false);
            _created.Add(go);

            var transport = go.AddComponent<UDPTransport>();
            transport.address = "127.0.0.1";
            transport.serverPort = Port;

            var manager = go.AddComponent<NetworkManager>();
            manager.startServerFlags = StartFlags.None;
            manager.startClientFlags = StartFlags.None;
            manager.cookieScope = cookies;

            var rules = ScriptableObject.CreateInstance<NetworkRules>();
            _created.Add(rules);
            manager.SetNetworkRules(rules);

            var prefabs = ScriptableObject.CreateInstance<NetworkPrefabs>();
            prefabs.autoGenerate = false;
            _created.Add(prefabs);
            manager.SetPrefabProvider(prefabs);
            manager.transport = transport;

            go.AddComponent<HostMigrationOrchestrator>().networkManager = manager;

            // A NetworkManager that wakes up next to NetworkManager.main destroys itself.
            typeof(NetworkManager).GetProperty(nameof(NetworkManager.main), BindingFlags.Public | BindingFlags.Static)!
                .GetSetMethod(true).Invoke(null, new object[] { null });
            go.SetActive(true);
            _managers.Add(manager);
            return manager;
        }

        private static IEnumerator Join(NetworkManager client)
        {
            client.StartClient();
            yield return WaitUntil(() => client.isLocalPlayerReady);
            Assert.IsTrue(client.isLocalPlayerReady, $"{client.name} did not join");
        }

        private IEnumerator Host(NetworkManager host)
        {
            host.StartServer();
            yield return WaitUntil(() => host.isServer);
            yield return Join(host);
        }

        [UnityTest]
        public IEnumerator LeavingDuringAMigration_EndsIt()
        {
            var host = CreatePlayer("Host");
            var elected = CreatePlayer("Elected");
            var local = CreatePlayer("Local", CookieScope.LiveWithProcess);
            yield return Host(host);
            yield return Join(elected);
            yield return Join(local);
            var migration = local.GetComponent<HostMigrationOrchestrator>();
            yield return WaitUntil(() => migration.hasCurrentHostPlayer && local.players.Count == 3);

            string failed = null;
            string aborted = null;
            migration.migrationFailed += reason => failed = reason;
            migration.migrationAborted += reason => aborted = reason;

            // The next host dies together with the old one, so this player keeps trying to reach it.
            elected.GetComponent<HostMigrationOrchestrator>().enabled = false;
            host.StopServer();
            host.StopClient();
            yield return WaitUntil(() => local.isTranferingToNewServer);
            Assert.IsTrue(local.isTranferingToNewServer, "the migration never started");

            local.StopClient();
            yield return WaitUntil(() => local.serverState != ConnectionState.Disconnected ||
                                         local.clientState == ConnectionState.Connected, 11f);

            Assert.AreEqual(ConnectionState.Disconnected, local.serverState, "a player who left hosted the match");
            Assert.AreEqual(ConnectionState.Disconnected, local.clientState);
            Assert.IsFalse(migration.isMigrating);
            Assert.IsNull(failed, "leaving is not a failed migration");
            Assert.IsNotNull(aborted);
            Assert.IsFalse(local.isClientStatePreservedForHostMigration);
        }

        [UnityTest]
        public IEnumerator StopClient_StartsAMigrationWhenLocalDisconnectsAreNotIgnored()
        {
            var host = CreatePlayer("Host");
            var local = CreatePlayer("Local", CookieScope.LiveWithProcess);
            yield return Host(host);
            yield return Join(local);
            var migration = local.GetComponent<HostMigrationOrchestrator>();
            migration.ignoreClientRequestedDisconnects = false;
            yield return WaitUntil(() => migration.hasCurrentHostPlayer);

            local.StopClient();
            Assert.IsTrue(migration.isMigrating);

            local.StopClient();
            Assert.IsFalse(migration.isMigrating, "stopping again ends it");
        }

        [UnityTest]
        public IEnumerator ConnectionThatNeverLoggedIn_LearnsNothingAboutThePlayers()
        {
            var host = CreatePlayer("Host");
            yield return Host(host);

            var go = new GameObject("Stranger");
            _created.Add(go);
            _stranger = go.AddComponent<UDPTransport>();
            var received = 0;
            _stranger.onDataReceived += (_, _, _) => received++;
            _stranger.Connect("127.0.0.1", Port);
            yield return WaitUntil(() => Pump() && _stranger.clientState == ConnectionState.Connected);
            Assert.AreEqual(ConnectionState.Connected, _stranger.clientState);
            yield return WaitUntil(() => Pump() && false, 0.3f);
            received = 0;

            var client = CreatePlayer("Client");
            client.StartClient();
            var migration = client.GetComponent<HostMigrationOrchestrator>();
            yield return WaitUntil(() => Pump() && client.isLocalPlayerReady && migration.hasCurrentHostPlayer);
            Assert.IsTrue(migration.hasCurrentHostPlayer, "the player who did log in was not told who hosts");
            yield return WaitUntil(() => Pump() && false, 0.5f);

            Assert.AreEqual(0, received);
        }

        private bool Pump()
        {
            _stranger.ReceiveMessages(Time.deltaTime);
            _stranger.SendMessages(Time.deltaTime);
            return true;
        }
    }
}
