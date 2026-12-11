using System.Text.Json.Nodes;
using FiveSafesTes.Core.Models.FederatedTasks;
using FiveSafesTes.Core.Models.Settings;
using FiveSafesTes.Core.Services;
using Microsoft.Extensions.Options;

namespace Agent.Api.FederatedTasks
{
    /// <summary>
    /// Signs the hospital's releases with the Agent's own key: the one it logs in with (SubmissionKeyCloakSettings
    /// PrivateKeyPath and KeyId), whose public key an operator registered. The private key never leaves the node.
    /// </summary>
    public sealed class ReleaseSigner
    {
        private readonly Func<ClientKey?> _key;

        public ReleaseSigner(Func<ClientKey?> key) => _key = key;

        public ReleaseSigner(IOptionsMonitor<SubmissionKeyCloakSettings> keycloak) : this(() => keycloak.CurrentValue.LoadClientKey()) { }

        /// <summary>The compact JWS over <paramref name="claims"/>, or null when the Agent has no key configured.</summary>
        public string? Sign(JsonObject claims)
        {
            var key = _key();
            if (key == null) return null;
            using (key.Key)
            {
                return ReleaseStatement.Sign(claims, key.Key, key.Kid);
            }
        }
    }
}
