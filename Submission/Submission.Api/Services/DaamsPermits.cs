using System.Net;
using System.Text.Json;
using Serilog;
using Submission.Api.Models;

namespace Submission.Api.Services
{
    /// <summary>What DAAMS says about a data permit. Validity is DAAMS's status only: the orchestrator compares no dates.</summary>
    public enum DaamsPermitStatus
    {
        Active,
        Expired,
        Revoked,

        /// <summary>Active, but its first day is still to come (DAAMS answers valid false).</summary>
        NotStarted,
        NotFound,

        /// <summary>The permit could not be checked: DAAMS is unreachable, refused the orchestrator, or answered badly.</summary>
        Unavailable
    }

    /// <summary>
    /// DAAMS's answer for a permit: its status and, for an active permit, its last day (inclusive) when it has one, and the
    /// hospitals and datasets it covers when it is a federated study's permit (null for any other permit).
    /// </summary>
    public sealed record DaamsPermit(DaamsPermitStatus Status, DateOnly? EndDate = null, IReadOnlyList<DaamsPermitHospital>? Hospitals = null);

    /// <summary>A hospital a federated study's permit covers: its NIF (its name in fed.sites) and its covered dataset ids.</summary>
    public sealed record DaamsPermitHospital(string TaxNumber, IReadOnlyList<string> Datasets);

    public interface IDaamsPermits
    {
        Task<DaamsPermit> GetAsync(string permitId, CancellationToken ct);
    }

    /// <summary>
    /// GET {BaseUrl}/permits/{id}/ on DAAMS's permit read API (Lake Admin, getPermitValidity). A timeout, a connection error or a 5xx is tried again twice
    /// (after 200 ms, then 1 s); a 4xx never is. The whole lookup stays under 5 seconds, so the caller's own request to
    /// the orchestrator doesn't time out first.
    /// </summary>
    public sealed class DaamsPermitsClient : IDaamsPermits
    {
        private static readonly TimeSpan[] Backoff = [TimeSpan.FromMilliseconds(200), TimeSpan.FromSeconds(1)];
        private static readonly TimeSpan Budget = TimeSpan.FromSeconds(5);

        private readonly HttpClient _http;
        private readonly DaamsSettings _settings;
        private readonly Func<TimeSpan, CancellationToken, Task> _delay;

        public DaamsPermitsClient(HttpClient http, DaamsSettings settings, Func<TimeSpan, CancellationToken, Task>? delay = null)
        {
            _http = http;
            _settings = settings;
            _delay = delay ?? Task.Delay;
        }

        public async Task<DaamsPermit> GetAsync(string permitId, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(_settings.BaseUrl))
            {
                Log.Error("DaamsSettings:BaseUrl is not set: data permit {PermitId} could not be checked", permitId);
                return new DaamsPermit(DaamsPermitStatus.Unavailable);
            }

            var url = $"{_settings.BaseUrl.TrimEnd('/')}/permits/{Uri.EscapeDataString(permitId)}/";
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
            budget.CancelAfter(Budget);
            for (var attempt = 0; ; attempt++)
            {
                if (attempt > 0)
                {
                    try
                    {
                        await _delay(Backoff[attempt - 1], budget.Token);
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    {
                        break;
                    }
                }

                var outcome = await AttemptAsync(url, permitId, budget.Token, ct);
                if (outcome is { } permit) return permit;
                if (attempt == Backoff.Length || budget.IsCancellationRequested) break;
            }

            Log.Warning("Data permit {PermitId} could not be checked with DAAMS: no usable answer after the retries", permitId);
            return new DaamsPermit(DaamsPermitStatus.Unavailable);
        }

        /// <summary>DAAMS's answer, or null when the attempt may be tried again (timeout, connection error, 5xx).</summary>
        private async Task<DaamsPermit?> AttemptAsync(string url, string permitId, CancellationToken budget, CancellationToken caller)
        {
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(budget);
            attempt.CancelAfter(TimeSpan.FromSeconds(Math.Max(1, _settings.TimeoutSeconds)));
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.Add("X-API-Key", _settings.ApiKey ?? string.Empty);
                using var response = await _http.SendAsync(request, attempt.Token);
                if ((int)response.StatusCode >= 500) return null;
                if (response.StatusCode == HttpStatusCode.NotFound) return new DaamsPermit(DaamsPermitStatus.NotFound);
                if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                {
                    Log.Error("DAAMS refused the orchestrator's key ({Status}) when checking data permit {PermitId}: check DaamsSettings:ApiKey",
                        (int)response.StatusCode, permitId);
                    return new DaamsPermit(DaamsPermitStatus.Unavailable);
                }
                if (!response.IsSuccessStatusCode)
                {
                    Log.Error("DAAMS answered {Status} when checking data permit {PermitId}", (int)response.StatusCode, permitId);
                    return new DaamsPermit(DaamsPermitStatus.Unavailable);
                }

                return await ReadStatusAsync(response, permitId, attempt.Token);
            }
            catch (HttpRequestException ex)
            {
                Log.Warning(ex, "DAAMS could not be reached when checking data permit {PermitId}", permitId);
                return null;
            }
            catch (OperationCanceledException) when (!caller.IsCancellationRequested)
            {
                Log.Warning("DAAMS did not answer in time when checking data permit {PermitId}", permitId);
                return null;
            }
        }

