using System.Diagnostics;
using System.Net;
using System.Text;
using Submission.Api.Models;
using Submission.Api.Services;
using Xunit;

namespace Submission.Api.Tests
{
    public class DaamsPermitsTests
    {
        private static DaamsSettings Settings(string? baseUrl = "http://daams.test/api") =>
            new() { BaseUrl = baseUrl, ApiKey = "the-key", TimeoutSeconds = 1 };

        private static string Active(string hospitals) =>
            $"{{\"number\":\"P-1\",\"state\":\"active\",\"valid\":true,\"startDate\":\"2026-03-01\",\"endDate\":\"2027-02-28\",\"hospitals\":{hospitals}}}";

        private static DaamsPermitsClient Client(ScriptedHandler handler, DaamsSettings? settings = null, bool realDelays = false) =>
            new(new HttpClient(handler), settings ?? Settings(), realDelays ? null : (_, _) => Task.CompletedTask);

        [Theory]
        [InlineData("200 active", DaamsPermitStatus.Active, 1)]
        [InlineData("200 not-started", DaamsPermitStatus.NotStarted, 1)]
        [InlineData("200 expired", DaamsPermitStatus.Expired, 1)]
        [InlineData("200 revoked", DaamsPermitStatus.Revoked, 1)]
        [InlineData("404", DaamsPermitStatus.NotFound, 1)]
        [InlineData("401", DaamsPermitStatus.Unavailable, 1)]
        [InlineData("403", DaamsPermitStatus.Unavailable, 1)]
        [InlineData("400", DaamsPermitStatus.Unavailable, 1)]
        [InlineData("302", DaamsPermitStatus.Unavailable, 1)]
        [InlineData("500,500,200 active", DaamsPermitStatus.Active, 3)]
        [InlineData("503,503,503", DaamsPermitStatus.Unavailable, 3)]
        [InlineData("timeout,200 active", DaamsPermitStatus.Active, 2)]
        [InlineData("connect,connect,connect", DaamsPermitStatus.Unavailable, 3)]
        [InlineData("200 suspended", DaamsPermitStatus.Unavailable, 1)]
        [InlineData("200 no-valid", DaamsPermitStatus.Unavailable, 1)]
        [InlineData("200 not-json", DaamsPermitStatus.Unavailable, 1)]
        public async Task Maps_DAAMS_answers(string script, DaamsPermitStatus expected, int calls)
        {
            var handler = new ScriptedHandler(script);

            var permit = await Client(handler).GetAsync("P-1", CancellationToken.None);

            Assert.Equal((expected, calls), (permit.Status, handler.Requests.Count));
        }

        // The end date is read only for an active, valid permit. One DAAMS sent but the orchestrator can't read is refused as
        // unavailable: a study can't run past an end the orchestrator can't enforce.
        [Theory]
        [InlineData("200 active-ends", DaamsPermitStatus.Active, "2026-12-31")]
        [InlineData("200 active", DaamsPermitStatus.Active, null)]
        [InlineData("200 active-bad-end", DaamsPermitStatus.Unavailable, null)]
        [InlineData("200 expired-ends", DaamsPermitStatus.Expired, null)]
        public async Task Reads_the_end_date_of_an_active_permit(string script, DaamsPermitStatus status, string? endDate)
        {
            var permit = await Client(new ScriptedHandler(script)).GetAsync("P-1", CancellationToken.None);

            Assert.Equal((status, endDate == null ? (DateOnly?)null : DateOnly.Parse(endDate)), (permit.Status, permit.EndDate));
        }

        // A federated study's permit lists the hospitals (NIF) and datasets (UUID) it covers; other permits have no list. A list
        // the orchestrator can't read makes the permit unavailable: coverage it can't read is never taken as granted.
        [Theory]
        [InlineData("200 active-hospitals", DaamsPermitStatus.Active,
            "500000001=3ae6111d-b873-4b73-86b1-52bd2c6ece3e;500000002=9c1d2f7e-5a44-4a0b-9d0e-6f2b8a7c1e55")]
        [InlineData("200 active", DaamsPermitStatus.Active, null)]
        [InlineData("200 active-empty-hospitals", DaamsPermitStatus.Active, "")]
        [InlineData("200 active-bad-hospitals", DaamsPermitStatus.Unavailable, null)]
        [InlineData("200 active-no-tax-number", DaamsPermitStatus.Unavailable, null)]
        [InlineData("200 active-empty-datasets", DaamsPermitStatus.Unavailable, null)]
        public async Task Reads_the_hospitals_a_federated_permit_covers(string script, DaamsPermitStatus status, string? expected)
        {
            var permit = await Client(new ScriptedHandler(script)).GetAsync("P-1", CancellationToken.None);

            var hospitals = permit.Hospitals?.Select(h => h.TaxNumber + "=" + string.Join(',', h.Datasets));
            Assert.Equal((status, expected), (permit.Status, hospitals is null ? null : string.Join(';', hospitals)));
        }

