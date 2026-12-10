using System.Net;
using System.Text;
using Agent.Api.FederatedTasks;
using FiveSafesTes.Core.Models.Enums;
using FiveSafesTes.Core.Models.FederatedTasks;
using FiveSafesTes.Core.Models.Settings;
using FiveSafesTes.Core.Models.Tes;
using Microsoft.Extensions.Options;
using Xunit;

namespace Agent.Api.Tests.FederatedTasks;

public class FederatedTaskClientTests
{
    private sealed class FakeTokens : IFederatedTokenSource
    {
        public Task<string> GetTokenAsync() => Task.FromResult("fake-token");
    }

    private sealed class CapturedPart
    {
        public string Name = "";
        public string? FileName;
        public string? ContentType;
        public byte[] Bytes = Array.Empty<byte>();
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly HttpStatusCode _status;
        private readonly string _body;
        public HttpRequestMessage? Request;
        public List<CapturedPart> Parts { get; } = new();
        public string? Body;

        public StubHandler(HttpStatusCode status, string body)
        {
            _status = status;
            _body = body;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Request = request;
            if (request.Content is not MultipartFormDataContent && request.Content != null)
                Body = await request.Content.ReadAsStringAsync(ct);
            if (request.Content is MultipartFormDataContent multipart)
            {
                foreach (var part in multipart)
                {
                    Parts.Add(new CapturedPart
                    {
                        Name = part.Headers.ContentDisposition!.Name!.Trim('"'),
                        FileName = part.Headers.ContentDisposition.FileName?.Trim('"'),
                        ContentType = part.Headers.ContentType?.MediaType,
                        Bytes = await part.ReadAsByteArrayAsync(ct)
                    });
                }
            }
            return new HttpResponseMessage(_status) { Content = new StringContent(_body, Encoding.UTF8, "application/json") };
        }
    }

    private sealed class Factory : IHttpClientFactory
    {
        private readonly HttpMessageHandler _handler;
        public Factory(HttpMessageHandler handler) => _handler = handler;
        public HttpClient CreateClient(string name) => new(_handler, disposeHandler: false);
    }

    private static FederatedTaskClient Client(StubHandler handler, ConfigInputMethod method = ConfigInputMethod.Upload,
        string clientId = "tre-client", string clientSecret = "secret", IFederatedTokenSource? tokens = null, bool key = false)
    {
        var settings = new SubmissionKeyCloakSettings
        {
            ConfigInputMethod = method, ClientId = clientId, ClientSecret = clientSecret,
            PrivateKeyPath = key ? "/keys/agent.pem" : null, KeyId = key ? "hospital-a:1" : null
        };
        return new FederatedTaskClient(
            new Factory(handler),
            new FixedMonitor(settings),
            Options.Create(new ApiEndpointSettings { SubmissionApiUrl = "http://submission" }),
            tokens ?? new FakeTokens());
    }

    private sealed class FixedMonitor : IOptionsMonitor<SubmissionKeyCloakSettings>
    {
        public FixedMonitor(SubmissionKeyCloakSettings value) => CurrentValue = value;
        public SubmissionKeyCloakSettings CurrentValue { get; }
        public SubmissionKeyCloakSettings Get(string? name) => CurrentValue;
        public IDisposable? OnChange(Action<SubmissionKeyCloakSettings, string?> listener) => null;
    }

    private static FederatedTaskResultReport Complete() => new()
    {
        TaskId = "11111111-1111-1111-1111-111111111111",
        State = TesState.COMPLETEEnum,
        DatasetSha256 = "abc"
    };

    private static FederatedTaskResultReport Failed() => new()
    {
        TaskId = "11111111-1111-1111-1111-111111111111",
        State = TesState.EXECUTORERROREnum,
        ErrorCode = "dataset_not_found",
        ErrorMessage = "no dataset",
        DatasetSha256 = "def"
    };

