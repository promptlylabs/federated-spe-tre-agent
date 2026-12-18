using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;

namespace Federated.IntegrationTests;

/// <summary>
/// Id is the my-tre part's task ID (null when my-tre is not among the hospitals). VersionId is the study version
/// Enqueue created, or on a 409 study_version_open the version still open.
/// </summary>
public record EnqueueOutcome(int Status, string? Id, string? ErrorCode, string? VersionId = null);
public record TaskView(string State, string? Phase, string? ErrorCode, string? ErrorMessage, string? ResultCiphertextSha256, string? ScanRulesVersion = null);
public record ResultView(byte[] Bytes, string Sha256);
public record HospitalPart(string Tre, string TaskId, string Phase);

/// <summary>
/// A study version as GetStudyVersion returns it: open, canceling or ended, its outcome once decided, and each hospital's
/// phase.
/// </summary>
public record StudyView(int Version, string State, IReadOnlyList<HospitalPart> Hospitals, string? Outcome = null,
    string? OutcomeReason = null, string? OutcomeMessage = null, string? AggregationErrorCode = null, string? PooledResultSha256 = null)
{
    public string PhaseOf(string tre) => Hospitals.Single(h => h.Tre == tre).Phase;
}

/// <summary>The login events Keycloak keeps for the Orchestrator realm, read as the dev stack's master admin (admin/admin).</summary>
public static class KeycloakEvents
{
    /// <summary>The newest events of <paramref name="type"/> (CLIENT_LOGIN, CLIENT_LOGIN_ERROR) for a client, newest first.</summary>
    public static async Task<JsonArray> ForClientAsync(StackSettings s, string clientId, string type)
    {
        using var http = new HttpClient();
        var token = await AdminTokenAsync(http, s);
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(s.Keycloak, $"/admin/realms/Orchestrator/events?client={Uri.EscapeDataString(clientId)}&type={type}&max=20"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var response = await http.SendAsync(request);
        response.EnsureSuccessStatusCode();
        return JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsArray();
    }

    /// <summary>
    /// Sets one attribute of a client in the Orchestrator realm (for example <c>access.token.lifespan</c>) and returns its
    /// previous value; an empty <paramref name="value"/> removes the attribute.
    /// </summary>
    public static async Task<string> SetClientAttributeAsync(StackSettings s, string clientId, string name, string value)
    {
        using var http = new HttpClient();
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await AdminTokenAsync(http, s));
        var clients = JsonNode.Parse(await http.GetStringAsync(
            new Uri(s.Keycloak, $"/admin/realms/Orchestrator/clients?clientId={Uri.EscapeDataString(clientId)}")))!.AsArray();
        var client = clients.Single()!.AsObject();
        var attributes = client["attributes"]?.AsObject() ?? new JsonObject();
        var previous = attributes[name]?.GetValue<string>() ?? "";
        attributes[name] = value;
        client["attributes"] = attributes.DeepClone();
        using var put = await http.PutAsync(new Uri(s.Keycloak, $"/admin/realms/Orchestrator/clients/{client["id"]!.GetValue<string>()}"),
            new StringContent(client.ToJsonString(), Encoding.UTF8, "application/json"));
        put.EnsureSuccessStatusCode();
        return previous;
    }

    private static async Task<string> AdminTokenAsync(HttpClient http, StackSettings s)
    {
        using var tokenResponse = await http.PostAsync(new Uri(s.Keycloak, "/realms/master/protocol/openid-connect/token"),
            new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "password", ["client_id"] = "admin-cli", ["username"] = "admin", ["password"] = "admin"
            }));
        tokenResponse.EnsureSuccessStatusCode();
        return JsonNode.Parse(await tokenResponse.Content.ReadAsStringAsync())!["access_token"]!.GetValue<string>();
    }
}

/// <summary>Addresses and dev logins of the stack in dev/federated (see its README). The host can be overridden.</summary>
public sealed class StackSettings
{
    public string Host { get; } = Environment.GetEnvironmentVariable("FEDERATED_STACK_HOST") is { Length: > 0 } h ? h : "localhost";
    public Uri Submission => new($"http://{Host}:5034");
    public Uri Agent => new($"http://{Host}:5269");
    public Uri Egress => new($"http://{Host}:5279");
    public Uri Keycloak => new($"http://{Host}:8180");
    public string RustFs => $"http://{Host}:9000";
    public string ResultsStore => $"http://{Host}:9100";
    public const string Tre = "my-tre";

    /// <summary>A second registered TRE with no Agent: its parts stay queued until they are cancelled.</summary>
    public const string OtherTre = "other-tre";

    /// <summary>A study with both hospitals. other-tre has no Agent on this stack, so its part stays queued.</summary>
    public const string BothHospitals = $"{Tre}|{OtherTre}";

    /// <summary>The fake DAAMS's active permit (dev/federated/fake-daams/permits.json).</summary>
    public const string ActivePermit = "PERMIT-DEV-ACTIVE";
    public static readonly string Image = DevRunnerImage.Name;
}

/// <summary>Fetches a password-grant token from the dev Keycloak, and reuses it until shortly before it expires.</summary>
internal sealed class TokenSource(HttpClient http, Uri keycloak, string realm, string client, string secret, string user, string password)
{
    private string? cached;
    private DateTime renewAt;