        private static async Task<DaamsPermit> ReadStatusAsync(HttpResponseMessage response, string permitId, CancellationToken ct)
        {
            try
            {
                await using var body = await response.Content.ReadAsStreamAsync(ct);
                using var json = await JsonDocument.ParseAsync(body, cancellationToken: ct);
                // DAAMS's PermitValidity: state (active, revoked, expired) and valid (active and started). DAAMS answers an
                // active permit past its end date as expired itself. Of its dates, only endDate is read, for an active permit:
                // a study version can't run past it.
                var root = json.RootElement;
                var state = root.ValueKind == JsonValueKind.Object
                            && root.TryGetProperty("state", out var s) && s.ValueKind == JsonValueKind.String
                    ? s.GetString()
                    : null;
                bool? valid = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("valid", out var v)
                    && v.ValueKind is JsonValueKind.True or JsonValueKind.False
                    ? v.GetBoolean()
                    : null;
                switch (state?.ToLowerInvariant(), valid)
                {
                    case ("active", true): return ReadActive(root, permitId);
                    case ("active", false): return new DaamsPermit(DaamsPermitStatus.NotStarted);
                    case ("expired", not null): return new DaamsPermit(DaamsPermitStatus.Expired);
                    case ("revoked", not null): return new DaamsPermit(DaamsPermitStatus.Revoked);
                }

                Log.Error("DAAMS's answer for data permit {PermitId} has a state or validity the orchestrator doesn't know: {State}, {Valid}",
                    permitId, state, valid);
                return new DaamsPermit(DaamsPermitStatus.Unavailable);
            }
            catch (JsonException)
            {
                Log.Error("DAAMS's answer for data permit {PermitId} is not readable JSON", permitId);
                return new DaamsPermit(DaamsPermitStatus.Unavailable);
            }
        }

        /// <summary>An active permit: its last day and the hospitals it covers, or unavailable when either can't be read.</summary>
        private static DaamsPermit ReadActive(JsonElement root, string permitId)
        {
            var permit = ReadEndDate(root, permitId);
            if (permit.Status != DaamsPermitStatus.Active)
            {
                return permit;
            }

            if (!TryReadHospitals(root, out var hospitals))
            {
                Log.Error("DAAMS's answer for data permit {PermitId} has a hospitals list the orchestrator can't read", permitId);
                return new DaamsPermit(DaamsPermitStatus.Unavailable);
            }

            return permit with { Hospitals = hospitals };
        }

        /// <summary>
        /// The hospitals list, or null when the answer has none (not a federated study's permit). False when it's there but not
        /// a list of {taxNumber: string, datasets: [string, …] (at least one)}.
        /// </summary>
        private static bool TryReadHospitals(JsonElement root, out IReadOnlyList<DaamsPermitHospital>? hospitals)
        {
            hospitals = null;
            if (!root.TryGetProperty("hospitals", out var list))
            {
                return true;
            }

            if (list.ValueKind != JsonValueKind.Array)
            {
                return false;
            }

            var read = new List<DaamsPermitHospital>();
            foreach (var item in list.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object
                    || !item.TryGetProperty("taxNumber", out var tax) || tax.ValueKind != JsonValueKind.String
                    || !item.TryGetProperty("datasets", out var datasets) || datasets.ValueKind != JsonValueKind.Array
                    || datasets.GetArrayLength() == 0 || datasets.EnumerateArray().Any(d => d.ValueKind != JsonValueKind.String))
                {
                    return false;
                }

                read.Add(new DaamsPermitHospital(tax.GetString()!, datasets.EnumerateArray().Select(d => d.GetString()!).ToList()));
            }

            hospitals = read;
            return true;
        }

        /// <summary>
        /// An active permit with its last day (YYYY-MM-DD, inclusive), or with none when DAAMS gives none. An end date that
        /// can't be read makes the permit unavailable: the orchestrator can't enforce an end it can't read.
        /// </summary>
        private static DaamsPermit ReadEndDate(JsonElement root, string permitId)
        {
            if (!root.TryGetProperty("endDate", out var end) || end.ValueKind == JsonValueKind.Null)
            {
                return new DaamsPermit(DaamsPermitStatus.Active);
            }

            if (end.ValueKind == JsonValueKind.String
                && DateOnly.TryParseExact(end.GetString(), "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.None, out var lastDay))
            {
                return new DaamsPermit(DaamsPermitStatus.Active, lastDay);
            }

            Log.Error("DAAMS's answer for data permit {PermitId} has an endDate the orchestrator can't read", permitId);
            return new DaamsPermit(DaamsPermitStatus.Unavailable);
        }
    }
}
