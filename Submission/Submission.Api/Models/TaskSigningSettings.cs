namespace Submission.Api.Models
{
    /// <summary>
    /// Where intake signs each hospital's task: Vault's Transit engine. With no <see cref="VaultAddress"/>, every federated
    /// study is refused with signing_unavailable; there is no switch to skip signing.
    /// </summary>
    public class TaskSigningSettings
    {
        public const string SectionName = "TaskSigning";

        public string? VaultAddress { get; set; }
        public string Mount { get; set; } = "federated-transit";
        public string KeyName { get; set; } = "task-signing";

        /// <summary>"approle" (the dev stack, a single server) or "kubernetes" (the research environment's cluster).</summary>
        public string AuthMethod { get; set; } = "approle";

        public string? RoleId { get; set; }

        /// <summary>The AppRole secret. Never logged. <see cref="SecretIdPath"/> is read instead when this is empty.</summary>
        public string? SecretId { get; set; }

        /// <summary>A file holding the AppRole secret (the dev stack's Vault setup writes one).</summary>
        public string? SecretIdPath { get; set; }

        /// <summary>The path of <see cref="RoleId"/> in a file, as for the secret.</summary>
        public string? RoleIdPath { get; set; }

        public string? KubernetesRole { get; set; }

        /// <summary>The longest one call to Vault may take.</summary>
        public int TimeoutSeconds { get; set; } = 2;
    }
}
