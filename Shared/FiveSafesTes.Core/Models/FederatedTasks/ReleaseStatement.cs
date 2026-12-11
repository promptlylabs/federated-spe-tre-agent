using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace FiveSafesTes.Core.Models.FederatedTasks
{
    /// <summary>
    /// A hospital's signature on what it released (form field Signature): a compact JWS, ES256, signed with the key the
    /// hospital's Agent logs in with (kid <c>&lt;tre&gt;:&lt;n&gt;</c>). It covers the ciphertext's hash, not its bytes, so
    /// anyone can check a stored result without reading it. It never carries the plaintext's hash: a small result could be
    /// guessed from it, and the ciphertext (authenticated encryption) already fixes the plaintext. Same encoding as
    /// <see cref="TaskSignature"/>; the claims are carried in the JWS (docs/node-contract.md states the format).
    /// </summary>
    public static class ReleaseStatement
    {
        public static JsonObject Claims(string taskId, string tre, string ciphertextSha256, string? datasetSha256, long issuedAt) =>
            new()
            {
                ["task_id"] = taskId.ToLowerInvariant(),
                ["tre"] = tre.ToLowerInvariant(),
                ["ciphertext_sha256"] = ciphertextSha256,
                ["dataset_sha256"] = datasetSha256,
                ["iat"] = issuedAt
            };

        public static string Sign(JsonObject claims, ECDsa key, string kid)
        {
            var input = TaskSignature.SigningInput(kid, claims);
            return TaskSignature.Compact(input, key.SignData(Encoding.ASCII.GetBytes(input), HashAlgorithmName.SHA256,
                DSASignatureFormat.IeeeP1363FixedFieldConcatenation));
        }

        /// <summary>
        /// Null when <paramref name="jws"/> is an ES256 signature by one of <paramref name="keys"/> (by kid), every claim in
        /// <paramref name="expected"/> equals the signed one, and it signs no other claim than those and <c>iat</c> (so a
        /// statement that still carries the plaintext's hash is refused); otherwise which check failed (never the request's values).
        /// <paramref name="kid"/> is the signature's key once it is known.
        /// </summary>
        public static string? Verify(string? jws, IReadOnlyDictionary<string, ECDsa> keys, JsonObject expected, out string? kid)
        {
            kid = null;
            if (string.IsNullOrEmpty(jws)) return "the release has no signature";
            var parts = jws.Split('.');
            if (parts.Length != 3) return "the signature is not a compact JWS";

            JsonNode? header, claims;
            byte[] signature;
            try
            {
                header = JsonNode.Parse(TaskSignature.FromBase64Url(parts[0]));
                claims = JsonNode.Parse(TaskSignature.FromBase64Url(parts[1]));
                signature = TaskSignature.FromBase64Url(parts[2]);
                // A repeated member is only found when the object is first read: read both now.
                _ = (header as JsonObject)?.Count;
                _ = (claims as JsonObject)?.Count;
            }
            catch (Exception ex) when (ex is FormatException or JsonException or ArgumentException)
            {
                return "the signature cannot be read";
            }

            if (header is not JsonObject h || h["alg"]?.GetValueKind() != JsonValueKind.String || (string?)h["alg"] != "ES256")
                return "the signature's algorithm is not ES256";
            var signedKid = h["kid"]?.GetValueKind() == JsonValueKind.String ? (string?)h["kid"] : null;
            if (signedKid is null || !keys.TryGetValue(signedKid, out var key)) return "the signature's key is not a current key of this hospital";
            if (signature.Length != 64
                || !key.VerifyData(Encoding.ASCII.GetBytes($"{parts[0]}.{parts[1]}"), signature, HashAlgorithmName.SHA256,
                    DSASignatureFormat.IeeeP1363FixedFieldConcatenation))
                return "the signature does not verify";
            if (claims is not JsonObject signed) return "the signed statement is not an object";
            foreach (var (name, value) in expected)
            {
                if (!JsonNode.DeepEquals(value, signed[name])) return $"the signed {name} is not the release's";
            }

            if (signed.Select(c => c.Key).FirstOrDefault(name => name != "iat" && !expected.ContainsKey(name)) is { } extra)
                return $"the signed statement has a claim it must not have: {extra}";

            kid = signedKid;
            return null;
        }
    }
}