    private static string Field(StubHandler h, string name) =>
        Encoding.UTF8.GetString(Assert.Single(h.Parts, p => p.Name == name).Bytes);

    [Fact]
    public async Task Report_complete_sends_multipart_with_the_encrypted_result_and_its_hashes()
    {
        var handler = new StubHandler(HttpStatusCode.OK, "{\"result\":true}");
        var file = Encoding.UTF8.GetBytes("{\"schema_version\":1}");

        var report = Complete();
        report.ResultSha256 = new string('e', 64);
        report.DatasetSha256 = new string('d', 64);
        await Client(handler).ReportAsync(report, file);

        Assert.Equal("multipart/form-data", handler.Request!.Content!.Headers.ContentType!.MediaType);
        Assert.Equal("Bearer", handler.Request.Headers.Authorization!.Scheme);
        Assert.Equal("fake-token", handler.Request.Headers.Authorization.Parameter);
        Assert.Equal("http://submission/api/FederatedTask/ReportResult", handler.Request.RequestUri!.ToString());
        Assert.Equal("COMPLETE", Field(handler, "State"));
        Assert.Equal("11111111-1111-1111-1111-111111111111", Field(handler, "TaskId"));
        var part = Assert.Single(handler.Parts, p => p.Name == "result");
        Assert.Equal(file, part.Bytes);
        Assert.Equal("result.json", part.FileName);
        Assert.Equal("application/json", part.ContentType);
        // The hash the reviewer approved, and the dataset's hash: neither is a data value, both travel in clear.
        Assert.Equal(new string('e', 64), Field(handler, "ResultSha256"));
        Assert.Equal(new string('d', 64), Field(handler, "DatasetSha256"));
    }

    [Fact]
    public async Task Report_error_sends_fields_and_no_file()
    {
        var handler = new StubHandler(HttpStatusCode.OK, "{\"result\":true}");

        await Client(handler).ReportAsync(Failed(), null);

        Assert.Equal("EXECUTOR_ERROR", Field(handler, "State"));
        Assert.Equal("dataset_not_found", Field(handler, "ErrorCode"));
        Assert.Equal("no dataset", Field(handler, "ErrorMessage"));
        Assert.Equal("def", Field(handler, "DatasetSha256"));
        Assert.DoesNotContain(handler.Parts, p => p.Name == "result");
    }

    [Fact]
    public async Task Report_parses_200_location()
    {
        var handler = new StubHandler(HttpStatusCode.OK,
            "{\"result\":true,\"result_bucket\":\"b\",\"result_key\":\"1/t/h.json\",\"result_sha256\":\"h\"}");

        var outcome = await Client(handler).ReportAsync(Complete(), new byte[] { 1 });

        Assert.True(outcome.Accepted);
        Assert.Equal(200, outcome.StatusCode);
        Assert.Equal("1/t/h.json", outcome.ResultKey);
        Assert.Equal("h", outcome.ResultSha256);
    }

    [Fact]
    public async Task Report_parses_400_error_code()
    {
        var handler = new StubHandler(HttpStatusCode.BadRequest, "{\"error_code\":\"invalid_result\",\"error_message\":\"m\"}");

        var outcome = await Client(handler).ReportAsync(Complete(), new byte[] { 1 });

        Assert.False(outcome.Accepted);
        Assert.Equal(400, outcome.StatusCode);
        Assert.Equal("invalid_result", outcome.ErrorCode);
        Assert.Equal("m", outcome.ErrorMessage);
    }

    [Fact]
    public async Task Report_maps_409_body_with_sha_and_key_to_outcome()
    {
        var handler = new StubHandler(HttpStatusCode.Conflict,
            "{\"error_code\":\"task_already_reported\",\"error_message\":\"m\",\"result_sha256\":\"stored\",\"result_key\":\"1/t/stored.json\"}");

        var outcome = await Client(handler).ReportAsync(Complete(), new byte[] { 1 });

        Assert.Equal(409, outcome.StatusCode);
        Assert.Equal("task_already_reported", outcome.ErrorCode);
        Assert.Equal("stored", outcome.ResultSha256);
        Assert.Equal("1/t/stored.json", outcome.ResultKey);
    }

