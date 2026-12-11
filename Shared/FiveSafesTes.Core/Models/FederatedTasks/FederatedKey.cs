using Newtonsoft.Json;

namespace FiveSafesTes.Core.Models.FederatedTasks
{
    /// <summary>
    /// A public key a hospital (or the aggregator) logs in and signs with. Registered by an operator, never replaced or
    /// deleted: removal sets RemovedAt, RemovedBy and the reason ("rotated" or "compromised", or "expired" when the
    /// orchestrator removed it at its expiry date).
    /// </summary>
    public class FederatedKey
    {
        public int Id { get; set; }

        /// <summary>The TRE name (lower case) or "aggregator".</summary>
        public string Owner { get; set; } = string.Empty;

        /// <summary>1, 2… per owner.</summary>
        public int Number { get; set; }

        /// <summary>"&lt;owner&gt;:&lt;number&gt;".</summary>
        public string Kid { get; set; } = string.Empty;

        /// <summary>The public key as a JWK (kty EC, crv P-256, x, y).</summary>
        public string PublicJwk { get; set; } = string.Empty;

        /// <summary>RFC 7638 thumbprint, "SHA256:&lt;base64url&gt;".</summary>
        public string Fingerprint { get; set; } = string.Empty;

        public DateTime AddedAt { get; set; }
        public string? AddedBy { get; set; }

        /// <summary>From then on the key no longer logs in or releases, as an expired certificate wouldn't.</summary>
        public DateTime ExpiresAt { get; set; }

        public DateTime? RemovedAt { get; set; }
        public string? RemovedBy { get; set; }
        public string? RemovalReason { get; set; }
    }

    public sealed class FederatedKeyRegistration
    {
        [JsonProperty("owner")] public string? Owner { get; set; }

        /// <summary>The public key as a JWK, in JSON.</summary>
        [JsonProperty("jwk")] public string? Jwk { get; set; }

        /// <summary>The fingerprint the hospital gave: "SHA256:&lt;base64url&gt;".</summary>
        [JsonProperty("fingerprint")] public string? Fingerprint { get; set; }

        /// <summary>Optional: an earlier expiry than the default validity (FederatedTaskSettings:KeyValidityDays). Must be in the future.</summary>
        [JsonProperty("expires_at")] public DateTime? ExpiresAt { get; set; }
    }

    public sealed class FederatedKeyRemoval
    {
        [JsonProperty("kid")] public string? Kid { get; set; }

        /// <summary>"rotated" or "compromised".</summary>
        [JsonProperty("reason")] public string? Reason { get; set; }
    }

    public sealed class FederatedKeyView
    {
        [JsonProperty("kid")] public string Kid { get; set; } = string.Empty;
        [JsonProperty("owner")] public string Owner { get; set; } = string.Empty;
        [JsonProperty("fingerprint")] public string Fingerprint { get; set; } = string.Empty;
        [JsonProperty("added_at")] public DateTime AddedAt { get; set; }
        [JsonProperty("added_by")] public string? AddedBy { get; set; }
        [JsonProperty("expires_at")] public DateTime ExpiresAt { get; set; }

        /// <summary>A current key within FederatedTaskSettings:KeyWarnDays of its expiry: register its replacement.</summary>
        [JsonProperty("expiring")] public bool Expiring { get; set; }

        [JsonProperty("removed_at")] public DateTime? RemovedAt { get; set; }
        [JsonProperty("removed_by")] public string? RemovedBy { get; set; }
        [JsonProperty("removal_reason")] public string? RemovalReason { get; set; }

        /// <summary>On Register and Remove: false when Keycloak's key cache could not be cleared, so Keycloak may still use its old list; clear it again.</summary>
        [JsonProperty("keycloak_cache_cleared", NullValueHandling = NullValueHandling.Ignore)] public bool? KeycloakCacheCleared { get; set; }

        public static FederatedKeyView Of(FederatedKey k, int warnDays) => new()
        {
            Kid = k.Kid, Owner = k.Owner, Fingerprint = k.Fingerprint,
            AddedAt = DateTime.SpecifyKind(k.AddedAt, DateTimeKind.Utc), AddedBy = k.AddedBy,
            ExpiresAt = DateTime.SpecifyKind(k.ExpiresAt, DateTimeKind.Utc),
            Expiring = k.RemovedAt == null && k.ExpiresAt.Ticks <= DateTime.UtcNow.AddDays(warnDays).Ticks,
            RemovedAt = k.RemovedAt is { } r ? DateTime.SpecifyKind(r, DateTimeKind.Utc) : null, RemovedBy = k.RemovedBy,
            RemovalReason = k.RemovalReason
        };
    }
}
