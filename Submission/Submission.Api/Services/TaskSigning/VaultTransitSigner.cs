using System.Text;
using Newtonsoft.Json.Linq;
using Serilog;
using Submission.Api.Models;

namespace Submission.Api.Services.TaskSigning
{
    /// <summary>
    /// Signs with Vault's Transit engine over its HTTP API: the private key is created in Vault and never leaves it, and Vault's
    /// audit log records every signature. Logs in by AppRole or with the pod's Kubernetes service account, and keeps the
    /// token until shortly before its lease ends. Tokens and secrets are never logged.
    /// </summary>
    public sealed class VaultTransitSigner : ITaskSigner
    {
        private const string ServiceAccountTokenPath = "/var/run/secrets/kubernetes.io/serviceaccount/token";
        private static readonly TimeSpan RenewBefore = TimeSpan.FromSeconds(30);

        private readonly HttpClient _http;
        private readonly TaskSigningSettings _settings;
        private readonly Func<string> _serviceAccountToken;
        private readonly SemaphoreSlim _login = new(1, 1);
        private string? _token;
        private DateTimeOffset _tokenUntil;

        public VaultTransitSigner(HttpClient http, TaskSigningSettings settings, Func<string>? serviceAccountToken = null)
        {
            _http = http;
            _settings = settings;
            _serviceAccountToken = serviceAccountToken ?? (() => File.ReadAllText(ServiceAccountTokenPath).Trim());
        }

        public async Task<(string Kid, byte[] Signature)?> SignAsync(byte[] signingInput, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(_settings.VaultAddress))
            {
                Log.Error("TaskSigning:VaultAddress is not set: the study's tasks could not be signed");
                return null;
            }

            try
            {
                var token = await TokenAsync(ct);
                if (token is null) return null;
                var answer = await PostAsync($"/v1/{_settings.Mount}/sign/{_settings.KeyName}", new JObject
                {
                    ["input"] = Convert.ToBase64String(signingInput),
                    ["hash_algorithm"] = "sha2-256",
                    ["marshaling_algorithm"] = "jws"
                }, token, ct);
                var signature = (string?)answer?["data"]?["signature"];
                // vault:v<N>:<base64url r‖s>
                var parts = signature?.Split(':');
                if (parts is not { Length: 3 } || parts[0] != "vault" || !parts[1].StartsWith('v')
                    || !int.TryParse(parts[1].AsSpan(1), out var version))
                {
                    Log.Error("Vault's answer to a signing request is not a Transit signature");
                    return null;
                }

                var bytes = FromBase64Url(parts[2]);
                if (bytes is not { Length: 64 })
                {
                    Log.Error("Vault's Transit signature is not an ES256 (r‖s) signature; check the key type is ecdsa-p256");
                    return null;
                }
                return ($"{_settings.KeyName}:{version}", bytes);
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException && !ct.IsCancellationRequested)
            {
                Log.Warning("Vault could not be reached to sign a task: {Error}", ex.Message);
                return null;
            }
        }

        private async Task<string?> TokenAsync(CancellationToken ct)
        {
            if (_token is not null && DateTimeOffset.UtcNow < _tokenUntil) return _token;
            await _login.WaitAsync(ct);
            try
            {
                if (_token is not null && DateTimeOffset.UtcNow < _tokenUntil) return _token;
                var kubernetes = string.Equals(_settings.AuthMethod, "kubernetes", StringComparison.OrdinalIgnoreCase);
                var answer = kubernetes
                    ? await PostAsync("/v1/auth/kubernetes/login", new JObject { ["role"] = _settings.KubernetesRole, ["jwt"] = _serviceAccountToken() }, null, ct)
                    : await PostAsync("/v1/auth/approle/login", new JObject
                    {
                        ["role_id"] = Setting(_settings.RoleId, _settings.RoleIdPath),
                        ["secret_id"] = Setting(_settings.SecretId, _settings.SecretIdPath)
                    }, null, ct);
                var token = (string?)answer?["auth"]?["client_token"];
                if (string.IsNullOrEmpty(token))
                {
                    Log.Error("Vault refused the orchestrator's {Method} login for task signing", kubernetes ? "Kubernetes" : "AppRole");
                    return null;
                }
                var lease = (int?)answer?["auth"]?["lease_duration"] ?? 0;
                _token = token;
                _tokenUntil = DateTimeOffset.UtcNow.AddSeconds(lease) - RenewBefore;
                return token;
            }
            finally
            {
                _login.Release();
            }
        }

        /// <summary>The answer's JSON on 2xx; null (logged with the status only) otherwise.</summary>
        private async Task<JObject?> PostAsync(string path, JObject body, string? token, CancellationToken ct)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(Math.Max(1, _settings.TimeoutSeconds)));
            using var request = new HttpRequestMessage(HttpMethod.Post, _settings.VaultAddress!.TrimEnd('/') + path)
            {
                Content = new StringContent(body.ToString(Newtonsoft.Json.Formatting.None), Encoding.UTF8, "application/json")
            };
            if (token is not null) request.Headers.Add("X-Vault-Token", token);
            using var response = await _http.SendAsync(request, timeout.Token);
            if (!response.IsSuccessStatusCode)
            {
                Log.Error("Vault answered {Status} to {Path}", (int)response.StatusCode, path);
                return null;
            }
            try
            {
                return JObject.Parse(await response.Content.ReadAsStringAsync(timeout.Token));
            }
            catch (Newtonsoft.Json.JsonException)
            {
                Log.Error("Vault's answer to {Path} is not JSON", path);
                return null;
            }
        }

        private static string? Setting(string? value, string? path) =>
            !string.IsNullOrEmpty(value) ? value : path is not null && File.Exists(path) ? File.ReadAllText(path).Trim() : null;

        private static byte[]? FromBase64Url(string s)
        {
            try
            {
                var b64 = s.Replace('-', '+').Replace('_', '/');
                return Convert.FromBase64String(b64.PadRight(b64.Length + (4 - b64.Length % 4) % 4, '='));
            }
            catch (FormatException)
            {
                return null;
            }
        }
    }
}