    public async Task<string> GetAsync()
    {
        if (cached != null && DateTime.UtcNow < renewAt) return cached;
        using var response = await http.PostAsync(new Uri(keycloak, $"/realms/{realm}/protocol/openid-connect/token"),
            new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "password", ["client_id"] = client, ["client_secret"] = secret,
                ["username"] = user, ["password"] = password
            }));
        response.EnsureSuccessStatusCode();
        var json = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
        var lifetime = json["expires_in"]?.GetValue<int>() ?? 60;
        renewAt = DateTime.UtcNow.AddSeconds(Math.Max(0, lifetime - 30));
        return cached = json["access_token"]!.GetValue<string>();
    }
}

/// <summary>
/// Fetches a client-credentials token, and reuses it until shortly before it expires. The client logs in with a secret
/// (DAAMS) or, as a hospital's Agent does, with its own key: an RFC 7523 client assertion signed ES256 (no secret).
/// </summary>
internal sealed class ClientTokenSource
{
    private readonly HttpClient http;
    private readonly Uri keycloak;
    private readonly string realm;
    private readonly string client;
    private readonly string? secret;
    private readonly Func<ECDsa>? key;
    private readonly string? kid;
    private string? cached;
    private DateTime renewAt;

    public ClientTokenSource(HttpClient http, Uri keycloak, string realm, string client, string secret)
        => (this.http, this.keycloak, this.realm, this.client, this.secret) = (http, keycloak, realm, client, secret);

    /// <summary><paramref name="key"/> is read when a token is first needed (the stack writes the key file).</summary>
    public ClientTokenSource(HttpClient http, Uri keycloak, string realm, string client, Func<ECDsa> key, string kid)
        => (this.http, this.keycloak, this.realm, this.client, this.key, this.kid) = (http, keycloak, realm, client, key, kid);

    public async Task<string> GetAsync()
    {
        if (cached != null && DateTime.UtcNow < renewAt) return cached;
        using var response = await RequestAsync();
        response.EnsureSuccessStatusCode();
        var json = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
        var lifetime = json["expires_in"]?.GetValue<int>() ?? 60;
        renewAt = DateTime.UtcNow.AddSeconds(Math.Max(0, lifetime - 30));
        return cached = json["access_token"]!.GetValue<string>();
    }

    /// <summary>One token request, never cached: Keycloak's answer as it is.</summary>
    public async Task<HttpResponseMessage> RequestAsync()
    {
        var form = new Dictionary<string, string> { ["grant_type"] = "client_credentials", ["client_id"] = client };
        if (key != null)
        {
            using var signer = key();
            form["client_assertion_type"] = "urn:ietf:params:oauth:client-assertion-type:jwt-bearer";
            form["client_assertion"] = Assertion(signer, kid!, client, await IssuerAsync());
        }
        else
        {
            form["client_secret"] = secret!;
        }

        return await http.PostAsync(new Uri(keycloak, $"/realms/{realm}/protocol/openid-connect/token"), new FormUrlEncodedContent(form));
    }

    /// <summary>Keycloak's issuer, the assertion's audience; it may differ from the address used here.</summary>
    private async Task<string> IssuerAsync()
    {
        var discovery = JsonNode.Parse(await http.GetStringAsync(new Uri(keycloak, $"/realms/{realm}/.well-known/openid-configuration")))!;
        return discovery["issuer"]!.GetValue<string>();
    }

    private static string Assertion(ECDsa signer, string kid, string client, string audience)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var header = new JsonObject { ["alg"] = "ES256", ["typ"] = "JWT", ["kid"] = kid };
        var payload = new JsonObject
        {
            ["iss"] = client, ["sub"] = client, ["aud"] = audience, ["jti"] = Guid.NewGuid().ToString("N"), ["iat"] = now, ["exp"] = now + 60
        };
        var input = $"{Base64Url(Encoding.UTF8.GetBytes(header.ToJsonString()))}.{Base64Url(Encoding.UTF8.GetBytes(payload.ToJsonString()))}";
        return $"{input}.{Base64Url(signer.SignData(Encoding.ASCII.GetBytes(input), HashAlgorithmName.SHA256))}";
    }

    internal static string Base64Url(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}

/// <summary>other-tre's login key: the stack makes it and registers it as other-tre:1, and copies it to dev/federated/.keys.</summary>
public static class NodeKeys
{
    public const string OtherTreKid = "other-tre:1";

    public static ECDsa OtherTre()
    {
        var key = ECDsa.Create();
        key.ImportFromPem(File.ReadAllText(Crypt4gh.RepoFile("dev/federated/.keys/other-tre.pem")));
        return key;
    }

    /// <summary>A compact JWS (ES256) over <paramref name="claims"/>, as a node signs its release.</summary>
    public static string Sign(JsonObject claims, ECDsa key, string kid)
    {
        var header = new JsonObject { ["alg"] = "ES256", ["typ"] = "JWT", ["kid"] = kid };
        var input = $"{ClientTokenSource.Base64Url(Encoding.UTF8.GetBytes(header.ToJsonString()))}.{ClientTokenSource.Base64Url(Encoding.UTF8.GetBytes(claims.ToJsonString()))}";
        return $"{input}.{ClientTokenSource.Base64Url(key.SignData(Encoding.ASCII.GetBytes(input), HashAlgorithmName.SHA256))}";
    }

    /// <summary>A public key as a JWK and its RFC 7638 fingerprint, as the registry takes them.</summary>
    public static (JsonObject Jwk, string Fingerprint) PublicJwk(ECDsa key)
    {
        var q = key.ExportParameters(false).Q;
        var (x, y) = (ClientTokenSource.Base64Url(q.X!), ClientTokenSource.Base64Url(q.Y!));
        var canonical = $"{{\"crv\":\"P-256\",\"kty\":\"EC\",\"x\":\"{x}\",\"y\":\"{y}\"}}";
        return (new JsonObject { ["kty"] = "EC", ["crv"] = "P-256", ["x"] = x, ["y"] = y },
            "SHA256:" + ClientTokenSource.Base64Url(SHA256.HashData(Encoding.UTF8.GetBytes(canonical))));
    }
}

