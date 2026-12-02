using System.Net;
using System.Text;
using Newtonsoft.Json.Linq;
using Submission.Api.Models;
using Submission.Api.Services.TaskSigning;
using Xunit;

namespace Submission.Api.Tests
{
    public class VaultTransitSignerTests
    {
        private static readonly byte[] Input = Encoding.ASCII.GetBytes("header.payload");
        private static readonly string Signature64 = Convert.ToBase64String(new byte[64]).TrimEnd('=').Replace('+', '-').Replace('/', '_');

        private static TaskSigningSettings Settings(string auth = "approle", string? address = "http://vault:8200") => new()
        {
            VaultAddress = address, AuthMethod = auth, RoleId = "role", SecretId = "secret", KubernetesRole = "orchestrator"
        };

        private static VaultTransitSigner Signer(ScriptedVault vault, TaskSigningSettings? settings = null) =>
            new(new HttpClient(vault), settings ?? Settings(), () => "sa-token");

        private const string Login = "{\"auth\":{\"client_token\":\"t1\",\"lease_duration\":3600}}";

        private static string Key(int latest) => $"{{\"data\":{{\"latest_version\":{latest}}}}}";

        private static string Signed(int version) => $"{{\"data\":{{\"signature\":\"vault:v{version}:{Signature64}\"}}}}";

        [Theory]
        [InlineData(1, "task-signing:1")]
        [InlineData(2, "task-signing:2")]
        public async Task Signs_with_the_current_key_version(int version, string kid)
        {
            var vault = new ScriptedVault((200, Login), (200, Key(version)), (200, Signed(version)));
            var signer = Signer(vault);

            var keyId = await signer.CurrentKeyIdAsync(CancellationToken.None);
            var signature = await signer.SignAsync(keyId!, Input, CancellationToken.None);

            Assert.Equal(kid, keyId);
            Assert.Equal(64, signature!.Length);
            Assert.Equal("/v1/federated-transit/keys/task-signing", vault.Requests[1].Path);
            var sign = vault.Requests[2];
            Assert.Equal(("/v1/federated-transit/sign/task-signing", "t1"), (sign.Path, sign.Token));
            var body = JObject.Parse(sign.Body);
            Assert.Equal(Convert.ToBase64String(Input), (string?)body["input"]);
            Assert.Equal(version, (int?)body["key_version"]);
            Assert.Equal(("sha2-256", "jws"), ((string?)body["hash_algorithm"], (string?)body["marshaling_algorithm"]));
        }

        [Fact]
        public async Task Logs_in_once_and_reuses_the_token()
        {
            var vault = new ScriptedVault((200, Login), (200, Signed(1)), (200, Signed(1)));
            var signer = Signer(vault);

            await signer.SignAsync("task-signing:1", Input, CancellationToken.None);
            await signer.SignAsync("task-signing:1", Input, CancellationToken.None);

            Assert.Equal(["/v1/auth/approle/login", "/v1/federated-transit/sign/task-signing", "/v1/federated-transit/sign/task-signing"],
                vault.Requests.Select(r => r.Path));
            Assert.Equal(("role", "secret"), ((string?)JObject.Parse(vault.Requests[0].Body)["role_id"], (string?)JObject.Parse(vault.Requests[0].Body)["secret_id"]));
        }

        // Vault restarted or revoked the token: the signer logs in again once instead of failing until the cached lease ends.
        [Fact]
        public async Task A_refused_token_is_dropped_and_the_signer_logs_in_again()
        {
            const string secondLogin = "{\"auth\":{\"client_token\":\"t2\",\"lease_duration\":3600}}";
            var vault = new ScriptedVault((200, Login), (200, Signed(1)), (403, "{\"errors\":[\"permission denied\"]}"), (200, secondLogin), (200, Signed(1)));
            var signer = Signer(vault);

            await signer.SignAsync("task-signing:1", Input, CancellationToken.None);
            var signature = await signer.SignAsync("task-signing:1", Input, CancellationToken.None);

            Assert.Equal(64, signature!.Length);
            Assert.Equal(["/v1/auth/approle/login", "/v1/federated-transit/sign/task-signing", "/v1/federated-transit/sign/task-signing",
                "/v1/auth/approle/login", "/v1/federated-transit/sign/task-signing"], vault.Requests.Select(r => r.Path));
            Assert.Equal("t2", vault.Requests[4].Token);
        }

