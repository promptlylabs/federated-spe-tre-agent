using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace FiveSafesTes.Core.Models.FederatedTasks
{
    /// <summary>P-256 public keys as JWKs: reading one, its RFC 7638 thumbprint, and whether it was valid at a time.</summary>
    public static class FederatedKeys
    {
        public const string Aggregator = "aggregator";
        public const string Rotated = "rotated";
        public const string Compromised = "compromised";

        /// <summary>
        /// The JWK as an EC P-256 public key, reduced to its own members (kty, crv, x, y), or null when it isn't one (another
        /// type or curve, a private part, bad coordinates, a point not on the curve).
        /// </summary>
        public static JsonObject? ReadPublicJwk(string? json)
        {
            JsonObject? jwk;
            try
            {
                jwk = json == null ? null : JsonNode.Parse(json) as JsonObject;
            }
            catch (System.Text.Json.JsonException)
            {
                return null;
            }

            if (jwk == null || jwk.ContainsKey("d") || Text(jwk, "kty") != "EC" || Text(jwk, "crv") != "P-256") return null;
            if (Coordinate(Text(jwk, "x")) == null || Coordinate(Text(jwk, "y")) == null) return null;
            var key = new JsonObject { ["kty"] = "EC", ["crv"] = "P-256", ["x"] = Text(jwk, "x"), ["y"] = Text(jwk, "y") };
            try
            {
                using var _ = ToEcdsa(key); // checks that the point is on the curve
            }
            catch (CryptographicException)
            {
                return null;
            }
            return key;
        }

        /// <summary>"SHA256:" + base64url(SHA-256 of {"crv","kty","x","y"} in that order, no whitespace).</summary>
        public static string Thumbprint(JsonObject jwk)
        {
            var canonical = $"{{\"crv\":\"{Text(jwk, "crv")}\",\"kty\":\"{Text(jwk, "kty")}\",\"x\":\"{Text(jwk, "x")}\",\"y\":\"{Text(jwk, "y")}\"}}";
            return "SHA256:" + Base64Url(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
        }

        public static ECDsa ToEcdsa(JsonObject jwk) => ECDsa.Create(new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            Q = new ECPoint { X = Coordinate(Text(jwk, "x")), Y = Coordinate(Text(jwk, "y")) }
        });

        /// <summary>Registered at that time and not yet removed.</summary>
        public static bool ValidAt(FederatedKey key, DateTime atUtc) =>
            key.AddedAt <= atUtc && (key.RemovedAt is not { } removed || atUtc < removed);

        public static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

        private static string? Text(JsonObject o, string name) => o[name] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

        private static byte[]? Coordinate(string? b64)
        {
            if (b64 == null) return null;
            try
            {
                var padded = b64.Replace('-', '+').Replace('_', '/');
                padded += new string('=', (4 - padded.Length % 4) % 4);
                var bytes = Convert.FromBase64String(padded);
                return bytes.Length == 32 ? bytes : null;
            }
            catch (FormatException)
            {
                return null;
            }
        }
    }
}
