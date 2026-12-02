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

        public async Task<string?> CurrentKeyIdAsync(CancellationToken ct)
        {
            if (!Configured()) return null;
            try
            {
                var answer = await AuthorisedAsync(HttpMethod.Get, $"/v1/{_settings.Mount}/keys/{_settings.KeyName}", null, ct);
                var version = (int?)answer?["data"]?["latest_version"];
                if (version is null or < 1)
                {
                    Log.Error("Vault's answer about the signing key has no latest_version");
                    return null;
                }
                return $"{_settings.KeyName}:{version}";
            }
            // A login file (service-account token, role or secret id) that can't be read leaves Vault unusable, as an unreachable Vault does.
            catch (Exception ex) when (ex is HttpRequestException or IOException or UnauthorizedAccessException
                                       || ex is OperationCanceledException && !ct.IsCancellationRequested)
            {
                Log.Warning("Vault could not be reached or logged in to, to sign a task: {Error}", ex.Message);
                return null;
            }
        }

        public async Task<byte[]?> SignAsync(string keyId, byte[] signingInput, CancellationToken ct)
        {
            if (!Configured()) return null;
            var prefix = _settings.KeyName + ":";
            if (!keyId.StartsWith(prefix, StringComparison.Ordinal) || !int.TryParse(keyId.AsSpan(prefix.Length), out var keyVersion))
            {
                Log.Error("The signing key id {KeyId} is not one of this signer's", keyId);
                return null;
            }

            try
            {
                var answer = await AuthorisedAsync(HttpMethod.Post, $"/v1/{_settings.Mount}/sign/{_settings.KeyName}", new JObject
                {
                    ["input"] = Convert.ToBase64String(signingInput),
                    ["key_version"] = keyVersion,
                    ["hash_algorithm"] = "sha2-256",
                    ["marshaling_algorithm"] = "jws"
                }, ct);
                var signature = (string?)answer?["data"]?["signature"];
                // vault:v<N>:<base64url r‖s>
                var parts = signature?.Split(':');
                if (parts is not { Length: 3 } || parts[0] != "vault" || !parts[1].StartsWith('v')
                    || !int.TryParse(parts[1].AsSpan(1), out var version) || version != keyVersion)
                {
                    Log.Error("Vault's answer to a signing request is not a Transit signature by key version {Version}", keyVersion);
                    return null;
                }

                var bytes = FromBase64Url(parts[2]);
                if (bytes is not { Length: 64 })
                {
                    Log.Error("Vault's Transit signature is not an ES256 (r‖s) signature; check the key type is ecdsa-p256");
                    return null;
                }
                return bytes;
            }
            // A login file (service-account token, role or secret id) that can't be read leaves Vault unusable, as an unreachable Vault does.
            catch (Exception ex) when (ex is HttpRequestException or IOException or UnauthorizedAccessException
                                       || ex is OperationCanceledException && !ct.IsCancellationRequested)
            {
                Log.Warning("Vault could not be reached or logged in to, to sign a task: {Error}", ex.Message);
                return null;
            }
        }

        /// <summary>
        /// A call with the cached token. If Vault refuses the token (it restarted, or revoked it), the token is dropped and
        /// the signer logs in once more before giving up, rather than failing until the cached lease ends.
        /// </summary>
        private async Task<JObject?> AuthorisedAsync(HttpMethod method, string path, JObject? body, CancellationToken ct)
        {
            for (var attempt = 0; attempt < 2; attempt++)
            {
                var token = await TokenAsync(ct);
                if (token is null) return null;
                try
                {
                    return await SendAsync(method, path, body, token, ct);
                }
                catch (TokenRefusedException)
                {
                    Log.Warning("Vault refused the signer's token on {Path}; logging in again", path);
                    Interlocked.CompareExchange(ref _token, null, token);
                }
            }
            return null;
        }

        private sealed class TokenRefusedException : Exception;

        private bool Configured()
        {
            if (!string.IsNullOrWhiteSpace(_settings.VaultAddress)) return true;
            Log.Error("TaskSigning:VaultAddress is not set: the study's tasks could not be signed");
            return false;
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
                    ? await SendAsync(HttpMethod.Post, "/v1/auth/kubernetes/login", new JObject { ["role"] = _settings.KubernetesRole, ["jwt"] = _serviceAccountToken() }, null, ct)
                    : await SendAsync(HttpMethod.Post, "/v1/auth/approle/login", new JObject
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
        private async Task<JObject?> SendAsync(HttpMethod method, string path, JObject? body, string? token, CancellationToken ct)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(Math.Max(1, _settings.TimeoutSeconds)));
            using var request = new HttpRequestMessage(method, _settings.VaultAddress!.TrimEnd('/') + path);
            if (body is not null)
                request.Content = new StringContent(body.ToString(Newtonsoft.Json.Formatting.None), Encoding.UTF8, "application/json");
            if (token is not null) request.Headers.Add("X-Vault-Token", token);
            using var response = await _http.SendAsync(request, timeout.Token);
            if (token is not null && response.StatusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden)
                throw new TokenRefusedException();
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
