using UnityEngine;

namespace PurrNet.HostMigration
{
    public sealed class HostMigrationOptionalAttribute : PropertyAttribute
    {
        public HostMigrationOptionalAttribute(string message = null)
        {
            this.message = message;
        }

        public string message { get; }
    }
}
