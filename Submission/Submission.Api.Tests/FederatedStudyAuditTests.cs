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
        private readonly SaveFailingDb _db;
        private readonly FakeResultStore _store = new();

        /// <summary>The database, with a switch to make the next saves fail (a database that doesn't answer).</summary>
        private sealed class SaveFailingDb(DbContextOptions<ApplicationDbContext> options) : ApplicationDbContext(options)
        {
            public bool FailSaves { get; set; }

            public override Task<int> SaveChangesAsync(CancellationToken cancellationToken = default) =>
                FailSaves ? throw new InvalidOperationException("the database did not answer") : base.SaveChangesAsync(cancellationToken);
        }

        public FederatedStudyAuditTests()
        {
            _db = new SaveFailingDb(new DbContextOptionsBuilder<ApplicationDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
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
                    ? [new Claim("preferred_username", user), new Claim("sub", user + "-sub"), new Claim(ClaimTypes.Role, "orchestrator-admin")]
                    : [new Claim("preferred_username", user)], "test", "preferred_username", ClaimTypes.Role))
            }
        };

        /// <summary>DAAMS's client: the submitter role and its Keycloak subject.</summary>
        private static ControllerContext AsSubmitter(string sub) => new()
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(
                    [new Claim("preferred_username", "service-account-daams"), new Claim("sub", sub), new Claim(ClaimTypes.Role, "federated-submitter")],
                    "test", "preferred_username", ClaimTypes.Role))
            }
        };

        private FederatedTaskController Studies(string user = "orchestrator-admin") =>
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
                TesTaskJson = "{}", SubmittedAt = At, SubmittedBy = "orchestrator-admin", DeadlineAt = At.AddDays(7)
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
                    part.ResultCiphertextSha256 = new string(treId == 1 ? 'c' : 'd', 64);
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

        /// <summary>A version for tre-a and tre-b, both running, no outcome yet.</summary>
        private FederatedStudyVersion SeedRunning()
        {
            var version = new FederatedStudyVersion
            {
                VersionId = Guid.NewGuid(), StudyId = "study-1", Version = 1, Sites = "tre-a|tre-b", CodeSha256 = new string('c', 64),
                TesTaskJson = "{}", SubmittedAt = At, SubmittedBy = "orchestrator-admin", DeadlineAt = At.AddDays(7)
            };
            foreach (var (treId, tre) in new[] { (1, "tre-a"), (2, "tre-b") })
            {
                var part = new FederatedTask { TaskId = Guid.NewGuid(), TreId = treId, TreName = tre, StudyId = "study-1", TesTaskJson = "{}", SubmittedAt = At };
                part.MoveTo(FederatedTaskPhase.Queued, At, FederatedActor.User("orchestrator-admin"));
                part.MoveTo(FederatedTaskPhase.Running, At.AddMinutes(1), FederatedActor.Hospital(tre));
                version.Parts.Add(part);
            }

            _db.FederatedStudyVersions.Add(version);
            _db.SaveChanges();
            return version;
        }

        private async Task<FederatedPhaseAudit> LastPhaseOfAsync(FederatedStudyVersion version, string tre)
        {
            var audit = Assert.IsType<FederatedStudyAuditView>(Assert.IsType<OkObjectResult>(await Studies().GetStudyAudit(version.VersionId.ToString())).Value);
            return audit.Hospitals.Single(h => h.Tre == tre).Phases.Last();
        }

        // The hospital moves its own part; an admin's cancel, the deadline and a TRE rename move it too, and are named.
        [Theory]
        [InlineData("hospital", "waiting_for_output_approval", "hospital", "tre-b")]
        [InlineData("cancel", "canceling", "user", "orchestrator-admin")]
        [InlineData("deadline", "canceling", "orchestrator", "orchestrator")]
        [InlineData("rename", "failed", "user", "tre-admin")]
        public async Task Each_phase_change_names_its_actor(string path, string phase, string kind, string name)
        {
            var version = SeedRunning();
            var partB = version.Parts.Single(p => p.TreName == "tre-b");
            switch (path)
            {
                case "hospital":
                    var agent = new FederatedTaskController(_db, _store, IntakeSettings.Default(), new AgentPollDispatch(), new FakeDaamsPermits(), new FakeTaskSigner())
                    {
                        ControllerContext = new ControllerContext
                        {
                            HttpContext = new DefaultHttpContext
                            {
                                User = new ClaimsPrincipal(new ClaimsIdentity(
                                    [new Claim("azp", "tre-b-client"), new Claim("preferred_username", "service-account-tre-b-client")], "test"))
                            }
                        }
                    };
                    Assert.IsType<OkObjectResult>(await agent.ReportProgress(new FederatedTaskProgressReport
                        { TaskId = partB.TaskId.ToString(), Phase = "waiting_for_output_approval" }));
                    break;
                case "cancel":
                    Assert.IsType<OkObjectResult>(await Studies().Cancel(version.VersionId.ToString()));
                    break;
                case "deadline":
                    await FederatedStudySweep.SweepOnceAsync(_db, At.AddDays(8), 1440, CancellationToken.None);
                    break;
                case "rename":
                    _db.Tres.Single(t => t.Id == 2).Name = "tre-b2";
                    await FederatedTaskRenames.SaveWithSweepAsync(_db, 2, "tre-b2", FederatedActor.User("tre-admin"));
                    break;
            }

            var last = await LastPhaseOfAsync(version, "tre-b");
            Assert.Equal((phase, kind, name), (last.Phase, last.Actor!.Kind, last.Actor.Name));
        }

        // Rows from before the actor was stored get one when read: queued is the submitter's, a reported phase the
        // hospital's, a cancel the person who stopped the study or else the orchestrator.
        [Theory]
        [InlineData(null, "orchestrator", "orchestrator")]
        [InlineData("dana", "user", "dana")]
        [InlineData(FederatedStop.Orchestrator, "orchestrator", "orchestrator")]
        public async Task An_older_phase_change_without_an_actor_is_given_one_when_read(string? stoppedBy, string kind, string name)
        {
            var version = Seed(bReleased: false);
            var audit = Assert.IsType<FederatedStudyAuditView>(Assert.IsType<OkObjectResult>(await Studies().GetStudyAudit(version.VersionId.ToString())).Value);
            var b = audit.Hospitals.Single(h => h.Tre == "tre-b").Phases;
            Assert.Equal(("user", "orchestrator-admin"), (b[0].Actor!.Kind, b[0].Actor!.Name));
            Assert.Equal(("hospital", "tre-b", "small cells"), (b.Last().Actor!.Kind, b.Last().Actor!.Name, b.Last().ErrorMessage));

            var open = SeedRunning();
            foreach (var part in open.Parts) part.PhaseChanges.ForEach(c => { c.ActorKind = null; c.ActorName = null; });
            open.StoppedBy = stoppedBy;
            open.Parts[0].RequestCancel(At.AddMinutes(5));
            _db.SaveChanges();

            var canceling = await LastPhaseOfAsync(open, "tre-a");
            Assert.Equal(("canceling", kind, name), (canceling.Phase, canceling.Actor!.Kind, canceling.Actor.Name));
        }

        /// <summary>A version whose pooled result and tre-a's result are stored; returns tre-a's task id.</summary>
        private (FederatedStudyVersion Version, string TaskA, byte[] Pooled, byte[] Hospital) SeedReadable()
        {
            var pooled = Encoding.UTF8.GetBytes("{\"pooled\":true}");
            var version = Seed(bReleased: true, pooled);
            var hospital = Encoding.UTF8.GetBytes("{\"hospital\":\"a\"}");
            var partA = version.Parts.Single(p => p.TreName == "tre-a");
            partA.ResultBucket = _store.Bucket;
            partA.ResultKey = "1/a.json";
            // The stored file is the ciphertext; its plaintext's hash differs and is never shown.
            partA.ResultSha256 = new string('f', 64);
            partA.ResultCiphertextSha256 = FederatedResultDocumentJson.Sha256Hex(hospital);
            _store.Objects["1/a.json"] = hospital;
            _db.SaveChanges();
            return (version, partA.TaskId.ToString(), pooled, hospital);
        }

        // A served result is an entry with the reader and the SHA-256 served; a 404 writes nothing.
        [Theory]
        [InlineData("result_read")]
        [InlineData("hospital_result_read")]
        public async Task Reading_a_result_is_recorded(string type)
        {
            var (version, taskA, pooled, hospital) = SeedReadable();
            var read = type == "result_read"
                ? await Studies("reader").GetStudyResult(version.VersionId.ToString())
                : await Studies("reader").GetTaskResult(taskA);
            Assert.IsType<FileContentResult>(read);
            AssertError(type == "result_read"
                ? await Studies("reader").GetStudyResult(Guid.NewGuid().ToString())
                : await Studies("reader").GetTaskResult(Guid.NewGuid().ToString()), 404, type == "result_read" ? "study_not_found" : "task_not_found");

            var entry = Assert.Single(await LogOfAsync(version), e => e.Type.EndsWith("read"));
            Assert.Equal((type, "user", "reader"), (entry.Type, entry.Actor!.Kind, entry.Actor.Name));
            Assert.Contains(FederatedResultDocumentJson.Sha256Hex(type == "result_read" ? pooled : hospital), entry.Details);
            Assert.DoesNotContain(new string('f', 64), entry.Details);
        }

        // No read without its entry: when the entry can't be saved, nothing is served.
        [Theory]
        [InlineData("result_read")]
        [InlineData("hospital_result_read")]
        public async Task A_read_whose_entry_cannot_be_saved_serves_nothing(string type)
        {
            var (version, taskA, _, _) = SeedReadable();
            _db.FailSaves = true;

            AssertError(type == "result_read"
                ? await Studies("reader").GetStudyResult(version.VersionId.ToString())
                : await Studies("reader").GetTaskResult(taskA), 503, "storage_unavailable");
        }

        private async Task<List<FederatedTrailItem>> TrailOfAsync(FederatedStudyVersion version) =>
            Assert.IsType<FederatedStudyAuditView>(Assert.IsType<OkObjectResult>(await Studies().GetStudyAudit(version.VersionId.ToString())).Value).Trail;

        // One list in time order: the hospitals' phase changes and the audit entries, each with its actor. At the same
        // Each released result shows the hospital's signature and the key it was made with, and what became of that key, so a
        // reader can judge a result whose key was later removed as compromised.
        [Fact]
        public async Task GetStudyAudit_shows_each_results_signature_and_key()
        {
            var version = Seed(bReleased: true);
            var a = version.Parts.Single(p => p.TreName == "tre-a");
            (a.ResultSignature, a.ResultSignatureKid) = ("jws-a", "tre-a:1");
            _db.FederatedKeys.Add(new FederatedKey
            {
                Owner = "tre-a", Number = 1, Kid = "tre-a:1", PublicJwk = "{}", Fingerprint = "SHA256:fp-a", AddedAt = At.AddDays(-1),
                RemovedAt = At.AddDays(1), RemovalReason = FederatedKeys.Compromised
            });
            _db.SaveChanges();

            var audit = Assert.IsType<FederatedStudyAuditView>(Assert.IsType<OkObjectResult>(await Studies().GetStudyAudit(version.VersionId.ToString())).Value);

            var hospital = audit.Hospitals.Single(h => h.Tre == "tre-a");
            Assert.Equal(("tre-a:1", "SHA256:fp-a", (DateTime?)At.AddDays(1), FederatedKeys.Compromised),
                (hospital.SignatureKid, hospital.KeyFingerprint, hospital.KeyRemovedAt, hospital.KeyRemovalReason));
            Assert.Null(audit.Hospitals.Single(h => h.Tre == "tre-b").SignatureKid);
        }

        // instant an entry comes before a phase change, so the order is the same on every read.
        [Fact]
        public async Task GetStudyAudit_merges_the_entries_and_the_phase_changes_in_time_order()
        {
            var version = SeedRunning();
            version.Parts.Single(p => p.TreName == "tre-b").Reject(FederatedTaskPhase.RejectedAtOutputApproval, At.AddMinutes(2),
                FederatedTaskErrorCodes.RejectedByReviewer, "small cells", FederatedActor.Hospital("tre-b"));
            _db.AuditLogs.Add(new AuditLog { LogType = LogType.FederatedStudySubmitted, Date = At, LoggedInUserName = "orchestrator-admin",
                HistoricFormData = $"{{\"versionId\":\"{version.VersionId}\"}}" });
            _db.SaveChanges();
            Assert.IsType<OkObjectResult>(await Studies().Cancel(version.VersionId.ToString()));

            var trail = await TrailOfAsync(version);

            Assert.Equal(new[]
            {
                ("study_submitted", "user"), ("phase_changed", "user"), ("phase_changed", "user"), ("phase_changed", "hospital"),
                ("phase_changed", "hospital"), ("phase_changed", "hospital"), ("study_canceled", "user"), ("phase_changed", "user")
            }, trail.Select(i => (i.Type, i.Actor.Kind)));
            var rejection = trail.Single(i => i.Phase == "rejected_at_output_approval");
            Assert.Equal(("tre-b", "rejected_by_reviewer", "small cells", At.AddMinutes(2)), (rejection.Tre, rejection.ErrorCode, rejection.ErrorMessage, rejection.At));
            Assert.Equal(version.Parts.Single(p => p.TreName == "tre-b").TaskId, rejection.TaskId);
            Assert.Equal(trail.Select(i => (i.Type, i.Tre, i.Phase)), (await TrailOfAsync(version)).Select(i => (i.Type, i.Tre, i.Phase)));
        }

        private async Task<List<FederatedAuditLogEntry>> LogOfAsync(FederatedStudyVersion version) =>
            Assert.IsType<FederatedStudyAuditView>(Assert.IsType<OkObjectResult>(await Studies().GetStudyAudit(version.VersionId.ToString())).Value).Log;

        // What the orchestrator decides on its own, and what the aggregator reports, is in the trail with who decided it.
        [Theory]
        [InlineData("deadline", "outcome_decided", "orchestrator", "incomplete")]
        [InlineData("ready", "outcome_decided", "orchestrator", "ready_for_aggregation")]
        [InlineData("aggregation_timeout", "outcome_decided", "orchestrator", "failed")]
        [InlineData("permit_end_at_poll", "outcome_decided", "orchestrator", "canceled")]
        [InlineData("running", "aggregation_started", "aggregator", null)]
        [InlineData("failed", "outcome_decided", "aggregator", "failed")]
        public async Task Each_decision_of_the_orchestrator_is_an_entry(string path, string type, string kind, string? outcome)
        {
            FederatedStudyVersion version;
            const string aggregator = "service-account-federated-aggregator";
            switch (path)
            {
                case "deadline":
                    version = SeedRunning();
                    await FederatedStudySweep.SweepOnceAsync(_db, At.AddDays(8), 1440, CancellationToken.None);
                    break;
                case "ready":
                    version = SeedRunning();
                    foreach (var part in version.Parts) part.MoveTo(FederatedTaskPhase.Released, At.AddMinutes(2), FederatedActor.Hospital(part.TreName));
                    _db.SaveChanges();
                    await FederatedStudySweep.SweepOnceAsync(_db, At.AddMinutes(3), 1440, CancellationToken.None);
                    break;
                case "aggregation_timeout":
                    version = Seed(bReleased: true);
                    await FederatedStudySweep.SweepOnceAsync(_db, At.AddDays(3), 1440, CancellationToken.None);
                    break;
                case "permit_end_at_poll":
                    version = Seed(bReleased: true);
                    version.PermitEndsAt = At.AddMinutes(10);
                    _db.SaveChanges();
                    await Aggregation(aggregator).GetPendingAggregations();
                    // The sweep sees it already ended: still one entry.
                    await FederatedStudySweep.SweepOnceAsync(_db, DateTime.UtcNow, 1440, CancellationToken.None);
                    break;
                case "running":
                    version = Seed(bReleased: true);
                    version.AggregationStartedAt = null;
                    _db.SaveChanges();
                    Assert.IsType<OkObjectResult>(await Aggregation(aggregator).ReportAggregation(
                        new FederatedAggregationReportForm { VersionId = version.VersionId.ToString(), Phase = "running" }, null));
                    break;
                default:
                    version = Seed(bReleased: true);
                    Assert.IsType<OkObjectResult>(await Aggregation(aggregator).ReportAggregation(
                        new FederatedAggregationReportForm { VersionId = version.VersionId.ToString(), Phase = "failed", ErrorCode = "code_error" }, null));
                    break;
            }

            var entry = Assert.Single(await LogOfAsync(version), e => e.Type == type);
            Assert.Equal(kind, entry.Actor!.Kind);
            // The entry has the time of the change it records, so the trail puts it before the phases it caused.
            if (path == "deadline") Assert.Equal(At.AddDays(8), entry.At);
            Assert.Equal(kind == "aggregator" ? aggregator : "orchestrator", entry.Actor.Name);
            if (outcome != null) Assert.Contains($"\"outcome\":\"{outcome}\"", entry.Details);
            Assert.Contains(version.VersionId.ToString(), entry.Details);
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
        public async Task Cancel_retry_and_the_aggregator_s_reports_write_audit_entries()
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

            Assert.Equal(new[] { LogType.FederatedStudyCanceled, LogType.FederatedAggregationRetried, LogType.FederatedAggregationStarted, LogType.FederatedOutcomeDecided },
                _db.AuditLogs.OrderBy(a => a.Id).Select(a => a.LogType));
            Assert.Equal(new[] { "alice", "bob", "service-account-federated-aggregator", "service-account-federated-aggregator" },
                _db.AuditLogs.OrderBy(a => a.Id).Select(a => a.LoggedInUserName));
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

            var audit = Assert.Single(_db.AuditLogs, a => a.LogType == LogType.FederatedPooledResultStored);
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

            Assert.Equal(("study-1", 1, version.VersionId, "orchestrator-admin", version.CodeSha256), (audit.StudyId, audit.Version, audit.VersionId, audit.SubmittedBy, audit.CodeSha256));
            Assert.Equal(("result_ready", version.PooledResultSha256), (audit.Outcome, audit.PooledResultSha256));
            Assert.Contains("\"result_sha256\":", Newtonsoft.Json.JsonConvert.SerializeObject(audit));
            Assert.Equal(At.AddMinutes(4), audit.AggregationStartedAt);
            Assert.Equal(new[] { "tre-a", "tre-b" }, audit.Hospitals.Select(h => h.Tre));
            Assert.Equal(new[] { "queued", "running", "released" }, audit.Hospitals[0].Phases.Select(p => p.Phase));
            Assert.Equal(At.AddMinutes(2), audit.Hospitals[0].Phases[2].At);
            // The stored file's hash only: a small result could be guessed from its plaintext hash, and the signature's
            // and the ACRO evidence's hashes would give it away just the same.
            Assert.Equal(new string('c', 64), audit.Hospitals[0].ResultCiphertextSha256);
            var json = Newtonsoft.Json.JsonConvert.SerializeObject(audit);
            Assert.DoesNotContain(new string('a', 64), json);
            Assert.DoesNotContain(new string('e', 64), json);
            Assert.DoesNotContain("\"signature\"", json);
            Assert.DoesNotContain("acro_evidence_sha256", json);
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

        // Each hospital's clean-up as it reported it: its items, [] for nothing to clean, absent when it hasn't reported.
        [Fact]
        public async Task GetStudyAudit_shows_each_hospitals_cleanup()
        {
            var version = Seed(bReleased: true, Encoding.UTF8.GetBytes("{\"pooled\":true}"));
            var items = "[{\"item\":\"dataset_copy\",\"action\":\"deleted\",\"sha256\":\"" + new string('d', 64) + "\",\"at\":\"2026-12-09T10:00:00Z\"},"
                + "{\"item\":\"result\",\"action\":\"kept\",\"sha256\":\"" + new string('a', 64) + "\",\"at\":\"2026-12-09T10:05:00Z\"}]";
            version.Parts.Single(p => p.TreName == "tre-a").CleanupJson = items;
            version.Parts.Single(p => p.TreName == "tre-b").CleanupJson = "[]";
            _db.SaveChanges();

            var audit = Assert.IsType<FederatedStudyAuditView>(Assert.IsType<OkObjectResult>(await Studies().GetStudyAudit(version.VersionId.ToString())).Value);

            var a = audit.Hospitals.Single(h => h.Tre == "tre-a").Cleanup!;
            Assert.Equal(new[] { ("dataset_copy", "deleted"), ("result", "kept") }, a.Select(i => (i.Item, i.Action)));
            // The dataset copy's hash stays; the result's is its plaintext hash (even of a rejected result), so it is hidden.
            Assert.Equal(new[] { new string('d', 64), null }, a.Select(i => i.Sha256));
            Assert.Empty(audit.Hospitals.Single(h => h.Tre == "tre-b").Cleanup!);

            version.Parts.ForEach(p => p.CleanupJson = null);
            _db.SaveChanges();
            var none = Assert.IsType<FederatedStudyAuditView>(Assert.IsType<OkObjectResult>(await Studies().GetStudyAudit(version.VersionId.ToString())).Value);
            Assert.All(none.Hospitals, h => Assert.Null(h.Cleanup));
            Assert.DoesNotContain("\"cleanup\"", Newtonsoft.Json.JsonConvert.SerializeObject(none));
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

            var entry = Assert.Single(audit.Log, e => e.Type == "aggregation_retried");
            Assert.Equal(("aggregation_retried", "bob"), (entry.Type, entry.User));
            Assert.Contains("run_failed", entry.Details);
            Assert.Equal(("user", "bob"), (entry.Actor!.Kind, entry.Actor.Name));

            // An entry written before the actor was stored, with no user: the orchestrator.
            _db.AuditLogs.Add(new AuditLog { LogType = LogType.FederatedStudyCanceled, Date = At, HistoricFormData = $"{{\"versionId\":\"{version.VersionId}\"}}" });
            _db.SaveChanges();
            var old = Assert.Single(await LogOfAsync(version), e => e.Type == "study_canceled");
            Assert.Equal(("orchestrator", "orchestrator"), (old.Actor!.Kind, old.Actor.Name));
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
        [InlineData(nameof(FederatedTaskController.GetStudyResult), "orchestrator-admin,federated-submitter")]
        [InlineData(nameof(FederatedTaskController.GetStudyAudit), "orchestrator-admin,orchestrator-auditor")]
        [InlineData(nameof(FederatedTaskController.GetStudy), "orchestrator-admin,orchestrator-auditor")]
        [InlineData(nameof(FederatedTaskController.GetStudyVersion), "orchestrator-admin,orchestrator-auditor")]
        [InlineData(nameof(FederatedTaskController.GetTask), "orchestrator-admin,orchestrator-auditor")]
        // The auditor reads trails and views, never a result file, and changes nothing.
        [InlineData(nameof(FederatedTaskController.GetTaskResult), "orchestrator-admin")]
        [InlineData(nameof(FederatedTaskController.Cancel), "orchestrator-admin")]
        [InlineData(nameof(FederatedTaskController.Enqueue), "orchestrator-admin")]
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