        [Fact]
        public async Task Sends_the_key_and_escapes_the_permit_id()
        {
            var handler = new ScriptedHandler("200 active");

            await Client(handler).GetAsync("Pedido 12/2026", CancellationToken.None);

            // A hand-written number stays one path segment: the slash as %2F, the space as %20, and DAAMS's trailing slash.
            var request = Assert.Single(handler.Requests);
            Assert.Equal("/api/permits/Pedido%2012%2F2026/", request.RequestUri!.AbsolutePath);
            Assert.Equal("the-key", Assert.Single(request.Headers.GetValues("X-API-Key")));
        }

        [Fact]
        public async Task Unconfigured_is_unavailable_without_a_call()
        {
            var handler = new ScriptedHandler("200 active");

            var permit = await Client(handler, Settings(baseUrl: null)).GetAsync("P-1", CancellationToken.None);

            Assert.Equal((DaamsPermitStatus.Unavailable, 0), (permit.Status, handler.Requests.Count));
        }

        [Fact]
        public async Task A_hanging_DAAMS_ends_within_the_budget()
        {
            var handler = new ScriptedHandler("hang,hang,hang");
            var clock = Stopwatch.StartNew();

            var permit = await Client(handler, realDelays: true).GetAsync("P-1", CancellationToken.None);

            Assert.Equal(DaamsPermitStatus.Unavailable, permit.Status);
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(5), $"took {clock.Elapsed}");
        }

        /// <summary>Answers each request with the next step of a comma-separated script; records the requests.</summary>
        private sealed class ScriptedHandler(string script) : HttpMessageHandler
        {
            private readonly Queue<string> _steps = new(script.Split(','));
            public List<HttpRequestMessage> Requests { get; } = new();

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                Requests.Add(request);
                var step = _steps.Count > 1 ? _steps.Dequeue() : _steps.Peek();
                switch (step)
                {
                    case "timeout":
                        throw new TaskCanceledException("timed out");
                    case "connect":
                        throw new HttpRequestException("connection refused");
                    case "hang":
                        await Task.Delay(Timeout.Infinite, ct);
                        throw new InvalidOperationException("unreachable");
                }

                var parts = step.Split(' ');
                var response = new HttpResponseMessage((HttpStatusCode)int.Parse(parts[0]));
                if (parts.Length > 1)
                {
                    // DAAMS's answer (portal_api_spec.yaml, PermitValidity): state, and valid only when active and started.
                    var body = parts[1] switch
                    {
                        "not-json" => "<html>",
                        "not-started" => "{\"number\":\"P-1\",\"state\":\"active\",\"valid\":false,\"startDate\":\"2099-01-01\",\"endDate\":null}",
                        "no-valid" => "{\"number\":\"P-1\",\"state\":\"active\",\"startDate\":null,\"endDate\":null}",
                        "active-ends" => "{\"number\":\"P-1\",\"state\":\"active\",\"valid\":true,\"startDate\":\"2026-01-01\",\"endDate\":\"2026-12-31\"}",
                        "active-bad-end" => "{\"number\":\"P-1\",\"state\":\"active\",\"valid\":true,\"startDate\":null,\"endDate\":\"31/12/2026\"}",
                        "expired-ends" => "{\"number\":\"P-1\",\"state\":\"expired\",\"valid\":false,\"startDate\":null,\"endDate\":\"2025-12-31\"}",
                        // The example of DAAMS's spec (PermitValidity.hospitals, PermitHospital).
                        "active-hospitals" => Active("[{\"taxNumber\":\"500000001\",\"datasets\":[\"3ae6111d-b873-4b73-86b1-52bd2c6ece3e\"]},"
                            + "{\"taxNumber\":\"500000002\",\"datasets\":[\"9c1d2f7e-5a44-4a0b-9d0e-6f2b8a7c1e55\"]}]"),
                        "active-empty-hospitals" => Active("[]"),
                        "active-bad-hospitals" => Active("{}"),
                        "active-no-tax-number" => Active("[{\"datasets\":[\"3ae6111d-b873-4b73-86b1-52bd2c6ece3e\"]}]"),
                        "active-empty-datasets" => Active("[{\"taxNumber\":\"500000001\",\"datasets\":[]}]"),
                        var state => $"{{\"number\":\"P-1\",\"state\":\"{state}\",\"valid\":{(state == "active" ? "true" : "false")},\"startDate\":null,\"endDate\":null}}"
                    };
                    response.Content = new StringContent(body, Encoding.UTF8, "application/json");
                }
                return response;
            }
        }
    }
}