    [Fact]
    public async Task Report_non_json_error_body_gives_null_codes()
    {
        var handler = new StubHandler(HttpStatusCode.BadGateway, "<html>Bad gateway</html>");

        var outcome = await Client(handler).ReportAsync(Complete(), new byte[] { 1 });

        Assert.Equal(502, outcome.StatusCode);
        Assert.Null(outcome.ErrorCode);
        Assert.Null(outcome.ErrorMessage);
    }

    [Fact]
    public async Task GetPending_deserializes_tes_tasks_with_bearer_token()
    {
        // The standard TES ListTasks response: the hospital's pending parts, filtered by its login.
        var handler = new StubHandler(HttpStatusCode.OK, "{\"tasks\":[{\"id\":\"t1\",\"state\":\"QUEUED\"}]}");

        var tasks = await Client(handler).GetPendingAsync();

        Assert.Equal("t1", Assert.Single(tasks).Id);
        Assert.Equal("fake-token", handler.Request!.Headers.Authorization!.Parameter);
        Assert.Equal("http://submission/v1/tasks?view=FULL", handler.Request.RequestUri!.ToString());
    }

    private sealed class ThrowingTokens : IFederatedTokenSource
    {
        public Task<string> GetTokenAsync() => throw new InvalidOperationException("keycloak down");
    }

    private sealed class EmptyTokens : IFederatedTokenSource
    {
        public Task<string> GetTokenAsync() => Task.FromResult("");
    }