/// <summary>
/// Stands in for other-tre's Agent, which this stack doesn't run: picks its part up and releases a
/// result chosen by the test, as an Agent does after the hospital's reviewer approved it. Lets a study pool two hospitals.
/// </summary>
public sealed class OtherTreAgent
{
    private readonly HttpClient http;
    private readonly StackSettings settings;
    private readonly ClientTokenSource token;

    internal OtherTreAgent(HttpClient http, StackSettings s)
    {
        this.http = http;
        settings = s;
        token = new ClientTokenSource(http, s.Keycloak, "Orchestrator", "tre-other-tre", NodeKeys.OtherTre, NodeKeys.OtherTreKid);
    }

    /// <summary>A fresh token request as other-tre's client, with <paramref name="key"/> or with a client secret.</summary>
    public Task<HttpResponseMessage> LoginAsync(ECDsa key, string kid) =>
        new ClientTokenSource(http, settings.Keycloak, "Orchestrator", "tre-other-tre", () => Copy(key), kid).RequestAsync();

    public Task<HttpResponseMessage> LoginAsync(string secret) =>
        new ClientTokenSource(http, settings.Keycloak, "Orchestrator", "tre-other-tre", secret).RequestAsync();

    /// <summary>The status of other-tre's poll for its tasks (read only), with the token from its own key.</summary>
    public async Task<int> PollStatusAsync() => await PollStatusAsync(await token.GetAsync());

    /// <summary>The status of other-tre's poll for its tasks (read only), with <paramref name="accessToken"/>.</summary>
    public async Task<int> PollStatusAsync(string accessToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(settings.Submission, "/api/FederatedTask/GetPendingTasksForTre"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        using var response = await http.SendAsync(request);
        return (int)response.StatusCode;
    }

    /// <summary>A new access token from other-tre's own key, never cached.</summary>
    public async Task<string> NewTokenAsync()
    {
        using var response = await new ClientTokenSource(http, settings.Keycloak, "Orchestrator", "tre-other-tre", NodeKeys.OtherTre, NodeKeys.OtherTreKid).RequestAsync();
        response.EnsureSuccessStatusCode();
        return JsonNode.Parse(await response.Content.ReadAsStringAsync())!["access_token"]!.GetValue<string>();
    }

    private static ECDsa Copy(ECDsa key)
    {
        var copy = ECDsa.Create();
        copy.ImportParameters(key.ExportParameters(true));
        return copy;
    }

    /// <summary>
    /// Releases other-tre's result as its Agent would: its part moves through running and waiting for review, then the result
    /// is reported COMPLETE, encrypted with crypt4gh to the aggregator's public key (the stack copies it to
    /// dev/federated/.keys), or to <paramref name="publicKey"/>, with the hash of the plaintext, signed with other-tre's key.
    /// </summary>
    public async Task ReleaseAsync(string taskId, string studyId, JsonObject value, JsonObject? acro = null, string? publicKey = null)
    {
        await ProgressAsync(taskId);
        using var key = NodeKeys.OtherTre();
        var (status, errorCode) = await ReportReleaseAsync(taskId, studyId, value, key, NodeKeys.OtherTreKid, acro, publicKey);
        if (status != 200) throw new InvalidOperationException($"other-tre's release was refused: {status} {errorCode}");
    }

    /// <summary>Moves other-tre's part through running and waiting for review.</summary>
    public async Task ProgressAsync(string taskId)
    {
        foreach (var phase in new[] { "running", "waiting_for_output_approval" })
        {
            using var progress = await SendAsync(HttpMethod.Post, "/api/FederatedTask/ReportProgress",
                new StringContent(new JsonObject { ["task_id"] = taskId, ["phase"] = phase }.ToJsonString(), Encoding.UTF8, "application/json"));
            progress.EnsureSuccessStatusCode();
        }
    }

    /// <summary>The hash of the file other-tre last released and its signature, as the hospital keeps them.</summary>
    public (string CiphertextSha256, string Signature)? LastRelease { get; private set; }

    /// <summary>Reports other-tre's result COMPLETE, signed with <paramref name="key"/> as <paramref name="kid"/>; Submission's status and error code.</summary>
    public async Task<(int Status, string? ErrorCode)> ReportReleaseAsync(string taskId, string studyId, JsonObject value, ECDsa key, string kid,
        JsonObject? acro = null, string? publicKey = null)
    {
        var document = new JsonObject
        {
            ["schemaVersion"] = 1, ["taskId"] = taskId, ["tre"] = StackSettings.OtherTre, ["studyId"] = studyId,
            ["operation"] = "run-analysis", ["dataset"] = "cohort_2024", ["datasetSha256"] = new string('a', 64),
            ["completedAt"] = DateTimeOffset.UtcNow.ToString("O"),
            ["result"] = new JsonObject { ["kind"] = "analysis", ["n"] = value["n"]!.GetValue<int>(), ["value"] = value.DeepClone() }
        };
        if (acro != null)
        {
            document["result"]!["acro"] = acro.DeepClone();
        }
        var plain = Encoding.UTF8.GetBytes(document.ToJsonString());
        var resultSha = Convert.ToHexStringLower(SHA256.HashData(plain));
        var datasetSha = document["datasetSha256"]!.GetValue<string>();
        var ciphertext = await Crypt4gh.EncryptAsync(plain, publicKey ?? Crypt4gh.AggregatorPublicKey);
        // Signed over the hashes it sends, as a hospital's Agent signs a release (docs/node-contract.md).
        var statement = new JsonObject
        {
            ["task_id"] = taskId.ToLowerInvariant(), ["tre"] = StackSettings.OtherTre, ["ciphertext_sha256"] = Convert.ToHexStringLower(SHA256.HashData(ciphertext)),
            ["dataset_sha256"] = datasetSha, ["iat"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
        };
        var signature = NodeKeys.Sign(statement, key, kid);
        using var form = new MultipartFormDataContent
        {
            { new StringContent(taskId), "TaskId" },
            { new StringContent("COMPLETE"), "State" },
            { new StringContent(resultSha), "ResultSha256" },
            { new StringContent(datasetSha), "DatasetSha256" },
            { new StringContent(signature), "Signature" },
            { new ByteArrayContent(ciphertext), "result", "result.c4gh" }
        };
        using var report = await SendAsync(HttpMethod.Post, "/api/FederatedTask/ReportResult", form);
        var body = await report.Content.ReadAsStringAsync();
        var errorCode = report.IsSuccessStatusCode ? null : JsonNode.Parse(body)?["error_code"]?.GetValue<string>();
        if (report.IsSuccessStatusCode) LastRelease = (statement["ciphertext_sha256"]!.GetValue<string>(), signature);
        return ((int)report.StatusCode, errorCode);
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, HttpContent content)
    {
        using var request = new HttpRequestMessage(method, new Uri(settings.Submission, path)) { Content = content };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await token.GetAsync());
        return await http.SendAsync(request);
    }
}

/// <summary>
/// The crypt4gh CLI, for the tests that stand in for a hospital. Installed in the test container;
/// the stack copies the aggregator's public key to dev/federated/.keys.
/// </summary>
public static class Crypt4gh
{
    public static string AggregatorPublicKey => RepoFile("dev/federated/.keys/aggregator.pub");

