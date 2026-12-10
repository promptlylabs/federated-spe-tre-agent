using System.Net.Http.Headers;
using FiveSafesTes.Core.Models.Enums;
using FiveSafesTes.Core.Models.FederatedTasks;
using FiveSafesTes.Core.Models.Settings;
using FiveSafesTes.Core.Models.Tes;
using Microsoft.Extensions.Options;
using Newtonsoft.Json;

namespace Agent.Api.FederatedTasks
{
    public class FederatedTaskClient : IFederatedTaskClient
    {
        private readonly IHttpClientFactory _httpClientFactory;
        private readonly IOptionsMonitor<SubmissionKeyCloakSettings> _keycloak;
        private readonly ApiEndpointSettings _endpoints;
        private readonly IFederatedTokenSource _tokens;

        public FederatedTaskClient(
            IHttpClientFactory httpClientFactory,
            IOptionsMonitor<SubmissionKeyCloakSettings> keycloak,
            IOptions<ApiEndpointSettings> endpoints,
            IFederatedTokenSource tokens)
        {
            _httpClientFactory = httpClientFactory;
            _keycloak = keycloak;
            _endpoints = endpoints.Value;
            _tokens = tokens;
        }

        public bool IsConfigured
        {
            get
            {
                var s = _keycloak.CurrentValue;
                return s.ConfigInputMethod == ConfigInputMethod.Upload
                       && !string.IsNullOrEmpty(s.ClientId)
                       && (!string.IsNullOrEmpty(s.ClientSecret) || s.HasClientKey);
            }
        }

        public async Task<List<TesTask>> GetPendingAsync()
        {
            // The standard TES ListTasks: with this Agent's login, Submission lists this hospital's pending parts.
            using var request = new HttpRequestMessage(HttpMethod.Get, Url("/v1/tasks?view=FULL"));
            await Authorize(request);

            using var response = await _httpClientFactory.CreateClient().SendAsync(request);
            response.EnsureSuccessStatusCode();

            var body = await response.Content.ReadAsStringAsync();
            return JsonConvert.DeserializeObject<TesListTasksResponse>(body)?.Tasks ?? new List<TesTask>();
        }

        public async Task<FederatedReportOutcome> ReportAsync(FederatedTaskResultReport report, byte[]? resultFile)
        {
            using var form = new MultipartFormDataContent();
            form.Add(new StringContent(report.TaskId), FederatedReportFields.TaskId);
            form.Add(new StringContent(WireState(report.State)), FederatedReportFields.State);

            if (report.RejectedAt != null)
                form.Add(new StringContent(report.RejectedAt), FederatedReportFields.RejectedAt);
            if (report.ErrorCode != null)
                form.Add(new StringContent(report.ErrorCode), FederatedReportFields.ErrorCode);
            if (report.ErrorMessage != null)
                form.Add(new StringContent(report.ErrorMessage), FederatedReportFields.ErrorMessage);

            // For COMPLETE the hash comes from the result document, so the form field is for error states only.
            if (report.DatasetSha256 != null)
                form.Add(new StringContent(report.DatasetSha256), FederatedReportFields.DatasetSha256);

            // The rules the code was scanned with go with every state, COMPLETE included.
            if (report.State == TesState.COMPLETEEnum && report.ResultSha256 != null)
                form.Add(new StringContent(report.ResultSha256), FederatedReportFields.ResultSha256);
            if (report.Signature != null)
                form.Add(new StringContent(report.Signature), FederatedReportFields.Signature);
            if (report.ScanRulesVersion != null)
                form.Add(new StringContent(report.ScanRulesVersion), FederatedReportFields.ScanRulesVersion);
            if (report.ScanRulesSha256 != null)
                form.Add(new StringContent(report.ScanRulesSha256), FederatedReportFields.ScanRulesSha256);

            if (resultFile != null)
            {
                var file = new ByteArrayContent(resultFile);
                file.Headers.ContentType = new MediaTypeHeaderValue("application/json");
                form.Add(file, FederatedReportFields.ResultFile, "result.json");
            }

            using var request = new HttpRequestMessage(HttpMethod.Post, Url("/api/FederatedTask/ReportResult")) { Content = form };
            await Authorize(request);

            using var response = await _httpClientFactory.CreateClient().SendAsync(request);
            var status = (int)response.StatusCode;
            var body = await response.Content.ReadAsStringAsync();

            if (status == 200)
            {
                var ok = TryParse<FederatedReportResponse>(body);
                return new FederatedReportOutcome(status, null, null, ok?.ResultKey, ok?.ResultSha256);
            }

            return ErrorOutcome(status, body);
        }

        public async Task<FederatedReportOutcome> ReportProgressAsync(string taskId, FederatedTaskPhase phase)
        {
            var payload = new FederatedTaskProgressReport { TaskId = taskId, Phase = FederatedTaskPhases.ToWire(phase) };
            using var request = new HttpRequestMessage(HttpMethod.Post, Url("/api/FederatedTask/ReportProgress"))
            {
                Content = new StringContent(JsonConvert.SerializeObject(payload), System.Text.Encoding.UTF8, "application/json")
            };
            await Authorize(request);

            using var response = await _httpClientFactory.CreateClient().SendAsync(request);
            var status = (int)response.StatusCode;
            var body = await response.Content.ReadAsStringAsync();

            return status == 200
                ? new FederatedReportOutcome(status, null, null, null, null)
                : ErrorOutcome(status, body);
        }

