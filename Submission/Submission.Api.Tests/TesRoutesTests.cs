using System.Reflection;
using System.Security.Claims;
using FiveSafesTes.Core.Models;
using FiveSafesTes.Core.Models.FederatedTasks;
using FiveSafesTes.Core.Models.Tes;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Submission.Api.Controllers;
using Submission.Api.Models;
using Submission.Api.Repositories.DbContexts;
using Submission.Api.Services;
using Xunit;

namespace Submission.Api.Tests;

/// <summary>The standard GA4GH TES routes, which serve federated studies only.</summary>
public class TesRoutesTests
{
    private const string Code = "def site_analysis(df):\n    return {'n': len(df)}\n\n\ndef aggregate(results):\n    return {'n': sum(r['n'] for r in results)}\n";

    private static ApplicationDbContext NewDb()
    {
        var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        foreach (var (id, name) in new[] { (1, "tre-a"), (2, "tre-b") })
        {
            db.Tres.Add(new Tre { Id = id, Name = name, AdminUsername = name + "-admin", KeycloakClientId = name + "-client", About = "", FormData = "" });
        }

        db.SaveChanges();
        return db;
    }

    private static TaskServiceApiController Tes(ApplicationDbContext db, FakeDaamsPermits? permits = null, ClaimsPrincipal? user = null,
        FakeTaskSigner? signer = null) =>
        new(db, IntakeSettings.Default(), new AgentPollDispatch(), permits ?? new FakeDaamsPermits(), signer ?? new FakeTaskSigner())
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = user ?? Admin() } }
        };

    private static ClaimsPrincipal Caller(IEnumerable<Claim> claims) =>
        new(new ClaimsIdentity(claims, "test", "preferred_username", ClaimTypes.Role));

    private static ClaimsPrincipal Admin(bool alsoSubmitter = false) =>
        Caller(new[] { new Claim("sub", "admin-sub"), new Claim("preferred_username", "control-admin"), new Claim(ClaimTypes.Role, "dare-control-admin") }
            .Concat(alsoSubmitter ? [new Claim(ClaimTypes.Role, "dare-federated-submitter")] : []));

    /// <summary>DAAMS's client: the submitter role, its Keycloak subject as "sub" or, as ASP.NET maps it by default, NameIdentifier.</summary>
    private static ClaimsPrincipal Submitter(string? sub, bool mapped = false) =>
        Caller(new[] { new Claim("preferred_username", "service-account-daams"), new Claim(ClaimTypes.Role, "dare-federated-submitter") }
            .Concat(sub == null ? [] : [new Claim(mapped ? ClaimTypes.NameIdentifier : "sub", sub)]));

    private static ClaimsPrincipal Auditor(bool alsoSubmitter = false) =>
        Caller(new[] { new Claim("sub", "auditor-sub"), new Claim("preferred_username", "control-auditor"), new Claim(ClaimTypes.Role, "dare-control-auditor") }
            .Concat(alsoSubmitter ? [new Claim(ClaimTypes.Role, "dare-federated-submitter")] : []));

    // The auditor sees every study, whoever submitted it, and reads each. Being an auditor never makes a caller the
    // orchestrator: a token that is also a submitter cancels its own study as the researcher.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_auditor_sees_every_study_and_never_stops_one_as_the_orchestrator(bool alsoSubmitter)
    {
        var db = NewDb();
        var auditor = Auditor(alsoSubmitter);
        var first = await SubmitAs(db, Submitter("daams-a"), "study-a");
        var second = await SubmitAs(db, alsoSubmitter ? auditor : Submitter("daams-b"), "study-b");

        Assert.Equal(2, Json(await Tes(db, user: auditor).ListTasks(null, null, null, "MINIMAL", default))["tasks"]!.Count());
        foreach (var id in new[] { first, second })
            Assert.Equal(id.ToString(), (string)Json(await Tes(db, user: auditor).GetTaskAsync(id.ToString(), "MINIMAL", default))["id"]!);

        if (alsoSubmitter)
        {
            await Tes(db, user: auditor).CancelTask(second.ToString(), default);
            Assert.Equal(FederatedStudyOutcomeReasons.CanceledByResearcher, db.FederatedStudyVersions.Single(v => v.VersionId == second).OutcomeReason);

            // Reading every study never lets it act on another submitter's: not found, and nothing changes.
            AssertError(await Tes(db, user: auditor).CancelTask(first.ToString(), default), 404, "task_not_found");
            Assert.Null(db.FederatedStudyVersions.Single(v => v.VersionId == first).Outcome);
            var studies = new FederatedTaskController(db, new FakeResultStore(), IntakeSettings.Default(), new AgentPollDispatch(), new FakeDaamsPermits(), new FakeTaskSigner())
            {
                ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = auditor } }
            };
            AssertError(await studies.GetStudyResult(first.ToString()), 404, "study_not_found");
        }
    }

    private static async Task<Guid> SubmitAs(ApplicationDbContext db, ClaimsPrincipal user, string studyId, string? requestId = null)
    {
        var task = Study(studyId);
        if (requestId != null) task.Tags!["fed.request_id"] = requestId;
        var result = await Tes(db, user: user).CreateTaskAsync(task, default);
        return Guid.Parse(Assert.IsType<TesCreateTaskResponse>(Assert.IsType<OkObjectResult>(result).Value).Id);
    }

    /// <summary>The TES controller as a hospital's Agent calls it: its Keycloak client, as GetAgentTre reads it.</summary>
    private static TaskServiceApiController Hospital(ApplicationDbContext db, string tre) =>
        new(db, IntakeSettings.Default(), new AgentPollDispatch(), new FakeDaamsPermits(), new FakeTaskSigner())
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(
                        [new Claim("azp", tre + "-client"), new Claim("preferred_username", "service-account-" + tre + "-client")], "test"))
                }
            }
        };

    private static TesTask Study(string studyId = "study-1", string name = "cohort study", string permit = "PERMIT-1",
        string permitKey = "fed.permit_id")
    {
        var task = FederatedTesProfile.BuildCodeTask("cohort_2024", Code, studyId, "tre-a|tre-b");
        task.Name = name;
        task.Tags![permitKey] = permit;
        task.Tags!["fed.requested_by"] = "ana.silva";
        return task;
    }

    private static async Task<Guid> Submit(ApplicationDbContext db, string studyId = "study-1", string name = "cohort study") =>
        Guid.Parse(Assert.IsType<TesCreateTaskResponse>(Assert.IsType<OkObjectResult>(await Tes(db).CreateTaskAsync(Study(studyId, name), default)).Value).Id);

    private static void AssertError(IActionResult result, int status, string code)
    {
        var obj = Assert.IsAssignableFrom<ObjectResult>(result);
        Assert.Equal(status, obj.StatusCode);
        Assert.Equal(code, Assert.IsType<FederatedApiError>(obj.Value).ErrorCode);
    }

    /// <summary>The JSON a TES client receives, with the view's serializer settings.</summary>
    private static JObject Json(IActionResult result)
    {
        var json = Assert.IsType<JsonResult>(result);
        Assert.Equal(200, json.StatusCode);
        return JObject.Parse(JsonConvert.SerializeObject(json.Value, (JsonSerializerSettings)json.SerializerSettings!));
    }

    [Fact]
    public void Routes_need_the_admin_role_or_for_reading_a_hospitals_login()
    {
        var reads = new[] { nameof(TaskServiceApiController.ListTasks), nameof(TaskServiceApiController.GetTaskAsync) };
        foreach (var action in typeof(TaskServiceApiController).GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
        {
            var roles = action.GetCustomAttribute<AuthorizeAttribute>()?.Roles;
            if (action.Name == nameof(TaskServiceApiController.GetServiceInfo))
            {
                Assert.NotNull(action.GetCustomAttribute<AllowAnonymousAttribute>());
            }
            else
            {
                Assert.Equal(reads.Contains(action.Name)
                    ? "dare-control-admin,dare-control-auditor,dare-federated-submitter,dare-tre-admin"
                    : "dare-control-admin,dare-federated-submitter", roles);
            }
        }
    }

    // The orchestrator records who submitted each study version by the token's subject, never by its display name, and keeps a
    // submitter to its own studies. The admin may act on any study.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_submitter_submits_and_is_recorded_by_its_subject(bool mapped)
    {
        using var db = NewDb();
        var id = await SubmitAs(db, Submitter("sub-a", mapped), "study-1");

        var v = db.FederatedStudyVersions.Single(x => x.VersionId == id);
        Assert.Equal(("sub-a", "service-account-daams"), (v.SubmitterId, v.SubmittedBy));
    }

    [Fact]
    public async Task A_study_owned_by_another_submitter_is_not_found_even_while_open()
    {
        using var db = NewDb();
        await SubmitAs(db, Submitter("sub-a"), "study-1");

        // Refused before DAAMS is asked: the same answer whatever the permit or DAAMS's health.
        var permits = new FakeDaamsPermits(DaamsPermitStatus.Revoked);
        AssertError(await Tes(db, permits, Submitter("sub-b")).CreateTaskAsync(Study("study-1"), default), 404, "study_not_found");
        Assert.Empty(permits.Lookups);
        Assert.Single(db.FederatedStudyVersions);
    }

    [Fact]
    public async Task A_request_id_used_by_another_submitter_is_a_conflict_without_its_version()
    {
        using var db = NewDb();
        await SubmitAs(db, Submitter("sub-a"), "study-1", requestId: "r1");
        var task = Study("study-1");
        task.Tags!["fed.request_id"] = "r1";

        var result = await Tes(db, user: Submitter("sub-b")).CreateTaskAsync(task, default);

        AssertError(result, 409, "request_id_conflict");
        Assert.Null(((FederatedApiError)((ObjectResult)result).Value!).VersionId);
    }

    [Fact]
    public async Task A_submitter_without_a_subject_is_refused_and_nothing_is_stored()
    {
        using var db = NewDb();

        Assert.IsType<ForbidResult>(await Tes(db, user: Submitter(null)).CreateTaskAsync(Study("study-1"), default));
        Assert.Empty(db.FederatedStudyVersions);
    }

    [Fact]
    public async Task A_submitter_reads_its_own_version_and_its_parts_only()
    {
        using var db = NewDb();
        var mine = await SubmitAs(db, Submitter("sub-a"), "study-a");
        var theirs = await SubmitAs(db, Submitter("sub-b"), "study-b");
        var myPart = db.FederatedTasks.First(t => t.StudyVersion.VersionId == mine).TaskId;
        var theirPart = db.FederatedTasks.First(t => t.StudyVersion.VersionId == theirs).TaskId;
        var a = Tes(db, user: Submitter("sub-a"));

        Assert.Equal(mine.ToString(), (string)Json(await a.GetTaskAsync(mine.ToString(), "MINIMAL", default))["id"]!);
        Assert.Equal(myPart.ToString(), (string)Json(await a.GetTaskAsync(myPart.ToString(), "MINIMAL", default))["id"]!);
        AssertError(await a.GetTaskAsync(theirs.ToString(), "MINIMAL", default), 404, "task_not_found");
        AssertError(await a.GetTaskAsync(theirPart.ToString(), "MINIMAL", default), 404, "task_not_found");
    }

    [Fact]
    public async Task A_submitter_lists_only_its_own_versions_and_pages_over_them()
    {
        using var db = NewDb();
        foreach (var s in new[] { "a1", "a2", "a3" }) await SubmitAs(db, Submitter("sub-a"), s);
        foreach (var s in new[] { "b1", "b2" }) await SubmitAs(db, Submitter("sub-b"), s);
        await SubmitAs(db, Admin(), "admin-1");
        var legacy = await SubmitAs(db, Admin(), "legacy-1");
        db.FederatedStudyVersions.Single(v => v.VersionId == legacy).SubmitterId = null;
        db.SaveChanges();
        var a = Tes(db, user: Submitter("sub-a"));

        var first = Json(await a.ListTasks(null, 2, null, "MINIMAL", default));
        var second = Json(await a.ListTasks(null, 2, (string)first["next_page_token"]!, "MINIMAL", default));

        Assert.Equal(2, first["tasks"]!.Count());
        Assert.Single(second["tasks"]!);
        Assert.Null((string?)second["next_page_token"]);
        var mine = db.FederatedStudyVersions.Where(v => v.SubmitterId == "sub-a").Select(v => v.VersionId.ToString()).ToHashSet();
        Assert.All(first["tasks"]!.Concat(second["tasks"]!), t => Assert.Contains((string)t["id"]!, mine));
        Assert.Equal(7, Json(await Tes(db).ListTasks(null, null, null, "MINIMAL", default))["tasks"]!.Count());
        Assert.Equal(7, Json(await Tes(db, user: Admin(alsoSubmitter: true)).ListTasks(null, null, null, "MINIMAL", default))["tasks"]!.Count());
    }

    [Fact]
    public async Task A_submitter_cancels_its_own_version_but_not_anothers()
    {
        using var db = NewDb();
        var mine = await SubmitAs(db, Submitter("sub-a"), "study-a");
        var theirs = await SubmitAs(db, Submitter("sub-b"), "study-b");
        var theirPart = db.FederatedTasks.First(t => t.StudyVersion.VersionId == theirs).TaskId;
        var a = Tes(db, user: Submitter("sub-a"));

        AssertError(await a.CancelTask(theirs.ToString(), default), 404, "task_not_found");
        AssertError(await a.CancelTask(theirPart.ToString(), default), 404, "task_not_found");
        Assert.Null(db.FederatedStudyVersions.AsNoTracking().Single(v => v.VersionId == theirs).Outcome);

        Assert.IsType<OkObjectResult>(await a.CancelTask(mine.ToString(), default));
        Assert.Equal(FederatedStudyOutcome.Canceled, db.FederatedStudyVersions.AsNoTracking().Single(v => v.VersionId == mine).Outcome);
    }

    // Intake itself never stores a version without an owner for a non-admin, whichever route calls it.
    [Fact]
    public async Task Intake_refuses_a_submitter_without_a_subject_on_any_route()
    {
        using var db = NewDb();
        var intake = new FederatedStudyIntake(db, IntakeSettings.Default(), new AgentPollDispatch(), new FakeDaamsPermits(), new FakeTaskSigner());

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            intake.SubmitAsync(Study("study-1"), Submitter(null), new DefaultHttpContext(), default));
        Assert.Empty(db.FederatedStudyVersions);
    }

    // A study can list each hospital's own dataset. Each hospital then receives an ordinary task: the code, only its own
    // dataset (without the name that said whose it is), and the command naming it, signed over exactly that task.
    private static TesTask PerHospitalStudy(params (string Site, string Dataset)[] datasets)
    {
        var task = FederatedTesProfile.BuildPerHospitalCodeTask(Code, "study-1", datasets);
        task.Tags!["fed.permit_id"] = "PERMIT-1";
        task.Tags!["fed.requested_by"] = "ana.silva";
        return task;
    }

    private static TesTask PartOf(ApplicationDbContext db, string tre) =>
        JsonConvert.DeserializeObject<TesTask>(db.FederatedTasks.Single(t => t.TreName == tre).TesTaskJson)!;

    [Fact]
    public async Task Each_hospital_receives_only_its_own_dataset_signed_over_its_own_task()
    {
        using var db = NewDb();
        var signer = new FakeTaskSigner();
        var created = await Tes(db, signer: signer).CreateTaskAsync(PerHospitalStudy(("tre-a", "ds-a"), ("tre-b", "ds-b")), default);
        Assert.IsType<OkObjectResult>(created);

        foreach (var (tre, dataset) in new[] { ("tre-a", "ds-a"), ("tre-b", "ds-b") })
        {
            var part = PartOf(db, tre);
            var input = Assert.Single(part.Inputs!, i => i.Url != null);
            Assert.Equal(($"dataset://{dataset}", $"/data/{dataset}", (string?)null), (input.Url, input.Path, input.Name));
            Assert.Equal(["run-analysis", "/code/analysis.py", $"/data/{dataset}", "/outputs/result.json"], part.Executors![0].Command);
            Assert.Equal(dataset, db.FederatedTasks.Single(t => t.TreName == tre).Dataset);

            // As the hospital's Agent reads it, with its task id: an ordinary task, and the signature matches it.
            part.Id = db.FederatedTasks.Single(t => t.TreName == tre).TaskId.ToString();
            var spec = FederatedTesProfile.Parse(part).Spec!;
            Assert.Equal((dataset, (IReadOnlyDictionary<string, string>?)null), (spec.Dataset, spec.HospitalDatasets));
            Assert.Null(TaskSignature.Verify(part, spec, tre, signer.Trusted, DateTimeOffset.UtcNow));
        }

        var stored = JsonConvert.DeserializeObject<TesTask>(db.FederatedStudyVersions.Single().TesTaskJson)!;
        Assert.Equal(2, stored.Inputs!.Count(i => i.Url != null));
        Assert.Equal("/data", stored.Executors![0].Command[2]);
    }

    // The fan-out matches each hospital's dataset input by the same rule as the profile (trimmed, lowercased), so a name the
    // profile accepts never fails the fan-out. U+212A (Kelvin sign) lowercases to "k" but differs from it under ordinal
    // case-insensitive comparison.
    [Theory]
    [InlineData(" TRE-K ")]
    [InlineData("tre-\u212A")]
    public async Task A_hospital_name_the_profile_accepts_is_matched_by_the_fan_out(string name)
    {
        using var db = NewDb();
        db.Tres.Add(new Tre { Id = 3, Name = "tre-k", AdminUsername = "tre-k-admin", KeycloakClientId = "tre-k-client", About = "", FormData = "" });
        db.SaveChanges();

        Assert.IsType<OkObjectResult>(await Tes(db).CreateTaskAsync(PerHospitalStudy((name, "ds-k"), ("tre-a", "ds-a")), default));
        Assert.Equal("/data/ds-k", PartOf(db, "tre-k").Executors![0].Command[2]);
    }

    [Fact]
    public async Task A_one_hospital_study_with_its_own_dataset_is_accepted()
    {
        using var db = NewDb();
        var task = PerHospitalStudy(("tre-a", "ds-a"));

        Assert.IsType<OkObjectResult>(await Tes(db).CreateTaskAsync(task, default));
        Assert.Equal("/data/ds-a", PartOf(db, "tre-a").Executors![0].Command[2]);
    }

    // A study runs only on what its permit covers: each hospital (NIF, any case) and that hospital's dataset. A permit with no
    // list isn't a federated study's permit. Nothing is stored or sent when it doesn't cover the study. The message repeats
    // nothing submitted (DAAMS knows its permit and study); Submission's log names the hospital and dataset.
    [Theory]
    [InlineData(false, null, "the data permit is not for a federated study")]
    [InlineData(false, "tre-a=ds-a", "the data permit does not cover one of the study's hospitals")]
    [InlineData(false, "tre-a=ds-a;tre-b=ds-x", "the data permit does not cover the dataset of one of the study's hospitals")]
    [InlineData(false, "", "the data permit does not cover one of the study's hospitals")]
    [InlineData(false, "TRE-A=DS-A;tre-b=ds-b,ds-z;tre-c=ds-c", null)]
    [InlineData(true, "tre-a=cohort_2024;tre-b=ds-b", "the data permit does not cover the dataset of one of the study's hospitals")]
    public async Task A_study_its_permit_does_not_cover_is_refused(bool sharedDataset, string? coverage, string? message)
    {
        using var db = NewDb();
        var permits = new FakeDaamsPermits
        {
            Hospitals = coverage?.Split(';', StringSplitOptions.RemoveEmptyEntries)
                .Select(h => new DaamsPermitHospital(h.Split('=')[0], h.Split('=')[1].Split(',')))
                .ToList()
        };
        var study = sharedDataset ? Study("study-1") : PerHospitalStudy(("tre-a", "ds-a"), ("tre-b", "ds-b"));

        var result = await Tes(db, permits).CreateTaskAsync(study, default);

        if (message is null)
        {
            Assert.IsType<OkObjectResult>(result);
            return;
        }
        AssertError(result, 400, "permit_mismatch");
        Assert.Equal(message, ((FederatedApiError)((ObjectResult)result).Value!).ErrorMessage);
        Assert.Empty(db.FederatedStudyVersions);
    }

    [Fact]
    public async Task A_shared_dataset_study_is_unchanged()
    {
        using var db = NewDb();
        await Submit(db);

        foreach (var tre in new[] { "tre-a", "tre-b" })
        {
            Assert.Equal("/data/cohort_2024", PartOf(db, tre).Executors![0].Command[2]);
            Assert.Equal("cohort_2024", db.FederatedTasks.Single(t => t.TreName == tre).Dataset);
        }
    }

    // A study version ends at the end of its permit's last day, if that comes before its usual deadline; the hospitals'
    // signatures expire with it.
    private static long SignatureExp(FederatedTask part)
    {
        var jws = JsonConvert.DeserializeObject<TesTask>(part.TesTaskJson)!.Tags![FederatedTesProfile.SignatureTag];
        var payload = jws.Split('.')[1].Replace('-', '+').Replace('_', '/');
        payload = payload.PadRight(payload.Length + (4 - payload.Length % 4) % 4, '=');
        return (long)JObject.Parse(System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(payload)))["exp"]!;
    }

    [Fact]
    public async Task A_permit_ending_before_the_usual_deadline_ends_the_version()
    {
        using var db = NewDb();
        var tomorrow = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(1);
        var permits = new FakeDaamsPermits { EndDate = tomorrow };

        await Tes(db, permits).CreateTaskAsync(Study(), default);

        var v = db.FederatedStudyVersions.Single();
        var end = PermitEnd.EndUtc(tomorrow)!.Value;
        Assert.Equal((end, end), (v.PermitEndsAt, v.DeadlineAt));
        Assert.All(db.FederatedTasks, p => Assert.Equal(new DateTimeOffset(end).ToUnixTimeSeconds(), SignatureExp(p)));
        var metadata = Json(await Tes(db).GetTaskAsync(v.VersionId.ToString(), "BASIC", default))["logs"]![0]!["metadata"]!;
        Assert.Equal(end, ((DateTime)metadata["permit_ends_at"]!).ToUniversalTime());
    }

    [Theory]
    [InlineData(30)]   // ends after the usual 7-day deadline
    [InlineData(null)] // no end date
    public async Task A_permit_ending_later_or_never_keeps_the_usual_deadline(int? daysAhead)
    {
        using var db = NewDb();
        var lastDay = daysAhead is { } d ? DateOnly.FromDateTime(DateTime.UtcNow).AddDays(d) : (DateOnly?)null;
        var permits = new FakeDaamsPermits { EndDate = lastDay };

        await Tes(db, permits).CreateTaskAsync(Study(), default);

        var v = db.FederatedStudyVersions.Single();
        Assert.Equal(v.SubmittedAt.AddMinutes(new FederatedTaskSettings().StudyTimeoutMinutes), v.DeadlineAt);
        Assert.Equal(lastDay is { } day ? PermitEnd.EndUtc(day) : null, v.PermitEndsAt);
    }

    // DAAMS may still call a permit valid when, in Lisbon, its last day is already over (it counts days differently):
    // a study that could never run is refused as expired, and nothing is stored.
    [Fact]
    public async Task A_permit_whose_end_has_passed_is_refused_as_expired()
    {
        using var db = NewDb();
        var permits = new FakeDaamsPermits { EndDate = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-1) };

        AssertError(await Tes(db, permits).CreateTaskAsync(Study(), default), 400, "permit_expired");
        Assert.Empty(db.FederatedStudyVersions);
    }

    // A permit number written by hand in Lake Admin reaches DAAMS as it was typed, and listing by it ignores case.
    [Fact]
    public async Task A_hand_written_permit_number_is_accepted_and_listed()
    {
        using var db = NewDb();
        var permits = new FakeDaamsPermits();

        Assert.IsType<OkObjectResult>(await Tes(db, permits).CreateTaskAsync(Study(permit: "Pedido 12/2026"), default));

        Assert.Equal("Pedido 12/2026", Assert.Single(permits.Lookups));
        var listed = Json(await Tes(db).ListTasks(null, null, null, "MINIMAL", default, null, ["fed.permit_id"], ["pedido 12/2026"]))["tasks"]!;
        Assert.Single(listed);
    }

    [Theory]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("   ")]
    public async Task A_permit_number_that_would_change_the_lookup_is_refused_without_asking_DAAMS(string permit)
    {
        using var db = NewDb();
        var permits = new FakeDaamsPermits();

        AssertError(await Tes(db, permits).CreateTaskAsync(Study(permit: permit), default), 400, "invalid_task");
        Assert.Empty(permits.Lookups);
        Assert.Empty(db.FederatedStudyVersions);
    }

    [Fact]
    public async Task A_repeated_request_returns_its_version_without_a_new_permit_lookup()
    {
        using var db = NewDb();
        var permits = new FakeDaamsPermits { EndDate = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(1) };
        var task = Study();
        task.Tags!["fed.request_id"] = "r1";
        var first = await Tes(db, permits).CreateTaskAsync(task, default);
        permits.EndDate = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(2);

        var again = await Tes(db, permits).CreateTaskAsync(task, default);

        Assert.Equal(((TesCreateTaskResponse)((OkObjectResult)first).Value!).Id, ((TesCreateTaskResponse)((OkObjectResult)again).Value!).Id);
        Assert.Single(permits.Lookups);
        Assert.Single(db.FederatedStudyVersions);
    }

    // Every stop records who stopped the study: a TES cancel by DAAMS's client is the researcher's, by the orchestrator's
    // admin the orchestrator's (a token with both roles is the admin).
    [Theory]
    [InlineData("submitter", "canceled_by_researcher", null)]
    [InlineData("admin", "canceled_by_orchestrator", "orchestrator")] // the admin's username is in the audit only
    [InlineData("both", "canceled_by_orchestrator", "orchestrator")]
    public async Task A_TES_cancel_records_who_stopped_the_study(string caller, string reason, string? stoppedBy)
    {
        using var db = NewDb();
        var user = caller switch { "submitter" => Submitter("sub-a"), "admin" => Admin(), _ => Admin(alsoSubmitter: true) };
        var id = await SubmitAs(db, caller == "submitter" ? Submitter("sub-a") : Admin(), "study-1");

        Assert.IsType<OkObjectResult>(await Tes(db, user: user).CancelTask(id.ToString(), default));

        var v = db.FederatedStudyVersions.AsNoTracking().Single();
        Assert.Equal((FederatedStudyOutcome.Canceled, reason, stoppedBy), (v.Outcome, v.OutcomeReason, v.StoppedBy));
        var metadata = Json(await Tes(db).GetTaskAsync(id.ToString(), "BASIC", default))["logs"]![0]!["metadata"]!;
        Assert.Equal((reason, stoppedBy), ((string?)metadata["outcome_reason"], (string?)metadata["stopped_by"]));
    }

    [Fact]
    public async Task The_admin_can_add_a_version_to_a_submitters_study()
    {
        using var db = NewDb();
        var first = await SubmitAs(db, Submitter("sub-a"), "study-1");
        await Tes(db).CancelTask(first.ToString(), default);

        var second = await SubmitAs(db, Admin(), "study-1");

        // The study stays its submitter's: the admin's version keeps the study's owner, so DAAMS still sees it and can submit again.
        var v = db.FederatedStudyVersions.Single(x => x.VersionId == second);
        Assert.Equal((2, "sub-a"), (v.Version, v.SubmitterId));
        Assert.Equal(second.ToString(), (string)Json(await Tes(db, user: Submitter("sub-a")).GetTaskAsync(second.ToString(), "MINIMAL", default))["id"]!);
        await Tes(db).CancelTask(second.ToString(), default);
        await SubmitAs(db, Submitter("sub-a"), "study-1");
    }

    [Fact]
    public async Task A_new_study_the_admin_submits_is_the_admins()
    {
        using var db = NewDb();
        var id = await SubmitAs(db, Admin(), "admin-study");
        Assert.Equal("admin-sub", db.FederatedStudyVersions.Single(x => x.VersionId == id).SubmitterId);
    }

    // A hospital fetches its work with the standard ListTasks: its own unfinished parts, never another hospital's, never a
    // study version.
    [Fact]
    public async Task A_hospital_lists_only_its_own_pending_parts()
    {
        using var db = NewDb();
        await Submit(db, "study-1");
        await Submit(db, "study-2");
        var mine = db.FederatedTasks.Where(t => t.TreName == "tre-a").Select(t => t.TaskId.ToString()).ToList();

        var list = Json(await Hospital(db, "tre-a").ListTasks(null, null, null, "FULL", default));

        Assert.Equal(mine.Order(), list["tasks"]!.Select(t => (string)t["id"]!).Order());
        Assert.All(list["tasks"]!, t => Assert.Equal("tre-a", (string?)t["tags"]!["fed.sites"]));
        Assert.Null((string?)list["next_page_token"]);
    }

    // A hospital's human admin (role dare-tre-admin, but not the TRE's Agent service account) is neither a hospital Agent nor
    // an orchestrator admin: refused, never the admin view of every study.
    [Fact]
    public async Task A_tre_admin_that_is_not_a_hospital_agent_is_refused()
    {
        using var db = NewDb();
        var version = await Submit(db);
        var human = new TaskServiceApiController(db, IntakeSettings.Default(), new AgentPollDispatch(), new FakeDaamsPermits(), new FakeTaskSigner())
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(
                        [new Claim("azp", "Dare-Control-API"), new Claim("preferred_username", "tre-agent-my-tre"), new Claim(ClaimTypes.Role, "dare-tre-admin")],
                        "test", "preferred_username", ClaimTypes.Role))
                }
            }
        };

        Assert.IsType<ForbidResult>(await human.ListTasks(null, null, null, "FULL", default));
        Assert.IsType<ForbidResult>(await human.GetTaskAsync(version.ToString(), "FULL", default));
    }

    [Theory]
    [InlineData("own part", 200)]
    [InlineData("other hospital's part", 404)]
    [InlineData("version", 404)]
    public async Task A_hospital_reads_only_its_own_parts(string what, int status)
    {
        using var db = NewDb();
        var version = await Submit(db);
        var id = what switch
        {
            "own part" => db.FederatedTasks.Single(t => t.TreName == "tre-a").TaskId.ToString(),
            "other hospital's part" => db.FederatedTasks.Single(t => t.TreName == "tre-b").TaskId.ToString(),
            _ => version.ToString()
        };

        var result = await Hospital(db, "tre-a").GetTaskAsync(id, "BASIC", default);

        if (status == 404) AssertError(result, 404, FederatedTaskErrorCodes.TaskNotFound);
        else Assert.Equal(id, (string?)Json(result)["id"]);
    }

    // TES 1.1 service-info is a GA4GH service-info: id, name, type (org.ga4gh / tes / 1.1.0), organization and version.
    [Fact]
    public void Service_info_describes_the_federated_profile()
    {
        var info = Assert.IsType<TesServiceInfo>(Assert.IsType<ObjectResult>(Tes(NewDb()).GetServiceInfo()).Value);

        Assert.Equal("SPMS federated TES", info.Name);
        Assert.Equal(("org.ga4gh", "tes", "1.1.0"), (info.Type.Group, info.Type.Artifact, info.Type.Version));
        Assert.False(string.IsNullOrEmpty(info.Id));
        Assert.False(string.IsNullOrEmpty(info.Organization.Name));
        Assert.False(string.IsNullOrEmpty(info.Organization.Url));
        Assert.False(string.IsNullOrEmpty(info.Version));
        foreach (var tag in new[] { "fed.sites", "fed.study_id", "fed.code_sha256", "fed.request_id", "fed.permit_id", "fed.requested_by" })
        {
            Assert.Contains(tag, info.Description);
        }
    }

    [Fact]
    public async Task CreateTask_refuses_a_revoked_permit()
    {
        using var db = NewDb();

        var result = await Tes(db, new FakeDaamsPermits(DaamsPermitStatus.Revoked)).CreateTaskAsync(Study(), default);

        AssertError(result, 400, "permit_revoked");
        Assert.Empty(db.FederatedStudyVersions);
    }

    // DAAMS lists every study and version under a permit for its timeline: newest first, so the first version of each study is
    // its current one. The permit and study are read from the stored columns, so a tag key sent with other case still matches,
    // and the permit number matches ignoring case, as DAAMS matches it.
    [Fact]
    public async Task List_by_permit_gives_each_study_and_version_newest_first()
    {
        using var db = NewDb();
        async Task<Guid> SubmitUnder(string study, string permit, string permitKey = "fed.permit_id") =>
            Guid.Parse(Assert.IsType<TesCreateTaskResponse>(Assert.IsType<OkObjectResult>(
                await Tes(db).CreateTaskAsync(Study(study, permit: permit, permitKey: permitKey), default)).Value).Id);
        var first = await SubmitUnder("study-1", "PERMIT-P");
        await Tes(db).CancelTask(first.ToString(), default);
        var second = await SubmitUnder("study-1", "PERMIT-P");
        var other = await SubmitUnder("study-2", "permit-p", permitKey: "Fed.Permit_Id");
        await SubmitUnder("study-3", "PERMIT-Q");

        var tasks = Json(await Tes(db).ListTasks(null, null, null, "BASIC", default, null, ["fed.permit_id"], ["Permit-P"]))["tasks"]!;

        Assert.Equal([other.ToString(), second.ToString(), first.ToString()], tasks.Select(t => (string)t["id"]!));
        Assert.Equal(["study-2", "study-1", "study-1"], tasks.Select(t => (string)t["logs"]![0]!["metadata"]!["study_id"]!));
        Assert.Equal(["1", "2", "1"], tasks.Select(t => (string)t["logs"]![0]!["metadata"]!["version"]!));
        Assert.All(tasks, t => Assert.False(string.IsNullOrEmpty((string?)t["tags"]!["fed.code_sha256"])));
        Assert.All(tasks, t => Assert.NotNull(t["creation_time"]));
        var byStudy = Json(await Tes(db).ListTasks(null, null, null, "MINIMAL", default, null, ["fed.study_id", "fed.permit_id"], ["study-1", "PERMIT-P"]))["tasks"]!;
        Assert.Equal([second.ToString(), first.ToString()], byStudy.Select(t => (string)t["id"]!));
    }

    [Fact]
    public async Task List_filters_by_state_and_tags()
    {
        using var db = NewDb();
        var open = await Submit(db, "study-1");
        var cancelled = await Submit(db, "study-2");
        await Tes(db).CancelTask(cancelled.ToString(), default);

        async Task<string[]> Ids(string? state, string[]? keys, string[]? values) =>
            Json(await Tes(db).ListTasks(null, null, null, "MINIMAL", default, state, keys, values))["tasks"]!.Select(t => (string)t["id"]!).ToArray();

        Assert.Equal([open.ToString()], await Ids("RUNNING", null, null));
        Assert.Equal([cancelled.ToString()], await Ids("CANCELED", null, null));
        Assert.Equal([cancelled.ToString()], await Ids(null, ["fed.study_id"], ["study-2"]));
        Assert.Equal(2, (await Ids(null, ["fed.study_id"], null)).Length);          // key only: any value
        Assert.Empty(await Ids(null, ["fed.study_id", "fed.sites"], ["study-1", "tre-a"]));   // every pair must match
        Assert.Equal(400, Assert.IsAssignableFrom<ObjectResult>(await Tes(db).ListTasks(null, null, null, "MINIMAL", default, "BOGUS")).StatusCode);
    }

    [Fact]
    public async Task Create_refuses_a_task_without_fed_sites()
    {
        using var db = NewDb();
        var task = Study();
        task.Tags!.Remove("fed.sites");

        AssertError(await Tes(db).CreateTaskAsync(task, default), 400, FederatedTaskErrorCodes.InvalidTask);
        Assert.Empty(db.FederatedStudyVersions);
    }

    [Fact]
    public async Task Create_applies_the_shared_intake()
    {
        using var db = NewDb();
        var unknownSite = Study();
        unknownSite.Tags!["fed.sites"] = "tre-a|tre-unknown";

        AssertError(await Tes(db).CreateTaskAsync(unknownSite, default), 400, FederatedTaskErrorCodes.UnknownHospital);
        var id = await Submit(db);

        Assert.Equal(id, db.FederatedStudyVersions.Single().VersionId);
        Assert.Single(db.AuditLogs.Where(a => a.LogType == LogType.FederatedStudySubmitted));
    }

    [Theory]
    [InlineData("version", 200)]
    [InlineData("part", 200)]
    [InlineData("unknown", 404)]
    [InlineData("42", 404)]
    public async Task Get_by_id(string what, int status)
    {
        using var db = NewDb();
        var version = await Submit(db);
        var part = db.FederatedTasks.First(t => t.TreName == "tre-a").TaskId;
        var id = what switch { "version" => version.ToString(), "part" => part.ToString(), "unknown" => Guid.NewGuid().ToString(), _ => what };

        var result = await Tes(db).GetTaskAsync(id, "FULL", default);

        if (status == 404)
        {
            AssertError(result, 404, FederatedTaskErrorCodes.TaskNotFound);
            return;
        }

        var task = Json(result);
        Assert.Equal(id, (string?)task["id"]);
        Assert.Equal(what == "version" ? "study-1" : null, (string?)task["logs"]?[0]?["metadata"]?["study_id"]);
        Assert.Equal(what == "part" ? "queued" : null, (string?)task["logs"]?[0]?["metadata"]?["phase"]);
    }

    // DAAMS is close to the researcher: a released hospital part shows its phase, never its result's hash or location (a small
    // JSON result could be guessed from its hash).
    [Fact]
    public async Task A_released_part_shows_no_result_details()
    {
        using var db = NewDb();
        await Submit(db);
        var part = db.FederatedTasks.First();
        part.MoveTo(FederatedTaskPhase.Running, DateTime.UtcNow);
        part.MoveTo(FederatedTaskPhase.WaitingForOutputApproval, DateTime.UtcNow);
        part.MoveTo(FederatedTaskPhase.Released, DateTime.UtcNow);
        (part.ResultBucket, part.ResultKey, part.ResultSha256) = ("federated-results", "1/x/abc.json", new string('a', 64));
        (part.ResultSignature, part.ResultSignatureKid) = ("jws-carrying-the-hash", "tre-a:1");
        db.SaveChanges();

        var metadata = Json(await Tes(db).GetTaskAsync(part.TaskId.ToString(), "FULL", default))["logs"]![0]!["metadata"]!;

        Assert.Equal("released", (string?)metadata["phase"]);
        // The signature's claims carry the result's hash; the key it was made with is shown.
        Assert.Equal((null, "tre-a:1"), ((string?)metadata["signature"], (string?)metadata["signature_kid"]));
        Assert.Null(metadata["result_sha256"]);
        Assert.Null(metadata["result_key"]);
        Assert.Null(metadata["result_bucket"]);
    }

    // What DAAMS reads (docs/federated-tasks.md, "What DAAMS reads"): changing a key breaks DAAMS, so it breaks this test first.
    [Theory]
    [InlineData("version", "study_id version version_state deadline_at hospital.tre-a.task_id hospital.tre-a.phase hospital.tre-b.task_id hospital.tre-b.phase")]
    [InlineData("queued", "phase round queued_at")]
    [InlineData("released", "phase round queued_at running_at waiting_for_output_approval_at released_at")]
    [InlineData("rejected", "phase round queued_at running_at waiting_for_output_approval_at rejected_at_output_approval_at error_code error_message")]
    public async Task The_metadata_DAAMS_reads_is_frozen(string what, string keys)
    {
        using var db = NewDb();
        var version = await Submit(db);
        var part = db.FederatedTasks.Single(t => t.TreName == "tre-a");
        if (what is "released" or "rejected")
        {
            part.MoveTo(FederatedTaskPhase.Running, DateTime.UtcNow);
            part.MoveTo(FederatedTaskPhase.WaitingForOutputApproval, DateTime.UtcNow);
        }
        if (what == "released") part.MoveTo(FederatedTaskPhase.Released, DateTime.UtcNow);
        if (what == "rejected") part.Reject(FederatedTaskPhase.RejectedAtOutputApproval, DateTime.UtcNow, "rejected_by_reviewer", "small cells");
        db.SaveChanges();

        var id = what == "version" ? version.ToString() : part.TaskId.ToString();
        var task = Json(await Tes(db).GetTaskAsync(id, "FULL", default));

        Assert.Equal(keys.Split(' ').Order(), ((JObject)task["logs"]![0]!["metadata"]!).Properties().Select(p => p.Name).Order());
        foreach (var tag in new[] { "fed.study_id", "fed.permit_id", "fed.requested_by" })
        {
            Assert.False(string.IsNullOrEmpty((string?)task["tags"]![tag]), tag);
        }
    }

    // A stored result's notes, for DAAMS to show next to it: the duplicates note when it was pooled from several hospitals.
    [Theory]
    [InlineData("tre-a|tre-b", "duplicates_possible")]
    [InlineData("tre-a", null)]
    public async Task A_stored_result_names_its_notes_for_DAAMS(string sites, string? notes)
    {
        using var db = NewDb();
        var id = await Submit(db);
        var version = db.FederatedStudyVersions.Single(v => v.VersionId == id);
        version.Sites = sites;
        version.PooledResultSha256 = new string('a', 64);
        db.SaveChanges();

        var metadata = (JObject)Json(await Tes(db).GetTaskAsync(id.ToString(), "BASIC", default))["logs"]![0]!["metadata"]!;

        Assert.Equal(notes, (string?)metadata["result_notes"]);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("MINIMAL")]
    [InlineData("BASIC")]
    [InlineData("FULL")]
    [InlineData("bogus")]
    public async Task Views(string? view)
    {
        using var db = NewDb();
        var id = (await Submit(db)).ToString();

        var result = await Tes(db).GetTaskAsync(id, view!, default);

        if (view == "bogus")
        {
            Assert.Equal(400, Assert.IsAssignableFrom<ObjectResult>(result).StatusCode);
            return;
        }

        var task = Json(result);
        if (view is null or "MINIMAL")
        {
            Assert.Equal(["id", "state"], task.Properties().Select(p => p.Name).Order());
            return;
        }

        var code = (string?)task["inputs"]![0]!["content"];
        Assert.Equal(view == "FULL" ? Code : null, code);
    }

    [Fact]
    public async Task List_newest_first_with_paging()
    {
        using var db = NewDb();
        var oldest = await Submit(db, "study-1", "alpha one");
        var middle = await Submit(db, "study-2", "alpha two");
        var newest = await Submit(db, "study-3", "beta");
        // The in-memory clock can tie: make the order explicit.
        var at = DateTime.UtcNow;
        foreach (var (id, minutes) in new[] { (oldest, -3), (middle, -2), (newest, -1) })
        {
            db.FederatedStudyVersions.Single(v => v.VersionId == id).SubmittedAt = at.AddMinutes(minutes);
        }

        db.SaveChanges();

        var first = Json(await Tes(db).ListTasks(null!, 2, null!, "MINIMAL", default));
        Assert.Equal([newest.ToString(), middle.ToString()], first["tasks"]!.Select(t => (string)t["id"]!));
        var token = (string)first["next_page_token"]!;
        var second = Json(await Tes(db).ListTasks(null!, 2, token, "MINIMAL", default));
        Assert.Equal([oldest.ToString()], second["tasks"]!.Select(t => (string)t["id"]!));
        Assert.Null((string?)second["next_page_token"]);

        var alpha = Json(await Tes(db).ListTasks("alpha", null, null!, "MINIMAL", default));
        Assert.Equal([middle.ToString(), oldest.ToString()], alpha["tasks"]!.Select(t => (string)t["id"]!));
    }

    [Theory]
    [InlineData("open", 200)]
    [InlineData("finished", 409)]
    [InlineData("part", 400)]
    [InlineData("unknown", 404)]
    public async Task Cancel(string what, int status)
    {
        using var db = NewDb();
        var version = await Submit(db);
        var part = db.FederatedTasks.First().TaskId;
        if (what == "finished")
        {
            var v = db.FederatedStudyVersions.Single();
            v.Outcome = FederatedStudyOutcome.Aggregated;
            db.SaveChanges();
        }

        var id = what switch { "part" => part.ToString(), "unknown" => Guid.NewGuid().ToString(), _ => version.ToString() };
        var result = await Tes(db).CancelTask(id, default);

        Assert.Equal(status, Assert.IsAssignableFrom<ObjectResult>(result).StatusCode);
        var stored = db.FederatedStudyVersions.Include(v => v.Parts).Single();
        switch (what)
        {
            case "open":
                Assert.IsType<TesCancelTaskResponse>(((ObjectResult)result).Value);
                Assert.Equal(FederatedStudyOutcome.Canceled, stored.Outcome);
                Assert.All(stored.Parts, p => Assert.Equal(FederatedTaskPhase.Canceled, p.Phase));
                break;
            case "finished":
                AssertError(result, 409, FederatedTaskErrorCodes.TaskAlreadyFinished);
                break;
            case "part":
                AssertError(result, 400, FederatedTaskErrorCodes.InvalidTask);
                Assert.Contains(version.ToString(), ((FederatedApiError)((ObjectResult)result).Value!).ErrorMessage);
                Assert.Null(stored.Outcome);
                break;
            default:
                AssertError(result, 404, FederatedTaskErrorCodes.TaskNotFound);
                break;
        }
    }
}