    internal static string RepoFile(string relative)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
        {
            var path = Path.Combine(dir.FullName, relative);
            if (File.Exists(path)) return path;
        }

        throw new FileNotFoundException($"{relative} not found: start the stack (it writes the aggregator's public key there)");
    }

    public static async Task<byte[]> EncryptAsync(byte[] plain, string publicKey)
    {
        var (code, output) = await RunAsync(["encrypt", "--recipient_pk", publicKey], plain);
        if (code != 0) throw new InvalidOperationException("crypt4gh encrypt failed: is the crypt4gh CLI installed in the test container?");
        return output;
    }

    /// <summary>A throwaway key pair, without a passphrase; returns the public key's path.</summary>
    public static async Task<string> OtherPublicKeyAsync()
    {
        var dir = Directory.CreateTempSubdirectory("c4gh-other").FullName;
        var start = new System.Diagnostics.ProcessStartInfo("crypt4gh-keygen") { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in new[] { "-f", "--nocrypt", "--sk", Path.Combine(dir, "other.sec"), "--pk", Path.Combine(dir, "other.pub") }) start.ArgumentList.Add(a);
        using var p = System.Diagnostics.Process.Start(start)!;
        await p.WaitForExitAsync();
        return Path.Combine(dir, "other.pub");
    }

    private static async Task<(int, byte[])> RunAsync(string[] args, byte[] input)
    {
        var start = new System.Diagnostics.ProcessStartInfo("crypt4gh")
        {
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false
        };
        foreach (var a in args) start.ArgumentList.Add(a);
        using var p = System.Diagnostics.Process.Start(start)!;
        using var output = new MemoryStream();
        var copy = p.StandardOutput.BaseStream.CopyToAsync(output);
        var error = p.StandardError.ReadToEndAsync();
        await p.StandardInput.BaseStream.WriteAsync(input);
        p.StandardInput.Close();
        await Task.WhenAll(copy, error);
        await p.WaitForExitAsync();
        return (p.ExitCode, output.ToArray());
    }
}

/// <summary>The orchestrator side: queues tasks and reads their state and stored result.</summary>
public sealed class SubmissionClient
{
    private readonly HttpClient http;
    private readonly Uri baseUri;
    private readonly Func<Task<string>> token;

    private readonly Uri keycloak;

    /// <summary>As the orchestrator admin (orchestrator-admin).</summary>
    internal SubmissionClient(HttpClient http, StackSettings s)
    {
        this.http = http;
        keycloak = s.Keycloak;
        baseUri = s.Submission;
        token = new TokenSource(http, s.Keycloak, "Orchestrator", "Orchestrator-API", "dev-orchestrator-api-secret", "orchestrator-admin", "OrchestratorAdmin1!").GetAsync;
    }

    /// <summary>As a submitter: a client of the Orchestrator realm with the submitter role (client credentials), as DAAMS logs in.</summary>
    internal SubmissionClient(HttpClient http, StackSettings s, string client, string secret)
    {
        this.http = http;
        keycloak = s.Keycloak;
        baseUri = s.Submission;
        token = new ClientTokenSource(http, s.Keycloak, "Orchestrator", client, secret).GetAsync;
    }

    /// <summary>
    /// Queues a code task that runs <paramref name="code"/> on the dataset, in the approved runner image, for my-tre and
    /// a new study by default.
    /// </summary>
    public Task<EnqueueOutcome> EnqueueCodeAsync(string dataset, string code, string? image = null, string? sites = null, string? studyId = null) =>
        EnqueueBodyAsync(CodeTask(dataset, code, image ?? StackSettings.Image, sites, studyId));

