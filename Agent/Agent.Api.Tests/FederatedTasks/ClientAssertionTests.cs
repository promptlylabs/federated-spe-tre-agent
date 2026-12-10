using FiveSafesTes.Core.Models.Settings;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using FiveSafesTes.Core.Services;
using Xunit;

namespace Agent.Api.Tests.FederatedTasks;

/// <summary>Logging in with a key (RFC 7523): the signed assertion, and the token request that carries it instead of a secret.</summary>
public class ClientAssertionTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);

    private static byte[] FromBase64Url(string s)
    {
        var p = s.Replace('-', '+').Replace('_', '/');
        return Convert.FromBase64String(p + new string('=', (4 - p.Length % 4) % 4));
    }

    [Fact]
    public void An_assertion_verifies_with_the_public_key_and_names_the_client()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);

        var jws = ClientAssertion.Create("tre-hospital-a", "http://keycloak/realms/Dare-Control", key, "hospital-a:1", Now);

        var parts = jws.Split('.');
        Assert.True(key.VerifyData(Encoding.ASCII.GetBytes(parts[0] + "." + parts[1]), FromBase64Url(parts[2]), HashAlgorithmName.SHA256));
        var header = JsonNode.Parse(FromBase64Url(parts[0]))!;
        Assert.Equal(("ES256", "hospital-a:1"), (header["alg"]!.GetValue<string>(), header["kid"]!.GetValue<string>()));
        var claims = JsonNode.Parse(FromBase64Url(parts[1]))!;
        Assert.Equal(("tre-hospital-a", "tre-hospital-a", "http://keycloak/realms/Dare-Control"),
            (claims["iss"]!.GetValue<string>(), claims["sub"]!.GetValue<string>(), claims["aud"]!.GetValue<string>()));
        Assert.Equal(60, claims["exp"]!.GetValue<long>() - claims["iat"]!.GetValue<long>());
        Assert.False(string.IsNullOrEmpty(claims["jti"]!.GetValue<string>()));
    }

    /// <summary>Keycloak as the token helper sees it: discovery, then the token endpoint, which records the form it got.</summary>
    private sealed class FakeKeycloak : HttpClientHandler
    {
        public Dictionary<string, string> TokenForm { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/.well-known/openid-configuration"))
                return Json("{\"issuer\":\"http://localhost:8180/realms/Dare-Control\",\"token_endpoint\":\"http://keycloak/realms/Dare-Control/protocol/openid-connect/token\",\"jwks_uri\":\"http://keycloak/realms/Dare-Control/protocol/openid-connect/certs\"}");
            if (request.RequestUri.AbsolutePath.EndsWith("/certs"))
                return Json("{\"keys\":[]}");
            foreach (var pair in (await request.Content!.ReadAsStringAsync(ct)).Split('&'))
            {
                var kv = pair.Split('=', 2);
                TokenForm[WebUtility.UrlDecode(kv[0])] = WebUtility.UrlDecode(kv[1]);
            }
            var payload = Convert.ToBase64String(Encoding.UTF8.GetBytes("{\"realm_access\":{\"roles\":[\"dare-tre-admin\"]}}")).TrimEnd('=').Replace('+', '-').Replace('/', '_');
            return Json($"{{\"access_token\":\"eyJhbGciOiJub25lIn0.{payload}.\",\"token_type\":\"Bearer\",\"expires_in\":300}}");
        }

        private static HttpResponseMessage Json(string body) =>
            new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }

    // A key path that can't be read is a configuration error the operator can read in the log, not an exception when
    // every job or request builds its token helper.
    [Fact]
    public void A_key_file_that_cannot_be_read_gives_no_key()
    {
        var settings = new SubmissionKeyCloakSettings { PrivateKeyPath = "/nowhere/node.pem", KeyId = "hospital-a:1" };

        Assert.Null(settings.LoadClientKey());
    }

    [Fact]
    public async Task A_token_request_with_a_key_sends_an_assertion_and_no_secret()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var keycloak = new FakeKeycloak();

        var (token, error) = await KeycloakCommon.GetTokenForUserGuts("tre-hospital-a", "", "dare-tre-admin", keycloak,
            "http://keycloak/realms/Dare-Control", "tre-hospital-a", "", keycloakDemoMode: true, isServiceAccount: true,
            clientKey: new ClientKey(key, "hospital-a:1"));

        Assert.Equal("", error);
        Assert.False(string.IsNullOrEmpty(token));
        Assert.Equal("urn:ietf:params:oauth:client-assertion-type:jwt-bearer", keycloak.TokenForm["client_assertion_type"]);
        // The audience is Keycloak's issuer, which Keycloak checks, even when the token endpoint is at another (internal) address.
        var claims = JsonNode.Parse(FromBase64Url(keycloak.TokenForm["client_assertion"].Split('.')[1]))!;
        Assert.Equal("http://localhost:8180/realms/Dare-Control", claims["aud"]!.GetValue<string>());
        Assert.False(keycloak.TokenForm.ContainsKey("client_secret"));
    }
}
