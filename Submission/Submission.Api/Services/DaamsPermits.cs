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

    public interface IDaamsPermits
    {
        Task<DaamsPermitStatus> GetStatusAsync(string permitId, CancellationToken ct);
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

        public async Task<DaamsPermitStatus> GetStatusAsync(string permitId, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(_settings.BaseUrl))
            {
                Log.Error("DaamsSettings:BaseUrl is not set: data permit {PermitId} could not be checked", permitId);
                return DaamsPermitStatus.Unavailable;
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
                if (outcome is { } status) return status;
                if (attempt == Backoff.Length || budget.IsCancellationRequested) break;
            }

            Log.Warning("Data permit {PermitId} could not be checked with DAAMS: no usable answer after the retries", permitId);
            return DaamsPermitStatus.Unavailable;
        }

        /// <summary>The permit's status, or null when the attempt may be tried again (timeout, connection error, 5xx).</summary>
        private async Task<DaamsPermitStatus?> AttemptAsync(string url, string permitId, CancellationToken budget, CancellationToken caller)
        {
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(budget);
            attempt.CancelAfter(TimeSpan.FromSeconds(Math.Max(1, _settings.TimeoutSeconds)));
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.Add("X-API-Key", _settings.ApiKey ?? string.Empty);
                using var response = await _http.SendAsync(request, attempt.Token);
                if ((int)response.StatusCode >= 500) return null;
                if (response.StatusCode == HttpStatusCode.NotFound) return DaamsPermitStatus.NotFound;
                if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                {
                    Log.Error("DAAMS refused the orchestrator's key ({Status}) when checking data permit {PermitId}: check DaamsSettings:ApiKey",
                        (int)response.StatusCode, permitId);
                    return DaamsPermitStatus.Unavailable;
                }
                if (!response.IsSuccessStatusCode)
                {
                    Log.Error("DAAMS answered {Status} when checking data permit {PermitId}", (int)response.StatusCode, permitId);
                    return DaamsPermitStatus.Unavailable;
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

        private static async Task<DaamsPermitStatus> ReadStatusAsync(HttpResponseMessage response, string permitId, CancellationToken ct)
        {
            try
            {
                await using var body = await response.Content.ReadAsStreamAsync(ct);
                using var json = await JsonDocument.ParseAsync(body, cancellationToken: ct);
                // DAAMS's PermitValidity: state (active, revoked, expired) and valid (active and started). DAAMS answers an
                // active permit past its end date as expired itself; its dates are not read.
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
                    case ("active", true): return DaamsPermitStatus.Active;
                    case ("active", false): return DaamsPermitStatus.NotStarted;
                    case ("expired", not null): return DaamsPermitStatus.Expired;
                    case ("revoked", not null): return DaamsPermitStatus.Revoked;
                }

                Log.Error("DAAMS's answer for data permit {PermitId} has a state or validity the orchestrator doesn't know: {State}, {Valid}",
                    permitId, state, valid);
                return DaamsPermitStatus.Unavailable;
            }
            catch (JsonException)
            {
                Log.Error("DAAMS's answer for data permit {PermitId} is not readable JSON", permitId);
                return DaamsPermitStatus.Unavailable;
            }
        }
    }
}
