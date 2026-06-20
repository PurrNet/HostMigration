using System;
using System.IO;
using UnityEditor;
using UnityEditor.TestTools.TestRunner.Api;
using UnityEngine;

namespace PurrNet.HostMigration.Tests
{
    public static class HostMigrationEditModeTestCommand
    {
        public static void Run()
        {
            var resultsPath = GetArgument("-testResults") ??
                              Path.GetFullPath("TestResults/EditModeResults.xml");

            Directory.CreateDirectory(Path.GetDirectoryName(resultsPath) ?? ".");

            var api = ScriptableObject.CreateInstance<TestRunnerApi>();
            api.RegisterCallbacks(new ExitOnFinished(resultsPath));
            api.Execute(new ExecutionSettings(new Filter
            {
                testMode = TestMode.EditMode,
                assemblyNames = new[] { "PurrNet.HostMigration.Tests.EditMode" }
            }));
        }

        private static string GetArgument(string name)
        {
            var args = Environment.GetCommandLineArgs();
            for (int i = 0; i < args.Length - 1; i++)
            {
                if (args[i] == name)
                    return args[i + 1];
            }

            return null;
        }

        private sealed class ExitOnFinished : ICallbacks
        {
            private readonly string _resultsPath;

            public ExitOnFinished(string resultsPath)
            {
                _resultsPath = resultsPath;
            }

            public void RunStarted(ITestAdaptor testsToRun)
            {
                Debug.Log($"HostMigration EditMode tests started: {testsToRun.TestCaseCount} test(s).");
            }

            public void RunFinished(ITestResultAdaptor result)
            {
                TestRunnerApi.SaveResultToFile(result, _resultsPath);
                if (!EnsureResultFileExists(_resultsPath))
                {
                    Debug.LogError($"HostMigration EditMode test results were not written to '{_resultsPath}'.");
                    EditorApplication.Exit(4);
                    return;
                }

                Debug.Log(
                    $"HostMigration EditMode tests finished: passed={result.PassCount}, failed={result.FailCount}, skipped={result.SkipCount}, inconclusive={result.InconclusiveCount}.");

                var total = result.PassCount + result.FailCount + result.SkipCount + result.InconclusiveCount;
                if (total == 0)
                {
                    Debug.LogError("HostMigration EditMode test run completed without executing any tests.");
                    EditorApplication.Exit(3);
                    return;
                }

                EditorApplication.Exit(result.FailCount == 0 ? 0 : 2);
            }

            private static bool EnsureResultFileExists(string resultsPath)
            {
                var defaultResultsPath = Path.Combine(Application.persistentDataPath, "TestResults.xml");
                if (!File.Exists(defaultResultsPath))
                    return File.Exists(resultsPath);

                Directory.CreateDirectory(Path.GetDirectoryName(resultsPath) ?? ".");
                File.Copy(defaultResultsPath, resultsPath, true);
                return File.Exists(resultsPath);
            }

            public void TestStarted(ITestAdaptor test)
            {
            }

            public void TestFinished(ITestResultAdaptor result)
            {
            }
        }
    }
}