    [Fact]
    public async Task Token_failure_propagates_from_report_and_get_pending()
    {
        var handler = new StubHandler(HttpStatusCode.OK, "[]");
        var client = Client(handler, tokens: new ThrowingTokens());

        await Assert.ThrowsAsync<InvalidOperationException>(() => client.ReportAsync(Complete(), null));
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.GetPendingAsync());
        Assert.Null(handler.Request);
    }

    [Fact]
    public async Task Empty_token_is_never_sent()
    {
        var handler = new StubHandler(HttpStatusCode.OK, "[]");
        var client = Client(handler, tokens: new EmptyTokens());

        await Assert.ThrowsAsync<InvalidOperationException>(() => client.ReportAsync(Complete(), null));
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.GetPendingAsync());
        Assert.Null(handler.Request);
    }

    [Theory]
    [InlineData(ConfigInputMethod.Upload, "id", "secret", true)]
    [InlineData(ConfigInputMethod.Manual, "id", "secret", false)]
    [InlineData(ConfigInputMethod.Upload, "", "secret", false)]
    [InlineData(ConfigInputMethod.Upload, "id", "", false)]
    // A key (its file and kid) instead of a secret: the hospital logs in with its own key.
    [InlineData(ConfigInputMethod.Upload, "id", "", true, true)]
    [InlineData(ConfigInputMethod.Upload, "", "", false, true)]
    public void IsConfigured_needs_upload_mode_and_client_credentials(ConfigInputMethod method, string id, string secret, bool expected, bool key = false)
    {
        var client = Client(new StubHandler(HttpStatusCode.OK, "{}"), method, id, secret, key: key);
        Assert.Equal(expected, client.IsConfigured);
    }

    [Fact]
    public async Task ReportProgressAsync_posts_json_and_parses_409()
    {
        var handler = new StubHandler(HttpStatusCode.Conflict, "{\"error_code\":\"invalid_transition\",\"error_message\":\"m\"}");

        var outcome = await Client(handler).ReportProgressAsync("11111111-1111-1111-1111-111111111111", FederatedTaskPhase.Running);

        Assert.Equal(HttpMethod.Post, handler.Request!.Method);
        Assert.Equal("http://submission/api/FederatedTask/ReportProgress", handler.Request.RequestUri!.ToString());
        Assert.Equal("fake-token", handler.Request.Headers.Authorization!.Parameter);
        Assert.Equal("application/json", handler.Request.Content!.Headers.ContentType!.MediaType);
        Assert.Equal("{\"task_id\":\"11111111-1111-1111-1111-111111111111\",\"phase\":\"running\"}", handler.Body);
        Assert.Equal(409, outcome.StatusCode);
        Assert.Equal("invalid_transition", outcome.ErrorCode);
        Assert.False(outcome.Accepted);
    }

    [Fact]
    public async Task ReportProgressAsync_200_is_accepted()
    {
        var handler = new StubHandler(HttpStatusCode.OK, "{\"phase\":\"running\"}");

        var outcome = await Client(handler).ReportProgressAsync("t", FederatedTaskPhase.Running);

        Assert.True(outcome.Accepted);
    }

    [Fact]
    public async Task ReportAsync_sends_canceled_and_rejected_at()
    {
        var handler = new StubHandler(HttpStatusCode.OK, "{\"result\":true}");
        var report = new FederatedTaskResultReport
        {
            TaskId = "11111111-1111-1111-1111-111111111111",
            State = TesState.CANCELEDEnum,
            RejectedAt = "input_checks",
            ErrorCode = "dataset_not_found",
            ErrorMessage = "no dataset"
        };

        await Client(handler).ReportAsync(report, null);

        Assert.Equal("CANCELED", Field(handler, "State"));
        Assert.Equal("input_checks", Field(handler, "RejectedAt"));
        Assert.Equal("dataset_not_found", Field(handler, "ErrorCode"));
    }

    [Fact]
    public async Task GetPendingAggregations_reads_the_jobs()
    {
        var id = Guid.NewGuid();
        var handler = new StubHandler(HttpStatusCode.OK, $"[{{\"versionId\":\"{id}\",\"studyId\":\"s\",\"version\":2,\"tesTaskJson\":\"{{}}\",\"codeSha256\":\"c\",\"resultsJson\":\"[]\"}}]");

        var job = Assert.Single(await Client(handler).GetPendingAggregationsAsync());

        Assert.Equal("http://submission/api/FederatedAggregation/GetPendingAggregations", handler.Request!.RequestUri!.ToString());
        Assert.Equal((id, 2, "[]"), (job.VersionId, job.Version, job.ResultsJson));
    }

    [Theory]
    [InlineData("aggregated", null, true, null)]
    [InlineData("failed", "code_error", false, 7)]
    [InlineData("running", null, false, null)]
    public async Task ReportAggregation_sends_the_fields_and_the_file_only_when_aggregated(string phase, string? code, bool withFile, int? line)
    {
        var handler = new StubHandler(HttpStatusCode.OK, "{}");

        var outcome = await Client(handler).ReportAggregationAsync(new FederatedAggregationReport("v-1", phase, code, line),
            withFile ? Encoding.UTF8.GetBytes("{\"pooled\":1}") : null);

        Assert.Equal(200, outcome.StatusCode);
        Assert.Equal("http://submission/api/FederatedAggregation/ReportAggregation", handler.Request!.RequestUri!.ToString());
        Assert.Equal(("v-1", phase), (Field(handler, "VersionId"), Field(handler, "Phase")));
        Assert.Equal(code != null, handler.Parts.Any(p => p.Name == "ErrorCode"));
        Assert.Equal(line?.ToString(), handler.Parts.SingleOrDefault(p => p.Name == "ErrorLine") is { } part ? Encoding.UTF8.GetString(part.Bytes) : null);
        Assert.Equal(withFile, handler.Parts.Any(p => p.Name == FederatedReportFields.ResultFile && p.FileName != null));
    }
}
