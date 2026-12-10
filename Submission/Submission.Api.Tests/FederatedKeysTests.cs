using System.Reflection;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using FiveSafesTes.Core.Models;
using FiveSafesTes.Core.Models.FederatedTasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using FiveSafesTes.Core.Models.Settings;
using FiveSafesTes.Core.Models.ViewModels;
using Submission.Api.Services;
using Submission.Api.Controllers;
using Submission.Api.Repositories.DbContexts;
using Submission.Api.Services.Contract;
using Xunit;

namespace Submission.Api.Tests
{
    /// <summary>The hospitals' (and the aggregator's) public keys: registered by an operator, never replaced, served to Keycloak.</summary>
    public class FederatedKeysTests
    {
        private readonly ApplicationDbContext _db;
        private readonly FakeKeycloakAdmin _keycloak = new();

        public FederatedKeysTests()
        {
            _db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
            _db.Tres.Add(new Tre { Id = 1, Name = "hospital-a", AdminUsername = "a", KeycloakClientId = "tre-hospital-a", About = "", FormData = "" });
            _db.SaveChanges();
        }

        private sealed class FakeKeycloakAdmin : IKeycloakAdminService
        {
            public int CacheClears { get; private set; }
            public bool FailClear { get; set; }
            public Task ClearKeysCacheAsync() { CacheClears++; return FailClear ? throw new HttpRequestException("down") : Task.CompletedTask; }
            public Task<(string clientUuid, string clientId)> CreateServiceAccountAsync(string treName) => throw new NotSupportedException();
            public Task<bool> DeleteServiceAccountAsync(string clientUuid) => throw new NotSupportedException();
        }