    /// <summary>
    /// A new study ID by default, so no test waits for another test's open version. The permit is one the fake DAAMS knows
    /// (dev/federated/fake-daams/permits.json), active by default.
    /// </summary>
    public static JsonObject FederationTags(string? sites = null, string? studyId = null, string permitId = StackSettings.ActivePermit) =>
        new()
        {
            ["fed.sites"] = sites ?? StackSettings.BothHospitals, ["fed.study_id"] = studyId ?? $"study-{Guid.NewGuid():N}",
            ["fed.permit_id"] = permitId, ["fed.requested_by"] = "researcher"
        };

    /// <summary>The lowercase hex SHA-256 of the code's UTF-8 bytes, as the tag fed.code_sha256 must hold.</summary>
    public static string CodeSha256(string code) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(code)));

    public static string CodeSha256Bytes(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    /// <summary>
    /// A code task in the shape FederatedTesProfile.BuildCodeTask builds (see docs/federated-tasks.md, "Code tasks"):
    /// the exact run-analysis command, the code inline, the dataset, the result:// output and the fed.* tags.
    /// </summary>
    public static JsonObject CodeTask(string dataset, string code, string? image = null, string? sites = null, string? studyId = null)
    {
        var tags = FederationTags(sites, studyId);
        tags["fed.code_sha256"] = CodeSha256(code);
        return new JsonObject
        {
            ["executors"] = new JsonArray(new JsonObject
            {
                ["image"] = image ?? StackSettings.Image,
                ["command"] = new JsonArray("run-analysis", "/code/analysis.py", $"/data/{dataset}", "/outputs/result.json")
            }),
            ["inputs"] = new JsonArray(
                new JsonObject { ["path"] = "/code/analysis.py", ["type"] = "FILE", ["content"] = code },
                new JsonObject { ["url"] = $"dataset://{dataset}", ["path"] = $"/data/{dataset}", ["type"] = "DIRECTORY" }),
            ["outputs"] = new JsonArray(new JsonObject { ["path"] = "/outputs/result.json", ["url"] = "result://", ["type"] = "FILE" }),
            ["tags"] = tags
        };
    }

    /// <summary>
    /// A code task that lists each hospital's own dataset (docs/federated-tasks.md, "The task DAAMS submits"): one dataset
    /// input per hospital, named by the hospital, and the command naming /data.
    /// </summary>
    public static JsonObject PerHospitalCodeTask(string code, params (string Site, string Dataset)[] datasets)
    {
        var task = CodeTask(datasets[0].Dataset, code, sites: string.Join('|', datasets.Select(d => d.Site)));
        task["executors"]![0]!["command"] = new JsonArray("run-analysis", "/code/analysis.py", "/data", "/outputs/result.json");
        var inputs = new JsonArray(new JsonObject { ["path"] = "/code/analysis.py", ["type"] = "FILE", ["content"] = code });
        foreach (var (site, dataset) in datasets)
            inputs.Add(new JsonObject { ["name"] = site, ["url"] = $"dataset://{dataset}", ["path"] = $"/data/{dataset}", ["type"] = "DIRECTORY" });
        task["inputs"] = inputs;
        return task;
    }

    /// <summary>Posts any task body as it is, for the tasks Submission must refuse. On a 200, reads my-tre's part from the version.</summary>
    public async Task<EnqueueOutcome> EnqueueBodyAsync(JsonObject body)
    {
        using var response = await SendAsync(HttpMethod.Post, "/api/FederatedTask/Enqueue",
            new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"));
        var json = TryParse(await response.Content.ReadAsStringAsync());
        if (!response.IsSuccessStatusCode)
            return new EnqueueOutcome((int)response.StatusCode, null, json?["error_code"]?.GetValue<string>(), json?["version_id"]?.GetValue<string>());
        var versionId = json!["id"]!.GetValue<string>();
        var study = await GetStudyVersionAsync(versionId);
        var mine = study.Hospitals.SingleOrDefault(h => h.Tre == StackSettings.Tre);
        return new EnqueueOutcome((int)response.StatusCode, mine?.TaskId, null, versionId);
    }

    public async Task<StudyView> GetStudyVersionAsync(string versionId)
    {
        using var response = await SendAsync(HttpMethod.Get, $"/api/FederatedTask/GetStudyVersion?id={versionId}");
        response.EnsureSuccessStatusCode();
        var view = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
        return new StudyView(view["version"]!.GetValue<int>(), view["state"]!.GetValue<string>(),
            view["hospitals"]!.AsArray()
                .Select(h => new HospitalPart(h!["tre"]!.GetValue<string>(), h["task_id"]!.GetValue<string>(), h["phase"]!.GetValue<string>()))
                .ToList(),
            view["outcome"]?.GetValue<string>(), view["outcome_reason"]?.GetValue<string>(), view["outcome_message"]?.GetValue<string>(),
            view["aggregation_error_code"]?.GetValue<string>(), view["result_sha256"]?.GetValue<string>());
    }

    /// <summary>Null for an empty or non-JSON body (a 401, or a server error page), so the status code is still reported.</summary>
    internal static JsonNode? TryParse(string body)
    {
        try { return JsonNode.Parse(body); }
        catch (JsonException) { return null; }
    }

    public async Task<TaskView> GetTaskAsync(string id)
    {
        using var response = await SendAsync(HttpMethod.Get, $"/api/FederatedTask/GetTask?id={id}");
        response.EnsureSuccessStatusCode();
        var task = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
        var meta = task["logs"]?.AsArray().FirstOrDefault()?["metadata"];
        string? Meta(string key) => meta?[key]?.GetValue<string>();
        return new TaskView(task["state"]!.GetValue<string>(), Meta("phase"), Meta("error_code"), Meta("error_message"), Meta("result_ciphertext_sha256"),
            Meta("scan_rules_version"));
    }

    /// <summary>The pooled result through GetStudyResult (hash checked by Submission), with the status code.</summary>
    public async Task<(int Status, byte[]? Bytes)> GetStudyResultAsync(string versionId)
    {
        using var response = await SendAsync(HttpMethod.Get, $"/api/FederatedTask/GetStudyResult?id={versionId}");
        return ((int)response.StatusCode, response.IsSuccessStatusCode ? await response.Content.ReadAsByteArrayAsync() : null);
    }

    /// <summary>The study version's audit trail, as GetStudyAudit returns it.</summary>
    public async Task<JsonNode> GetStudyAuditAsync(string versionId)
    {
        using var response = await SendAsync(HttpMethod.Get, $"/api/FederatedTask/GetStudyAudit?id={versionId}");
        response.EnsureSuccessStatusCode();
        return JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
    }

    /// <summary>Cancels a study version as an orchestrator admin. Returns the HTTP status and the version's state after it.</summary>
    public async Task<(int Status, string? State)> CancelAsync(string versionId)
    {
        using var response = await SendAsync(HttpMethod.Post, $"/api/FederatedTask/Cancel?id={versionId}");
        var json = TryParse(await response.Content.ReadAsStringAsync());
        return ((int)response.StatusCode, json?["state"]?.GetValue<string>());
    }

    /// <summary>The stored result, or null when Submission has none for the task.</summary>
    public async Task<ResultView?> GetResultAsync(string id)
    {
        using var response = await SendAsync(HttpMethod.Get, $"/api/FederatedTask/GetTaskResult?id={id}");
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        var bytes = await response.Content.ReadAsByteArrayAsync();
        return new ResultView(bytes, Convert.ToHexStringLower(SHA256.HashData(bytes)));
    }

    internal async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, HttpContent? content = null)
    {
        var request = new HttpRequestMessage(method, new Uri(baseUri, path)) { Content = content };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await token());
        return await http.SendAsync(request);
    }

    /// <summary>Registers <paramref name="key"/>'s public key for <paramref name="owner"/>, as an operator does; returns its kid.</summary>
    public async Task<string> RegisterKeyAsync(string owner, ECDsa key, DateTime? expiresAt = null)
    {
        var (jwk, fingerprint) = NodeKeys.PublicJwk(key);
        var body = new JsonObject { ["owner"] = owner, ["jwk"] = jwk.ToJsonString(), ["fingerprint"] = fingerprint };
        if (expiresAt is { } at) body["expires_at"] = at.ToUniversalTime().ToString("O");
        using var response = await SendAsync(HttpMethod.Post, "/api/FederatedKeys/Register", new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"));
        response.EnsureSuccessStatusCode();
        return JsonNode.Parse(await response.Content.ReadAsStringAsync())!["kid"]!.GetValue<string>();
    }

    public async Task RemoveKeyAsync(string kid, string reason)
    {
        var body = new JsonObject { ["kid"] = kid, ["reason"] = reason };
        using var response = await SendAsync(HttpMethod.Post, "/api/FederatedKeys/Remove", new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"));
        response.EnsureSuccessStatusCode();
    }

    /// <summary>The status of a GET on the TES routes as another user of the Orchestrator realm (password grant).</summary>
    public async Task<int> TesStatusAsAsync(string user, string password, string path)
    {
        var other = new TokenSource(http, keycloak, "Orchestrator", "Orchestrator-API", "dev-orchestrator-api-secret", user, password);
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(baseUri, path));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await other.GetAsync());
        using var response = await http.SendAsync(request);
        return (int)response.StatusCode;
    }

    /// <summary>A call to the standard TES routes (/v1/...), as DAAMS makes it; <paramref name="anonymous"/> sends no token.</summary>
    public async Task<(int Status, JsonNode? Body)> TesAsync(HttpMethod method, string path, JsonObject? body = null, bool anonymous = false)
    {
        using var request = new HttpRequestMessage(method, new Uri(baseUri, path))
        {
            Content = body == null ? null : new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json")
        };
        if (!anonymous)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await token());
        }

        using var response = await http.SendAsync(request);
        return ((int)response.StatusCode, TryParse(await response.Content.ReadAsStringAsync()));
    }
}

