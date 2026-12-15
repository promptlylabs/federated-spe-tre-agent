using System.Reflection;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using FiveSafesTes.Core.Models;
using FiveSafesTes.Core.Models.FederatedTasks;
using FiveSafesTes.Core.Models.Tes;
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
    public class FederatedAggregationTests
    {
        private static readonly DateTime Ready = new(2026, 11, 25, 12, 0, 0, DateTimeKind.Utc);
        private readonly ApplicationDbContext _db;
        private readonly FakeResultStore _store = new();

        public FederatedAggregationTests()
        {
            _db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
            _db.Tres.Add(new Tre { Id = 1, Name = "tre-a", AdminUsername = "a", KeycloakClientId = "tre-a-client", About = "", FormData = "" });
            _db.Tres.Add(new Tre { Id = 2, Name = "tre-b", AdminUsername = "b", KeycloakClientId = "tre-b-client", About = "", FormData = "" });
            _db.SaveChanges();
        }

        private FederatedAggregationController Controller() => new(_db, _store)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("preferred_username", "someone")], "test"))
                }
            }
        };

        /// <summary>A version for tre-a and tre-b with the given outcome; each value released and stored, null for a rejected part.</summary>
        private FederatedStudyVersion Seed(FederatedStudyOutcome? outcome, string? valueA, string? valueB, string? acroA = null)
        {
            var version = new FederatedStudyVersion
            {
                VersionId = Guid.NewGuid(),
                StudyId = "study-1",
                Version = (_db.FederatedStudyVersions.Max(v => (int?)v.Version) ?? 0) + 1,
                Sites = "tre-a|tre-b",
                CodeSha256 = new string('c', 64),
                TesTaskJson = "{\"tags\":{\"fed.sites\":\"tre-a|tre-b\"}}",
                SubmittedAt = Ready.AddHours(-1),
                DeadlineAt = Ready.AddDays(6),
                Outcome = outcome,
                ReadyAt = outcome == FederatedStudyOutcome.ReadyForAggregation ? Ready : null
            };
            // tre-b's part is added first, so fed.sites order (not insertion order) must decide the results order.
            foreach (var (treId, tre, value) in new[] { (2, "tre-b", valueB), (1, "tre-a", valueA) })
            {
                var part = new FederatedTask
                {
                    TaskId = Guid.NewGuid(), TreId = treId, TreName = tre, StudyId = "study-1", Operation = "run-analysis",
                    Dataset = "cohort_2024", TesTaskJson = "{}", SubmittedAt = version.SubmittedAt
                };
                part.MoveTo(FederatedTaskPhase.Queued, version.SubmittedAt);
                part.MoveTo(FederatedTaskPhase.Running, version.SubmittedAt);
                if (value is null)
                {
                    part.Reject(FederatedTaskPhase.RejectedAtOutputApproval, version.SubmittedAt, FederatedTaskErrorCodes.RejectedByReviewer, "small cells");
                }
                else
                {
                    var bytes = FederatedResultDocumentJson.SerializeAnalysis(new FederatedAnalysisResultDocument
                    {
                        TaskId = part.TaskId.ToString(), Tre = tre, StudyId = "study-1", Operation = "run-analysis", Dataset = "cohort_2024",
                        DatasetSha256 = new string('d', 64), CompletedAt = Ready,
                        Result = new FederatedAnalysisResult
                        {
                            N = 1, Value = JsonDocument.Parse(value).RootElement.Clone(),
                            Acro = tre == "tre-a" && acroA != null ? JsonDocument.Parse(acroA).RootElement.Clone() : null
                        }
                    });
                    part.MoveTo(FederatedTaskPhase.Released, version.SubmittedAt);
                    part.ResultBucket = _store.Bucket;
                    part.ResultSha256 = FederatedResultDocumentJson.Sha256Hex(bytes);
                    part.ResultKey = FederatedResultKeys.For(treId, part.TaskId, part.ResultSha256);
                    // What the bucket holds is the ciphertext; these tests store the document itself in its place.
                    part.ResultCiphertextSha256 = part.ResultSha256;
                    _store.Objects[part.ResultKey] = bytes;
                }
                version.Parts.Add(part);
            }

            _db.FederatedStudyVersions.Add(version);
            _db.SaveChanges();
            return version;
        }

        private FederatedStudyVersion Reload(FederatedStudyVersion version)
        {
            _db.ChangeTracker.Clear();
            return _db.FederatedStudyVersions.Single(v => v.Id == version.Id);
        }

        private static List<FederatedAggregationJob> Jobs(IActionResult result) =>
            Assert.IsType<List<FederatedAggregationJob>>(Assert.IsType<OkObjectResult>(result).Value);

        private static void AssertError(IActionResult result, int status, string code)
        {
            var obj = Assert.IsType<ObjectResult>(result);
            Assert.Equal(status, obj.StatusCode);
            Assert.Equal(code, Assert.IsType<FederatedApiError>(obj.Value).ErrorCode);
        }

        private const string Checks = "{\"minimum\":10,\"withheldCells\":0,\"valueChecked\":false}";

        private static byte[] Pooled(FederatedStudyVersion v, int sites = 2, long n = 4, string value = "{\"n\":4,\"mean_age\":35.0}",
            string? checks = Checks, IEnumerable<FederatedResultNote>? notes = null) =>
            Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
            {
                schemaVersion = 1, studyId = v.StudyId, version = v.Version, versionId = v.VersionId, codeSha256 = v.CodeSha256,
                sites, completedAt = Ready,
                notes = (notes ?? FederatedPooledResultDocument.NotesFor(sites)).Select(x => new { code = x.Code, text = x.Text }),
                result = checks == null
                    ? (object)new { kind = "aggregate", n, value = JsonDocument.Parse(value).RootElement, tables = Array.Empty<object>() }
                    : new { kind = "aggregate", n, value = JsonDocument.Parse(value).RootElement, tables = Array.Empty<object>(), checks = JsonDocument.Parse(checks).RootElement }
            }));

        private static byte[] WithNullNotes(byte[] document)
        {
            var json = System.Text.Json.Nodes.JsonNode.Parse(document)!.AsObject();
            json["notes"] = null;
            return Encoding.UTF8.GetBytes(json.ToJsonString());
        }

        private static IFormFile File(byte[] bytes) => new FormFile(new MemoryStream(bytes), 0, bytes.Length, FederatedReportFields.ResultFile, "pooled.json");

        private Task<IActionResult> Report(FederatedStudyVersion v, string phase, string? errorCode = null, byte[]? file = null, int? errorLine = null) =>
            Controller().ReportAggregation(new FederatedAggregationReportForm { VersionId = v.VersionId.ToString(), Phase = phase, ErrorCode = errorCode, ErrorLine = errorLine },
                file is null ? null : File(file));

        /// <summary>
        /// The line of the researcher's file that failed helps them fix aggregate(); it's a number, so no text from the code
        /// reaches Submission. Only code_error takes one.
        /// </summary>
        [Fact]
        public async Task Code_error_keeps_the_line_number_and_nothing_else()
        {
            var version = Seed(FederatedStudyOutcome.ReadyForAggregation, "{\"n\":3}", "{\"n\":1}");
            var other = Seed(FederatedStudyOutcome.ReadyForAggregation, "{\"n\":3}", "{\"n\":1}");

            Assert.IsType<OkObjectResult>(await Report(version, "failed", "code_error", errorLine: 7));
            AssertError(await Report(other, "failed", "run_failed", errorLine: 7), 400, "invalid_task");
            AssertError(await Report(other, "failed", "code_error", errorLine: 0), 400, "invalid_task");

            Assert.EndsWith("(analysis.py line 7)", Reload(version).OutcomeMessage);
            // In its own field too, next to error_code, so DAAMS can show the line in its own words.
            var stored = Reload(version);
            Assert.Equal(7, stored.AggregationErrorLine);
            var metadata = FederatedStudyVersions.ToTesTask(stored).Logs![0].Metadata!;
            Assert.Equal(("code_error", "7"), (metadata["error_code"], metadata["error_line"]));
        }

        [Fact]
        public async Task A_code_error_without_a_line_has_no_error_line()
        {
            var version = Seed(FederatedStudyOutcome.ReadyForAggregation, "{\"n\":3}", "{\"n\":1}");

            Assert.IsType<OkObjectResult>(await Report(version, "failed", "code_error"));

            var stored = Reload(version);
            Assert.Null(stored.AggregationErrorLine);
            Assert.False(FederatedStudyVersions.ToTesTask(stored).Logs![0].Metadata!.ContainsKey("error_line"));
        }

        [Fact]
        public async Task GetPending_hands_out_ready_versions_with_their_encrypted_results()
        {
            const string acro = "{\"tables\":[{\"method\":\"crosstab\",\"statistic\":\"count\",\"rows\":[\"F\"],\"columns\":[\"n\"],\"count\":[[2]]}]}";
            var ready = Seed(FederatedStudyOutcome.ReadyForAggregation, "{\"n\":3,\"mean_age\":40}", "{\"n\":1,\"mean_age\":20}", acro);
            Seed(null, "{\"n\":3}", "{\"n\":1}");
            Seed(FederatedStudyOutcome.Incomplete, "{\"n\":3}", null);
            Seed(FederatedStudyOutcome.Aggregated, "{\"n\":3}", "{\"n\":1}");

            var job = Assert.Single(Jobs(await Controller().GetPendingAggregations()));

            Assert.Equal(ready.VersionId, job.VersionId);
            Assert.Equal(("study-1", ready.Version, ready.CodeSha256, ready.TesTaskJson), (job.StudyId, job.Version, job.CodeSha256, job.TesTaskJson));
            // Each hospital's stored file as it is (the ciphertext), in fed.sites order, with the hash its reviewer approved and
            // what the aggregator checks the decrypted document against. Submission reads none of it.
            var parts = ready.Parts.OrderBy(p => p.TreName).ToList();
            Assert.Equal(parts.Select(p => (p.TaskId, p.TreName, p.ResultSha256!, "run-analysis", "cohort_2024")),
                job.Results.Select(r => (r.TaskId, r.Tre, r.ResultSha256, r.Operation, r.Dataset)));
            Assert.Equal(_store.Objects[parts[0].ResultKey!], Convert.FromBase64String(job.Results[0].CiphertextBase64));
            Assert.Equal("[]", job.ResultsJson);
            Assert.Equal("[]", job.EvidenceJson);
        }

        // The aggregator checks each signature with the key it was made with, from the registry's history: a key rotated after
        // the release still holds (it was current at release); one removed as compromised marks the result untrusted.
        [Theory]
        [InlineData(null, false)]
        [InlineData(FederatedKeys.Rotated, false)]
        // A key that expired still vouches for what it signed before (spec TC-06).
        [InlineData(FederatedKeys.Expired, false)]
        [InlineData(FederatedKeys.Compromised, true)]
        public async Task GetPending_gives_each_result_its_signature_and_key(string? removedAs, bool untrusted)
        {
            var ready = Seed(FederatedStudyOutcome.ReadyForAggregation, "{\"n\":3}", "{\"n\":1}");
            foreach (var part in ready.Parts)
            {
                (part.ResultSignature, part.ResultSignatureKid) = ("jws-" + part.TreName, part.TreName + ":1");
                _db.FederatedKeys.Add(new FederatedKey
                {
                    Owner = part.TreName, Number = 1, Kid = part.TreName + ":1", PublicJwk = "{\"jwk\":\"" + part.TreName + "\"}", Fingerprint = "SHA256:x",
                    AddedAt = Ready.AddDays(-1),
                    RemovedAt = part.TreName == "tre-a" && removedAs != null ? Ready.AddMinutes(1) : null,
                    RemovalReason = part.TreName == "tre-a" ? removedAs : null
                });
            }
            _db.SaveChanges();

            var job = Assert.Single(Jobs(await Controller().GetPendingAggregations()));

            var a = job.Results.Single(r => r.Tre == "tre-a");
            Assert.Equal(("jws-tre-a", "tre-a:1", "{\"jwk\":\"tre-a\"}", untrusted), (a.Signature, a.SignatureKid, a.KeyJwk, a.KeyCompromised));
            Assert.False(job.Results.Single(r => r.Tre == "tre-b").KeyCompromised);
        }

        [Theory]
        [InlineData("changed")]
        [InlineData("missing")]
        public async Task GetPending_fails_a_version_whose_site_file_cannot_be_read_back(string how)
        {
            var version = Seed(FederatedStudyOutcome.ReadyForAggregation, "{\"n\":3}", "{\"n\":1}");
            var key = version.Parts.First(p => p.TreName == "tre-a").ResultKey!;
            if (how == "changed") _store.Objects[key] = Encoding.UTF8.GetBytes("{}");
            else _store.Objects.Remove(key);

            Assert.Empty(Jobs(await Controller().GetPendingAggregations()));

            var stored = Reload(version);
            Assert.Equal((FederatedStudyOutcome.Failed, "internal_error"), (stored.Outcome, stored.AggregationErrorCode));
        }

        // Submission can't read the results: the aggregator sends each hospital's figures with its reports, also a failure,
        // and the research environment's reviewer's per-hospital n comes from them.
        [Theory]
        [InlineData("running", null)]
        [InlineData("failed", "small_numbers")]
        public async Task ReportAggregation_stores_each_hospitals_figures(string phase, string? code)
        {
            var version = Seed(FederatedStudyOutcome.ReadyForAggregation, "{\"n\":3}", "{\"n\":1}");
            var a = version.Parts.Single(p => p.TreName == "tre-a");
            var b = version.Parts.Single(p => p.TreName == "tre-b");
            var figures = Newtonsoft.Json.JsonConvert.SerializeObject(new[]
            {
                new FederatedHospitalFigures { TaskId = a.TaskId, N = 30, DatasetSha256 = new string('1', 64), AcroEvidenceSha256 = new string('e', 64) },
                new FederatedHospitalFigures { TaskId = b.TaskId, N = 4, DatasetSha256 = new string('2', 64) },
                new FederatedHospitalFigures { TaskId = Guid.NewGuid(), N = 99 } // not this version's: ignored
            });

            Assert.IsType<OkObjectResult>(await Controller().ReportAggregation(
                new FederatedAggregationReportForm { VersionId = version.VersionId.ToString(), Phase = phase, ErrorCode = code, HospitalsJson = figures }, null));

            var stored = _db.FederatedTasks.AsNoTracking().Where(t => t.TaskId == a.TaskId || t.TaskId == b.TaskId).OrderBy(t => t.TreName).ToList();
            Assert.Equal(new[] { ("tre-a", (long?)30, new string('1', 64), (string?)new string('e', 64)), ("tre-b", (long?)4, new string('2', 64), null) },
                stored.Select(p => (p.TreName, p.ResultN, p.DatasetSha256!, p.AcroEvidenceSha256)));
        }

        [Fact]
        public async Task GetPending_skips_a_version_when_storage_is_down()
        {
            var version = Seed(FederatedStudyOutcome.ReadyForAggregation, "{\"n\":3}", "{\"n\":1}");
            _store.FailGets = true;

            Assert.Empty(Jobs(await Controller().GetPendingAggregations()));

            Assert.Equal(FederatedStudyOutcome.ReadyForAggregation, Reload(version).Outcome);
        }

        [Fact]
        public async Task Running_records_the_first_start_only()
        {
            var version = Seed(FederatedStudyOutcome.ReadyForAggregation, "{\"n\":3}", "{\"n\":1}");

            Assert.IsType<OkObjectResult>(await Report(version, "running"));
            var first = Reload(version).AggregationStartedAt;
            Assert.IsType<OkObjectResult>(await Report(version, "running"));

            Assert.NotNull(first);
            Assert.Equal(first, Reload(version).AggregationStartedAt);
        }

        [Fact]
        public async Task Aggregated_stores_the_pooled_result()
        {
            var version = Seed(FederatedStudyOutcome.ReadyForAggregation, "{\"n\":3}", "{\"n\":1}");
            var bytes = Pooled(version);

            Assert.IsType<OkObjectResult>(await Report(version, "aggregated", file: bytes));

            var stored = Reload(version);
            var sha = FederatedResultDocumentJson.Sha256Hex(bytes);
            Assert.Equal(FederatedStudyOutcome.Aggregated, stored.Outcome);
            // No running report came first (it was lost, or a retry collected an earlier run): the audit trail still has a start.
            Assert.NotNull(stored.AggregationStartedAt);
            Assert.Equal((_store.Bucket, $"studies/{version.VersionId:D}/{sha}.json", sha), (stored.PooledResultBucket, stored.PooledResultKey, stored.PooledResultSha256));
            Assert.Equal(bytes, _store.Objects[stored.PooledResultKey!]);

            // The identical report again (a lost response) changes nothing.
            Assert.IsType<OkObjectResult>(await Report(version, "aggregated", file: bytes));
        }

        [Theory]
        [InlineData("versionId")]
        [InlineData("sites")]
        [InlineData("n")]
        [InlineData("kind")]
        [InlineData("no checks")]
        [InlineData("value checked")]
        [InlineData("none")]
        [InlineData("no notes")]
        [InlineData("other note text")]
        [InlineData("extra note")]
        [InlineData("null notes")]
        public async Task Aggregated_with_a_document_that_does_not_match_is_refused(string wrong)
        {
            var version = Seed(FederatedStudyOutcome.ReadyForAggregation, "{\"n\":3}", "{\"n\":1}");
            var other = new FederatedStudyVersion { VersionId = Guid.NewGuid(), StudyId = version.StudyId, Version = version.Version, CodeSha256 = version.CodeSha256 };
            byte[]? bytes = wrong switch
            {
                "versionId" => Pooled(other),
                "sites" => Pooled(version, sites: 3),
                "n" => Pooled(version, n: 5),
                "kind" => Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(Pooled(version)).Replace("\"aggregate\"", "\"analysis\"")),
                // The marker that aggregate()'s values were not checked for small numbers must be there, and must say so.
                "no checks" => Pooled(version, checks: null),
                "value checked" => Pooled(version, checks: Checks.Replace("false", "true")),
                // A result pooled from several hospitals must carry the duplicates note, exactly and only once.
                "no notes" => Pooled(version, notes: []),
                "other note text" => Pooled(version, notes: [new FederatedResultNote
                    { Code = "duplicates_possible", Text = FederatedPooledResultDocument.DuplicatesPossible.Text + " " }]),
                "extra note" => Pooled(version, notes: [FederatedPooledResultDocument.DuplicatesPossible, FederatedPooledResultDocument.DuplicatesPossible]),
                "null notes" => WithNullNotes(Pooled(version)),
                _ => null
            };

            var result = await Report(version, "aggregated", file: bytes);

            AssertError(result, 400, wrong == "none" ? "invalid_task" : "invalid_result");
            Assert.Equal(FederatedStudyOutcome.ReadyForAggregation, Reload(version).Outcome);
            Assert.DoesNotContain(_store.Objects.Keys, k => k.StartsWith("studies/"));
        }

        [Theory]
        [InlineData("invalid_task")]
        [InlineData("image_not_approved")]
        [InlineData("unsafe_code")]
        [InlineData("code_error")]
        [InlineData("invalid_result")]
        [InlineData("result_too_large")]
        [InlineData("timeout")]
        [InlineData("out_of_memory")]
        [InlineData("run_failed")]
        [InlineData("internal_error")]
        [InlineData("result_unreadable")]
        public async Task Failed_records_the_code_with_a_fixed_message(string code)
        {
            var version = Seed(FederatedStudyOutcome.ReadyForAggregation, "{\"n\":3}", "{\"n\":1}");

            Assert.IsType<OkObjectResult>(await Report(version, "failed", code));

            var stored = Reload(version);
            Assert.Equal((FederatedStudyOutcome.Failed, code), (stored.Outcome, stored.AggregationErrorCode));
            Assert.NotNull(stored.AggregationStartedAt);
            Assert.False(string.IsNullOrWhiteSpace(stored.OutcomeMessage));
        }

        [Theory]
        [InlineData("failed", "boom")]
        [InlineData("failed", null)]
        [InlineData("aggregation_timeout", null)]
        [InlineData("done", null)]
        public async Task Bad_reports_are_refused(string phase, string? code)
        {
            var version = Seed(FederatedStudyOutcome.ReadyForAggregation, "{\"n\":3}", "{\"n\":1}");

            AssertError(await Report(version, phase, code), 400, "invalid_task");
            Assert.Equal(FederatedStudyOutcome.ReadyForAggregation, Reload(version).Outcome);
        }

        [Fact]
        public async Task Reports_on_a_version_that_is_not_ready_are_refused()
        {
            var incomplete = Seed(FederatedStudyOutcome.Incomplete, "{\"n\":3}", null);
            var timedOut = Seed(FederatedStudyOutcome.ReadyForAggregation, "{\"n\":3}", "{\"n\":1}");
            FederatedStudyOutcomes.TimeOutAggregation(timedOut, Ready.AddDays(2), 1440);
            _db.SaveChanges();

            AssertError(await Report(incomplete, "running"), 409, "task_already_finished");
            // A pooled result that arrives after the timeout is not taken: the admin retries instead.
            AssertError(await Report(timedOut, "aggregated", file: Pooled(timedOut)), 409, "task_already_finished");
            Assert.DoesNotContain(_store.Objects.Keys, k => k.StartsWith("studies/"));
            AssertError(await Controller().ReportAggregation(new FederatedAggregationReportForm { VersionId = Guid.NewGuid().ToString(), Phase = "running" }, null),
                404, "study_not_found");
        }

        [Theory]
        [InlineData(FederatedStudyOutcome.Failed, "aggregation_timeout", 200)]
        [InlineData(FederatedStudyOutcome.Failed, "run_failed", 200)]
        [InlineData(FederatedStudyOutcome.Failed, "internal_error", 200)]
        [InlineData(FederatedStudyOutcome.Failed, "result_unreadable", 200)]
        [InlineData(FederatedStudyOutcome.Failed, "code_error", 409)]
        [InlineData(FederatedStudyOutcome.Aggregated, null, 409)]
        [InlineData(FederatedStudyOutcome.ReadyForAggregation, null, 409)]
        public async Task Retry_reopens_only_infrastructure_failures(FederatedStudyOutcome outcome, string? code, int status)
        {
            var version = Seed(outcome, "{\"n\":3}", "{\"n\":1}");
            version.AggregationErrorCode = code;
            version.AggregationErrorLine = 7;
            version.AggregationStartedAt = Ready;
            version.ReadyAt = Ready;
            _db.SaveChanges();

            var result = await Controller().RetryAggregation(version.VersionId.ToString());

            var stored = Reload(version);
            if (status == 200)
            {
                Assert.IsType<OkObjectResult>(result);
                Assert.Equal(FederatedStudyOutcome.ReadyForAggregation, stored.Outcome);
                Assert.Null(stored.AggregationErrorCode);
                Assert.Null(stored.AggregationErrorLine);
                Assert.Null(stored.AggregationStartedAt);
                Assert.True(stored.ReadyAt > Ready);
            }
            else
            {
                AssertError(result, 409, "task_already_finished");
                Assert.Equal(outcome, stored.Outcome);
            }
        }

        /// <summary>Once the data permit has ended nothing is pooled: not a version handed out before, nor one an admin retries.</summary>
        [Fact]
        public async Task Nothing_is_pooled_after_the_permit_ended()
        {
            var reported = Seed(FederatedStudyOutcome.ReadyForAggregation, "{\"n\":3}", "{\"n\":1}");
            var pending = Seed(FederatedStudyOutcome.ReadyForAggregation, "{\"n\":3}", "{\"n\":1}");
            var failed = Seed(FederatedStudyOutcome.Failed, "{\"n\":3}", "{\"n\":1}");
            failed.AggregationErrorCode = FederatedTaskErrorCodes.AggregationTimeout;
            foreach (var v in new[] { reported, pending, failed })
            {
                v.PermitEndsAt = DateTime.UtcNow.AddMinutes(-1);
            }
            _db.SaveChanges();

            AssertError(await Report(reported, "aggregated", file: Pooled(reported)), 409, "task_already_finished");
            Assert.Empty(Jobs(await Controller().GetPendingAggregations()));
            AssertError(await Controller().RetryAggregation(failed.VersionId.ToString()), 409, "task_already_finished");

            foreach (var v in new[] { reported, pending })
            {
                var stored = Reload(v);
                Assert.Equal((FederatedStudyOutcome.Canceled, "permit_ended"), (stored.Outcome, stored.OutcomeReason));
            }
            Assert.Equal(FederatedStudyOutcome.Failed, Reload(failed).Outcome);
            Assert.DoesNotContain(_store.Objects.Keys, k => k.StartsWith("studies/"));
        }

        [Fact]
        public async Task Retry_of_an_unknown_version_is_404()
        {
            AssertError(await Controller().RetryAggregation(Guid.NewGuid().ToString()), 404, "study_not_found");
        }

        [Theory]
        [InlineData(nameof(FederatedAggregationController.GetPendingAggregations), "federated-aggregator")]
        [InlineData(nameof(FederatedAggregationController.ReportAggregation), "federated-aggregator")]
        [InlineData(nameof(FederatedAggregationController.RetryAggregation), "orchestrator-admin")]
        public void Routes_need_their_role(string action, string role)
        {
            var authorize = typeof(FederatedAggregationController).GetMethod(action)!.GetCustomAttribute<AuthorizeAttribute>();

            Assert.Equal(role, authorize!.Roles);
        }
    }
}
