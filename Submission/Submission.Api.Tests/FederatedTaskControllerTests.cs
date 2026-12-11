using System.Reflection;
using System.Security.Claims;
using FiveSafesTes.Core.Models;
using FiveSafesTes.Core.Models.FederatedTasks;
using FiveSafesTes.Core.Models.Tes;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Newtonsoft.Json;
using Submission.Api.Controllers;
using Submission.Api.Repositories.DbContexts;
using Submission.Api.Models;
using Submission.Api.Services;
using Xunit;

namespace Submission.Api.Tests
{
    public class FederatedTaskControllerTests
    {
        private static ApplicationDbContext NewDb()
        {
            var db = OpenDb(Guid.NewGuid().ToString());
            db.Tres.Add(NewTre(1, "tre-a", "tre-a-admin", "tre-a-client"));
            db.Tres.Add(NewTre(2, "tre-b", "tre-b-admin", "tre-b-client"));
            RegisterReleaseKeys(db);
            db.SaveChanges();
            return db;
        }

        // Each hospital's release key (tre-a:1, tre-b:1), as an operator registers it; ReportAs signs releases with tre-a's.
        private static readonly System.Security.Cryptography.ECDsa TreAKey = System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256);
        private static readonly System.Security.Cryptography.ECDsa TreBKey = System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256);

        private static void RegisterReleaseKeys(ApplicationDbContext db)
        {
            foreach (var (owner, key) in new[] { ("tre-a", TreAKey), ("tre-b", TreBKey) })
            {
                var q = key.ExportParameters(false).Q;
                var jwk = new System.Text.Json.Nodes.JsonObject
                {
                    ["kty"] = "EC", ["crv"] = "P-256", ["x"] = FederatedKeys.Base64Url(q.X!), ["y"] = FederatedKeys.Base64Url(q.Y!)
                };
                db.FederatedKeys.Add(new FederatedKey
                {
                    Owner = owner, Number = 1, Kid = owner + ":1", PublicJwk = jwk.ToJsonString(), Fingerprint = FederatedKeys.Thumbprint(jwk),
                    AddedAt = DateTime.UtcNow.AddDays(-1), ExpiresAt = DateTime.UtcNow.AddDays(300)
                });
            }
        }

        // A second context on the same database stands in for a second request.
        private static ApplicationDbContext OpenDb(string name) =>
            new(new DbContextOptionsBuilder<ApplicationDbContext>().UseInMemoryDatabase(name).Options);

        // A context with a materialization interceptor gets its own EF service provider, and so its own in-memory
        // store, unless every context names the same root.
        private static ApplicationDbContext OpenDb(string name, Microsoft.EntityFrameworkCore.Storage.InMemoryDatabaseRoot root) =>
            new(new DbContextOptionsBuilder<ApplicationDbContext>().UseInMemoryDatabase(name, root).Options);

        private static Tre NewTre(int id, string name, string admin, string clientId) => new()
        {
            Id = id,
            Name = name,
            AdminUsername = admin,
            KeycloakClientId = clientId,
            About = "",
            FormData = ""
        };

        private static FederatedTaskController ControllerFor(ApplicationDbContext db, string username, FakeResultStore? store = null,
            FederatedTaskSettings? settings = null, IFederatedTaskDispatch? dispatch = null, FakeDaamsPermits? permits = null,
            FakeTaskSigner? signer = null)
        {
            // "orchestrator-admin" is the orchestrator admin, as the admin routes' [Authorize] guarantees in production.
            var identity = new ClaimsIdentity(username == "orchestrator-admin"
                ? [new Claim("preferred_username", username), new Claim("sub", "admin-sub"), new Claim(ClaimTypes.Role, "orchestrator-admin")]
                : [new Claim("preferred_username", username)], "test", "preferred_username", ClaimTypes.Role);
            return new FederatedTaskController(db, store ?? new FakeResultStore(), settings ?? IntakeSettings.Default(),
                dispatch ?? new AgentPollDispatch(), permits ?? new FakeDaamsPermits(), signer ?? new FakeTaskSigner())
            {
                ControllerContext = new ControllerContext
                {
                    HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(identity) }
                }
            };
        }

        private static FederatedTaskController AgentControllerFor(ApplicationDbContext db, string clientId, FakeResultStore? store = null) =>
            ControllerWithClaims(db, store, new Claim("azp", clientId), new Claim("preferred_username", "service-account-" + clientId));

        private static FederatedTaskController ControllerWithClaims(ApplicationDbContext db, params Claim[] claims) =>
            ControllerWithClaims(db, null, claims);

        private static FederatedTaskController ControllerWithClaims(ApplicationDbContext db, FakeResultStore? store, params Claim[] claims) =>
            new(db, store ?? new FakeResultStore(), IntakeSettings.Default(), new AgentPollDispatch(), new FakeDaamsPermits(), new FakeTaskSigner())
            {
                ControllerContext = new ControllerContext
                {
                    HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(claims, "test")) }
                }
            };

        private static FederatedApiError AssertError(IActionResult result, int status, string code)
        {
            var obj = Assert.IsType<ObjectResult>(result);
            Assert.Equal(status, obj.StatusCode);
            var error = Assert.IsType<FederatedApiError>(obj.Value);
            Assert.Equal(code, error.ErrorCode);
            Assert.False(string.IsNullOrWhiteSpace(error.ErrorMessage));
            return error;
        }

        // A study names two hospitals: intake refuses fewer.
        private static TesTask AnalysisTask(string tre = "tre-a|tre-b", string dataset = "cohort_2024") =>
            FakeDaamsPermits.WithPermit(FederatedTesProfile.BuildCodeTask(dataset, Code, "study-1", tre));

        private static FederatedStudyVersion NewVersion(ApplicationDbContext db, string studyId = "study-1") =>
            new()
            {
                VersionId = Guid.NewGuid(),
                StudyId = studyId,
                Version = db.FederatedStudyVersions.Where(v => v.StudyId == studyId).Max(v => (int?)v.Version) + 1 ?? 1,
                TesTaskJson = "{}",
                SubmittedAt = DateTime.UtcNow,
                DeadlineAt = DateTime.UtcNow.AddDays(7)
            };

        private static FederatedCleanupItem CleanupItem(string item, string action, string? reason = null) =>
            new() { Item = item, Action = action, Sha256 = new string('d', 64), At = new DateTime(2026, 12, 9, 10, 0, 0, DateTimeKind.Utc), Reason = reason };

        // A hospital reports what it deleted or kept once its part has ended: only for its own tasks, and only well-formed items.
        [Theory]
        [InlineData("accepted", 200, null)]
        [InlineData("empty", 200, null)]
        [InlineData("other tre", 404, "task_not_found")]
        [InlineData("not ended", 409, "invalid_transition")]
        [InlineData("bad item", 400, "invalid_task")]
        [InlineData("reason without failed", 400, "invalid_task")]
        public async Task ReportCleanup_answers(string what, int status, string? code)
        {
            using var db = NewDb();
            var task = SeedTask(db, what == "other tre" ? 2 : 1, what == "not ended" ? TesState.RUNNINGEnum : TesState.COMPLETEEnum);
            if (what == "not ended") task.Phase = FederatedTaskPhase.Running;
            db.SaveChanges();
            List<FederatedCleanupItem> items = what switch
            {
                "empty" => [],
                "bad item" => [CleanupItem("dataset", "deleted")],
                "reason without failed" => [CleanupItem("result", "deleted", "the TRE storage did not answer")],
                _ => [CleanupItem("dataset_copy", "deleted"), CleanupItem("result", "kept")]
            };

            var result = await AgentControllerFor(db, "tre-a-client")
                .ReportCleanup(new FederatedCleanupReport { TaskId = task.TaskId.ToString(), Items = items });

            if (code is null)
            {
                Assert.True(result is OkResult or OkObjectResult, result.GetType().Name);
                Assert.Equal(items.Count, JsonConvert.DeserializeObject<List<FederatedCleanupItem>>(Reload(db, task.TaskId).CleanupJson!)!.Count);
            }
            else
            {
                AssertError(result, status, code);
                Assert.Null(Reload(db, task.TaskId).CleanupJson);
            }
        }

        // A deletion that failed and then succeeded is reported again: the part keeps the latest list, the audit log both.
        [Fact]
        public async Task A_later_cleanup_report_replaces_the_earlier_one()
        {
            using var db = NewDb();
            var task = SeedTask(db, 1, TesState.EXECUTORERROREnum);
            db.SaveChanges();
            var agent = AgentControllerFor(db, "tre-a-client");

            await agent.ReportCleanup(new FederatedCleanupReport
                { TaskId = task.TaskId.ToString(), Items = [CleanupItem("result", "failed", "the TRE storage did not answer")] });
            await agent.ReportCleanup(new FederatedCleanupReport { TaskId = task.TaskId.ToString(), Items = [CleanupItem("result", "deleted")] });

            var stored = JsonConvert.DeserializeObject<List<FederatedCleanupItem>>(Reload(db, task.TaskId).CleanupJson!)!;
            Assert.Equal(("result", "deleted"), (Assert.Single(stored).Item, stored[0].Action));
            var entries = db.AuditLogs.Where(a => a.LogType == FiveSafesTes.Core.Models.LogType.FederatedCleanupReported).ToList();
            Assert.Equal(2, entries.Count);
            Assert.All(entries, e => Assert.Contains(task.StudyVersion!.VersionId.ToString(), e.HistoricFormData));
            // The result's hash is its plaintext's: the trail shows the entries, so they don't carry it.
            Assert.All(entries, e => Assert.DoesNotContain(new string('d', 64), e.HistoricFormData));
        }

        private static FederatedTask SeedTask(ApplicationDbContext db, int treId, TesState state, TesTask? task = null, string? treName = null, FederatedStudyVersion? version = null)
        {
            version ??= NewVersion(db);
            var entity = new FederatedTask
            {
                StudyVersion = version,
                TaskId = Guid.NewGuid(),
                TreId = treId,
                TreName = treName ?? (treId == 1 ? "tre-a" : "tre-b"),
                StudyId = "study-1",
                Operation = "run-analysis",
                Dataset = "cohort_2024",
                TesTaskJson = JsonConvert.SerializeObject(task ?? AnalysisTask(treName ?? (treId == 1 ? "tre-a" : "tre-b"))),
                State = state,
                Phase = state switch
                {
                    TesState.COMPLETEEnum => FederatedTaskPhase.Released,
                    TesState.EXECUTORERROREnum or TesState.SYSTEMERROREnum => FederatedTaskPhase.Failed,
                    _ => FederatedTaskPhase.Queued
                },
                SubmittedAt = DateTime.UtcNow
            };
            db.FederatedTasks.Add(entity);
            db.SaveChanges();
            return entity;
        }

        private static TesTask TwoSiteTask()
        {
            var task = AnalysisTask();
            task.Tags!["fed.sites"] = "tre-a|tre-b";
            return task;
        }

        private static Guid EnqueuedVersionId(IActionResult result) =>
            Guid.Parse(Assert.IsType<TesCreateTaskResponse>(Assert.IsType<OkObjectResult>(result).Value).Id);

        [Theory]
        [InlineData("fed.sites")]
        [InlineData("FED.SITES")]
        public async Task Enqueue_TwoSites_CreatesVersionAndOnePartEach(string sitesKey)
        {
            using var db = NewDb();
            var task = AnalysisTask();
            task.Tags!.Remove("fed.sites");
            task.Tags[sitesKey] = "tre-a|tre-b";

            var versionId = EnqueuedVersionId(await ControllerFor(db, "orchestrator-admin").Enqueue(task));

            var version = db.FederatedStudyVersions.Include(v => v.Parts).Single();
            Assert.Equal(versionId, version.VersionId);
            Assert.Equal(1, version.Version);
            Assert.Equal("tre-a|tre-b", version.Sites);
            Assert.Equal(["tre-a", "tre-b"], version.Parts.Select(p => p.TreName).Order());
            foreach (var part in version.Parts)
            {
                Assert.Equal(part.TreName == "tre-a" ? 1 : 2, part.TreId);
                Assert.Equal(FederatedTaskPhase.Queued, part.Phase);
                // The orchestrator's fed.hospitals and fed.signature are the only other differences
                // (Enqueue_tells_each_part_how_many_hospitals_the_study_has, Enqueue_signs_each_hospitals_task).
                Assert.Equal(version.TesTaskJson.Replace($"\"{sitesKey}\":\"tre-a|tre-b\"", $"\"fed.sites\":\"{part.TreName}\""),
                    System.Text.RegularExpressions.Regex.Replace(part.TesTaskJson.Replace(",\"fed.hospitals\":\"2\"", ""), ",\"fed.signature\":\"[^\"]*\"", ""));
                var sitesKeys = JsonConvert.DeserializeObject<TesTask>(part.TesTaskJson)!.Tags!
                    .Where(t => t.Key.Equals("fed.sites", StringComparison.OrdinalIgnoreCase)).ToList();
                Assert.Equal(new[] { new KeyValuePair<string, string>("fed.sites", part.TreName) }, sitesKeys);
                Assert.Equal("1", part.ToTesTask().Logs![0].Metadata!["round"]);
            }
        }

        [Theory]
        [InlineData("tre-a|tre-b", "2")]
        [InlineData("tre-a", "1")]
        public async Task Enqueue_tells_each_part_how_many_hospitals_the_study_has(string sites, string expected)
        {
            using var db = NewDb();
            var task = CodeTask();
            task.Tags!["fed.sites"] = sites;
            // A submitter's value never counts: the orchestrator sets it, in every spelling.
            task.Tags["FED.HOSPITALS"] = "7";

            await ControllerFor(db, "orchestrator-admin").Enqueue(task);

            foreach (var part in db.FederatedTasks)
            {
                var tags = JsonConvert.DeserializeObject<TesTask>(part.TesTaskJson)!.Tags!
                    .Where(t => t.Key.Equals("fed.hospitals", StringComparison.OrdinalIgnoreCase)).ToList();
                Assert.Equal(new[] { new KeyValuePair<string, string>("fed.hospitals", expected) }, tags);
            }
            // The stored submission is as sent, so a repeated fed.request_id still compares the same bytes.
            Assert.Contains("\"FED.HOSPITALS\":\"7\"", db.FederatedStudyVersions.Single().TesTaskJson);
        }

        [Theory]
        [InlineData(Code)]
        // One hospital: aggregate() is optional, the result is released on its own.
        [InlineData("def site_analysis(df):\n    return {'n': len(df)}\n")]
        public async Task Enqueue_one_hospital_is_accepted_with_or_without_aggregate(string code)
        {
            using var db = NewDb();
            var task = CodeTask(code: code);
            task.Tags!["fed.sites"] = "tre-a";

            Assert.IsType<OkObjectResult>(await ControllerFor(db, "orchestrator-admin").Enqueue(task));
            Assert.Single(db.FederatedTasks);
        }

        [Theory]
        [InlineData("def site_analysis(df):\n    return {'n': len(df)}\n")]
        // Not at the top level: the aggregator can't call it.
        [InlineData("def site_analysis(df):\n    def aggregate(results):\n        return results[0]\n    return {'n': len(df)}\n")]
        public async Task Enqueue_several_hospitals_without_aggregate_is_refused(string code)
        {
            using var db = NewDb();

            var error = AssertError(await ControllerFor(db, "orchestrator-admin").Enqueue(CodeTask(code: code)), 400, FederatedTaskErrorCodes.AggregateMissing);

            Assert.Contains("aggregate(results)", error.ErrorMessage);
            Assert.Contains("more than one hospital", error.ErrorMessage);
            Assert.Empty(db.FederatedStudyVersions);
        }

        [Theory]
        [InlineData("def aggregate (results):\n    return results[0]\n")]
        [InlineData("def  aggregate(results):\n    return results[0]\n")]
        [InlineData("\uFEFFdef aggregate(results):\n    return results[0]\n")]
        public async Task Enqueue_accepts_aggregate_written_with_harmless_variations(string aggregate)
        {
            using var db = NewDb();
            var code = aggregate + "\n\ndef site_analysis(df):\n    return {'n': len(df)}\n";

            Assert.IsType<OkObjectResult>(await ControllerFor(db, "orchestrator-admin").Enqueue(CodeTask(code: code)));
        }

        [Fact]
        public async Task Enqueue_sets_the_deadline_from_settings()
        {
            using var db = NewDb();
            var settings = IntakeSettings.Default(); settings.StudyTimeoutMinutes = 90;

            var versionId = EnqueuedVersionId(await ControllerFor(db, "orchestrator-admin", settings: settings).Enqueue(TwoSiteTask()));

            var version = db.FederatedStudyVersions.Single();
            Assert.Equal(version.SubmittedAt.AddMinutes(90), version.DeadlineAt);
            var view = ViewOf(await ControllerFor(db, "orchestrator-admin").GetStudyVersion(versionId.ToString()));
            Assert.Equal(("open", null), (view.State, view.Outcome));
            Assert.EndsWith("Z\"", JsonConvert.SerializeObject(view.DeadlineAt));
        }

        [Fact]
        public async Task Enqueue_UnknownSite_StoresNothing()
        {
            using var db = NewDb();
            var task = AnalysisTask();
            task.Tags!["fed.sites"] = "tre-a|nope";

            var result = await ControllerFor(db, "orchestrator-admin").Enqueue(task);

            var error = AssertError(result, 400, FederatedTaskErrorCodes.UnknownHospital);
            Assert.Equal("a hospital in this study is not part of the federation", error.ErrorMessage);
            Assert.Empty(db.FederatedStudyVersions);
            Assert.Empty(db.FederatedTasks);
        }

        [Fact]
        public async Task Enqueue_OpenVersion_Refused()
        {
            using var db = NewDb();
            var first = EnqueuedVersionId(await ControllerFor(db, "orchestrator-admin").Enqueue(TwoSiteTask()));

            var result = await ControllerFor(db, "orchestrator-admin").Enqueue(AnalysisTask());

            var error = AssertError(result, 409, FederatedTaskErrorCodes.StudyVersionOpen);
            Assert.Equal(first, error.VersionId);
            Assert.Single(db.FederatedStudyVersions);
        }

        [Theory]
        [InlineData(2, "ended")]
        [InlineData(2, "canceling")]
        [InlineData(3, "canceling", "ended")]
        public async Task Enqueue_PreviousVersionNotBlocking_CreatesNext(int expected, params string[] previous)
        {
            using var db = NewDb();
            foreach (var state in previous)
            {
                var version = NewVersion(db);
                if (state == "ended")
                {
                    version.Outcome = FederatedStudyOutcome.ReadyForAggregation;
                    SeedTask(db, 1, TesState.COMPLETEEnum, version: version);
                }
                else
                {
                    // Decided, with a part the hospital has not confirmed cancelling yet.
                    version.Outcome = FederatedStudyOutcome.Incomplete;
                    var part = SeedTask(db, 1, TesState.QUEUEDEnum, version: version);
                    part.MoveTo(FederatedTaskPhase.Canceling, DateTime.UtcNow);
                    db.SaveChanges();
                }
            }

            var versionId = EnqueuedVersionId(await ControllerFor(db, "orchestrator-admin").Enqueue(AnalysisTask()));

            Assert.Equal(expected, db.FederatedStudyVersions.Single(v => v.VersionId == versionId).Version);
        }

        [Fact]
        public async Task Enqueue_ConcurrentSubmission_LoserGets409()
        {
            var name = Guid.NewGuid().ToString();
            var root = new Microsoft.EntityFrameworkCore.Storage.InMemoryDatabaseRoot();
            using var setup = OpenDb(name, root);
            setup.Tres.Add(NewTre(1, "tre-a", "tre-a-admin", "tre-a-client"));
            RegisterReleaseKeys(setup);
            setup.Tres.Add(NewTre(2, "tre-b", "tre-b-admin", "tre-b-client"));
            setup.SaveChanges();
            // Another submission saves an open v1 first; the in-memory provider has no unique index, so the collision
            // Postgres would raise is thrown here.
            var interceptor = new BeforeFirstSave(() =>
            {
                using var other = OpenDb(name, root);
                SeedTask(other, 1, TesState.QUEUEDEnum);
                throw UniqueViolation();
            });
            using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
                .UseInMemoryDatabase(name, root).AddInterceptors(interceptor).Options);

            var result = await ControllerFor(db, "orchestrator-admin").Enqueue(AnalysisTask());

            AssertError(result, 409, FederatedTaskErrorCodes.StudyVersionOpen);
            using var check = OpenDb(name, root);
            Assert.Single(check.FederatedStudyVersions);
        }

        private static DbUpdateException UniqueViolation() => new("duplicate key value violates unique constraint",
            new Npgsql.PostgresException("duplicate key", "ERROR", "ERROR", Npgsql.PostgresErrorCodes.UniqueViolation));

        [Fact]
        public async Task Enqueue_OtherSaveError_IsNotTakenForACollision()
        {
            var name = Guid.NewGuid().ToString();
            var root = new Microsoft.EntityFrameworkCore.Storage.InMemoryDatabaseRoot();
            using var setup = OpenDb(name, root);
            setup.Tres.Add(NewTre(1, "tre-a", "tre-a-admin", "tre-a-client"));
            RegisterReleaseKeys(setup);
            setup.Tres.Add(NewTre(2, "tre-b", "tre-b-admin", "tre-b-client"));
            setup.SaveChanges();
            var interceptor = new BeforeFirstSave(() => throw new DbUpdateException("insert or update violates foreign key constraint",
                new Npgsql.PostgresException("fk", "ERROR", "ERROR", Npgsql.PostgresErrorCodes.ForeignKeyViolation)));
            using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
                .UseInMemoryDatabase(name, root).AddInterceptors(interceptor).Options);

            await Assert.ThrowsAsync<DbUpdateException>(() => ControllerFor(db, "orchestrator-admin").Enqueue(AnalysisTask()));
        }

        private sealed class RecordingDispatch : IFederatedTaskDispatch
        {
            public List<Guid> Sent { get; } = [];

            public Task SendAsync(FederatedTask part, CancellationToken ct)
            {
                Sent.Add(part.TaskId);
                return Task.CompletedTask;
            }
        }

        [Fact]
        public async Task Enqueue_CallsDispatchOncePerPart()
        {
            using var db = NewDb();
            var dispatch = new RecordingDispatch();

            await ControllerFor(db, "orchestrator-admin", dispatch: dispatch).Enqueue(TwoSiteTask());

            Assert.Equal(db.FederatedTasks.Select(t => t.TaskId).ToList().Order(), dispatch.Sent.Order());
        }

        [Fact]
        public async Task Fanout_HospitalsSeeOnlyTheirOwnPart()
        {
            using var db = NewDb();
            await ControllerFor(db, "orchestrator-admin").Enqueue(TwoSiteTask());
            var partA = db.FederatedTasks.Single(t => t.TreName == "tre-a");
            var partB = db.FederatedTasks.Single(t => t.TreName == "tre-b");

            var pending = await AgentControllerFor(db, "tre-a-client").GetPendingTasksForTre();

            var task = Assert.Single(Assert.IsType<List<TesTask>>(Assert.IsType<OkObjectResult>(pending).Value));
            Assert.Equal(partA.TaskId.ToString(), task.Id);
            Assert.Equal("tre-a", task.Tags!["fed.sites"]);
            AssertError(await Progress(AgentControllerFor(db, "tre-a-client"), partB.TaskId, "running"), 404, FederatedTaskErrorCodes.TaskNotFound);
        }

        private const string Code = "def site_analysis(df):\n    return {'n': len(df)}\n\n\ndef aggregate(results):\n    return {'n': sum(r['n'] for r in results)}\n";

        private static TesTask CodeTask(double? ramGb = 8, long? cpuCores = 2, double? diskGb = 10, string code = Code) => new()
        {
            Executors =
            [
                new TesExecutor
                {
                    Image = FederatedTesProfile.ExampleRunnerImage,
                    Command = ["run-analysis", "/code/analysis.py", "/data/cohort_2024", "/outputs/result.json"]
                }
            ],
            Inputs =
            [
                new TesInput { Path = "/code/analysis.py", Type = TesFileType.FILEEnum, Content = code },
                new TesInput { Url = "dataset://cohort_2024", Path = "/data/cohort_2024", Type = TesFileType.DIRECTORYEnum }
            ],
            Outputs = [new TesOutput { Path = "/outputs/result.json", Url = "result://", Type = TesFileType.FILEEnum }],
            Resources = new TesResources { CpuCores = cpuCores, RamGb = ramGb, DiskGb = diskGb },
            Tags = new Dictionary<string, string>
            {
                ["fed.sites"] = "tre-a|tre-b",
                ["fed.study_id"] = "study-1",
                ["fed.permit_id"] = "PERMIT-1",
                ["fed.requested_by"] = "ana.silva",
                ["fed.code_sha256"] = Convert.ToHexStringLower(
                    System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(code)))
            }
        };

        /// <summary>CodeTask on another dataset: the same code, study and sites.</summary>
        private static TesTask DatasetTask(string dataset)
        {
            var task = CodeTask();
            task.Executors![0].Command = ["run-analysis", "/code/analysis.py", $"/data/{dataset}", "/outputs/result.json"];
            task.Inputs![1] = new TesInput { Url = $"dataset://{dataset}", Path = $"/data/{dataset}", Type = TesFileType.DIRECTORYEnum };
            return task;
        }

        private static TesTask WithRequestId(TesTask task, string requestId)
        {
            task.Tags!["fed.request_id"] = requestId;
            return task;
        }

        [Theory]
        [InlineData("a", true)]
        [InlineData("daams-2026-11-27:req.42_x", true)]
        [InlineData("", false)]
        [InlineData("a b", false)]
        [InlineData("é", false)]
        [InlineData(null, false)]   // 129 characters, built below
        [InlineData("128", true)]   // 128 characters, built below
        public async Task Request_id_tag_is_checked(string? requestId, bool accepted)
        {
            using var db = NewDb();
            requestId = requestId switch { null => new string('a', 129), "128" => new string('a', 128), _ => requestId };

            var result = await ControllerFor(db, "orchestrator-admin").Enqueue(WithRequestId(CodeTask(), requestId));

            if (accepted)
            {
                Assert.IsType<OkObjectResult>(result);
                Assert.Equal(requestId, db.FederatedStudyVersions.Single().RequestId);
            }
            else
            {
                Assert.Contains("fed.request_id", AssertError(result, 400, FederatedTaskErrorCodes.InvalidTask).ErrorMessage);
                Assert.Empty(db.FederatedStudyVersions);
            }
        }

        // Each hospital's task is signed for that hospital, so its Agent can check it before running anything; a signature the
        // submitter sent is replaced, never trusted.
        [Fact]
        public async Task Enqueue_signs_each_hospitals_task()
        {
            using var db = NewDb();
            var signer = new FakeTaskSigner();
            var task = CodeTask();
            task.Tags!["FED.SIGNATURE"] = "forged";

            Assert.IsType<OkObjectResult>(await ControllerFor(db, "orchestrator-admin", signer: signer).Enqueue(task));

            Assert.Equal(2, db.FederatedTasks.Count());
            foreach (var part in db.FederatedTasks.ToList())
            {
                var served = part.ToTesTask();
                Assert.Equal([FederatedTesProfile.SignatureTag], served.Tags!.Keys.Where(k => k.Contains("signature", StringComparison.OrdinalIgnoreCase)));
                Assert.Null(TaskSignature.Verify(served, FederatedTesProfile.Parse(served).Spec!, part.TreName, signer.Trusted, DateTimeOffset.UtcNow));
                // Valid until the version's deadline (plus the 5 minutes for clocks), not after.
                var deadline = new DateTimeOffset(DateTime.SpecifyKind(part.StudyVersion!.DeadlineAt, DateTimeKind.Utc));
                Assert.Null(TaskSignature.Verify(served, FederatedTesProfile.Parse(served).Spec!, part.TreName, signer.Trusted, deadline.AddMinutes(4)));
                Assert.NotNull(TaskSignature.Verify(served, FederatedTesProfile.Parse(served).Spec!, part.TreName, signer.Trusted, deadline.AddMinutes(6)));
            }
        }

        [Fact]
        public async Task Enqueue_refuses_a_study_that_cannot_be_signed()
        {
            using var db = NewDb();

            var result = await ControllerFor(db, "orchestrator-admin", signer: new FakeTaskSigner { Fail = true }).Enqueue(CodeTask());

            AssertError(result, 503, FederatedTaskErrorCodes.SigningUnavailable);
            Assert.Empty(db.FederatedStudyVersions);
            Assert.Empty(db.FederatedTasks);
        }

        [Theory]
        [InlineData("fed.permit_id")]
        [InlineData("fed.requested_by")]
        public async Task Enqueue_refuses_without_researcher_or_permit(string missingTag)
        {
            using var db = NewDb();
            var permits = new FakeDaamsPermits();
            var task = CodeTask();
            task.Tags!.Remove(missingTag);

            var result = await ControllerFor(db, "orchestrator-admin", permits: permits).Enqueue(task);

            Assert.Contains(missingTag, AssertError(result, 400, FederatedTaskErrorCodes.InvalidTask).ErrorMessage);
            Assert.Empty(db.FederatedStudyVersions);
            Assert.Empty(permits.Lookups);
        }

        [Theory]
        [InlineData(DaamsPermitStatus.NotFound, 400, "permit_missing")]
        [InlineData(DaamsPermitStatus.Expired, 400, "permit_expired")]
        [InlineData(DaamsPermitStatus.Revoked, 400, "permit_revoked")]
        [InlineData(DaamsPermitStatus.NotStarted, 400, "permit_not_started")]
        [InlineData(DaamsPermitStatus.Unavailable, 503, "permit_unavailable")]
        public async Task Enqueue_refuses_a_permit_DAAMS_does_not_allow(DaamsPermitStatus status, int httpStatus, string code)
        {
            // The message is for the researcher and repeats nothing submitted.
            using var db = NewDb();
            var dispatch = new RecordingDispatch();

            var result = await ControllerFor(db, "orchestrator-admin", dispatch: dispatch, permits: new FakeDaamsPermits(status)).Enqueue(CodeTask());

            Assert.DoesNotContain("PERMIT-1", AssertError(result, httpStatus, code).ErrorMessage);
            Assert.Empty(db.FederatedStudyVersions);
            Assert.Empty(db.FederatedTasks);
            Assert.Empty(dispatch.Sent);
        }

        [Fact]
        public async Task Enqueue_stores_the_permit_and_researcher()
        {
            using var db = NewDb();
            var permits = new FakeDaamsPermits();

            var versionId = EnqueuedVersionId(await ControllerFor(db, "orchestrator-admin", permits: permits).Enqueue(CodeTask()));

            Assert.Equal(["PERMIT-1"], permits.Lookups);
            var version = db.FederatedStudyVersions.Single();
            Assert.Equal(("PERMIT-1", "ana.silva"), (version.PermitId, version.RequestedBy));
            var json = JsonConvert.SerializeObject(ViewOf(await ControllerFor(db, "orchestrator-admin").GetStudyVersion(versionId.ToString())));
            Assert.Contains("\"permit_id\":\"PERMIT-1\"", json);
            Assert.Contains("\"requested_by\":\"ana.silva\"", json);
            var audit = db.AuditLogs.Single(a => a.LogType == FiveSafesTes.Core.Models.LogType.FederatedStudySubmitted).HistoricFormData;
            Assert.Contains("PERMIT-1", audit);
            Assert.Contains("ana.silva", audit);
            Assert.All(db.FederatedTasks, t => Assert.Contains("fed.permit_id", t.TesTaskJson));
            Assert.All(db.FederatedTasks, t => Assert.Contains("fed.requested_by", t.TesTaskJson));
        }

        // A retry of an accepted submission gets its study back, even when the permit has ended since: the permit was
        // checked when the study was accepted.
        [Fact]
        public async Task A_replayed_request_is_not_checked_again()
        {
            using var db = NewDb();
            var permits = new FakeDaamsPermits();

            var first = EnqueuedVersionId(await ControllerFor(db, "orchestrator-admin", permits: permits).Enqueue(WithRequestId(CodeTask(), "r1")));
            permits.Status = DaamsPermitStatus.Revoked;
            var again = EnqueuedVersionId(await ControllerFor(db, "orchestrator-admin", permits: permits).Enqueue(WithRequestId(CodeTask(), "r1")));

            Assert.Equal(first, again);
            Assert.Single(permits.Lookups);
        }

        // A client that retries after a timeout gets the study it already created, even though that version is still open
        // (which would otherwise be refused as study_version_open), and nothing is stored or audited twice.
        [Fact]
        public async Task Repeated_request_id_returns_the_same_version_while_it_is_open()
        {
            using var db = NewDb();

            var first = EnqueuedVersionId(await ControllerFor(db, "orchestrator-admin").Enqueue(WithRequestId(CodeTask(), "r1")));
            var again = EnqueuedVersionId(await ControllerFor(db, "orchestrator-admin").Enqueue(WithRequestId(CodeTask(), "r1")));

            Assert.Equal(first, again);
            Assert.Single(db.FederatedStudyVersions);
            Assert.Single(db.AuditLogs.Where(a => a.LogType == FiveSafesTes.Core.Models.LogType.FederatedStudySubmitted));
        }

        // The TES 1.1 fields are not written when unset, so a stored task's bytes do not change with the model and a retry with
        // the same fed.request_id still matches it.
        [Fact]
        public async Task Stored_task_leaves_unset_tes_1_1_fields_out()
        {
            using var db = NewDb();
            Assert.IsType<OkObjectResult>(await ControllerFor(db, "orchestrator-admin").Enqueue(CodeTask()));

            var stored = db.FederatedStudyVersions.Single().TesTaskJson;
            foreach (var field in new[] { "ignore_error", "streamable", "path_prefix" })
            {
                Assert.DoesNotContain(field, stored);
            }
        }

        [Theory]
        [InlineData("study")]
        [InlineData("code")]
        [InlineData("sites")]
        [InlineData("sites order")]
        [InlineData("dataset")]
        [InlineData("resources")]
        public async Task Reused_request_id_with_other_content_conflicts(string what)
        {
            using var db = NewDb();
            db.Tres.Add(NewTre(3, "tre-c", "tre-c-admin", "tre-c-client"));
            db.SaveChanges();
            Assert.IsType<OkObjectResult>(await ControllerFor(db, "orchestrator-admin").Enqueue(WithRequestId(CodeTask(), "r1")));

            var other = what == "code"
                ? CodeTask(code: Code + "\n# changed\n")
                : CodeTask();
            if (what == "study") other.Tags!["fed.study_id"] = "study-2";
            if (what == "sites") other.Tags!["fed.sites"] = "tre-a|tre-c";
            if (what == "sites order") other.Tags!["fed.sites"] = "tre-b|tre-a";
            if (what == "dataset") other = DatasetTask("cohort_2025");
            if (what == "resources") other = CodeTask(ramGb: 4);

            AssertError(await ControllerFor(db, "orchestrator-admin").Enqueue(WithRequestId(other, "r1")), 409, FederatedTaskErrorCodes.RequestIdConflict);
            Assert.Single(db.FederatedStudyVersions);
        }

        [Fact]
        public async Task Enqueue_valid_code_task_is_stored_queued()
        {
            using var db = NewDb();
            var result = await ControllerFor(db, "orchestrator-admin").Enqueue(CodeTask());

            Assert.IsType<OkObjectResult>(result);
            var row = db.FederatedTasks.Single(t => t.TreName == "tre-a");
            Assert.Equal("run-analysis", row.Operation);
            Assert.Equal("cohort_2024", row.Dataset);
            Assert.Equal(FederatedTaskPhase.Queued, row.Phase);
            Assert.Contains("def site_analysis(df)", row.TesTaskJson);
        }

        // Non-ASCII, a tab and Windows line endings: the JSON serialisation round trip must not change a byte. (The
        // in-memory database keeps the string as is; the Postgres round trip was checked on the dev stack.)
        // CRLF line endings: the intake check for aggregate() must still find it.
        private const string AwkwardCode = "# é\tcafé\r\ndef site_analysis(df):\r\n    return {'n': len(df)}\r\n\r\ndef aggregate(results):\r\n    return results[0]\r\n";

        [Fact]
        public async Task Agent_of_the_addressed_tre_receives_the_code_unchanged()
        {
            using var db = NewDb();
            Assert.IsType<OkObjectResult>(await ControllerFor(db, "orchestrator-admin").Enqueue(CodeTask(code: AwkwardCode)));

            var result = await AgentControllerFor(db, "tre-a-client").GetPendingTasksForTre();

            var task = Assert.Single(Assert.IsType<List<TesTask>>(Assert.IsType<OkObjectResult>(result).Value));
            var code = Assert.Single(task.Inputs!, i => i.Path == "/code/analysis.py").Content;
            Assert.Equal(AwkwardCode, code);
            var sha = Convert.ToHexStringLower(
                System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(code!)));
            Assert.Equal(sha, task.Tags!["fed.code_sha256"]);
        }

        [Fact]
        public async Task Stored_task_cannot_be_changed_after_intake()
        {
            using var db = NewDb();
            Assert.IsType<OkObjectResult>(await ControllerFor(db, "orchestrator-admin").Enqueue(CodeTask()));
            var row = db.FederatedTasks.Single(t => t.TreName == "tre-a");

            // Init-only stops plain assignments; this is the route EF would still allow.
            db.Entry(row).Property(x => x.TesTaskJson).CurrentValue = "{}";

            var error = Assert.Throws<InvalidOperationException>(() => db.SaveChanges());
            Assert.Contains("TesTaskJson", error.Message);
        }

        [Fact]
        public async Task Enqueue_code_task_with_unapproved_image_is_rejected_and_not_stored()
        {
            using var db = NewDb();
            var settings = new FederatedTaskSettings { ApprovedRunnerImages = ["federated.local/spms-datalake/federated-runner:0.0.0"] };

            var result = await ControllerFor(db, "orchestrator-admin", settings: settings).Enqueue(CodeTask());

            AssertError(result, StatusCodes.Status400BadRequest, "image_not_approved");
            Assert.Empty(db.FederatedTasks);
        }

        [Fact]
        public async Task Enqueue_code_task_over_resource_limits_is_rejected_and_not_stored()
        {
            using var db = NewDb();

            var result = await ControllerFor(db, "orchestrator-admin").Enqueue(CodeTask(ramGb: 32));

            var error = AssertError(result, StatusCodes.Status400BadRequest, "invalid_task");
            Assert.Contains("resources.ram_gb", error.ErrorMessage);
            Assert.Empty(db.FederatedTasks);
        }

        [Theory]
        [InlineData(0L, 8.0, 10.0)]
        [InlineData(2L, -1.0, 10.0)]
        [InlineData(2L, 8.0, double.NaN)]
        public async Task Non_positive_or_nan_resources_are_rejected(long cpu, double ram, double disk)
        {
            using var db = NewDb();

            var result = await ControllerFor(db, "orchestrator-admin").Enqueue(CodeTask(ram, cpu, disk));

            AssertError(result, StatusCodes.Status400BadRequest, "invalid_task");
            Assert.Empty(db.FederatedTasks);
        }

        [Fact]
        public void Settings_defaults_match_the_spec()
        {
            var empty = new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build();

            foreach (var settings in new[] { new FederatedTaskSettings(), FederatedTaskSettings.FromConfiguration(empty) })
            {
                Assert.Empty(settings.ApprovedRunnerImages);
                Assert.Equal(4, settings.MaxCpuCores);
                Assert.Equal(16, settings.MaxRamGb);
                Assert.Equal(20, settings.MaxDiskGb);
            }
        }

        // The shipped appsettings.json, read from the source tree, layered with an override file as in a deployment.
        private static FederatedTaskSettings SettingsWithOverride(string overrideJson)
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null && !File.Exists(Path.Combine(dir.FullName, "Submission", "Submission.Api", "appsettings.json")))
            {
                dir = dir.Parent;
            }

            Assert.NotNull(dir);
            var config = new ConfigurationBuilder()
                .AddJsonFile(Path.Combine(dir!.FullName, "Submission", "Submission.Api", "appsettings.json"))
                .AddJsonStream(new MemoryStream(System.Text.Encoding.UTF8.GetBytes(overrideJson)))
                .Build();
            return FederatedTaskSettings.FromConfiguration(config);
        }

        [Fact]
        public void Without_an_override_no_runner_image_is_approved()
        {
            var settings = SettingsWithOverride("{}");

            Assert.Empty(settings.ApprovedRunnerImages);
        }

        [Fact]
        public void Default_settings_have_no_problems()
        {
            Assert.Empty(new FederatedTaskSettings().Problems());
        }

        [Theory]
        [InlineData(0L, 16.0, 20.0, "FederatedTaskSettings:MaxCpuCores must be more than 0")]
        [InlineData(4L, -1.0, 20.0, "FederatedTaskSettings:MaxRamGb must be more than 0")]
        [InlineData(4L, 16.0, double.NaN, "FederatedTaskSettings:MaxDiskGb must be more than 0")]
        [InlineData(4L, 16.0, 20.0, "FederatedTaskSettings:StudyTimeoutMinutes must be more than 0", 0)]
        [InlineData(4L, 16.0, 20.0, "FederatedTaskSettings:StudySweepSeconds must be more than 0", 10080, 0)]
        [InlineData(4L, 16.0, 20.0, "FederatedTaskSettings:AggregationTimeoutMinutes must be more than 0", 10080, 300, 0)]
        [InlineData(4L, 16.0, 20.0, "FederatedTaskSettings:AuditRetentionDays must be at least 365", 10080, 300, 1440, 364)]
        public void Wrong_settings_are_problems(long cpu, double ram, double disk, string problem, int timeoutMinutes = 10080,
            int sweepSeconds = 300, int aggregationMinutes = 1440, int retentionDays = 365)
        {
            var settings = new FederatedTaskSettings
            {
                MaxCpuCores = cpu, MaxRamGb = ram, MaxDiskGb = disk, StudyTimeoutMinutes = timeoutMinutes, StudySweepSeconds = sweepSeconds,
                AggregationTimeoutMinutes = aggregationMinutes, AuditRetentionDays = retentionDays
            };

            Assert.Equal([problem], settings.Problems());
        }

        [Fact]
        public void Configured_runner_images_are_approved()
        {
            var config = new Microsoft.Extensions.Configuration.ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["FederatedTaskSettings:ApprovedRunnerImages:0"] = "registry.example/spms-datalake/federated-runner:1.0.0",
                    ["FederatedTaskSettings:MaxRamGb"] = "32"
                })
                .Build();

            var settings = FederatedTaskSettings.FromConfiguration(config);

            Assert.Equal(["registry.example/spms-datalake/federated-runner:1.0.0"], settings.ApprovedRunnerImages);
            Assert.Equal(32, settings.MaxRamGb);
            Assert.Equal(4, settings.MaxCpuCores);
        }

        [Fact]
        public async Task Enqueue_records_queued_phase()
        {
            using var db = NewDb();
            await ControllerFor(db, "orchestrator-admin").Enqueue(AnalysisTask());

            var row = db.FederatedTasks.Include(x => x.PhaseChanges).Single(t => t.TreName == "tre-a");
            Assert.Equal(FederatedTaskPhase.Queued, row.Phase);
            var change = Assert.Single(row.PhaseChanges);
            Assert.Equal(FederatedTaskPhase.Queued, change.Phase);
            Assert.Equal(row.SubmittedAt, change.At);
        }

        [Fact]
        public async Task GetTask_queued_task_shows_phase_and_queued_at()
        {
            using var db = NewDb();
            await ControllerFor(db, "orchestrator-admin").Enqueue(AnalysisTask());
            var id = db.FederatedTasks.Single(t => t.TreName == "tre-a").TaskId;

            var task = await GetTask(db, id);

            Assert.Equal(TesState.QUEUEDEnum, task.State);
            var metadata = Assert.Single(task.Logs).Metadata;
            Assert.Equal("queued", metadata["phase"]);
            Assert.True(metadata.ContainsKey("queued_at"));
        }

        [Theory]
        [InlineData(TesState.CANCELINGEnum, "CANCELING")]
        [InlineData(TesState.PREEMPTEDEnum, "PREEMPTED")]
        public async Task GetTask_returns_a_tes_1_1_state_as_stored(TesState state, string wire)
        {
            using var db = NewDb();
            var seeded = SeedTask(db, 1, state);

            var task = await GetTask(db, seeded.TaskId);

            Assert.Equal(state, task.State);
            Assert.Contains($"\"state\":\"{wire}\"", JsonConvert.SerializeObject(task));
        }

        [Fact]
        public async Task GetTask_backfilled_task_has_no_running_time()
        {
            using var db = NewDb();
            var seeded = SeedTask(db, 1, TesState.COMPLETEEnum);
            var queuedAt = new DateTime(2026, 11, 1, 10, 0, 0, DateTimeKind.Utc);
            var releasedAt = queuedAt.AddMinutes(5);
            seeded.Phase = FederatedTaskPhase.Released;
            seeded.PhaseChanges.Add(new FederatedTaskPhaseChange { Phase = FederatedTaskPhase.Queued, At = queuedAt });
            seeded.PhaseChanges.Add(new FederatedTaskPhaseChange { Phase = FederatedTaskPhase.Released, At = releasedAt });
            db.SaveChanges();

            var task = await GetTask(db, seeded.TaskId);

            var log = Assert.Single(task.Logs);
            Assert.False(log.Metadata.ContainsKey("running_at"));
            Assert.Null(log.StartTime);
            Assert.Equal(new DateTimeOffset(releasedAt, TimeSpan.Zero), log.EndTime);
        }

        [Fact]
        public async Task Enqueue_StoresDefinedStateInTaskJson()
        {
            using var db = NewDb();
            var task = AnalysisTask();
            task.State = TesState.COMPLETEEnum;

            await ControllerFor(db, "orchestrator-admin").Enqueue(task);

            Assert.Contains("\"state\":\"UNKNOWN\"", db.FederatedTasks.Single(t => t.TreName == "tre-a").TesTaskJson);
        }

        [Fact]
        public void TreDelete_IsRestrictedByFederatedTasks()
        {
            using var db = NewDb();
            var fk = db.Model.FindEntityType(typeof(FederatedTask))!.GetForeignKeys()
                .Single(x => x.PrincipalEntityType.ClrType == typeof(Tre));

            Assert.Equal(DeleteBehavior.Restrict, fk.DeleteBehavior);
        }

        public static IEnumerable<object[]> OutsideProfile()
        {
            var image = AnalysisTask();
            image.Executors[0].Image = "ubuntu:22.04";
            yield return [image, FederatedTaskErrorCodes.ImageNotApproved];

            var unknown = AnalysisTask();
            unknown.Tags!["fed.sites"] = "tre-zzz";
            yield return [unknown, FederatedTaskErrorCodes.UnknownHospital];

            var output = AnalysisTask();
            output.Outputs = [new TesOutput { Url = "s3://x/y", Path = "/out" }];
            yield return [output, FederatedTaskErrorCodes.InvalidTask];
        }

        [Theory]
        [MemberData(nameof(OutsideProfile))]
        public async Task Enqueue_RejectsOutsideProfile(TesTask task, string code)
        {
            using var db = NewDb();
            var result = await ControllerFor(db, "orchestrator-admin").Enqueue(task);

            AssertError(result, 400, code);
            Assert.Equal(0, db.FederatedTasks.Count());
        }

        [Fact]
        public async Task Enqueue_with_only_the_old_tags_is_refused_naming_the_missing_tag()
        {
            using var db = NewDb();
            var task = AnalysisTask();
            task.Tags = new Dictionary<string, string> { ["tres"] = "tre-a", ["study_id"] = "study-1" };

            var result = await ControllerFor(db, "orchestrator-admin").Enqueue(task);

            var error = AssertError(result, 400, FederatedTaskErrorCodes.InvalidTask);
            Assert.Contains("fed.sites", error.ErrorMessage);
            Assert.Equal(0, db.FederatedTasks.Count());
        }

        [Fact]
        public async Task Enqueue_keeps_tags_outside_the_namespace()
        {
            using var db = NewDb();
            var task = AnalysisTask();
            task.Tags!["daams.request"] = "r-42";

            await ControllerFor(db, "orchestrator-admin").Enqueue(task);

            var stored = JsonConvert.DeserializeObject<TesTask>(db.FederatedTasks.Single(t => t.TreName == "tre-a").TesTaskJson)!;
            Assert.Equal("r-42", stored.Tags!["daams.request"]);
        }

        [Fact]
        public async Task Enqueue_TreLookupIsCaseInsensitive()
        {
            using var db = NewDb();
            var task = AnalysisTask();
            task.Tags!["fed.sites"] = "TRE-A|tre-b";
            var result = await ControllerFor(db, "orchestrator-admin").Enqueue(task);

            Assert.IsType<OkObjectResult>(result);
            Assert.Equal(1, db.FederatedTasks.Single(t => t.TreName == "tre-a").TreId);
        }

        [Fact]
        public async Task Enqueue_StripsServerOwnedFields()
        {
            using var db = NewDb();
            var task = AnalysisTask();
            task.Id = "spoofed";
            task.State = TesState.COMPLETEEnum;
            task.CreationTime = DateTimeOffset.UtcNow.AddDays(-1);
            task.Logs = [new TesTaskLog { Metadata = new Dictionary<string, string> { ["value"] = "999" } }];

            await ControllerFor(db, "orchestrator-admin").Enqueue(task);

            var pending = Assert.IsType<OkObjectResult>(
                await AgentControllerFor(db, "tre-a-client").GetPendingTasksForTre());
            var returned = Assert.Single(Assert.IsType<List<TesTask>>(pending.Value));
            var metadata = Assert.Single(returned.Logs!).Metadata;
            Assert.DoesNotContain("value", metadata.Keys);
            Assert.Equal("queued", metadata["phase"]);
            Assert.Equal(TesState.QUEUEDEnum, returned.State);
            Assert.NotEqual("spoofed", returned.Id);
        }

        [Fact]
        public async Task GetPending_accepts_tre_service_account()
        {
            using var db = NewDb();
            var mine = SeedTask(db, 1, TesState.QUEUEDEnum);
            SeedTask(db, 2, TesState.QUEUEDEnum);

            var result = await AgentControllerFor(db, "tre-a-client").GetPendingTasksForTre();

            var task = Assert.Single(Assert.IsType<List<TesTask>>(Assert.IsType<OkObjectResult>(result).Value));
            Assert.Equal(mine.TaskId.ToString(), task.Id);
        }

        [Fact]
        public async Task GetPending_rejects_tre_admin_username()
        {
            using var db = NewDb();
            SeedTask(db, 1, TesState.QUEUEDEnum);

            var result = await ControllerWithClaims(db, new Claim("preferred_username", "tre-a-admin")).GetPendingTasksForTre();

            Assert.IsType<ForbidResult>(result);
        }

        [Fact]
        public async Task GetPending_rejects_username_without_matching_azp()
        {
            using var db = NewDb();
            SeedTask(db, 1, TesState.QUEUEDEnum);

            var result = await ControllerWithClaims(db,
                new Claim("azp", "other"),
                new Claim("preferred_username", "service-account-tre-a-client")).GetPendingTasksForTre();

            Assert.IsType<ForbidResult>(result);
        }

        [Fact]
        public async Task GetPending_ReturnsOnlyCallersQueuedTasks()
        {
            using var db = NewDb();
            var mine = SeedTask(db, 1, TesState.QUEUEDEnum);
            SeedTask(db, 1, TesState.COMPLETEEnum);
            SeedTask(db, 2, TesState.QUEUEDEnum);

            var result = await AgentControllerFor(db, "tre-a-client").GetPendingTasksForTre();

            var ok = Assert.IsType<OkObjectResult>(result);
            var task = Assert.Single(Assert.IsType<List<TesTask>>(ok.Value));
            Assert.Equal(mine.TaskId.ToString(), task.Id);
            Assert.Equal(TesState.QUEUEDEnum, task.State);
            Assert.Equal("run-analysis", task.Executors![0].Command![0]);
        }

        [Fact]
        public async Task GetPending_SkipsTasksEnqueuedUnderAnOldTreName()
        {
            using var db = NewDb();
            for (var i = 0; i < 60; i++)
            {
                SeedTask(db, 1, TesState.QUEUEDEnum, treName: "old-tre-a");
            }
            var current = SeedTask(db, 1, TesState.QUEUEDEnum);

            var result = await AgentControllerFor(db, "tre-a-client").GetPendingTasksForTre();

            var task = Assert.Single(Assert.IsType<List<TesTask>>(Assert.IsType<OkObjectResult>(result).Value));
            Assert.Equal(current.TaskId.ToString(), task.Id);
        }

        private static Dictionary<string, string> Fields(Guid taskId, string state, string? errorCode = null, string? errorMessage = null, string? datasetSha256 = null)
        {
            var fields = new Dictionary<string, string>
            {
                [FederatedReportFields.TaskId] = taskId.ToString(),
                [FederatedReportFields.State] = state
            };
            if (errorCode != null) fields[FederatedReportFields.ErrorCode] = errorCode;
            if (errorMessage != null) fields[FederatedReportFields.ErrorMessage] = errorMessage;
            if (datasetSha256 != null) fields[FederatedReportFields.DatasetSha256] = datasetSha256;
            return fields;
        }

        private static FederatedTask SeededTask(ApplicationDbContext db, int treId = 1) => SeedTask(db, treId, TesState.QUEUEDEnum);

        /// <summary>A valid result document for the task, as the Agent would write it.</summary>
        private static byte[] ValidResult(FederatedTask task, Action<FederatedAnalysisResultDocument>? tweak = null)
        {
            var doc = new FederatedAnalysisResultDocument
            {
                TaskId = task.TaskId.ToString(),
                Tre = task.TreName,
                StudyId = task.StudyId,
                Operation = task.Operation,
                Dataset = task.Dataset,
                DatasetSha256 = new string('b', 64),
                CompletedAt = DateTimeOffset.UtcNow,
                Result = new FederatedAnalysisResult { N = 2, Value = JsonValue("{\"mean_age\":40.5,\"n\":2}") }
            };
            tweak?.Invoke(doc);
            return FederatedResultDocumentJson.SerializeAnalysis(doc);
        }

        private static System.Text.Json.JsonElement JsonValue(string json) =>
            System.Text.Json.JsonDocument.Parse(json).RootElement.Clone();

        /// <summary>Calls ReportResult as a multipart request: the text fields, plus the given files as file parts.</summary>
        private static Task<IActionResult> ReportAs(FederatedTaskController controller, Dictionary<string, string> fields,
            params (string Name, string FileName, byte[] Content)[] files)
        {
            var formFiles = new FormFileCollection();
            foreach (var (name, fileName, content) in files)
            {
                formFiles.Add(new FormFile(new MemoryStream(content), 0, content.Length, name, fileName));
            }

            controller.ControllerContext.HttpContext.Request.Form =
                new FormCollection(fields.ToDictionary(x => x.Key, x => new Microsoft.Extensions.Primitives.StringValues(x.Value)), formFiles);

            var form = new FederatedTaskReportForm
            {
                TaskId = fields.GetValueOrDefault(FederatedReportFields.TaskId),
                State = fields.GetValueOrDefault(FederatedReportFields.State),
                ErrorCode = fields.GetValueOrDefault(FederatedReportFields.ErrorCode),
                ErrorMessage = fields.GetValueOrDefault(FederatedReportFields.ErrorMessage),
                DatasetSha256 = fields.GetValueOrDefault(FederatedReportFields.DatasetSha256),
                RejectedAt = fields.GetValueOrDefault(FederatedReportFields.RejectedAt),
                ScanRulesVersion = fields.GetValueOrDefault(FederatedReportFields.ScanRulesVersion),
                ScanRulesSha256 = fields.GetValueOrDefault(FederatedReportFields.ScanRulesSha256),
                ResultSha256 = fields.GetValueOrDefault(FederatedReportFields.ResultSha256),
                Signature = fields.GetValueOrDefault(FederatedReportFields.Signature) is { Length: > 0 } jws ? jws : null
            };
            // A release is signed as tre-a's Agent signs it, unless the test sets the signature (empty: none).
            if (form.State == "COMPLETE" && form.Signature == null && !fields.ContainsKey(FederatedReportFields.Signature)
                && files.Length == 1 && Guid.TryParse(form.TaskId, out _))
            {
                form.Signature = ReleaseStatement.Sign(ReleaseStatement.Claims(form.TaskId!, "tre-a", FederatedResultDocumentJson.Sha256Hex(files[0].Content),
                    form.DatasetSha256, 1_765_000_000), TreAKey, "tre-a:1");
            }
            return controller.ReportResult(form);
        }

        /// <summary>
        /// A release as the Agent sends it: the file (the ciphertext; Submission doesn't read it, so any bytes stand in) and the
        /// approved plaintext's hash, by default the file's own hash.
        /// </summary>
        private static Task<IActionResult> ReportComplete(FederatedTaskController controller, FederatedTask task, byte[]? content = null, string fileName = "result.json",
            string? approvedSha = null)
        {
            var bytes = content ?? ValidResult(task);
            var fields = Fields(task.TaskId, "COMPLETE");
            fields[FederatedReportFields.ResultSha256] = approvedSha ?? FederatedResultDocumentJson.Sha256Hex(bytes);
            return ReportAs(controller, fields, (FederatedReportFields.ResultFile, fileName, bytes));
        }

        private static async Task<TesTask> GetTask(ApplicationDbContext db, Guid id)
        {
            var result = await ControllerFor(db, "orchestrator-admin").GetTask(id.ToString());
            return Assert.IsType<TesTask>(Assert.IsType<OkObjectResult>(result).Value);
        }

        [Fact]
        public async Task Report_complete_stores_file_and_returns_location()
        {
            using var db = NewDb();
            var store = new FakeResultStore();
            var seeded = SeededTask(db);
            // The ciphertext is stored as sent; Submission can't read it and doesn't try (not even that it's JSON).
            var bytes = System.Text.Encoding.UTF8.GetBytes("crypt4gh\u0001 not readable here");
            var sha = new string('e', 64);

            var fields = Fields(seeded.TaskId, "COMPLETE");
            fields[FederatedReportFields.ResultSha256] = sha;
            fields[FederatedReportFields.DatasetSha256] = new string('b', 64);

            var result = await ReportAs(AgentControllerFor(db, "tre-a-client", store), fields, (FederatedReportFields.ResultFile, "result.json", bytes));

            var response = Assert.IsType<FederatedReportResponse>(Assert.IsType<OkObjectResult>(result).Value);
            // Named by the stored bytes' own hash: a resend (other ciphertext, same plaintext) can never overwrite it.
            var key = $"1/{seeded.TaskId}/{FederatedResultDocumentJson.Sha256Hex(bytes)}.c4gh";
            Assert.True(response.Result);
            Assert.Equal("federated-results", response.ResultBucket);
            Assert.Equal(key, response.ResultKey);
            Assert.Equal(sha, response.ResultSha256);
            var stored = Assert.Single(store.Objects);
            Assert.Equal(key, stored.Key);
            Assert.Equal(bytes, stored.Value);
            var row = db.FederatedTasks.AsNoTracking().Single();
            Assert.Equal(TesState.COMPLETEEnum, row.State);
            Assert.Equal("federated-results", row.ResultBucket);
            Assert.Equal(key, row.ResultKey);
            Assert.Equal(sha, row.ResultSha256);
            Assert.Equal(FederatedResultDocumentJson.Sha256Hex(bytes), row.ResultCiphertextSha256);
            // The dataset hash comes with the release, as with an error report; the n only from the aggregator.
            Assert.Null(row.ResultN);
            Assert.Equal(new string('b', 64), row.DatasetSha256);
            Assert.NotNull(row.CompletedAt);
        }

        [Fact]
        public async Task Report_complete_then_GetTask_shows_result_location()
        {
            using var db = NewDb();
            var seeded = SeededTask(db);
            var bytes = ValidResult(seeded);

            var approved = new string('a', 64);
            await ReportComplete(AgentControllerFor(db, "tre-a-client"), seeded, bytes, approvedSha: approved);

            var task = await GetTask(db, seeded.TaskId);
            Assert.Equal(TesState.COMPLETEEnum, task.State);
            var metadata = task.Logs![0].Metadata;
            Assert.Equal("federated-results", metadata["result_bucket"]);
            // The stored file's hash, not the plaintext's: a small result could be guessed from it. The signature never carries it.
            Assert.Equal(FederatedResultDocumentJson.Sha256Hex(bytes), metadata["result_ciphertext_sha256"]);
            Assert.DoesNotContain(metadata, kv => kv.Value == approved || kv.Key == "result_sha256");
            var encoded = metadata["signature"].Split('.')[1].Replace('-', '+').Replace('_', '/');
            var payload = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(encoded.PadRight(encoded.Length + (4 - encoded.Length % 4) % 4, '=')));
            Assert.DoesNotContain("result_sha256", payload);
            Assert.DoesNotContain(approved, payload);
        }

        [Fact]
        public async Task Report_complete_accepts_document_for_mixed_case_tre_name()
        {
            using var db = NewDb();
            db.Tres.Single(x => x.Id == 1).Name = "Tre-A";
            db.SaveChanges();
            var seeded = SeededTask(db);

            var result = await ReportComplete(AgentControllerFor(db, "tre-a-client"), seeded);

            Assert.IsType<OkObjectResult>(result);
        }

        [Fact]
        public async Task Report_complete_storage_failure_leaves_task_queued()
        {
            using var db = NewDb();
            var store = new FakeResultStore { FailPuts = true };
            var seeded = SeededTask(db);

            var result = await ReportComplete(AgentControllerFor(db, "tre-a-client", store), seeded);

            var error = AssertError(result, 503, FederatedTaskErrorCodes.StorageUnavailable);
            Assert.DoesNotContain("storage down", error.ErrorMessage);
            var row = db.FederatedTasks.AsNoTracking().Single();
            Assert.Equal(TesState.QUEUEDEnum, row.State);
            Assert.Null(row.ResultBucket);
            Assert.Null(row.ResultKey);
            Assert.Null(row.ResultSha256);
            Assert.Null(row.CompletedAt);
        }

        [Fact]
        public async Task Report_complete_too_large_returns_result_too_large()
        {
            using var db = NewDb();
            var store = new FakeResultStore();
            var seeded = SeededTask(db);

            var result = await ReportComplete(AgentControllerFor(db, "tre-a-client", store), seeded, new byte[FederatedResultLimits.MaxEncryptedResultBytes + 1]);

            AssertError(result, 400, FederatedTaskErrorCodes.ResultTooLarge);
            Assert.Empty(store.Objects);
            Assert.Equal(TesState.QUEUEDEnum, db.FederatedTasks.AsNoTracking().Single().State);
        }

        // A release must say which result its reviewer approved: the hash travels with the ciphertext.
        [Theory]
        [InlineData(null)]
        [InlineData("abc")]
        [InlineData("EEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEE")]
        public async Task A_release_without_the_approved_hash_is_invalid_result(string? approvedSha)
        {
            using var db = NewDb();
            var store = new FakeResultStore();
            var seeded = SeededTask(db);
            var fields = Fields(seeded.TaskId, "COMPLETE");
            if (approvedSha != null) fields[FederatedReportFields.ResultSha256] = approvedSha;

            var result = await ReportAs(AgentControllerFor(db, "tre-a-client", store), fields, (FederatedReportFields.ResultFile, "result.json", ValidResult(seeded)));

            AssertError(result, 400, FederatedTaskErrorCodes.InvalidResult);
            Assert.Empty(store.Objects);
        }

        // Encrypting twice gives other bytes: a release resent after a lost answer is known by the approved hash, so the
        // Agent gets the same hash back and marks its copy released.
        [Fact]
        public async Task A_resent_release_is_answered_with_the_same_hash()
        {
            using var db = NewDb();
            var store = new FakeResultStore();
            var seeded = SeededTask(db);
            var sha = new string('e', 64);
            await ReportComplete(AgentControllerFor(db, "tre-a-client", store), seeded, "crypt4gh-first"u8.ToArray(), approvedSha: sha);

            var again = await ReportComplete(AgentControllerFor(db, "tre-a-client", store), seeded, "crypt4gh-second"u8.ToArray(), approvedSha: sha);

            var error = Assert.IsType<FederatedApiError>(Assert.IsType<ObjectResult>(again).Value);
            Assert.Equal((FederatedTaskErrorCodes.TaskAlreadyReported, sha), (error.ErrorCode, error.ResultSha256));
            Assert.Single(store.Objects);
            // The resend carries a new signature (another ciphertext); the first one stays with the stored result.
            var row = db.FederatedTasks.AsNoTracking().Single();
            var first = ReleaseStatement.Claims(seeded.TaskId.ToString(), "tre-a", FederatedResultDocumentJson.Sha256Hex("crypt4gh-first"u8.ToArray()), null, 0);
            first.Remove("iat");
            Assert.Null(ReleaseStatement.Verify(row.ResultSignature, new Dictionary<string, System.Security.Cryptography.ECDsa> { ["tre-a:1"] = TreAKey },
                first, out _));
        }

        private static string SignedJws(string header, string payload)
        {
            var input = Jws(header, payload);
            return input + "." + FederatedKeys.Base64Url(TreAKey.SignData(System.Text.Encoding.ASCII.GetBytes(input),
                System.Security.Cryptography.HashAlgorithmName.SHA256, System.Security.Cryptography.DSASignatureFormat.IeeeP1363FixedFieldConcatenation));
        }

        private static string Jws(string header, string payload) =>
            $"{FederatedKeys.Base64Url(System.Text.Encoding.UTF8.GetBytes(header))}.{FederatedKeys.Base64Url(System.Text.Encoding.UTF8.GetBytes(payload))}";

        // A release is stored only with a valid signature by a current key of the hospital that sends it, over the hashes it sends.
        [Theory]
        [InlineData("valid")]
        [InlineData("missing")]
        [InlineData("unknown_kid")]
        [InlineData("other_hospital")]
        [InlineData("removed_key")]
        [InlineData("expired_key")]
        [InlineData("other_ciphertext")]
        [InlineData("plaintext_hash")]
        [InlineData("alg_hs256")]
        [InlineData("unreadable")]
        [InlineData("duplicate_claims")]
        [InlineData("too_long")]
        public async Task A_release_signature_is_checked(string variant)
        {
            using var db = NewDb();
            var store = new FakeResultStore();
            var seeded = SeedTask(db, 1, TesState.QUEUEDEnum, version: NewVersion(db));
            var bytes = "crypt4gh-bytes"u8.ToArray();
            var sha = new string('e', 64);
            var claims = ReleaseStatement.Claims(seeded.TaskId.ToString(), "tre-a", FederatedResultDocumentJson.Sha256Hex(bytes), null, 1_765_000_000);
            var (key, kid) = (TreAKey, "tre-a:1");
            switch (variant)
            {
                case "unknown_kid": kid = "tre-a:9"; break;
                case "other_hospital": (key, kid) = (TreBKey, "tre-b:1"); break; // verifies, but it isn't tre-a's key
                case "removed_key": db.FederatedKeys.Single(k => k.Kid == "tre-a:1").RemovedAt = DateTime.UtcNow.AddMinutes(-1); db.SaveChanges(); break;
                // Past its date, before the sweep removes it.
                case "expired_key": db.FederatedKeys.Single(k => k.Kid == "tre-a:1").ExpiresAt = DateTime.UtcNow.AddMinutes(-1); db.SaveChanges(); break;
                case "other_ciphertext": claims["ciphertext_sha256"] = new string('0', 64); break;
                // The old statement, with the plaintext's hash in it: refused, so the stored seal never reveals it.
                case "plaintext_hash": claims["result_sha256"] = sha; break;
            }
            var fields = Fields(seeded.TaskId, "COMPLETE");
            fields[FederatedReportFields.ResultSha256] = sha;
            fields[FederatedReportFields.Signature] = variant switch
            {
                "missing" => "",
                // A JWS that names another algorithm, can't be read, repeats a claim, or is far longer than any real one.
                "alg_hs256" => Jws("{\"alg\":\"HS256\",\"kid\":\"tre-a:1\"}", claims.ToJsonString()) + ".c2ln",
                "unreadable" => "a.b.c",
                "duplicate_claims" => SignedJws("{\"alg\":\"ES256\",\"kid\":\"tre-a:1\"}", "{\"tre\":\"tre-a\",\"tre\":\"tre-a\"}"),
                "too_long" => ReleaseStatement.Sign(claims, key, kid) + new string('A', FederatedResultLimits.MaxSignatureLength),
                _ => ReleaseStatement.Sign(claims, key, kid)
            };

            var result = await ReportAs(AgentControllerFor(db, "tre-a-client", store), fields, (FederatedReportFields.ResultFile, "result.json", bytes));

            var row = db.FederatedTasks.AsNoTracking().Single();
            if (variant == "valid")
            {
                Assert.Equal("tre-a:1", Assert.IsType<FederatedReportResponse>(Assert.IsType<OkObjectResult>(result).Value).SignatureKid);
                Assert.Equal((fields[FederatedReportFields.Signature], "tre-a:1"), (row.ResultSignature, row.ResultSignatureKid));
                return;
            }
            AssertError(result, 400, FederatedTaskErrorCodes.InvalidSignature);
            Assert.Empty(store.Objects);
            Assert.Equal((TesState.QUEUEDEnum, null), (row.State, row.ResultSignature));
            // Spec TC-02: the refused attempt is in the audit log, with the hospital, the task and the reason.
            var entry = Assert.Single(db.AuditLogs, a => a.LogType == LogType.FederatedReleaseRefused);
            Assert.Contains(seeded.TaskId.ToString(), entry.HistoricFormData);
            // The version's ID, by which the study's audit trail finds its entries.
            Assert.Contains(seeded.StudyVersion!.VersionId.ToString("D"), entry.HistoricFormData);
            Assert.Contains("\"tre\":\"tre-a\"", entry.HistoricFormData);
            Assert.Contains("\"reason\":", entry.HistoricFormData);
        }

        [Fact]
        public async Task Report_complete_without_file_is_invalid_task()
        {
            using var db = NewDb();
            var seeded = SeededTask(db);

            var result = await ReportAs(AgentControllerFor(db, "tre-a-client"), Fields(seeded.TaskId, "COMPLETE"));

            AssertError(result, 400, FederatedTaskErrorCodes.InvalidTask);
            Assert.Equal(TesState.QUEUEDEnum, db.FederatedTasks.AsNoTracking().Single().State);
        }

        [Fact]
        public async Task Report_complete_with_extra_file_part_is_invalid_task()
        {
            using var db = NewDb();
            var store = new FakeResultStore();
            var seeded = SeededTask(db);
            var bytes = ValidResult(seeded);

            var result = await ReportAs(AgentControllerFor(db, "tre-a-client", store), Fields(seeded.TaskId, "COMPLETE"),
                (FederatedReportFields.ResultFile, "result.json", bytes), ("other", "other.json", bytes));

            AssertError(result, 400, FederatedTaskErrorCodes.InvalidTask);
            Assert.Empty(store.Objects);
        }

        [Fact]
        public async Task Report_complete_with_wrongly_named_file_part_is_invalid_task()
        {
            using var db = NewDb();
            var seeded = SeededTask(db);

            var result = await ReportAs(AgentControllerFor(db, "tre-a-client"), Fields(seeded.TaskId, "COMPLETE"),
                ("file", "result.json", ValidResult(seeded)));

            AssertError(result, 400, FederatedTaskErrorCodes.InvalidTask);
        }

        [Fact]
        public async Task Report_complete_ignores_client_file_name()
        {
            using var db = NewDb();
            var store = new FakeResultStore();
            var seeded = SeededTask(db);
            var bytes = ValidResult(seeded);

            var result = await ReportComplete(AgentControllerFor(db, "tre-a-client", store), seeded, bytes, "../../evil.json");

            Assert.IsType<OkObjectResult>(result);
            Assert.Equal($"1/{seeded.TaskId}/{FederatedResultDocumentJson.Sha256Hex(bytes)}.c4gh", Assert.Single(store.Objects).Key);
        }

        [Fact]
        public async Task Report_error_with_file_is_invalid_task()
        {
            using var db = NewDb();
            var store = new FakeResultStore();
            var seeded = SeededTask(db);

            var result = await ReportAs(AgentControllerFor(db, "tre-a-client", store),
                Fields(seeded.TaskId, "EXECUTOR_ERROR", "dataset_not_found"),
                (FederatedReportFields.ResultFile, "result.json", ValidResult(seeded)));

            AssertError(result, 400, FederatedTaskErrorCodes.InvalidTask);
            Assert.Empty(store.Objects);
            Assert.Equal(TesState.QUEUEDEnum, db.FederatedTasks.AsNoTracking().Single().State);
        }

        [Fact]
        public async Task Report_error_writes_no_file()
        {
            using var db = NewDb();
            var store = new FakeResultStore();
            var seeded = SeededTask(db);
            var hash = new string('0', 63) + "f";

            var result = await ReportAs(AgentControllerFor(db, "tre-a-client", store),
                Fields(seeded.TaskId, "EXECUTOR_ERROR", "dataset_not_found", "no such dataset", hash));

            var response = Assert.IsType<FederatedReportResponse>(Assert.IsType<OkObjectResult>(result).Value);
            Assert.True(response.Result);
            Assert.Null(response.ResultKey);
            Assert.Empty(store.Objects);
            var row = db.FederatedTasks.AsNoTracking().Single();
            Assert.Equal(TesState.EXECUTORERROREnum, row.State);
            Assert.Equal("dataset_not_found", row.ErrorCode);
            Assert.Equal("no such dataset", row.ResultErrorMessage);
            Assert.Equal(hash, row.DatasetSha256);
            Assert.Null(row.ResultKey);
            var task = await GetTask(db, seeded.TaskId);
            Assert.Equal("dataset_not_found", task.Logs![0].Metadata["error_code"]);
        }

        [Theory]
        [InlineData("Dataset-Not-Found")]
        [InlineData("")]
        [InlineData(" ")]
        [InlineData("a_very_long_code_a_very_long_code_a_very_long_code_a_very_long_code_x")]
        public async Task Report_error_rejects_bad_error_code(string code)
        {
            using var db = NewDb();
            var seeded = SeededTask(db);

            var result = await ReportAs(AgentControllerFor(db, "tre-a-client"), Fields(seeded.TaskId, "EXECUTOR_ERROR", code));

            AssertError(result, 400, FederatedTaskErrorCodes.InvalidTask);
            Assert.Equal(TesState.QUEUEDEnum, db.FederatedTasks.AsNoTracking().Single().State);
        }

        [Fact]
        public async Task Report_error_without_error_code_is_invalid_task()
        {
            using var db = NewDb();
            var seeded = SeededTask(db);

            var result = await ReportAs(AgentControllerFor(db, "tre-a-client"), Fields(seeded.TaskId, "SYSTEM_ERROR"));

            var error = AssertError(result, 400, FederatedTaskErrorCodes.InvalidTask);
            Assert.Contains("ErrorCode", error.ErrorMessage);
        }

        [Theory]
        [InlineData(513)]
        [InlineData(-1)]
        public async Task Report_error_rejects_long_or_control_message(int length)
        {
            using var db = NewDb();
            var seeded = SeededTask(db);
            var message = length < 0 ? "a\u0000b" : new string('x', length);

            var result = await ReportAs(AgentControllerFor(db, "tre-a-client"), Fields(seeded.TaskId, "EXECUTOR_ERROR", "internal_error", message));

            AssertError(result, 400, FederatedTaskErrorCodes.InvalidTask);
            Assert.Equal(TesState.QUEUEDEnum, db.FederatedTasks.AsNoTracking().Single().State);
        }

        [Theory]
        [InlineData("abc")]
        [InlineData("ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789")]
        [InlineData("zzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzz")]
        public async Task Report_error_rejects_bad_dataset_sha256(string hash)
        {
            using var db = NewDb();
            var seeded = SeededTask(db);

            var result = await ReportAs(AgentControllerFor(db, "tre-a-client"), Fields(seeded.TaskId, "EXECUTOR_ERROR", "internal_error", datasetSha256: hash));

            AssertError(result, 400, FederatedTaskErrorCodes.InvalidTask);
            Assert.Equal(TesState.QUEUEDEnum, db.FederatedTasks.AsNoTracking().Single().State);
        }

        [Fact]
        public async Task Report_other_tres_task_returns_404_and_stores_nothing()
        {
            using var db = NewDb();
            var store = new FakeResultStore();
            var seeded = SeededTask(db);

            var result = await ReportComplete(AgentControllerFor(db, "tre-b-client", store), seeded);

            AssertError(result, 404, FederatedTaskErrorCodes.TaskNotFound);
            Assert.Empty(store.Objects);
            Assert.Equal(TesState.QUEUEDEnum, db.FederatedTasks.AsNoTracking().Single().State);
        }

        [Fact]
        public async Task Report_already_errored_returns_409_without_sha()
        {
            using var db = NewDb();
            var seeded = SeedTask(db, 1, TesState.EXECUTORERROREnum);

            var result = await ReportAs(AgentControllerFor(db, "tre-a-client"), Fields(seeded.TaskId, "SYSTEM_ERROR", "internal_error"));

            var error = AssertError(result, 409, FederatedTaskErrorCodes.TaskAlreadyReported);
            Assert.Null(error.ResultSha256);
            Assert.Null(error.ResultKey);
        }

        [Fact]
        public async Task ReportResult_AlreadyReported_Returns409_AndFirstResultKept()
        {
            using var db = NewDb();
            var seeded = SeededTask(db);
            var store = new FakeResultStore();
            var controller = AgentControllerFor(db, "tre-a-client", store);
            var first = ValidResult(seeded);
            await ReportComplete(controller, seeded, first);

            var second = await ReportComplete(controller, seeded, ValidResult(seeded, d => d.Result.Value = JsonValue("{\"mean_age\":99}")));

            var error = AssertError(second, 409, FederatedTaskErrorCodes.TaskAlreadyReported);
            Assert.Single(store.Objects);
            var firstSha = FederatedResultDocumentJson.Sha256Hex(first);
            Assert.Equal(firstSha, error.ResultSha256);
            Assert.Equal(db.FederatedTasks.AsNoTracking().Single().ResultKey, error.ResultKey);
            Assert.NotNull(error.ResultKey);
            Assert.Equal(firstSha, db.FederatedTasks.AsNoTracking().Single().ResultSha256);
        }

        [Fact]
        public async Task ReportResult_ConcurrentReports_SecondReturns409_AndFirstKept()
        {
            var name = Guid.NewGuid().ToString();
            using var setup = OpenDb(name);
            setup.Tres.Add(NewTre(1, "tre-a", "tre-a-admin", "tre-a-client"));
            RegisterReleaseKeys(setup);
            setup.SaveChanges();
            var seeded = SeedTask(setup, 1, TesState.QUEUEDEnum);

            // Both requests load the task while it is QUEUED, before either saves.
            using var dbA = OpenDb(name);
            using var dbB = OpenDb(name);
            dbA.FederatedTasks.Single();
            dbB.FederatedTasks.Single();

            var bytes = ValidResult(seeded);
            var first = await ReportComplete(AgentControllerFor(dbA, "tre-a-client"), seeded, bytes);
            var second = await ReportAs(AgentControllerFor(dbB, "tre-a-client"), Fields(seeded.TaskId, "SYSTEM_ERROR", "internal_error"));

            Assert.IsType<OkObjectResult>(first);
            AssertError(second, 409, FederatedTaskErrorCodes.TaskAlreadyReported);
            using var check = OpenDb(name);
            var row = check.FederatedTasks.Single();
            Assert.Equal(TesState.COMPLETEEnum, row.State);
            Assert.Equal(FederatedResultDocumentJson.Sha256Hex(bytes), row.ResultSha256);
            Assert.Null(row.ErrorCode);
        }

        [Fact]
        public async Task ReportResult_ConcurrentCompleteReports_SecondReturns409WithWinnersSha()
        {
            var name = Guid.NewGuid().ToString();
            using var setup = OpenDb(name);
            setup.Tres.Add(NewTre(1, "tre-a", "tre-a-admin", "tre-a-client"));
            RegisterReleaseKeys(setup);
            setup.SaveChanges();
            var seeded = SeedTask(setup, 1, TesState.QUEUEDEnum);
            using var dbA = OpenDb(name);
            using var dbB = OpenDb(name);
            dbA.FederatedTasks.Single();
            dbB.FederatedTasks.Single();

            var winner = ValidResult(seeded);
            await ReportComplete(AgentControllerFor(dbA, "tre-a-client"), seeded, winner);
            var second = await ReportComplete(AgentControllerFor(dbB, "tre-a-client"), seeded, ValidResult(seeded, d => d.Result.Value = JsonValue("{\"mean_age\":7}")));

            var error = AssertError(second, 409, FederatedTaskErrorCodes.TaskAlreadyReported);
            Assert.Equal(FederatedResultDocumentJson.Sha256Hex(winner), error.ResultSha256);
            Assert.Equal(Submission.Api.Services.FederatedResultKeys.For(1, seeded.TaskId, FederatedResultDocumentJson.Sha256Hex(winner)), error.ResultKey);
        }

        [Fact]
        public async Task Report_from_non_agent_missing_task_id_and_state_is_forbidden()
        {
            using var db = NewDb();
            var controller = ControllerWithClaims(db, new Claim("preferred_username", "tre-a-admin"));
            controller.ControllerContext.HttpContext.Request.Form = new FormCollection(new Dictionary<string, Microsoft.Extensions.Primitives.StringValues>());

            var result = await controller.ReportResult(new FederatedTaskReportForm { TaskId = null, State = null });

            Assert.IsType<ForbidResult>(result);
            var nullability = new NullabilityInfoContext();
            Assert.Equal(NullabilityState.Nullable, nullability.Create(typeof(FederatedTaskReportForm).GetProperty(nameof(FederatedTaskReportForm.TaskId))!).WriteState);
            Assert.Equal(NullabilityState.Nullable, nullability.Create(typeof(FederatedTaskReportForm).GetProperty(nameof(FederatedTaskReportForm.State))!).WriteState);
        }

        [Fact]
        public async Task Report_rejects_tre_admin_username()
        {
            using var db = NewDb();
            var store = new FakeResultStore();
            var seeded = SeededTask(db);

            var result = await ReportComplete(ControllerWithClaims(db, store, new Claim("preferred_username", "tre-a-admin")), seeded);

            Assert.IsType<ForbidResult>(result);
            Assert.Empty(store.Objects);
            Assert.Equal(TesState.QUEUEDEnum, db.FederatedTasks.AsNoTracking().Single().State);
        }

        [Theory]
        [InlineData("not-a-guid", "COMPLETE")]
        [InlineData("00000000-0000-0000-0000-000000000001", "RUNNING")]
        [InlineData("00000000-0000-0000-0000-000000000001", "complete")]
        [InlineData("00000000-0000-0000-0000-000000000001", "")]
        public async Task ReportResult_BadInput_Returns400(string taskId, string state)
        {
            using var db = NewDb();
            var fields = new Dictionary<string, string>
            {
                [FederatedReportFields.TaskId] = taskId,
                [FederatedReportFields.State] = state,
                [FederatedReportFields.ErrorCode] = "internal_error"
            };

            var result = await ReportAs(AgentControllerFor(db, "tre-a-client"), fields);

            AssertError(result, 400, FederatedTaskErrorCodes.InvalidTask);
        }

        [Theory]
        [InlineData("azp", "", "service-account-tre-a-client", false)]
        [InlineData(null, null, "service-account-tre-a-client", false)]
        [InlineData("azp", "", "service-account-", false)]
        [InlineData("client_id", "tre-a-client", "service-account-tre-a-client", true)]
        [InlineData("azp", "tre-a-client", "SERVICE-ACCOUNT-TRE-A-CLIENT", true)]
        [InlineData("azp", "TRE-A-CLIENT", "service-account-tre-a-client", false)]
        public async Task GetPending_agent_identity_edge_cases(string? claimType, string? azp, string username, bool accepted)
        {
            using var db = NewDb();
            db.Tres.Add(NewTre(3, "tre-c", "tre-c-admin", ""));
            db.SaveChanges();
            var claims = new List<Claim> { new("preferred_username", username) };
            if (claimType != null)
            {
                claims.Add(new Claim(claimType, azp!));
            }

            var result = await ControllerWithClaims(db, claims.ToArray()).GetPendingTasksForTre();

            if (accepted)
            {
                Assert.IsType<OkObjectResult>(result);
            }
            else
            {
                Assert.IsType<ForbidResult>(result);
            }
        }

        [Fact]
        public async Task GetTask_Unknown_Returns404()
        {
            using var db = NewDb();
            var result = await ControllerFor(db, "orchestrator-admin").GetTask(Guid.NewGuid().ToString());
            AssertError(result, 404, FederatedTaskErrorCodes.TaskNotFound);
        }

        private static async Task<(FederatedTask Task, FakeResultStore Store, byte[] Bytes)> CompletedTask(ApplicationDbContext db)
        {
            var store = new FakeResultStore();
            var seeded = SeededTask(db);
            var bytes = ValidResult(seeded);
            await ReportComplete(AgentControllerFor(db, "tre-a-client", store), seeded, bytes);
            return (seeded, store, bytes);
        }

        [Fact]
        public async Task GetTaskResult_returns_stored_bytes_as_attachment()
        {
            using var db = NewDb();
            var (task, store, bytes) = await CompletedTask(db);
            var controller = ControllerFor(db, "orchestrator-admin", store);

            var result = await controller.GetTaskResult(task.TaskId.ToString());

            var file = Assert.IsType<FileContentResult>(result);
            // Only ever the ciphertext: no route serves a hospital's result in clear.
            Assert.Equal("application/octet-stream", file.ContentType);
            Assert.Equal($"{task.TaskId}.c4gh", file.FileDownloadName);
            Assert.Equal(bytes, file.FileContents);
            Assert.Equal("nosniff", controller.Response.Headers["X-Content-Type-Options"].ToString());
        }

        [Fact]
        public async Task GetTaskResult_reads_from_the_bucket_recorded_on_the_task()
        {
            using var db = NewDb();
            var (task, store, _) = await CompletedTask(db);
            var row = db.FederatedTasks.Single(x => x.TaskId == task.TaskId);
            row.ResultBucket = "old-results";
            db.SaveChanges();

            await ControllerFor(db, "orchestrator-admin", store).GetTaskResult(task.TaskId.ToString());

            Assert.Equal("old-results", store.LastGetBucket);
        }

        [Fact]
        public async Task GetTaskResult_unknown_task_404_task_not_found()
        {
            using var db = NewDb();
            AssertError(await ControllerFor(db, "orchestrator-admin").GetTaskResult(Guid.NewGuid().ToString()), 404, FederatedTaskErrorCodes.TaskNotFound);
            AssertError(await ControllerFor(db, "orchestrator-admin").GetTaskResult("not-a-guid"), 404, FederatedTaskErrorCodes.TaskNotFound);
        }

        [Fact]
        public async Task GetTaskResult_failed_task_404_result_not_found()
        {
            using var db = NewDb();
            var seeded = SeedTask(db, 1, TesState.EXECUTORERROREnum);

            var result = await ControllerFor(db, "orchestrator-admin").GetTaskResult(seeded.TaskId.ToString());

            AssertError(result, 404, FederatedTaskErrorCodes.ResultNotFound);
        }

        [Fact]
        public async Task GetTaskResult_storage_down_503()
        {
            using var db = NewDb();
            var (task, store, _) = await CompletedTask(db);
            store.FailGets = true;

            var result = await ControllerFor(db, "orchestrator-admin", store).GetTaskResult(task.TaskId.ToString());

            AssertError(result, 503, FederatedTaskErrorCodes.StorageUnavailable);
        }

        [Fact]
        public async Task GetTaskResult_missing_object_404_result_not_found()
        {
            using var db = NewDb();
            var (task, store, _) = await CompletedTask(db);
            store.Objects.Clear();

            var result = await ControllerFor(db, "orchestrator-admin", store).GetTaskResult(task.TaskId.ToString());

            AssertError(result, 404, FederatedTaskErrorCodes.ResultNotFound);
        }

        [Fact]
        public async Task GetTaskResult_tampered_object_500_and_serves_nothing()
        {
            using var db = NewDb();
            var (task, store, bytes) = await CompletedTask(db);
            store.Objects[task.ResultKey!] = [.. bytes, (byte)' '];

            var result = await ControllerFor(db, "orchestrator-admin", store).GetTaskResult(task.TaskId.ToString());

            AssertError(result, 500, FederatedTaskErrorCodes.InternalError);
            Assert.IsNotType<FileContentResult>(result);
        }

        [Fact]
        public void InvalidModelState_ReturnsErrorBody_NotValidationProblemDetails()
        {
            using var db = NewDb();
            var controller = AgentControllerFor(db, "tre-a-client");
            var actionContext = new ActionContext(controller.HttpContext, new RouteData(), new ActionDescriptor());
            actionContext.ModelState.AddModelError("State", "Error converting value \"BOGUS\"");
            var context = new ActionExecutingContext(actionContext, [], new Dictionary<string, object?>(), controller);

            controller.OnActionExecuting(context);

            var error = AssertError(context.Result!, 400, FederatedTaskErrorCodes.InvalidTask);
            Assert.Contains("State", error.ErrorMessage);
        }

        [Fact]
        public void ErrorBody_SerializesWithTaskMetadataKeys_AndNoReferenceId()
        {
            // The same settings Submission.Api registers globally.
            var settings = new JsonSerializerSettings
            {
                ReferenceLoopHandling = ReferenceLoopHandling.Ignore,
                PreserveReferencesHandling = PreserveReferencesHandling.Objects
            };

            var json = JsonConvert.SerializeObject(
                new FederatedApiError { ErrorCode = "task_not_found", ErrorMessage = "task not found" }, settings);

            Assert.Equal("{\"error_code\":\"task_not_found\",\"error_message\":\"task not found\"}", json);
        }

        private static Task<IActionResult> Cancel(ApplicationDbContext db, Guid versionId) =>
            ControllerFor(db, "orchestrator-admin").Cancel(versionId.ToString());

        private static FederatedStudyVersion NewTwoSiteVersion(ApplicationDbContext db)
        {
            var version = NewVersion(db);
            version.Sites = "tre-a|tre-b";
            return version;
        }

        private static FederatedStudyVersionView ViewOf(IActionResult result) =>
            Assert.IsType<FederatedStudyVersionView>(Assert.IsType<OkObjectResult>(result).Value);

        [Fact]
        public async Task GetStudy_Latest_ShowsEachHospitalsPhase()
        {
            using var db = NewDb();
            var version = NewTwoSiteVersion(db);
            SeedAtPhase(db, FederatedTaskPhase.WaitingForOutputApproval, treId: 2, version: version);
            var released = SeedAtPhase(db, FederatedTaskPhase.Released, treId: 1, version: version);
            released.ResultSha256 = new string('a', 64);
            released.ScanRulesVersion = "2026.11.1";
            db.SaveChanges();

            var view = ViewOf(await ControllerFor(db, "orchestrator-admin").GetStudy("study-1"));
            Assert.Equal("2026.11.1", view.Hospitals[0].ScanRulesVersion);

            Assert.Equal("open", view.State);
            Assert.Equal(new[] { 1 }, view.Versions);
            Assert.Equal(new[] { "tre-a", "tre-b" }, view.Hospitals.Select(h => h.Tre).ToArray());
            Assert.Equal(new[] { "released", "waiting_for_output_approval" }, view.Hospitals.Select(h => h.Phase).ToArray());
            // No hospital's result hash for DAAMS: a small result could be guessed from it.
            Assert.DoesNotContain(new string('a', 64), JsonConvert.SerializeObject(view));
            Assert.True(view.Hospitals[1].Times.ContainsKey("waiting_for_output_approval_at"));
        }

        [Fact]
        public async Task GetStudy_ByNumberAndById_SameVersion()
        {
            using var db = NewDb();
            var first = NewTwoSiteVersion(db);
            SeedAtPhase(db, FederatedTaskPhase.Released, version: first);
            var second = NewTwoSiteVersion(db);
            second.Version = 2;
            SeedAtPhase(db, FederatedTaskPhase.Running, version: second);
            var controller = ControllerFor(db, "orchestrator-admin");

            var byNumber = ViewOf(await controller.GetStudy("study-1", 1));
            var byId = ViewOf(await controller.GetStudyVersion(first.VersionId.ToString()));

            Assert.Equal(first.VersionId, byNumber.VersionId);
            Assert.Equal(first.VersionId, byId.VersionId);
            Assert.Equal(new[] { 1, 2 }, byNumber.Versions);
            Assert.Null(byId.Versions);
            Assert.Equal(2, ViewOf(await controller.GetStudy("study-1")).Version);
        }

        [Fact]
        public async Task GetStudy_Unknown_404()
        {
            using var db = NewDb();
            var controller = ControllerFor(db, "orchestrator-admin");
            SeedAtPhase(db, FederatedTaskPhase.Queued);

            AssertError(await controller.GetStudy("nope"), 404, FederatedTaskErrorCodes.StudyNotFound);
            AssertError(await controller.GetStudy("study-1", 7), 404, FederatedTaskErrorCodes.StudyNotFound);
            AssertError(await controller.GetStudyVersion(Guid.NewGuid().ToString()), 404, FederatedTaskErrorCodes.StudyNotFound);
            AssertError(await controller.GetStudyVersion("nope"), 404, FederatedTaskErrorCodes.StudyNotFound);
        }

        [Fact]
        public async Task GetTask_WithVersionId_NotFound()
        {
            using var db = NewDb();
            var version = NewTwoSiteVersion(db);
            SeedAtPhase(db, FederatedTaskPhase.Queued, version: version);

            AssertError(await ControllerFor(db, "orchestrator-admin").GetTask(version.VersionId.ToString()), 404, FederatedTaskErrorCodes.TaskNotFound);
        }

        [Fact]
        public async Task Cancel_Version_MixedPhases()
        {
            using var db = NewDb();
            var version = NewTwoSiteVersion(db);
            var released = SeedAtPhase(db, FederatedTaskPhase.Released, treId: 1, version: version);
            var queued = SeedAtPhase(db, FederatedTaskPhase.Queued, treId: 1, version: version);
            var running = SeedAtPhase(db, FederatedTaskPhase.Running, treId: 2, version: version);

            var view = ViewOf(await Cancel(db, version.VersionId));

            Assert.Equal("canceling", view.State);
            Assert.Equal(("canceled", "canceled_by_orchestrator", "orchestrator"), (view.Outcome, view.OutcomeReason, view.StoppedBy));
            Assert.Equal("orchestrator-admin", db.AuditLogs.Single(a => a.LogType == FiveSafesTes.Core.Models.LogType.FederatedStudyCanceled).LoggedInUserName);
            Assert.NotNull(view.CanceledAt);
            Assert.Equal(view.OutcomeAt, view.CanceledAt);
            Assert.Equal(FederatedTaskPhase.Released, Reload(db, released.TaskId).Phase);
            Assert.Equal(FederatedTaskPhase.Canceled, Reload(db, queued.TaskId).Phase);
            Assert.Equal(FederatedTaskPhase.Canceling, Reload(db, running.TaskId).Phase);

            await AgentControllerFor(db, "tre-b-client").ReportProgress(
                new FederatedTaskProgressReport { TaskId = running.TaskId.ToString(), Phase = "canceled" });

            Assert.Equal("ended", ViewOf(await ControllerFor(db, "orchestrator-admin").GetStudyVersion(version.VersionId.ToString())).State);
        }

        [Theory]
        [InlineData(FederatedStudyOutcome.Incomplete, 409)]
        [InlineData(FederatedStudyOutcome.Aggregated, 409)]
        [InlineData(FederatedStudyOutcome.Canceled, 200)]
        public async Task Cancel_after_an_outcome(FederatedStudyOutcome outcome, int status)
        {
            using var db = NewDb();
            var version = NewTwoSiteVersion(db);
            var at = new DateTime(2026, 11, 25, 9, 0, 0, DateTimeKind.Utc);
            (version.Outcome, version.OutcomeAt) = (outcome, at);
            var running = SeedAtPhase(db, FederatedTaskPhase.Running, version: version);
            if (outcome == FederatedStudyOutcome.Canceled)
            {
                version.OutcomeReason = FederatedStudyOutcomeReasons.CanceledByOrchestrator;
                running.MoveTo(FederatedTaskPhase.Canceling, at);
                db.SaveChanges();
            }

            var result = await Cancel(db, version.VersionId);

            if (status == 409)
            {
                AssertError(result, 409, FederatedTaskErrorCodes.TaskAlreadyFinished);
            }
            else
            {
                Assert.Equal(at, ViewOf(result).CanceledAt);
            }
            var stored = db.FederatedStudyVersions.Single();
            Assert.Equal((outcome, at), (stored.Outcome, stored.OutcomeAt));
            // Nothing moved: a decided version's parts are not cancelled again.
            Assert.Equal(outcome == FederatedStudyOutcome.Canceled ? 1 : 0,
                Reload(db, running.TaskId).PhaseChanges.Count(c => c.Phase == FederatedTaskPhase.Canceling));
        }

        [Fact]
        public async Task Cancel_unknown_version_is_404()
        {
            using var db = NewDb();

            AssertError(await Cancel(db, Guid.NewGuid()), 404, FederatedTaskErrorCodes.StudyNotFound);
        }

        [Fact]
        public async Task Cancel_with_every_part_final_but_undecided_is_canceled()
        {
            using var db = NewDb();
            var version = NewTwoSiteVersion(db);
            SeedAtPhase(db, FederatedTaskPhase.Released, treId: 1, version: version);
            SeedTask(db, 2, TesState.EXECUTORERROREnum, version: version);

            var view = ViewOf(await Cancel(db, version.VersionId));

            Assert.Equal(("canceled", "ended"), (view.Outcome, view.State));
        }

        [Fact]
        public void Cancel_is_for_orchestrator_admins_only()
        {
            var authorize = typeof(FederatedTaskController).GetMethod(nameof(FederatedTaskController.Cancel))!
                .GetCustomAttribute<Microsoft.AspNetCore.Authorization.AuthorizeAttribute>();

            Assert.Equal("orchestrator-admin", authorize?.Roles);
        }

        [Fact]
        public async Task Report_complete_on_a_canceling_task_is_refused_and_stores_no_file()
        {
            using var db = NewDb();
            var seeded = SeedAtPhase(db, FederatedTaskPhase.Canceling);
            var store = new FakeResultStore();

            var result = await ReportComplete(AgentControllerFor(db, "tre-a-client", store), seeded);

            AssertError(result, 409, FederatedTaskErrorCodes.TaskCanceling);
            Assert.Empty(store.Objects);
            AssertUnchanged(db, seeded);
        }

        // Past the deadline the sweep cancels every unfinished part: a release that arrives before the sweep runs must not
        // count, or the study would pool a result the hospital sent too late.
        [Fact]
        public async Task Report_complete_after_the_deadline_is_refused_and_stores_no_file()
        {
            using var db = NewDb();
            var version = NewVersion(db);
            version.DeadlineAt = DateTime.UtcNow.AddMinutes(-1);
            db.FederatedStudyVersions.Add(version);
            db.SaveChanges();
            var seeded = SeedAtPhase(db, FederatedTaskPhase.WaitingForOutputApproval, version: version);
            var store = new FakeResultStore();

            var result = await ReportComplete(AgentControllerFor(db, "tre-a-client", store), seeded);

            AssertError(result, 409, FederatedTaskErrorCodes.TaskCanceling);
            Assert.Empty(store.Objects);
            AssertUnchanged(db, seeded);
        }

        [Fact]
        public async Task Report_error_on_a_canceling_task_is_refused()
        {
            using var db = NewDb();
            var seeded = SeedAtPhase(db, FederatedTaskPhase.Canceling);

            var result = await ReportAs(AgentControllerFor(db, "tre-a-client"),
                Fields(seeded.TaskId, "SYSTEM_ERROR", FederatedTaskErrorCodes.InternalError, "boom"));

            AssertError(result, 409, FederatedTaskErrorCodes.TaskCanceling);
            AssertUnchanged(db, seeded);
        }

        [Theory]
        [InlineData("running")]
        [InlineData("waiting_for_output_approval")]
        public async Task Progress_on_a_canceling_task_is_refused(string phase)
        {
            using var db = NewDb();
            var seeded = SeedAtPhase(db, FederatedTaskPhase.Canceling);

            var result = await Progress(AgentControllerFor(db, "tre-a-client"), seeded.TaskId, phase);

            AssertError(result, 409, FederatedTaskErrorCodes.TaskCanceling);
            AssertUnchanged(db, seeded);
        }

        [Fact]
        public async Task Progress_canceled_confirms_the_cancel()
        {
            using var db = NewDb();
            var seeded = SeedAtPhase(db, FederatedTaskPhase.Canceling);

            var result = await Progress(AgentControllerFor(db, "tre-a-client"), seeded.TaskId, "canceled");

            Assert.Equal("canceled", Assert.IsType<FederatedProgressResponse>(Assert.IsType<OkObjectResult>(result).Value).Phase);
            var row = Reload(db, seeded.TaskId);
            Assert.Equal(FederatedTaskPhase.Canceled, row.Phase);
            Assert.Equal(TesState.CANCELEDEnum, row.State);
            var task = await GetTask(db, seeded.TaskId);
            Assert.Equal("canceled", Assert.Single(task.Logs!).Metadata["phase"]);
        }

        [Theory]
        [InlineData(FederatedTaskPhase.Queued)]
        [InlineData(FederatedTaskPhase.Running)]
        [InlineData(FederatedTaskPhase.WaitingForOutputApproval)]
        public async Task Progress_canceled_without_a_cancel_is_refused(FederatedTaskPhase phase)
        {
            using var db = NewDb();
            var seeded = SeedAtPhase(db, phase);

            var result = await Progress(AgentControllerFor(db, "tre-a-client"), seeded.TaskId, "canceled");

            AssertError(result, 409, FederatedTaskErrorCodes.InvalidTransition);
            AssertUnchanged(db, seeded);
        }

        private static FederatedTask SeedAtPhase(ApplicationDbContext db, FederatedTaskPhase phase, int treId = 1, DateTime? submittedAt = null, FederatedStudyVersion? version = null)
        {
            var task = SeedTask(db, treId, TesState.QUEUEDEnum, version: version);
            task.SubmittedAt = submittedAt ?? task.SubmittedAt;
            task.MoveTo(FederatedTaskPhase.Queued, task.SubmittedAt);
            if (phase is FederatedTaskPhase.Canceling or FederatedTaskPhase.Canceled)
            {
                task.MoveTo(FederatedTaskPhase.Running, task.SubmittedAt.AddSeconds(1));
                task.MoveTo(FederatedTaskPhase.Canceling, task.SubmittedAt.AddSeconds(2));
                if (phase == FederatedTaskPhase.Canceled) task.MoveTo(FederatedTaskPhase.Canceled, task.SubmittedAt.AddSeconds(3));
            }
            else if (phase != FederatedTaskPhase.Queued)
            {
                task.MoveTo(phase, task.SubmittedAt.AddSeconds(1));
            }
            db.SaveChanges();
            return task;
        }

        private static FederatedTask Reload(ApplicationDbContext db, Guid id) =>
            db.FederatedTasks.AsNoTracking().Include(x => x.PhaseChanges).Single(x => x.TaskId == id);

        private static void AssertUnchanged(ApplicationDbContext db, FederatedTask seeded)
        {
            var row = Reload(db, seeded.TaskId);
            Assert.Equal(seeded.Phase, row.Phase);
            Assert.Equal(seeded.State, row.State);
            Assert.Equal(seeded.PhaseChanges.Count, row.PhaseChanges.Count);
        }

        [Theory]
        [InlineData(FederatedTaskPhase.Running)]
        [InlineData(FederatedTaskPhase.WaitingForOutputApproval)]
        public async Task ReportResult_complete_from_unfinished_phase_is_released(FederatedTaskPhase from)
        {
            using var db = NewDb();
            var seeded = SeedAtPhase(db, from);

            var result = await ReportComplete(AgentControllerFor(db, "tre-a-client", new FakeResultStore()), seeded);

            Assert.IsType<OkObjectResult>(result);
            var row = Reload(db, seeded.TaskId);
            Assert.Equal(FederatedTaskPhase.Released, row.Phase);
            Assert.Equal(TesState.COMPLETEEnum, row.State);
        }

        [Theory]
        [InlineData("COMPLETE")]
        [InlineData("CANCELED")]
        public async Task ReportResult_ScanRules_StoredAndInMetadata(string state)
        {
            using var db = NewDb();
            var seeded = SeedAtPhase(db, FederatedTaskPhase.Running);
            var fields = Fields(seeded.TaskId, state);
            fields[FederatedReportFields.ScanRulesVersion] = "2026.11.1";
            fields[FederatedReportFields.ScanRulesSha256] = new string('c', 64);
            if (state == "COMPLETE") fields[FederatedReportFields.ResultSha256] = FederatedResultDocumentJson.Sha256Hex(ValidResult(seeded));
            var files = new List<(string, string, byte[])>();
            if (state == "COMPLETE")
            {
                files.Add((FederatedReportFields.ResultFile, "result.json", ValidResult(seeded)));
            }
            else
            {
                fields[FederatedReportFields.ErrorCode] = "unsafe_code";
                fields[FederatedReportFields.ErrorMessage] = "not allowed";
                fields[FederatedReportFields.RejectedAt] = "input_checks";
            }

            var result = await ReportAs(AgentControllerFor(db, "tre-a-client"), fields, files.ToArray());

            Assert.IsType<OkObjectResult>(result);
            var metadata = (await GetTask(db, seeded.TaskId)).Logs![0].Metadata;
            Assert.Equal("2026.11.1", metadata["scan_rules_version"]);
            Assert.Equal(new string('c', 64), metadata["scan_rules_sha256"]);
        }

        [Theory]
        [InlineData("65", null)]
        [InlineData("bad\nversion", null)]
        [InlineData(null, "zzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzz")]
        public async Task ReportResult_InvalidScanRules_400(string? version, string? sha)
        {
            using var db = NewDb();
            var seeded = SeedAtPhase(db, FederatedTaskPhase.Running);
            var fields = Fields(seeded.TaskId, "EXECUTOR_ERROR", "internal_error");
            if (version == "65") version = new string('v', 65);
            if (version != null) fields[FederatedReportFields.ScanRulesVersion] = version;
            if (sha != null) fields[FederatedReportFields.ScanRulesSha256] = sha;

            var result = await ReportAs(AgentControllerFor(db, "tre-a-client"), fields);

            AssertError(result, 400, FederatedTaskErrorCodes.InvalidTask);
            Assert.Equal(FederatedTaskPhase.Running, Reload(db, seeded.TaskId).Phase);
        }

        [Theory]
        [InlineData("input_checks", FederatedTaskPhase.RejectedByInputChecks, "dataset_not_found")]
        [InlineData("output_approval", FederatedTaskPhase.RejectedAtOutputApproval, "output_rejected")]
        public async Task ReportResult_canceled_is_rejected_with_reason(string rejectedAt, FederatedTaskPhase expected, string code)
        {
            using var db = NewDb();
            var seeded = SeedAtPhase(db, FederatedTaskPhase.Running);
            var fields = Fields(seeded.TaskId, "CANCELED", code, "not allowed");
            fields[FederatedReportFields.RejectedAt] = rejectedAt;

            var result = await ReportAs(AgentControllerFor(db, "tre-a-client"), fields);

            Assert.IsType<OkObjectResult>(result);
            var row = Reload(db, seeded.TaskId);
            Assert.Equal(expected, row.Phase);
            Assert.Equal(TesState.CANCELEDEnum, row.State);
            Assert.Equal(code, row.ErrorCode);
            Assert.Equal("not allowed", row.ResultErrorMessage);
            var last = row.PhaseChanges.OrderBy(c => c.Id).Last();
            Assert.Equal(expected, last.Phase);
            Assert.Equal(code, last.ErrorCode);
            Assert.Equal("not allowed", last.ErrorMessage);
        }

        [Fact]
        public async Task ReportResult_rejected_at_with_complete_is_400()
        {
            using var db = NewDb();
            var seeded = SeedAtPhase(db, FederatedTaskPhase.Running);
            var fields = Fields(seeded.TaskId, "COMPLETE");
            fields[FederatedReportFields.RejectedAt] = "input_checks";

            var result = await ReportAs(AgentControllerFor(db, "tre-a-client", new FakeResultStore()), fields,
                (FederatedReportFields.ResultFile, "result.json", ValidResult(seeded)));

            AssertError(result, 400, FederatedTaskErrorCodes.InvalidTask);
            AssertUnchanged(db, seeded);
        }

        [Fact]
        public async Task ReportResult_rejected_at_with_error_state_is_400()
        {
            using var db = NewDb();
            var seeded = SeedAtPhase(db, FederatedTaskPhase.Running);
            var fields = Fields(seeded.TaskId, "SYSTEM_ERROR", "boom", "x");
            fields[FederatedReportFields.RejectedAt] = "input_checks";

            var result = await ReportAs(AgentControllerFor(db, "tre-a-client"), fields);

            AssertError(result, 400, FederatedTaskErrorCodes.InvalidTask);
            AssertUnchanged(db, seeded);
        }

        [Theory]
        [InlineData(null, "dataset_not_found", "msg")]
        [InlineData("elsewhere", "dataset_not_found", "msg")]
        [InlineData("input_checks", "dataset_not_found", null)]
        [InlineData("input_checks", "dataset_not_found", "  ")]
        public async Task ReportResult_canceled_with_bad_fields_is_400(string? rejectedAt, string code, string? message)
        {
            using var db = NewDb();
            var seeded = SeedAtPhase(db, FederatedTaskPhase.Running);
            var fields = Fields(seeded.TaskId, "CANCELED", code, message);
            if (rejectedAt != null) fields[FederatedReportFields.RejectedAt] = rejectedAt;

            var result = await ReportAs(AgentControllerFor(db, "tre-a-client"), fields);

            AssertError(result, 400, FederatedTaskErrorCodes.InvalidTask);
            AssertUnchanged(db, seeded);
        }

        [Fact]
        public async Task ReportResult_canceled_with_file_is_400()
        {
            using var db = NewDb();
            var seeded = SeedAtPhase(db, FederatedTaskPhase.Running);
            var fields = Fields(seeded.TaskId, "CANCELED", "dataset_not_found", "msg");
            fields[FederatedReportFields.RejectedAt] = "input_checks";

            var result = await ReportAs(AgentControllerFor(db, "tre-a-client"), fields,
                (FederatedReportFields.ResultFile, "result.json", new byte[] { 1 }));

            AssertError(result, 400, FederatedTaskErrorCodes.InvalidTask);
            AssertUnchanged(db, seeded);
        }

        [Fact]
        public async Task GetPending_returns_running_and_waiting_tasks()
        {
            using var db = NewDb();
            SeedAtPhase(db, FederatedTaskPhase.Running);
            SeedAtPhase(db, FederatedTaskPhase.WaitingForOutputApproval);
            SeedAtPhase(db, FederatedTaskPhase.Released);

            var result = await AgentControllerFor(db, "tre-a-client").GetPendingTasksForTre();

            var tasks = Assert.IsType<List<TesTask>>(Assert.IsType<OkObjectResult>(result).Value);
            Assert.Equal(new[] { TesState.RUNNINGEnum, TesState.RUNNINGEnum }, tasks.Select(t => t.State).ToArray());
            Assert.Equal(new FederatedTaskPhase?[] { FederatedTaskPhase.Running, FederatedTaskPhase.WaitingForOutputApproval },
                tasks.Select(FederatedTaskPhases.PhaseOf).ToArray());
        }

        [Fact]
        public async Task GetPending_returns_canceling_before_an_older_running_task()
        {
            using var db = NewDb();
            var start = DateTime.UtcNow.AddHours(-2);
            SeedAtPhase(db, FederatedTaskPhase.Running, submittedAt: start);
            var canceling = SeedAtPhase(db, FederatedTaskPhase.Canceling, submittedAt: start.AddMinutes(10));

            var result = await AgentControllerFor(db, "tre-a-client").GetPendingTasksForTre();

            var tasks = Assert.IsType<List<TesTask>>(Assert.IsType<OkObjectResult>(result).Value);
            Assert.Equal(2, tasks.Count);
            Assert.Equal(canceling.TaskId.ToString(), tasks[0].Id);
        }

        [Fact]
        public async Task GetPending_loads_each_tasks_history_with_the_tasks()
        {
            // The test provider has no lazy loading, so the phase times are there only if the query includes them.
            var name = Guid.NewGuid().ToString();
            using (var setup = OpenDb(name))
            {
                setup.Tres.Add(NewTre(1, "tre-a", "tre-a-admin", "tre-a-client"));
                RegisterReleaseKeys(setup);
                setup.SaveChanges();
                SeedAtPhase(setup, FederatedTaskPhase.Running);
            }

            using var db = OpenDb(name);
            var result = await AgentControllerFor(db, "tre-a-client").GetPendingTasksForTre();

            var task = Assert.Single(Assert.IsType<List<TesTask>>(Assert.IsType<OkObjectResult>(result).Value));
            var metadata = Assert.Single(task.Logs!).Metadata;
            Assert.True(metadata.ContainsKey("queued_at"));
            Assert.True(metadata.ContainsKey("running_at"));
        }

        [Fact]
        public async Task GetPending_waiting_tasks_do_not_crowd_out_queued()
        {
            using var db = NewDb();
            var start = DateTime.UtcNow.AddHours(-2);
            for (var i = 0; i < 50; i++)
            {
                SeedAtPhase(db, FederatedTaskPhase.WaitingForOutputApproval, submittedAt: start.AddSeconds(i));
            }
            var queued = SeedAtPhase(db, FederatedTaskPhase.Queued, submittedAt: start.AddMinutes(10));
            var running = SeedAtPhase(db, FederatedTaskPhase.Running, submittedAt: start.AddMinutes(20));

            var result = await AgentControllerFor(db, "tre-a-client").GetPendingTasksForTre();

            var tasks = Assert.IsType<List<TesTask>>(Assert.IsType<OkObjectResult>(result).Value);
            Assert.Equal(50, tasks.Count);
            Assert.Equal(running.TaskId.ToString(), tasks[0].Id);
            Assert.Equal(queued.TaskId.ToString(), tasks[1].Id);
        }

        /// <summary>Runs a competing write once, just before the first save of the context it is attached to.</summary>
        private sealed class BeforeFirstSave(Action competingWrite) : Microsoft.EntityFrameworkCore.Diagnostics.SaveChangesInterceptor
        {
            private bool _done;

            public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int>> SavingChangesAsync(
                Microsoft.EntityFrameworkCore.Diagnostics.DbContextEventData eventData,
                Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> result, CancellationToken cancellationToken = default)
            {
                if (!_done)
                {
                    _done = true;
                    competingWrite();
                }

                return ValueTask.FromResult(result);
            }
        }

        [Fact]
        public async Task ReportResult_complete_that_loses_to_a_cancel_is_refused_and_its_file_goes_when_the_cancel_is_confirmed()
        {
            var name = Guid.NewGuid().ToString();
            using var setup = OpenDb(name);
            setup.Tres.Add(NewTre(1, "tre-a", "tre-a-admin", "tre-a-client"));
            RegisterReleaseKeys(setup);
            setup.SaveChanges();
            var seeded = SeedAtPhase(setup, FederatedTaskPhase.WaitingForOutputApproval);

            // The cancel is saved after ReportResult has stored the file and before it saves the task.
            var interceptor = new BeforeFirstSave(() =>
            {
                using var other = OpenDb(name);
                var t = other.FederatedTasks.Include(x => x.PhaseChanges).Single();
                t.MoveTo(FederatedTaskPhase.Canceling, DateTime.UtcNow);
                other.SaveChanges();
            });
            using var dbA = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
                .UseInMemoryDatabase(name).AddInterceptors(interceptor).Options);
            var store = new FakeResultStore();

            var result = await ReportComplete(AgentControllerFor(dbA, "tre-a-client", store), seeded);

            AssertError(result, 409, FederatedTaskErrorCodes.TaskCanceling);
            using var check = OpenDb(name);
            Assert.Equal(FederatedTaskPhase.Canceling, Reload(check, seeded.TaskId).Phase);

            var confirmed = await Progress(AgentControllerFor(check, "tre-a-client", store), seeded.TaskId, "canceled");

            Assert.IsType<OkObjectResult>(confirmed);
            Assert.Empty(store.Objects);
        }

        [Fact]
        public async Task Progress_canceled_deletes_every_result_stored_for_the_task_only()
        {
            using var db = NewDb();
            var seeded = SeedAtPhase(db, FederatedTaskPhase.Canceling);
            var store = new FakeResultStore();
            store.Objects[$"1/{seeded.TaskId:D}/{new string('a', 64)}.json"] = [1];
            var other = $"1/{Guid.NewGuid():D}/{new string('b', 64)}.json";
            store.Objects[other] = [2];

            var result = await Progress(AgentControllerFor(db, "tre-a-client", store), seeded.TaskId, "canceled");

            Assert.IsType<OkObjectResult>(result);
            Assert.Equal([other], store.Objects.Keys);
        }

        [Fact]
        public async Task Progress_canceled_when_storage_fails_keeps_the_task_canceling()
        {
            using var db = NewDb();
            var seeded = SeedAtPhase(db, FederatedTaskPhase.Canceling);
            var store = new FakeResultStore { FailDeletes = true };

            var result = await Progress(AgentControllerFor(db, "tre-a-client", store), seeded.TaskId, "canceled");

            AssertError(result, 503, FederatedTaskErrorCodes.StorageUnavailable);
            AssertUnchanged(db, seeded);
        }

        [Fact]
        public async Task GetPending_hands_out_a_canceling_task_enqueued_under_an_old_tre_name()
        {
            using var db = NewDb();
            var seeded = SeedAtPhase(db, FederatedTaskPhase.Canceling);
            seeded.TreName = "old-name";
            db.SaveChanges();

            var pending = Assert.IsType<List<TesTask>>(Assert.IsType<OkObjectResult>(
                await AgentControllerFor(db, "tre-a-client").GetPendingTasksForTre()).Value);

            Assert.Equal(seeded.TaskId.ToString(), Assert.Single(pending).Id);
        }

        [Fact]
        public async Task ReportResult_complete_retries_on_top_of_a_concurrent_progress_report()
        {
            var name = Guid.NewGuid().ToString();
            using var setup = OpenDb(name);
            setup.Tres.Add(NewTre(1, "tre-a", "tre-a-admin", "tre-a-client"));
            RegisterReleaseKeys(setup);
            setup.SaveChanges();
            var seeded = SeedAtPhase(setup, FederatedTaskPhase.Queued);

            // The competing progress report is saved after ReportResult has loaded the task and before its first save,
            // so that save hits the Phase concurrency token and the retry has to apply on top of 'running'.
            var interceptor = new BeforeFirstSave(() =>
            {
                using var other = OpenDb(name);
                var t = other.FederatedTasks.Include(x => x.PhaseChanges).Single();
                t.MoveTo(FederatedTaskPhase.Running, DateTime.UtcNow);
                other.SaveChanges();
            });
            using var dbA = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
                .UseInMemoryDatabase(name).AddInterceptors(interceptor).Options);

            var result = await ReportComplete(AgentControllerFor(dbA, "tre-a-client", new FakeResultStore()), seeded);

            Assert.IsType<OkObjectResult>(result);
            using var check = OpenDb(name);
            var row = Reload(check, seeded.TaskId);
            Assert.Equal(FederatedTaskPhase.Released, row.Phase);
            Assert.Equal(TesState.COMPLETEEnum, row.State);
            // The in-memory provider has no transactions, so the history row added by the conflicted first save can
            // survive as a duplicate 'released' row; a relational provider rolls the whole save back. Distinct order is
            // asserted, which still proves the retry applied on top of 'running'.
            Assert.Equal(
                new[] { FederatedTaskPhase.Queued, FederatedTaskPhase.Running, FederatedTaskPhase.Released },
                row.PhaseChanges.OrderBy(c => c.Id).Select(c => c.Phase).Distinct().ToArray());
        }

        private static Task<IActionResult> Progress(FederatedTaskController controller, Guid taskId, string? phase) =>
            controller.ReportProgress(new FederatedTaskProgressReport { TaskId = taskId.ToString(), Phase = phase });

        [Fact]
        public async Task ReportProgress_queued_to_running_records_history()
        {
            using var db = NewDb();
            var seeded = SeededTask(db);

            var result = await Progress(AgentControllerFor(db, "tre-a-client"), seeded.TaskId, "running");

            var ok = Assert.IsType<OkObjectResult>(result);
            Assert.Equal("running", Assert.IsType<FederatedProgressResponse>(ok.Value).Phase);
            var row = db.FederatedTasks.AsNoTracking().Include(x => x.PhaseChanges).Single();
            Assert.Equal(FederatedTaskPhase.Running, row.Phase);
            Assert.Equal(TesState.RUNNINGEnum, row.State);
            Assert.Contains(row.PhaseChanges, c => c.Phase == FederatedTaskPhase.Running);
        }

        [Fact]
        public async Task ReportProgress_repeat_running_is_ok_and_adds_no_history()
        {
            using var db = NewDb();
            var seeded = SeededTask(db);
            var controller = AgentControllerFor(db, "tre-a-client");
            await Progress(controller, seeded.TaskId, "running");

            var result = await Progress(controller, seeded.TaskId, "running");

            var ok = Assert.IsType<OkObjectResult>(result);
            Assert.Equal("running", Assert.IsType<FederatedProgressResponse>(ok.Value).Phase);
            var row = db.FederatedTasks.AsNoTracking().Include(x => x.PhaseChanges).Single();
            Assert.Single(row.PhaseChanges, c => c.Phase == FederatedTaskPhase.Running);
        }

        [Fact]
        public async Task ReportProgress_waiting_then_running_is_409_invalid_transition()
        {
            using var db = NewDb();
            var seeded = SeededTask(db);
            var controller = AgentControllerFor(db, "tre-a-client");
            await Progress(controller, seeded.TaskId, "waiting_for_output_approval");

            var result = await Progress(controller, seeded.TaskId, "running");

            AssertError(result, 409, FederatedTaskErrorCodes.InvalidTransition);
            Assert.Equal(FederatedTaskPhase.WaitingForOutputApproval, db.FederatedTasks.AsNoTracking().Single().Phase);
        }

        [Fact]
        public async Task ReportProgress_on_released_is_409_already_reported_with_sha()
        {
            using var db = NewDb();
            var seeded = SeededTask(db);
            var bytes = ValidResult(seeded);
            await ReportComplete(AgentControllerFor(db, "tre-a-client"), seeded, bytes);

            var result = await Progress(AgentControllerFor(db, "tre-a-client"), seeded.TaskId, "running");

            var error = AssertError(result, 409, FederatedTaskErrorCodes.TaskAlreadyReported);
            Assert.Equal(FederatedResultDocumentJson.Sha256Hex(bytes), error.ResultSha256);
            Assert.NotNull(error.ResultKey);
        }

        [Theory]
        [InlineData("released")]
        [InlineData("failed")]
        [InlineData("queued")]
        [InlineData("bogus")]
        [InlineData(null)]
        public async Task ReportProgress_final_phase_name_is_400(string? phase)
        {
            using var db = NewDb();
            var seeded = SeededTask(db);

            var result = await Progress(AgentControllerFor(db, "tre-a-client"), seeded.TaskId, phase);

            AssertError(result, 400, FederatedTaskErrorCodes.InvalidTask);
            Assert.Equal(FederatedTaskPhase.Queued, db.FederatedTasks.AsNoTracking().Single().Phase);
        }

        [Fact]
        public async Task ReportProgress_bad_guid_is_400()
        {
            using var db = NewDb();

            var result = await AgentControllerFor(db, "tre-a-client")
                .ReportProgress(new FederatedTaskProgressReport { TaskId = "nope", Phase = "running" });

            AssertError(result, 400, FederatedTaskErrorCodes.InvalidTask);
        }

        [Fact]
        public async Task ReportProgress_other_tre_is_404()
        {
            using var db = NewDb();
            var seeded = SeededTask(db);

            var result = await Progress(AgentControllerFor(db, "tre-b-client"), seeded.TaskId, "running");

            AssertError(result, 404, FederatedTaskErrorCodes.TaskNotFound);
            Assert.Equal(FederatedTaskPhase.Queued, db.FederatedTasks.AsNoTracking().Single().Phase);
        }

        [Fact]
        public async Task ReportProgress_non_agent_is_403()
        {
            using var db = NewDb();
            var seeded = SeededTask(db);

            var result = await Progress(ControllerFor(db, "orchestrator-admin"), seeded.TaskId, "running");

            Assert.IsType<ForbidResult>(result);
        }

        [Fact]
        public async Task ReportProgress_racing_final_report_is_409_not_500()
        {
            var name = Guid.NewGuid().ToString();
            using var setup = OpenDb(name);
            setup.Tres.Add(NewTre(1, "tre-a", "tre-a-admin", "tre-a-client"));
            RegisterReleaseKeys(setup);
            setup.SaveChanges();
            var seeded = SeedTask(setup, 1, TesState.QUEUEDEnum);

            // Context A has read the task as queued before the final report is saved through context B.
            using var dbA = OpenDb(name);
            using var dbB = OpenDb(name);
            dbA.FederatedTasks.Include(x => x.PhaseChanges).Single();
            var bytes = ValidResult(seeded);
            Assert.IsType<OkObjectResult>(await ReportComplete(AgentControllerFor(dbB, "tre-a-client"), seeded, bytes));

            var result = await Progress(AgentControllerFor(dbA, "tre-a-client"), seeded.TaskId, "running");

            var error = AssertError(result, 409, FederatedTaskErrorCodes.TaskAlreadyReported);
            Assert.Equal(FederatedResultDocumentJson.Sha256Hex(bytes), error.ResultSha256);
            using var check = OpenDb(name);
            var row = check.FederatedTasks.Include(x => x.PhaseChanges).Single();
            Assert.Equal(FederatedTaskPhase.Released, row.Phase);
            Assert.Equal(TesState.COMPLETEEnum, row.State);
            // The in-memory provider has no transactions, so a running history row added in the failed save can
            // survive here; a relational provider rolls the whole save back. Phase and State are the guarantee tested.
        }

        /// <summary>Before every save, flips the task between queued and running so the save always loses the race.</summary>
        private sealed class BeforeEverySave(string dbName) : Microsoft.EntityFrameworkCore.Diagnostics.SaveChangesInterceptor
        {
            public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int>> SavingChangesAsync(
                Microsoft.EntityFrameworkCore.Diagnostics.DbContextEventData eventData,
                Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> result, CancellationToken cancellationToken = default)
            {
                using var other = OpenDb(dbName);
                var t = other.FederatedTasks.Single();
                t.Phase = t.Phase == FederatedTaskPhase.Queued ? FederatedTaskPhase.Running : FederatedTaskPhase.Queued;
                other.SaveChanges();
                return ValueTask.FromResult(result);
            }
        }

        private static (string Name, FederatedTask Seeded, ApplicationDbContext Racing) AlwaysRacing()
        {
            var name = Guid.NewGuid().ToString();
            using (var setup = OpenDb(name))
            {
                setup.Tres.Add(NewTre(1, "tre-a", "tre-a-admin", "tre-a-client"));
                RegisterReleaseKeys(setup);
                setup.SaveChanges();
                var seeded = SeedAtPhase(setup, FederatedTaskPhase.Queued);
                var racing = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
                    .UseInMemoryDatabase(name).AddInterceptors(new BeforeEverySave(name)).Options);
                return (name, seeded, racing);
            }
        }

        [Fact]
        public async Task ReportProgress_that_keeps_losing_the_race_is_409_task_busy()
        {
            var (name, seeded, racing) = AlwaysRacing();
            using var _ = racing;

            var result = await Progress(AgentControllerFor(racing, "tre-a-client"), seeded.TaskId, "waiting_for_output_approval");

            AssertError(result, 409, FederatedTaskErrorCodes.TaskBusy);
            using var check = OpenDb(name);
            Assert.NotEqual(FederatedTaskPhase.WaitingForOutputApproval, Reload(check, seeded.TaskId).Phase);
        }

        [Fact]
        public async Task ReportResult_that_keeps_losing_the_race_is_409_task_busy()
        {
            var (name, seeded, racing) = AlwaysRacing();
            using var _ = racing;

            var result = await ReportComplete(AgentControllerFor(racing, "tre-a-client", new FakeResultStore()), seeded);

            AssertError(result, 409, FederatedTaskErrorCodes.TaskBusy);
            using var check = OpenDb(name);
            var row = Reload(check, seeded.TaskId);
            Assert.False(FederatedTaskPhases.IsFinal(row.Phase));
            Assert.Equal(TesState.QUEUEDEnum, row.State);
        }

        /// <summary>
        /// Before the first save, moves the task to running through another context so the save loses the race, then
        /// makes the next read of a task fail, as if the database went away.
        /// </summary>
        private sealed class LoseRaceThenFailReread(string dbName, Microsoft.EntityFrameworkCore.Storage.InMemoryDatabaseRoot root)
            : Microsoft.EntityFrameworkCore.Diagnostics.SaveChangesInterceptor, Microsoft.EntityFrameworkCore.Diagnostics.IMaterializationInterceptor
        {
            private bool _raced;

            public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int>> SavingChangesAsync(
                Microsoft.EntityFrameworkCore.Diagnostics.DbContextEventData eventData,
                Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> result, CancellationToken cancellationToken = default)
            {
                if (!_raced)
                {
                    _raced = true;
                    using var other = OpenDb(dbName, root);
                    var t = other.FederatedTasks.Include(x => x.PhaseChanges).Single();
                    t.MoveTo(FederatedTaskPhase.Running, DateTime.UtcNow);
                    other.SaveChanges();
                }

                return ValueTask.FromResult(result);
            }

            public object InitializedInstance(Microsoft.EntityFrameworkCore.Diagnostics.MaterializationInterceptionData materializationData, object entity) =>
                _raced && entity is FederatedTask ? throw new InvalidOperationException("database unavailable") : entity;
        }

        [Fact]
        public async Task ReportResult_reread_failure_after_a_race_is_503_and_records_nothing()
        {
            var name = Guid.NewGuid().ToString();
            var root = new Microsoft.EntityFrameworkCore.Storage.InMemoryDatabaseRoot();
            using var setup = OpenDb(name, root);
            setup.Tres.Add(NewTre(1, "tre-a", "tre-a-admin", "tre-a-client"));
            RegisterReleaseKeys(setup);
            setup.SaveChanges();
            var seeded = SeedAtPhase(setup, FederatedTaskPhase.Queued);
            using var racing = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
                .UseInMemoryDatabase(name, root).AddInterceptors(new LoseRaceThenFailReread(name, root)).Options);

            var result = await ReportComplete(AgentControllerFor(racing, "tre-a-client", new FakeResultStore()), seeded);

            AssertError(result, 503, FederatedTaskErrorCodes.StorageUnavailable);
            using var check = OpenDb(name, root);
            var row = Reload(check, seeded.TaskId);
            Assert.Equal(FederatedTaskPhase.Running, row.Phase);
            Assert.Equal(TesState.RUNNINGEnum, row.State);
        }
    }
}