/// <summary>The hospital reviewer in the Data Egress app (user reviewer).</summary>
public sealed class EgressClient
{
    private readonly HttpClient http;
    private readonly Uri baseUri;
    private readonly TokenSource token;

    internal EgressClient(HttpClient http, StackSettings s)
    {
        this.http = http;
        baseUri = s.Egress;
        token = new TokenSource(http, s.Keycloak, "Data-Egress", "Data-Egress-API", "dev-data-egress-api-secret", "reviewer", "Reviewer1!");
    }

    /// <summary>The id of the task's undecided review request, once the Agent has registered it.</summary>
    public async Task<int> WaitForRowAsync(string taskId, TimeSpan timeout)
    {
        var until = DateTime.UtcNow + timeout;
        while (true)
        {
            using var response = await SendAsync(HttpMethod.Get, "/api/DataEgress/GetAllEgresses?unprocessedonly=true");
            response.EnsureSuccessStatusCode();
            var row = JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsArray()
                .FirstOrDefault(r => r?["submissionId"]?.GetValue<string>() == taskId);
            if (row != null) return row["id"]!.GetValue<int>();
            if (DateTime.UtcNow > until) throw new TimeoutException($"task {taskId}: no review request in the Egress app after {timeout}");
            await Task.Delay(TimeSpan.FromSeconds(2));
        }
    }

