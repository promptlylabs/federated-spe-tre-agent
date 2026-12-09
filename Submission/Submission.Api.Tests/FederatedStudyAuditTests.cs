using System.Reflection;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using FiveSafesTes.Core.Models;
using FiveSafesTes.Core.Models.FederatedTasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Submission.Api.Controllers;
using Submission.Api.Models;
using Submission.Api.Repositories.DbContexts;
using Submission.Api.Services;
using Xunit;

namespace Submission.Api.Tests
{
    /// <summary>The pooled result read back and a study version's audit trail.</summary>
    public class FederatedStudyAuditTests
    {
        private static readonly DateTime At = new(2026, 11, 25, 12, 0, 0, DateTimeKind.Utc);
        private readonly ApplicationDbContext _db;
        private readonly FakeResultStore _store = new();

        public FederatedStudyAuditTests()
        {
            _db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
            _db.Tres.Add(new Tre { Id = 1, Name = "tre-a", AdminUsername = "a", KeycloakClientId = "tre-a-client", About = "", FormData = "" });
            _db.Tres.Add(new Tre { Id = 2, Name = "tre-b", AdminUsername = "b", KeycloakClientId = "tre-b-client", About = "", FormData = "" });
            _db.SaveChanges();
        }

        // The study routes' callers are orchestrator admins, as their [Authorize] guarantees in production.
        private static ControllerContext As(string user, bool admin = false) => new()
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(admin
                    ? [new Claim("preferred_username", user), new Claim("sub", user + "-sub"), new Claim(ClaimTypes.Role, "dare-control-admin")]
                    : [new Claim("preferred_username", user)], "test", "preferred_username", ClaimTypes.Role))
            }
        };

        /// <summary>DAAMS's client: the submitter role and its Keycloak subject.</summary>
        private static ControllerContext AsSubmitter(string sub) => new()
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(
                    [new Claim("preferred_username", "service-account-daams"), new Claim("sub", sub), new Claim(ClaimTypes.Role, "dare-federated-submitter")],
                    "test", "preferred_username", ClaimTypes.Role))
            }
        };

        private FederatedTaskController Studies(string user = "control-admin") =>
            new(_db, _store, IntakeSettings.Default(), new AgentPollDispatch(), new FakeDaamsPermits(), new FakeTaskSigner()) { ControllerContext = As(user, admin: true) };

        private FederatedTaskController StudiesAsSubmitter(string sub) =>
            new(_db, _store, IntakeSettings.Default(), new AgentPollDispatch(), new FakeDaamsPermits(), new FakeTaskSigner()) { ControllerContext = AsSubmitter(sub) };

        private FederatedAggregationController Aggregation(string user) => new(_db, _store) { ControllerContext = As(user) };

        /// <summary>A version for tre-a and tre-b: tre-a released, tre-b released or rejected; aggregated when pooled is given.</summary>
        private FederatedStudyVersion Seed(bool bReleased, byte[]? pooled = null)
        {
            var version = new FederatedStudyVersion
            {
                VersionId = Guid.NewGuid(), StudyId = "study-1", Version = 1, Sites = "tre-a|tre-b", CodeSha256 = new string('c', 64),
                TesTaskJson = "{}", SubmittedAt = At, SubmittedBy = "control-admin", DeadlineAt = At.AddDays(7)
            };
            foreach (var (treId, tre, released) in new[] { (1, "tre-a", true), (2, "tre-b", bReleased) })
            {
                var part = new FederatedTask { TaskId = Guid.NewGuid(), TreId = treId, TreName = tre, StudyId = "study-1", TesTaskJson = "{}", SubmittedAt = At };
                part.MoveTo(FederatedTaskPhase.Queued, At);
                part.MoveTo(FederatedTaskPhase.Running, At.AddMinutes(1));
                if (released)
                {
                    part.MoveTo(FederatedTaskPhase.Released, At.AddMinutes(2));
                    part.ResultSha256 = new string(treId == 1 ? 'a' : 'b', 64);
                    part.AcroEvidenceSha256 = treId == 1 ? new string('e', 64) : null;
                }
                else
                {
                    part.Reject(FederatedTaskPhase.RejectedAtOutputApproval, At.AddMinutes(2), FederatedTaskErrorCodes.RejectedByReviewer, "small cells");
                }

                version.Parts.Add(part);
            }

            if (!bReleased)
            {
                FederatedStudyOutcomes.Decide(version, At.AddMinutes(3));
            }
            else
            {
                FederatedStudyOutcomes.Decide(version, At.AddMinutes(3));
                version.AggregationStartedAt = At.AddMinutes(4);
                if (pooled != null)
                {
                    var sha = FederatedResultDocumentJson.Sha256Hex(pooled);
                    var key = FederatedResultKeys.ForPooled(version.VersionId, sha);
                    _store.Objects[key] = pooled;
                    FederatedStudyOutcomes.Aggregate(version, At.AddMinutes(5), _store.Bucket, key, sha);
                }
            }

            _db.FederatedStudyVersions.Add(version);
            _db.SaveChanges();
            return version;
        }

        private static void AssertError(IActionResult result, int status, string code)
        {
            var obj = Assert.IsType<ObjectResult>(result);
            Assert.Equal((status, code), (obj.StatusCode!.Value, Assert.IsType<FederatedApiError>(obj.Value).ErrorCode));
        }

        [Fact]
        public async Task Enqueue_records_the_submitter_and_writes_an_audit_entry()
        {
            const string code = "def site_analysis(df):\n    return {'n': len(df)}\n\n\ndef aggregate(results):\n    return results[0]\n";
            var task = FakeDaamsPermits.WithPermit(FederatedTesProfile.BuildCodeTask("cohort_2024", code, "study-9", "tre-a|tre-b"));

            var result = await Studies("alice").Enqueue(task);

            var id = Guid.Parse(Assert.IsType<FiveSafesTes.Core.Models.Tes.TesCreateTaskResponse>(Assert.IsType<OkObjectResult>(result).Value).Id);
            Assert.Equal("alice", _db.FederatedStudyVersions.Single().SubmittedBy);
            var audit = Assert.Single(_db.AuditLogs);
            Assert.Equal((LogType.FederatedStudySubmitted, "alice"), (audit.LogType, audit.LoggedInUserName));
            Assert.Contains(id.ToString(), audit.HistoricFormData);
        }

        [Fact]
        public async Task Cancel_and_retry_write_audit_entries_but_a_failed_report_does_not()
        {
            var open = new FederatedStudyVersion
            {
                VersionId = Guid.NewGuid(), StudyId = "study-1", Version = 1, Sites = "tre-a|tre-b", CodeSha256 = new string('c', 64),
                TesTaskJson = "{}", SubmittedAt = At, DeadlineAt = At.AddDays(7)
            };
            var queued = new FederatedTask { TaskId = Guid.NewGuid(), TreId = 1, TreName = "tre-a", StudyId = "study-1", TesTaskJson = "{}", SubmittedAt = At };
            queued.MoveTo(FederatedTaskPhase.Queued, At);
            open.Parts.Add(queued);
            _db.FederatedStudyVersions.Add(open);
            _db.SaveChanges();
            Assert.IsType<OkObjectResult>(await Studies("alice").Cancel(open.VersionId.ToString()));
            // A version whose aggregator report is still to come.
            var ready = new FederatedStudyVersion
            {
                VersionId = Guid.NewGuid(), StudyId = "study-2", Version = 1, Sites = "tre-a|tre-b", CodeSha256 = new string('c', 64),
                TesTaskJson = "{}", SubmittedAt = At, DeadlineAt = At.AddDays(7), Outcome = FederatedStudyOutcome.Failed, AggregationErrorCode = "run_failed"
            };
            _db.FederatedStudyVersions.Add(ready);
            _db.SaveChanges();

            await Aggregation("bob").RetryAggregation(ready.VersionId.ToString());
            await Aggregation("service-account-federated-aggregator").ReportAggregation(
                new FederatedAggregationReportForm { VersionId = ready.VersionId.ToString(), Phase = "failed", ErrorCode = "code_error" }, null);

            Assert.Equal(new[] { LogType.FederatedStudyCanceled, LogType.FederatedAggregationRetried },
                _db.AuditLogs.OrderBy(a => a.Id).Select(a => a.LogType));
            Assert.Equal(new[] { "alice", "bob" }, _db.AuditLogs.OrderBy(a => a.Id).Select(a => a.LoggedInUserName));
        }

        [Fact]
        public async Task Storing_the_pooled_result_writes_an_audit_entry_with_its_hash()
        {
            var version = new FederatedStudyVersion
            {
                VersionId = Guid.NewGuid(), StudyId = "study-3", Version = 1, Sites = "tre-a|tre-b", CodeSha256 = new string('c', 64),
                TesTaskJson = "{}", SubmittedAt = At, DeadlineAt = At.AddDays(7), Outcome = FederatedStudyOutcome.ReadyForAggregation, ReadyAt = At
            };
            foreach (var (treId, tre) in new[] { (1, "tre-a"), (2, "tre-b") })
            {
                var part = new FederatedTask { TaskId = Guid.NewGuid(), TreId = treId, TreName = tre, StudyId = "study-3", TesTaskJson = "{}", SubmittedAt = At };
                part.MoveTo(FederatedTaskPhase.Released, At);
                version.Parts.Add(part);
            }
            _db.FederatedStudyVersions.Add(version);
            _db.SaveChanges();
            var pooled = new FederatedPooledResultDocument
            {
                StudyId = "study-3", Version = 1, VersionId = version.VersionId, CodeSha256 = version.CodeSha256, Sites = 2, CompletedAt = At,
                Notes = FederatedPooledResultDocument.NotesFor(2),
                Result = new FederatedPooledResult
                {
                    N = 4, Value = JsonDocument.Parse("{\"n\":4}").RootElement.Clone(), Tables = JsonDocument.Parse("[]").RootElement.Clone(),
                    Checks = new FederatedPooledChecks { Minimum = 10 }
                }
            }.Serialize();

            Assert.IsType<OkObjectResult>(await Aggregation("service-account-federated-aggregator").ReportAggregation(
                new FederatedAggregationReportForm { VersionId = version.VersionId.ToString(), Phase = "aggregated" },
                new FormFile(new MemoryStream(pooled), 0, pooled.Length, "result", "pooled.json")));

            var audit = Assert.Single(_db.AuditLogs);
            Assert.Equal(LogType.FederatedPooledResultStored, audit.LogType);
            Assert.Contains(FederatedResultDocumentJson.Sha256Hex(pooled), audit.HistoricFormData);
        }

        [Fact]
        public async Task GetStudyResult_returns_the_pooled_file_after_checking_its_hash()
        {
            var pooled = Encoding.UTF8.GetBytes("{\"pooled\":true}");
            var version = Seed(bReleased: true, pooled);

            var file = Assert.IsType<FileContentResult>(await Studies().GetStudyResult(version.VersionId.ToString()));

            Assert.Equal(pooled, file.FileContents);
            Assert.Equal("application/json", file.ContentType);
            Assert.Equal($"{version.VersionId}.json", file.FileDownloadName);
        }

        [Theory]
        [InlineData("incomplete", 404, "result_not_found")]
        [InlineData("changed", 500, "internal_error")]
        [InlineData("missing", 404, "result_not_found")]
        [InlineData("storage_down", 503, "storage_unavailable")]
        [InlineData("unknown", 404, "study_not_found")]
        [InlineData("site_key", 404, "result_not_found")]
        public async Task GetStudyResult_refuses_when_there_is_no_good_pooled_file(string how, int status, string code)
        {
            var version = how == "incomplete" ? Seed(bReleased: false) : Seed(bReleased: true, Encoding.UTF8.GetBytes("{\"pooled\":true}"));
            if (how == "changed") _store.Objects[version.PooledResultKey!] = Encoding.UTF8.GetBytes("{}");
            if (how == "missing") _store.Objects.Remove(version.PooledResultKey!);
            if (how == "storage_down") _store.FailGets = true;
            if (how == "site_key")
            {
                // A pooled key that isn't under studies/<versionId>/ (a hand-edited row, a future caller): a hospital's file
                // with a matching hash must still never be served from here.
                var site = version.Parts[0];
                var bytes = Encoding.UTF8.GetBytes("{\"site\":true}");
                version.PooledResultKey = FederatedResultKeys.For(site.TreId, site.TaskId, FederatedResultDocumentJson.Sha256Hex(bytes));
                version.PooledResultSha256 = FederatedResultDocumentJson.Sha256Hex(bytes);
                _store.Objects[version.PooledResultKey] = bytes;
                _db.SaveChanges();
            }

            AssertError(await Studies().GetStudyResult(how == "unknown" ? Guid.NewGuid().ToString() : version.VersionId.ToString()), status, code);
        }

        [Fact]
        public async Task GetStudyAudit_of_an_aggregated_version_shows_how_it_was_produced()
        {
            var version = Seed(bReleased: true, Encoding.UTF8.GetBytes("{\"pooled\":true}"));

            var audit = Assert.IsType<FederatedStudyAuditView>(Assert.IsType<OkObjectResult>(await Studies().GetStudyAudit(version.VersionId.ToString())).Value);

            Assert.Equal(("study-1", 1, version.VersionId, "control-admin", version.CodeSha256), (audit.StudyId, audit.Version, audit.VersionId, audit.SubmittedBy, audit.CodeSha256));
            Assert.Equal(("result_ready", version.PooledResultSha256), (audit.Outcome, audit.PooledResultSha256));
            Assert.Contains("\"result_sha256\":", Newtonsoft.Json.JsonConvert.SerializeObject(audit));
            Assert.Equal(At.AddMinutes(4), audit.AggregationStartedAt);
            Assert.Equal(new[] { "tre-a", "tre-b" }, audit.Hospitals.Select(h => h.Tre));
            Assert.Equal(new[] { "queued", "running", "released" }, audit.Hospitals[0].Phases.Select(p => p.Phase));
            Assert.Equal(At.AddMinutes(2), audit.Hospitals[0].Phases[2].At);
            Assert.Equal(new string('a', 64), audit.Hospitals[0].ResultSha256);
            Assert.Equal(new string('e', 64), audit.Hospitals[0].AcroEvidenceSha256);
            Assert.EndsWith("Z\"", Newtonsoft.Json.JsonConvert.SerializeObject(audit.SubmittedAt));
        }

        // Whether each hospital's result went into the study's result, and why not, from its final phase and the version's outcome.
        [Theory]
        [InlineData("tre-a|tre-b", "Released", null, "Aggregated", "all_final", true, null)]
        [InlineData("tre-a", "Released", null, "Aggregated", "all_final", true, null)]
        [InlineData("tre-a|tre-b", "Released", null, "Incomplete", "minimum_unreachable", false, "no_pooled_result")]
        [InlineData("tre-a|tre-b", "Released", null, "ReadyForAggregation", "all_final", false, "not_finished")]
        [InlineData("tre-a|tre-b", "RejectedByInputChecks", "unsafe_code", "Incomplete", "minimum_unreachable", false, "rejected_by_input_checks")]
        [InlineData("tre-a|tre-b", "RejectedAtOutputApproval", "rejected_by_reviewer", "Aggregated", "all_final", false, "rejected_at_output_approval")]
        [InlineData("tre-a|tre-b", "Failed", "run_failed", "Aggregated", "all_final", false, "failed")]
        [InlineData("tre-a|tre-b", "Failed", "timeout", "Aggregated", "all_final", false, "timed_out")]
        [InlineData("tre-a|tre-b|tre-c", "Canceled", null, "Aggregated", "timeout", false, "timed_out")]
        [InlineData("tre-a|tre-b", "Canceled", null, "Incomplete", "timeout_below_minimum", false, "timed_out")]
        [InlineData("tre-a|tre-b", "Canceled", null, "Canceled", "canceled_by_researcher", false, "canceled")]
        [InlineData("tre-a|tre-b", "WaitingForOutputApproval", null, null, null, false, "not_finished")]
        // Cut off by the deadline, then the version stopped by the researcher before it was pooled: still timed out.
        [InlineData("tre-a|tre-b", "Canceled", null, "Canceled", "canceled_by_researcher", false, "timed_out", true)]
        // Still stopping in a version that has its outcome: as a cancelled hospital, not "not finished".
        [InlineData("tre-a|tre-b", "Canceling", null, "Canceled", "canceled_by_researcher", false, "canceled")]
        [InlineData("tre-a|tre-b", "Canceling", null, "Incomplete", "timeout_below_minimum", false, "timed_out", true)]
        public void The_audit_says_whether_each_hospital_contributed(string sites, string phase, string? errorCode, string? outcome,
            string? reason, bool contributed, string? notContributedReason, bool cutByDeadline = false)
        {
            var version = new FederatedStudyVersion
            {
                VersionId = Guid.NewGuid(), StudyId = "study-1", Version = 1, Sites = sites, CodeSha256 = new string('c', 64),
                TesTaskJson = "{}", SubmittedAt = At, DeadlineAt = At.AddDays(7),
                Outcome = outcome is null ? null : Enum.Parse<FederatedStudyOutcome>(outcome), OutcomeReason = reason
            };
            version.Parts.Add(new FederatedTask
            {
                TaskId = Guid.NewGuid(), TreId = 1, TreName = "tre-a", StudyId = "study-1", TesTaskJson = "{}", SubmittedAt = At,
                Phase = Enum.Parse<FederatedTaskPhase>(phase), ErrorCode = errorCode
            });
            if (cutByDeadline)
            {
                version.Parts[0].PhaseChanges.Add(new FederatedTaskPhaseChange
                    { Phase = FederatedTaskPhase.Canceling, At = At, ErrorCode = FederatedStudyOutcomes.DeadlineCause });
            }

            var hospital = Assert.Single(FederatedStudyVersions.ToAudit(version).Hospitals);

            Assert.Equal((contributed, notContributedReason), (hospital.Contributed, hospital.NotContributedReason));
        }

        [Fact]
        public async Task GetStudyAudit_lists_the_version_s_audit_log_entries_so_a_retry_stays_visible()
        {
            var version = Seed(bReleased: true, Encoding.UTF8.GetBytes("{\"pooled\":true}"));
            var other = Guid.NewGuid();
            FederatedAudit.Add(_db, LogType.FederatedAggregationRetried, new ClaimsPrincipal(new ClaimsIdentity([new Claim("preferred_username", "bob")], "t")), null,
                new { versionId = version.VersionId, after = "run_failed" });
            FederatedAudit.Add(_db, LogType.FederatedStudyCanceled, new ClaimsPrincipal(new ClaimsIdentity([new Claim("preferred_username", "eve")], "t")), null,
                new { versionId = other });
            _db.SaveChanges();

            var audit = Assert.IsType<FederatedStudyAuditView>(Assert.IsType<OkObjectResult>(await Studies().GetStudyAudit(version.VersionId.ToString())).Value);

            var entry = Assert.Single(audit.Log);
            Assert.Equal(("aggregation_retried", "bob"), (entry.Type, entry.User));
            Assert.Contains("run_failed", entry.Details);
        }

        [Fact]
        public async Task GetStudyAudit_of_an_incomplete_version_says_why_there_is_no_pooled_result()
        {
            var version = Seed(bReleased: false);

            var audit = Assert.IsType<FederatedStudyAuditView>(Assert.IsType<OkObjectResult>(await Studies().GetStudyAudit(version.VersionId.ToString())).Value);

            Assert.Equal(("incomplete", "minimum_unreachable", (string?)null), (audit.Outcome, audit.OutcomeReason, audit.PooledResultSha256));
            var rejected = audit.Hospitals.Single(h => h.Tre == "tre-b").Phases.Last();
            Assert.Equal(("rejected_at_output_approval", "rejected_by_reviewer"), (rejected.Phase, rejected.ErrorCode));
            AssertError(await Studies().GetStudyAudit(Guid.NewGuid().ToString()), 404, "study_not_found");
        }

        [Theory]
        [InlineData(nameof(FederatedTaskController.GetStudyResult), "dare-control-admin,dare-federated-submitter")]
        [InlineData(nameof(FederatedTaskController.GetStudyAudit), "dare-control-admin")]
        public void Study_reads_need_these_roles(string action, string roles)
        {
            Assert.Equal(roles, typeof(FederatedTaskController).GetMethod(action)!.GetCustomAttribute<AuthorizeAttribute>()!.Roles);
        }

        // A submitter fetches the pooled result of its own studies only; another submitter's, or one recorded before submitters
        // were, is not found.
        [Fact]
        public async Task A_submitter_gets_its_own_pooled_result_and_not_anothers()
        {
            var pooled = Encoding.UTF8.GetBytes("{\"pooled\":true}");
            var version = Seed(bReleased: true, pooled);
            version.SubmitterId = "sub-a";
            _db.SaveChanges();

            var file = Assert.IsType<FileContentResult>(await StudiesAsSubmitter("sub-a").GetStudyResult(version.VersionId.ToString()));
            Assert.Equal(pooled, file.FileContents);
            AssertError(await StudiesAsSubmitter("sub-b").GetStudyResult(version.VersionId.ToString()), 404, "study_not_found");

            version.SubmitterId = null;
            _db.SaveChanges();
            AssertError(await StudiesAsSubmitter("sub-a").GetStudyResult(version.VersionId.ToString()), 404, "study_not_found");
        }
    }
}
