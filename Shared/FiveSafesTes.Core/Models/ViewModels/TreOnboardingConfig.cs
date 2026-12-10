namespace FiveSafesTes.Core.Models.ViewModels
{
    /// <summary>
    /// Onboarding configuration file produced for a TRE by the Submission platform.
    /// The TRE admin downloads this and provides it to the Agent on first startup.
    /// It names the TRE's Keycloak client and holds no credential: the Agent logs in as that
    /// client with its own private key (private_key_jwt), whose public key an operator registers.
    /// </summary>
    public class TreOnboardingConfig
    {
        public int TREId { get; set; }
        public string TREName { get; set; } = string.Empty;
        public string SubmissionURL { get; set; } = string.Empty;
        public string KeycloakRealmSettingURL { get; set; } = string.Empty;
        /// <summary>The hospital's Keycloak client; the Agent logs in as it with its own key.</summary>
        public string ClientId { get; set; } = string.Empty;
        public bool IsConfigurationImported { get; set; }
    }
}