    /// <summary>True while the task's review request is still waiting for a reviewer in the Egress app.</summary>
    public async Task<bool> HasOpenRequestAsync(string taskId)
    {
        using var response = await SendAsync(HttpMethod.Get, "/api/DataEgress/GetAllEgresses?unprocessedonly=true");
        response.EnsureSuccessStatusCode();
        return JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsArray()
            .Any(r => r?["submissionId"]?.GetValue<string>() == taskId);
    }

    /// <summary>The study the Agent registered with the task's review request, as the Egress app stores it.</summary>
    public async Task<JsonNode> GetStudyAsync(string taskId)
    {
        var row = await WaitForRowAsync(taskId, TimeSpan.FromSeconds(60));
        using var get = await SendAsync(HttpMethod.Get, $"/api/DataEgress/GetEgress?id={row}");
        get.EnsureSuccessStatusCode();
        return JsonNode.Parse(await get.Content.ReadAsStringAsync())!["study"]!;
    }

    /// <summary>Decides every file of the task's review request and completes it, as the Egress UI does.</summary>
    public async Task DecideAsync(string taskId, bool approve, string? reason)
    {
        var row = await WaitForRowAsync(taskId, TimeSpan.FromSeconds(60));
        using var get = await SendAsync(HttpMethod.Get, $"/api/DataEgress/GetEgress?id={row}");
        get.EnsureSuccessStatusCode();
        var egress = JsonNode.Parse(await get.Content.ReadAsStringAsync())!;
        foreach (var file in egress["files"]!.AsArray()) file!["status"] = approve ? 1 : 2;
        egress["decisionReason"] = reason;
        using var post = await SendAsync(HttpMethod.Post, "/api/DataEgress/CompleteEgress",
            new StringContent(egress.ToJsonString(), Encoding.UTF8, "application/json"));
        if (!post.IsSuccessStatusCode)
            throw new InvalidOperationException($"CompleteEgress for task {taskId}: HTTP {(int)post.StatusCode} {await post.Content.ReadAsStringAsync()}");
    }

    internal async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, HttpContent? content = null)
    {
        var request = new HttpRequestMessage(method, new Uri(baseUri, path)) { Content = content };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await token.GetAsync());
        return await http.SendAsync(request);
    }
}

/// <summary>Runs the Agent's federated poll now (Hangfire "Trigger now"), instead of waiting up to a minute.</summary>
public sealed class AgentPoll
{
    private const string JobName = "Run Federated Tasks";
    private static readonly Regex CsrfToken = new("<meta name=\"csrf-token\" content=\"([^\"]+)\"", RegexOptions.Compiled);
    private readonly Uri agent;
    private readonly TimeSpan timeout;

    internal AgentPoll(StackSettings s) : this(s.Agent, TimeSpan.FromSeconds(15)) { }

    internal AgentPoll(Uri agent, TimeSpan timeout)
    {
        this.agent = agent;
        this.timeout = timeout;
    }

    /// <summary>Best effort: false when the dashboard did not accept the trigger (the minute poll still runs).</summary>
    public async Task<bool> TriggerAsync()
    {
        try
        {
            using var handler = new HttpClientHandler { CookieContainer = new CookieContainer() };
            using var http = new HttpClient(handler) { BaseAddress = agent, Timeout = timeout };
            http.DefaultRequestHeaders.Authorization =
                new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes("admin:password")));
            var page = await http.GetStringAsync("/hangfire/recurring");
            var csrf = CsrfToken.Match(page);
            if (!csrf.Success) return false;
            using var request = new HttpRequestMessage(HttpMethod.Post, "/hangfire/recurring/trigger")
            {
                Content = new FormUrlEncodedContent(new[] { new KeyValuePair<string, string>("jobs[]", JobName) })
            };
            request.Headers.Add("RequestVerificationToken", WebUtility.HtmlDecode(csrf.Groups[1].Value));
            using var response = await http.SendAsync(request);
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
        {
            // Unreachable or too slow (HttpClient's timeout throws TaskCanceledException): the minute poll still runs.
            return false;
        }
    }
}

/// <summary>The TRE's RustFS: test datasets, and the saved results the Agent reviews.</summary>
public sealed class TreStorage : IDisposable
{
    private const string Datasets = "federated-datasets";
    private const string Outputs = "federated-outputs";
    private readonly AmazonS3Client s3;

    internal TreStorage(StackSettings s) =>
        s3 = new AmazonS3Client(new BasicAWSCredentials("rustfsadmin", "rustfsadmin123"),
            new AmazonS3Config { ServiceURL = s.RustFs, ForcePathStyle = true, AuthenticationRegion = "us-east-1" });

    public Task ListDatasetsAsync() => s3.ListObjectsV2Async(new ListObjectsV2Request { BucketName = Datasets, MaxKeys = 1 });

    public async Task<bool> HasDatasetAsync(string dataset)
    {
        var listed = await s3.ListObjectsV2Async(new ListObjectsV2Request { BucketName = Datasets, Prefix = $"dataset/{dataset}/" });
        return (listed.S3Objects ?? []).Any(o => o.Key.EndsWith(".csv", StringComparison.OrdinalIgnoreCase));
    }

    public Task PutDatasetFileAsync(string dataset, string fileName, string csv) =>
        s3.PutObjectAsync(new PutObjectRequest { BucketName = Datasets, Key = $"dataset/{dataset}/{fileName}", ContentBody = csv });

