using UnityEditor;
using UnityEngine;

namespace PurrNet.HostMigration.Editor
{
    [CustomEditor(typeof(HostMigrationOrchestrator))]
    public sealed class HostMigrationOrchestratorEditor : UnityEditor.Editor
    {
        public override void OnInspectorGUI()
        {
            DrawDefaultInspector();

            EditorGUILayout.Space();

            using (new EditorGUI.DisabledScope(!Application.isPlaying))
            {
                if (GUILayout.Button("Begin Host Handoff (Host)"))
                    InvokeForTargets(orchestrator => orchestrator.BeginHostHandoff());

                if (GUILayout.Button("Simulate Lost Host (Client)"))
                    InvokeForTargets(orchestrator => orchestrator.SimulateLostHost());
            }
        }

        private void InvokeForTargets(System.Action<HostMigrationOrchestrator> action)
        {
            for (int i = 0; i < targets.Length; i++)
            {
                if (targets[i] is HostMigrationOrchestrator orchestrator)
                    action(orchestrator);
            }
        }
    }
}