        private FederatedKeysController Keys() => new(_db, _keycloak)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("preferred_username", "operator-1")], "test"))
                }
            }
        };

        /// <summary>A new P-256 public key as a JWK, and its RFC 7638 thumbprint computed here from the canonical members.</summary>
        private static (JsonObject Jwk, string Fingerprint) NewKey()
        {
            using var ec = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var p = ec.ExportParameters(false);
            var x = Base64Url(p.Q.X!);
            var y = Base64Url(p.Q.Y!);
            var canonical = $"{{\"crv\":\"P-256\",\"kty\":\"EC\",\"x\":\"{x}\",\"y\":\"{y}\"}}";
            return (new JsonObject { ["kty"] = "EC", ["crv"] = "P-256", ["x"] = x, ["y"] = y },
                "SHA256:" + Base64Url(SHA256.HashData(Encoding.UTF8.GetBytes(canonical))));
        }

        private static string Base64Url(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');

        private static void AssertError(IActionResult result, int status, string code)
        {
            var obj = Assert.IsType<ObjectResult>(result);
            Assert.Equal((status, code), (obj.StatusCode!.Value, Assert.IsType<FederatedApiError>(obj.Value).ErrorCode));
        }

        private async Task<string> RegisterAsync(string owner, JsonObject jwk, string fingerprint)
        {
            var ok = Assert.IsType<OkObjectResult>(await Keys().Register(new FederatedKeyRegistration { Owner = owner, Jwk = jwk.ToJsonString(), Fingerprint = fingerprint }));
            return Assert.IsType<FederatedKeyView>(ok.Value).Kid;
        }

        [Fact]
        public async Task Registering_a_key_checks_its_fingerprint_and_numbers_it()
        {
            var (first, firstFp) = NewKey();
            var (second, secondFp) = NewKey();

            Assert.Equal("hospital-a:1", await RegisterAsync("hospital-a", first, firstFp));
            Assert.Equal("hospital-a:2", await RegisterAsync("hospital-a", second, secondFp));
            var (aggregator, aggregatorFp) = NewKey();
            Assert.Equal("aggregator:1", await RegisterAsync("aggregator", aggregator, aggregatorFp));

            // The fingerprint the hospital gave must be this key's; anything else isn't a P-256 public key.
            var (third, _) = NewKey();
            AssertError(await Keys().Register(new FederatedKeyRegistration { Owner = "hospital-a", Jwk = third.ToJsonString(), Fingerprint = firstFp }), 400, "invalid_key");
            var withPrivate = third.DeepClone().AsObject();
            withPrivate["d"] = "AAAA";
            AssertError(await Keys().Register(new FederatedKeyRegistration { Owner = "hospital-a", Jwk = withPrivate.ToJsonString(), Fingerprint = firstFp }), 400, "invalid_key");
            AssertError(await Keys().Register(new FederatedKeyRegistration { Owner = "hospital-a", Jwk = "{\"kty\":\"RSA\",\"n\":\"x\",\"e\":\"AQAB\"}", Fingerprint = firstFp }), 400, "invalid_key");
            AssertError(await Keys().Register(new FederatedKeyRegistration { Owner = "nobody", Jwk = third.ToJsonString(), Fingerprint = firstFp }), 400, "invalid_key");

            // A point that isn't on the curve (a typo in y) is refused, even with its own fingerprint.
            var offCurve = third.DeepClone().AsObject();
            offCurve["y"] = Base64Url(new byte[32]);
            AssertError(await Keys().Register(new FederatedKeyRegistration { Owner = "hospital-a", Jwk = offCurve.ToJsonString(), Fingerprint = FederatedKeys.Thumbprint(offCurve) }), 400, "invalid_key");
            // A key is registered once: a removed key can't come back, and two owners can't share one.
            AssertError(await Keys().Register(new FederatedKeyRegistration { Owner = "aggregator", Jwk = first.ToJsonString(), Fingerprint = firstFp }), 400, "invalid_key");
            // Only the key's own members are kept and handed to Keycloak.
            var extra = third.DeepClone().AsObject();
            extra["key_ops"] = new JsonArray("sign");
            Assert.Equal("hospital-a:3", await RegisterAsync("hospital-a", extra, FederatedKeys.Thumbprint(third)));
            Assert.False(JsonNode.Parse(_db.FederatedKeys.Single(k => k.Kid == "hospital-a:3").PublicJwk)!.AsObject().ContainsKey("key_ops"));

            var entry = Assert.Single(_db.AuditLogs, a => a.LogType == LogType.FederatedKeyRegistered && a.HistoricFormData!.Contains("hospital-a:1"));
            Assert.Equal("operator-1", entry.LoggedInUserName);
            // Each new key clears Keycloak's key cache, so the key logs in at once (Keycloak reloads a client's keys at
            // most every 10 seconds on its own).
            Assert.Equal(4, _keycloak.CacheClears);
        }

        [Fact]
        public async Task A_removed_key_leaves_the_jwks_but_stays_in_the_list()
        {
            var (first, firstFp) = NewKey();
            var (second, secondFp) = NewKey();
            await RegisterAsync("hospital-a", first, firstFp);
            await RegisterAsync("hospital-a", second, secondFp);
            _keycloak.FailClear = true; // the removal stands even when Keycloak doesn't answer

            var removedView = Assert.IsType<FederatedKeyView>(Assert.IsType<OkObjectResult>(await Keys().Remove(new FederatedKeyRemoval { Kid = "hospital-a:1", Reason = "compromised" })).Value);
            // The operator is told Keycloak may still accept the key, so they can clear its cache again.
            Assert.False(removedView.KeycloakCacheCleared);

            Assert.Equal(3, _keycloak.CacheClears);
            var jwks = JsonNode.Parse(Assert.IsType<ContentResult>(await Keys().Jwks("hospital-a")).Content!)!;
            var only = Assert.Single(jwks["keys"]!.AsArray())!;
            Assert.Equal(("hospital-a:2", "ES256", "sig"), (only["kid"]!.GetValue<string>(), only["alg"]!.GetValue<string>(), only["use"]!.GetValue<string>()));
            var all = Assert.IsType<List<FederatedKeyView>>(Assert.IsType<OkObjectResult>(await Keys().List("hospital-a")).Value);
            var removed = all.Single(k => k.Kid == "hospital-a:1");
            Assert.Equal(("operator-1", "compromised", firstFp), (removed.RemovedBy, removed.RemovalReason, removed.Fingerprint));
            Assert.NotNull(removed.RemovedAt);
            Assert.Single(_db.AuditLogs, a => a.LogType == LogType.FederatedKeyRemoved);
            AssertError(await Keys().Remove(new FederatedKeyRemoval { Kid = "hospital-a:2", Reason = "lost" }), 400, "invalid_key");
        }

        [Theory]
        [InlineData(-1, false)]
        [InlineData(0, true)]
        [InlineData(5, true)]
        [InlineData(10, false)]
        public void ValidAt_follows_the_history(int minutes, bool valid)
        {
            var added = new DateTime(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc);
            var key = new FederatedKey { AddedAt = added, RemovedAt = added.AddMinutes(10) };

            Assert.Equal(valid, FederatedKeys.ValidAt(key, added.AddMinutes(minutes)));
        }

        [Fact]
        public async Task A_hospital_onboarding_file_names_its_client_and_holds_no_credential()
        {
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["SubmissionApiUrl"] = "http://submission" }).Build();
            var tres = new TreController(_db, null!, _keycloak, null!, new SubmissionKeyCloakSettings { MetadataAddress = "http://kc/.well-known/openid-configuration" }, configuration)
            {
                ControllerContext = new ControllerContext
                {
                    HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("preferred_username", "a")], "test")) }
                }
            };

            var file = Assert.IsType<FileContentResult>(await tres.DownloadConfig(1));
            var config = JsonNode.Parse(file.FileContents)!.AsObject();
            Assert.Equal("tre-hospital-a", (string?)config["ClientId"]);
            Assert.False(config.ContainsKey("JWT"));

            // A new hospital's Keycloak client logs in with a key from the registry's JWKS, never with a secret.
            var client = KeycloakAdminService.KeyLoginClient("tre-agent-hospital-a", "Hospital A", "http://submission-api:8080/");
            Assert.Equal("client-jwt", client["clientAuthenticatorType"]);
            Assert.Equal(new Dictionary<string, string>
            {
                ["use.jwks.url"] = "true",
                ["jwks.url"] = "http://submission-api:8080/api/FederatedKeys/hospital%20a/jwks",
                ["token.endpoint.auth.signing.alg"] = "ES256"
            }, client["attributes"]);
        }

        // The registry's owner "aggregator" is the aggregator's: a TRE of that name would share its keys and its login.
        [Theory]
        [InlineData("aggregator")]
        [InlineData(" Aggregator ")]
        public async Task A_tre_cannot_be_named_aggregator(string name)
        {
            var tres = new TreController(_db, null!, _keycloak, null!, new SubmissionKeyCloakSettings(), new ConfigurationBuilder().Build());

            var result = await tres.SaveTre(new FormData { FormIoString = Newtonsoft.Json.JsonConvert.SerializeObject(new Tre { Name = name, AdminUsername = "x", About = "y" }) });

            Assert.IsType<BadRequestObjectResult>(result);
            Assert.DoesNotContain(_db.Tres, t => t.Name.Trim().ToLower() == "aggregator");
        }

        [Theory]
        [InlineData(nameof(FederatedKeysController.Register), "dare-control-admin")]
        [InlineData(nameof(FederatedKeysController.Remove), "dare-control-admin")]
        [InlineData(nameof(FederatedKeysController.List), "dare-control-admin,dare-control-auditor")]
        public void Key_routes_need_these_roles(string action, string roles)
        {
            Assert.Equal(roles, typeof(FederatedKeysController).GetMethod(action)!.GetCustomAttribute<AuthorizeAttribute>()!.Roles);
            Assert.NotNull(typeof(FederatedKeysController).GetMethod(nameof(FederatedKeysController.Jwks))!.GetCustomAttribute<AllowAnonymousAttribute>());
        }
    }
}