    public async Task DeleteDatasetAsync(string dataset)
    {
        var listed = await s3.ListObjectsV2Async(new ListObjectsV2Request { BucketName = Datasets, Prefix = $"dataset/{dataset}/" });
        foreach (var obj in listed.S3Objects ?? [])
            await s3.DeleteObjectAsync(Datasets, obj.Key);
    }

    /// <summary>True while the TRE holds the task's saved result, waiting for output approval.</summary>
    public async Task<bool> HasOutputAsync(string taskId)
    {
        var listed = await s3.ListObjectsV2Async(new ListObjectsV2Request { BucketName = Outputs, Prefix = $"{taskId}.json" });
        return (listed.S3Objects ?? []).Count > 0;
    }

    public Task OverwriteResultAsync(string taskId, byte[] bytes) =>
        s3.PutObjectAsync(new PutObjectRequest { BucketName = Outputs, Key = $"{taskId}.json", InputStream = new MemoryStream(bytes) });

    public void Dispose() => s3.Dispose();
}

/// <summary>
/// The orchestrator's result store, where Submission keeps released results ({tre}/{task}/{sha256}.json). Checked
/// directly: GetTaskResult answers 404 for every task that is not COMPLETE, whatever is stored.
/// </summary>
public sealed class ResultStore : IDisposable
{
    private const string Bucket = "federated-results";
    private readonly AmazonS3Client s3;

    internal ResultStore(StackSettings s) =>
        s3 = new AmazonS3Client(new BasicAWSCredentials("orchadmin", "orchadmin123"),
            new AmazonS3Config { ServiceURL = s.ResultsStore, ForcePathStyle = true, AuthenticationRegion = "us-east-1" });

    public Task ListAsync() => s3.ListObjectsV2Async(new ListObjectsV2Request { BucketName = Bucket, MaxKeys = 1 });

    /// <summary>True when any result file of the task is stored.</summary>
    public async Task<bool> HasResultAsync(string taskId)
    {
        var request = new ListObjectsV2Request { BucketName = Bucket };
        while (true)
        {
            var listed = await s3.ListObjectsV2Async(request);
            if ((listed.S3Objects ?? []).Any(o => o.Key.Contains($"/{taskId}/", StringComparison.OrdinalIgnoreCase))) return true;
            if (listed.IsTruncated != true) return false;
            request.ContinuationToken = listed.NextContinuationToken;
        }
    }

    /// <summary>The pooled result stored for a study version (studies/{versionId}/{sha256}.json), or null.</summary>
    public async Task<byte[]?> GetPooledAsync(string versionId)
    {
        var listed = await s3.ListObjectsV2Async(new ListObjectsV2Request { BucketName = Bucket, Prefix = $"studies/{versionId}/" });
        var key = (listed.S3Objects ?? []).Select(o => o.Key).SingleOrDefault();
        if (key == null) return null;
        using var response = await s3.GetObjectAsync(Bucket, key);
        using var buffer = new MemoryStream();
        await response.ResponseStream.CopyToAsync(buffer);
        return buffer.ToArray();
    }

    public void Dispose() => s3.Dispose();
}

public static class Await
{
    /// <summary>
    /// How long a test waits for a task to leave a phase. A code task needs one Agent poll to start and a later one to
    /// collect, and the runner image may run under emulation (amd64 on Apple silicon), so this is well over a minute.
    /// </summary>
    public static readonly TimeSpan PhaseWait = TimeSpan.FromMinutes(6);

    private static readonly TimeSpan PollEvery = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan TriggerEvery = TimeSpan.FromSeconds(15);

    /// <summary>Polls GetStudyVersion until done(study) or the timeout. The sweep decides outcomes every 15 s on this stack.</summary>
    public static async Task<StudyView> UntilStudyAsync(StackFixture s, string versionId, Func<StudyView, bool> done, TimeSpan timeout)
    {
        var until = DateTime.UtcNow + timeout;
        while (true)
        {
            var study = await s.Submission.GetStudyVersionAsync(versionId);
            if (done(study)) return study;
            if (DateTime.UtcNow > until)
                throw new TimeoutException($"study version {versionId}: still {study.State}/{study.Outcome ?? "no outcome"} after {timeout}");
            await Task.Delay(PollEvery);
        }
    }

    /// <summary>
    /// Polls GetTask until done(task) or the timeout. While the task waits for the Agent (phase queued, running or
    /// canceling), triggers the Agent's poll at the start and every 15 s.
    /// </summary>
    public static async Task<TaskView> UntilAsync(StackFixture s, string id, Func<TaskView, bool> done, TimeSpan timeout)
    {
        var until = DateTime.UtcNow + timeout;
        var nextTrigger = DateTime.UtcNow;
        TaskView view;
        while (true)
        {
            view = await s.Submission.GetTaskAsync(id);
            if (done(view)) return view;
            if (DateTime.UtcNow > until)
                throw new TimeoutException($"task {id}: still {view.State}/{view.Phase} after {timeout}");
            if (view.Phase is "queued" or "running" or "canceling" && DateTime.UtcNow >= nextTrigger)
            {
                await s.Agent.TriggerAsync();
                nextTrigger = DateTime.UtcNow + TriggerEvery;
            }
            await Task.Delay(PollEvery);
        }
    }

    /// <summary>Waits until the Agent is done with the task for now: its phase is neither queued nor running.</summary>
    public static Task<TaskView> UntilSettledAsync(StackFixture s, string id, TimeSpan timeout) =>
        UntilAsync(s, id, t => t.Phase is not ("queued" or "running"), timeout);
}
