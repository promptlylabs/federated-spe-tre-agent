using FiveSafesTes.Core.Models.Enums;
using FiveSafesTes.Core.Services;

namespace FiveSafesTes.Core.Models.Settings
{
    public class SubmissionKeyCloakSettings: BaseKeyCloakSettings
    {
        public string? Username { get; set; }
        public string? PasswordEnc { get; set; }
        public ConfigInputMethod ConfigInputMethod { get; set; } = ConfigInputMethod.Manual;

        /// <summary>
        /// The client's own P-256 private key (PEM file) and the kid it is registered under in the orchestrator's key
        /// registry (ANZE-6014). When both are set, the client logs in with the key (private_key_jwt), not ClientSecret.
        /// </summary>
        public string? PrivateKeyPath { get; set; }
        public string? KeyId { get; set; }

        public bool HasClientKey => !string.IsNullOrWhiteSpace(PrivateKeyPath) && !string.IsNullOrWhiteSpace(KeyId);

        /// <summary>The key to log in with, or null when none is configured.</summary>
        public ClientKey? LoadClientKey() => HasClientKey ? new ClientKey(ClientAssertion.LoadKey(PrivateKeyPath!), KeyId!) : null;
    }
}
