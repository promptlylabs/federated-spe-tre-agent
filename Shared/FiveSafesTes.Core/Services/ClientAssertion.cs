using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace FiveSafesTes.Core.Services
{
    /// <summary>A client's own P-256 key and the kid it is registered under.</summary>
    public sealed record ClientKey(ECDsa Key, string Kid);

    /// <summary>
    /// RFC 7523 client authentication (Keycloak "Signed JWT" / private_key_jwt): instead of a client secret, the client
    /// sends a short-lived JWT signed with its own key. The orchestrator keeps only the public key.
    /// </summary>
    public static class ClientAssertion
    {
        public const string Type = "urn:ietf:params:oauth:client-assertion-type:jwt-bearer";

        /// <summary>
        /// ES256 JWS: iss = sub = the client, aud = the authorization server's issuer (Keycloak checks it; the token
        /// endpoint's address can differ inside a cluster), a new jti, valid 60 seconds.
        /// </summary>
        public static string Create(string clientId, string audience, ECDsa key, string kid, DateTimeOffset now)
        {
            var header = new JsonObject { ["alg"] = "ES256", ["typ"] = "JWT", ["kid"] = kid };
            var iat = now.ToUnixTimeSeconds();
            var claims = new JsonObject
            {
                ["iss"] = clientId, ["sub"] = clientId, ["aud"] = audience, ["jti"] = Guid.NewGuid().ToString("N"),
                ["iat"] = iat, ["exp"] = iat + 60
            };
            var input = Base64Url(Encoding.UTF8.GetBytes(header.ToJsonString())) + "." + Base64Url(Encoding.UTF8.GetBytes(claims.ToJsonString()));
            var signature = key.SignData(Encoding.ASCII.GetBytes(input), HashAlgorithmName.SHA256);
            return input + "." + Base64Url(signature);
        }

        /// <summary>A P-256 private key from a PKCS#8 (or SEC1) PEM file.</summary>
        public static ECDsa LoadKey(string pemPath)
        {
            var key = ECDsa.Create();
            key.ImportFromPem(File.ReadAllText(pemPath));
            return key;
        }

        private static string Base64Url(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }
}