        [Fact]
        public async Task Logs_in_with_the_pods_service_account_on_kubernetes()
        {
            var vault = new ScriptedVault((200, Login), (200, Key(1)));

            await Signer(vault, Settings(auth: "kubernetes")).CurrentKeyIdAsync(CancellationToken.None);

            var login = vault.Requests[0];
            Assert.Equal("/v1/auth/kubernetes/login", login.Path);
            Assert.Equal(("orchestrator", "sa-token"), ((string?)JObject.Parse(login.Body)["role"], (string?)JObject.Parse(login.Body)["jwt"]));
        }

        [Theory]
        [InlineData("login refused")]
        [InlineData("sign fails")]
        [InlineData("not a vault signature")]
        [InlineData("another key version")]
        [InlineData("wrong length")]
        [InlineData("unreachable")]
        [InlineData("not this signer's key")]
        [InlineData("service-account token unreadable")]
        public async Task A_failure_gives_no_signature(string what)
        {
            var vault = what switch
            {
                "login refused" => new ScriptedVault((400, "{\"errors\":[\"invalid role\"]}")),
                "sign fails" => new ScriptedVault((200, Login), (500, "{}")),
                "not a vault signature" => new ScriptedVault((200, Login), (200, "{\"data\":{\"signature\":\"abc\"}}")),
                "another key version" => new ScriptedVault((200, Login), (200, Signed(2))),
                "wrong length" => new ScriptedVault((200, Login), (200, "{\"data\":{\"signature\":\"vault:v1:AAAA\"}}")),
                "not this signer's key" => new ScriptedVault((200, Login)),
                _ => new ScriptedVault(true)
            };

            var keyId = what == "not this signer's key" ? "other-key:1" : "task-signing:1";
            var signer = what == "service-account token unreadable"
                ? new VaultTransitSigner(new HttpClient(vault), Settings(auth: "kubernetes"), () => throw new FileNotFoundException("no token"))
                : Signer(vault);
            Assert.Null(await signer.SignAsync(keyId, Input, CancellationToken.None));
        }

        [Fact]
        public async Task Unconfigured_gives_no_key_and_no_signature_without_a_call()
        {
            var vault = new ScriptedVault((200, Login));
            var signer = Signer(vault, Settings(address: null));

            Assert.Null(await signer.CurrentKeyIdAsync(CancellationToken.None));
            Assert.Null(await signer.SignAsync("task-signing:1", Input, CancellationToken.None));
            Assert.Empty(vault.Requests);
        }

        /// <summary>Answers each request with the next scripted answer; records path, token and body.</summary>
        private sealed class ScriptedVault : HttpMessageHandler
        {
            private readonly Queue<(int Status, string Body)> _answers;
            private readonly bool _unreachable;
            public List<(string Path, string? Token, string Body)> Requests { get; } = new();

            public ScriptedVault(params (int, string)[] answers) => _answers = new Queue<(int, string)>(answers);
            public ScriptedVault(bool unreachable) : this() => _unreachable = unreachable;

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                var token = request.Headers.TryGetValues("X-Vault-Token", out var values) ? values.Single() : null;
                Requests.Add((request.RequestUri!.AbsolutePath, token, request.Content == null ? "" : await request.Content.ReadAsStringAsync(ct)));
                if (_unreachable) throw new HttpRequestException("connection refused");
                var (status, body) = _answers.Dequeue();
                return new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            }
        }
    }
}
