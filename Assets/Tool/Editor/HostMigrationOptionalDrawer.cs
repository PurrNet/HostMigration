using UnityEditor;
using UnityEngine;
using PurrNet.HostMigration;

namespace PurrNet.HostMigration.Editor
{
    [CustomPropertyDrawer(typeof(HostMigrationOptionalAttribute))]
    public sealed class HostMigrationOptionalDrawer : PropertyDrawer
    {
        private const float ToggleWidth = 16f;
        private const float ToggleSpacing = 2f;

        public override void OnGUI(Rect position, SerializedProperty property, GUIContent label)
        {
            if (property.propertyType != SerializedPropertyType.ObjectReference)
            {
                EditorGUI.PropertyField(position, property, label, true);
                return;
            }

            var optional = (HostMigrationOptionalAttribute)attribute;
            if (!string.IsNullOrWhiteSpace(optional.message))
                label = new GUIContent(label.text, optional.message);

            EditorGUI.BeginProperty(position, label, property);

            var controlId = GUIUtility.GetControlID(FocusType.Passive, position);
            var contentRect = EditorGUI.PrefixLabel(position, controlId, label);

            var toggleRect = contentRect;
            toggleRect.width = ToggleWidth;
            toggleRect.height = EditorGUIUtility.singleLineHeight;

            var fieldRect = contentRect;
            fieldRect.xMin += ToggleWidth + ToggleSpacing;

            var enabled = property.objectReferenceValue != null || property.isExpanded;

            EditorGUI.BeginChangeCheck();
            enabled = EditorGUI.Toggle(toggleRect, GUIContent.none, enabled);
            if (EditorGUI.EndChangeCheck())
            {
                property.isExpanded = enabled;
                if (!enabled)
                    property.objectReferenceValue = null;
            }

            using (new EditorGUI.DisabledScope(!enabled))
            {
                EditorGUI.PropertyField(fieldRect, property, GUIContent.none, true);
            }

            if (property.objectReferenceValue != null)
                property.isExpanded = true;

            EditorGUI.EndProperty();
        }

        public override float GetPropertyHeight(SerializedProperty property, GUIContent label)
        {
            return EditorGUI.GetPropertyHeight(property, label, true);
        }
    }
}