        public async Task<TesState?> GetStateAsync(string taskId)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, Url($"/v1/tasks/{Uri.EscapeDataString(taskId)}?view=MINIMAL"));
            await Authorize(request);

            using var response = await _httpClientFactory.CreateClient().SendAsync(request);
            if (response.StatusCode == System.Net.HttpStatusCode.NotFound) return null;
            response.EnsureSuccessStatusCode();

            var body = await response.Content.ReadAsStringAsync();
            return JsonConvert.DeserializeObject<TesTask>(body)?.State;
        }

        public async Task<FederatedReportOutcome> ReportCleanupAsync(string taskId, IReadOnlyList<FederatedCleanupItem> items)
        {
            var payload = new FederatedCleanupReport { TaskId = taskId, Items = items.ToList<FederatedCleanupItem?>() };
            using var request = new HttpRequestMessage(HttpMethod.Post, Url("/api/FederatedTask/ReportCleanup"))
            {
                Content = new StringContent(JsonConvert.SerializeObject(payload), System.Text.Encoding.UTF8, "application/json")
            };
            await Authorize(request);

            using var response = await _httpClientFactory.CreateClient().SendAsync(request);
            var status = (int)response.StatusCode;
            var body = await response.Content.ReadAsStringAsync();

            return status == 200
                ? new FederatedReportOutcome(status, null, null, null, null)
                : ErrorOutcome(status, body);
        }

        public async Task<List<FederatedAggregationJob>> GetPendingAggregationsAsync()
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, Url("/api/FederatedAggregation/GetPendingAggregations"));
            await Authorize(request);

            using var response = await _httpClientFactory.CreateClient().SendAsync(request);
            response.EnsureSuccessStatusCode();

            var body = await response.Content.ReadAsStringAsync();
            return JsonConvert.DeserializeObject<List<FederatedAggregationJob>>(body) ?? new List<FederatedAggregationJob>();
        }

        public async Task<FederatedReportOutcome> ReportAggregationAsync(FederatedAggregationReport report, byte[]? pooledFile)
        {
            using var form = new MultipartFormDataContent();
            form.Add(new StringContent(report.VersionId), FederatedAggregationPhases.VersionIdField);
            form.Add(new StringContent(report.Phase), FederatedAggregationPhases.PhaseField);
            if (report.ErrorCode != null)
                form.Add(new StringContent(report.ErrorCode), FederatedAggregationPhases.ErrorCodeField);
            if (report.ErrorLine is { } line)
                form.Add(new StringContent(line.ToString(System.Globalization.CultureInfo.InvariantCulture)), FederatedAggregationPhases.ErrorLineField);
            if (report.Hospitals != null)
                form.Add(new StringContent(JsonConvert.SerializeObject(report.Hospitals)), FederatedAggregationPhases.HospitalsField);
            if (pooledFile != null)
            {
                var file = new ByteArrayContent(pooledFile);
                file.Headers.ContentType = new MediaTypeHeaderValue("application/json");
                form.Add(file, FederatedReportFields.ResultFile, "pooled.json");
            }

            using var request = new HttpRequestMessage(HttpMethod.Post, Url("/api/FederatedAggregation/ReportAggregation")) { Content = form };
            await Authorize(request);

            using var response = await _httpClientFactory.CreateClient().SendAsync(request);
            var status = (int)response.StatusCode;
            var body = await response.Content.ReadAsStringAsync();
            return status == 200 ? new FederatedReportOutcome(status, null, null, null, null) : ErrorOutcome(status, body);
        }

        private static FederatedReportOutcome ErrorOutcome(int status, string body)
        {
            var error = TryParse<FederatedApiError>(body);
            // A body that parses but has no error_code is not ours (e.g. "{}" from a proxy).
            if (error == null || string.IsNullOrEmpty(error.ErrorCode))
                return new FederatedReportOutcome(status, null, null, null, null);
            return new FederatedReportOutcome(status, error.ErrorCode, error.ErrorMessage, error.ResultKey, error.ResultSha256);
        }

        private string Url(string endpoint) => _endpoints.SubmissionApiUrl + endpoint;

        private async Task Authorize(HttpRequestMessage request)
        {
            var token = await _tokens.GetTokenAsync();
            if (string.IsNullOrEmpty(token))
                throw new InvalidOperationException("No token for the TRE service account");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        private static T? TryParse<T>(string body) where T : class
        {
            try
            {
                return JsonConvert.DeserializeObject<T>(body);
            }
            catch (JsonException)
            {
                return null;
            }
        }

        private static string WireState(TesState state) => state switch
        {
            TesState.COMPLETEEnum => "COMPLETE",
            TesState.CANCELEDEnum => "CANCELED",
            TesState.EXECUTORERROREnum => "EXECUTOR_ERROR",
            TesState.SYSTEMERROREnum => "SYSTEM_ERROR",
            _ => throw new ArgumentOutOfRangeException(nameof(state), state, "not a federated report state")
        };
    }
}
