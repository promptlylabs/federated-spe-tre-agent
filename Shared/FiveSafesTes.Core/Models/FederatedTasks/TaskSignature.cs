using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FiveSafesTes.Core.Models.Tes;

namespace FiveSafesTes.Core.Models.FederatedTasks
{
    /// <summary>
    /// The orchestrator's signature on a hospital's task (tag fed.signature): a compact JWS, ES256, over a fixed set of claims
    /// built from the task, carried in the JWS itself. A node verifies the signature with a public key it pinned, then
    /// compares every claim with the task it received. Only the claims are signed, never the task's JSON bytes, so no
    /// canonical form is needed. The same code builds the claims on both sides (docs/node-contract.md states the format).
    /// </summary>
    public static class TaskSignature
    {
        public const string Issuer = "federated-orchestrator";

        /// <summary>How far a node's clock may be ahead of the orchestrator's: a signature is accepted until exp plus this.</summary>
        public static readonly TimeSpan ClockSkew = TimeSpan.FromMinutes(5);

        /// <summary>
        /// The claims for one hospital's part of a study version. <paramref name="expiresAt"/> is the version's deadline (Unix
        /// seconds): after it the version has ended and the part can't contribute, so a replay of it is refused.
        /// </summary>
        public static JsonObject Claims(TesTask task, string taskId, string tre, FederatedTaskSpec spec, int hospitals, long issuedAt,
            long expiresAt)
        {
            var executor = task.Executors?.FirstOrDefault();
            return new JsonObject
            {
                ["iss"] = Issuer,
                ["iat"] = issuedAt,
                ["exp"] = expiresAt,
                ["task_id"] = taskId,
                ["tre"] = tre.ToLowerInvariant(),
                ["study_id"] = spec.StudyId,
                ["round"] = spec.Round,
                ["dataset"] = spec.Dataset,
                ["image"] = executor?.Image,
                ["command"] = new JsonArray((executor?.Command ?? []).Select(c => (JsonNode?)JsonValue.Create(c)).ToArray()),
                ["code_sha256"] = spec.CodeSha256,
                ["resources"] = new JsonObject
                {
                    ["cpu_cores"] = task.Resources?.CpuCores,
                    ["ram_gb"] = task.Resources?.RamGb,
                    ["disk_gb"] = task.Resources?.DiskGb
                },
                // As sent, not as parsed: they are informational at a node, so a node whose rule for them is stricter (it
                // leaves them out of its spec) must still be able to check the signature. Intake has checked them already.
                ["permit_id"] = TagAsSent(task, FederatedTesProfile.PermitIdTag),
                ["requested_by"] = TagAsSent(task, FederatedTesProfile.RequestedByTag),
                ["hospitals"] = hospitals
            };
        }

        /// <summary>base64url(header).base64url(claims): the bytes (ASCII) the key signs.</summary>
        public static string SigningInput(string kid, JsonObject claims)
        {
            var header = new JsonObject { ["alg"] = "ES256", ["typ"] = "JWT", ["kid"] = kid };
            return $"{Base64Url(Encoding.UTF8.GetBytes(header.ToJsonString()))}.{Base64Url(Encoding.UTF8.GetBytes(claims.ToJsonString()))}";
        }

        /// <summary>The compact JWS: the signing input and the ES256 signature (r‖s, 64 bytes).</summary>
        public static string Compact(string signingInput, byte[] signature) => $"{signingInput}.{Base64Url(signature)}";

        /// <summary>A tag's value exactly as the task carries it (its key in any case), or null when the task has none.</summary>
        private static string? TagAsSent(TesTask task, string key) =>
            task.Tags?.FirstOrDefault(t => t.Key.Equals(key, StringComparison.OrdinalIgnoreCase)).Value;

        /// <summary>
        /// Null when the task carries a valid signature from a trusted key, it has not expired at <paramref name="now"/> (exp
        /// plus <see cref="ClockSkew"/>), and every signed claim matches the task as received for <paramref name="tre"/>;
        /// otherwise the reason, for the node's log only.
        /// </summary>
        public static string? Verify(TesTask task, FederatedTaskSpec spec, string tre, IReadOnlyDictionary<string, ECDsa> trustedKeys,
            DateTimeOffset now)
        {
            var jws = task.Tags?.FirstOrDefault(t => t.Key.Equals(FederatedTesProfile.SignatureTag, StringComparison.OrdinalIgnoreCase)).Value;
            if (string.IsNullOrEmpty(jws)) return "the task has no signature";
            var parts = jws.Split('.');
            if (parts.Length != 3) return "the signature is not a compact JWS";

            JsonNode? header, claims;
            byte[] signature;
            try
            {
                header = JsonNode.Parse(FromBase64Url(parts[0]));
                claims = JsonNode.Parse(FromBase64Url(parts[1]));
                signature = FromBase64Url(parts[2]);
            }
            catch (Exception ex) when (ex is FormatException or JsonException)
            {
                return "the signature cannot be read";
            }

            if (header is not JsonObject h || h["alg"]?.GetValueKind() != JsonValueKind.String || (string?)h["alg"] != "ES256")
                return "the signature's algorithm is not ES256";
            var kid = h["kid"]?.GetValueKind() == JsonValueKind.String ? (string?)h["kid"] : null;
            if (kid is null || !trustedKeys.TryGetValue(kid, out var key)) return $"the signature's key '{kid}' is not trusted";
            if (signature.Length != 64
                || !key.VerifyData(Encoding.ASCII.GetBytes($"{parts[0]}.{parts[1]}"), signature, HashAlgorithmName.SHA256,
                    DSASignatureFormat.IeeeP1363FixedFieldConcatenation))
                return "the signature does not verify";
            if (claims is not JsonObject signed || signed["iss"]?.GetValueKind() != JsonValueKind.String || (string?)signed["iss"] != Issuer)
                return "the signed claims are not the orchestrator's";

            var hospitalsTag = task.Tags?.FirstOrDefault(t => t.Key.Equals(FederatedTesProfile.HospitalsTag, StringComparison.OrdinalIgnoreCase)).Value;
            int.TryParse(hospitalsTag, NumberStyles.None, CultureInfo.InvariantCulture, out var hospitals);
            if (signed["exp"]?.GetValueKind() != JsonValueKind.Number || !signed["exp"]!.AsValue().TryGetValue<long>(out var expiresAt))
                return "the signature has no expiry";
            if (now > DateTimeOffset.FromUnixTimeSeconds(expiresAt) + ClockSkew)
                return $"the signature expired at {DateTimeOffset.FromUnixTimeSeconds(expiresAt):O}";
            var issuedAt = signed["iat"]?.GetValueKind() == JsonValueKind.Number && signed["iat"]!.AsValue().TryGetValue<long>(out var iat) ? iat : 0;
            var expected = Claims(task, task.Id ?? string.Empty, tre, spec, hospitals, issuedAt, expiresAt);
            foreach (var (name, value) in expected)
            {
                if (!JsonNode.DeepEquals(value, signed[name])) return $"the task's {name} does not match its signature";
            }
            return null;
        }

        internal static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

        internal static byte[] FromBase64Url(string s)
        {
            var b64 = s.Replace('-', '+').Replace('_', '/');
            return Convert.FromBase64String(b64.PadRight(b64.Length + (4 - b64.Length % 4) % 4, '='));
        }
    }
}
