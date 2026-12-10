using System.Reflection;
using System.Security.Claims;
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

namespace Submission.Api.Tests;

/// <summary>
/// DAAMS halts a study through Lake Admin: as its administrator, with a name and a reason, or because the study's permit was
/// revoked. Either way the study stops as a cancel does, and the stop says who and why.
/// </summary>
public class FederatedHaltTests
{
    private const string Code = "def site_analysis(df):\n    return {'n': len(df)}\n\n\ndef aggregate(results):\n    return {'n': sum(r['n'] for r in results)}\n";
    private readonly ApplicationDbContext _db;

    public FederatedHaltTests()
    {
        _db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        foreach (var (id, name) in new[] { (1, "tre-a"), (2, "tre-b") })
            _db.Tres.Add(new Tre { Id = id, Name = name, AdminUsername = name + "-admin", KeycloakClientId = name + "-client", About = "", FormData = "" });
        _db.SaveChanges();
    }

    private static ClaimsPrincipal Caller(params Claim[] claims) => new(new ClaimsIdentity(claims, "test", "preferred_username", ClaimTypes.Role));
    private static ClaimsPrincipal Daams(string sub = "sub-a") =>
        Caller(new Claim("sub", sub), new Claim("preferred_username", "service-account-daams"), new Claim(ClaimTypes.Role, "dare-federated-submitter"));
    private static ClaimsPrincipal Admin() =>
        Caller(new Claim("sub", "admin-sub"), new Claim("preferred_username", "control-admin"), new Claim(ClaimTypes.Role, "dare-control-admin"));

    private FederatedTaskController Studies(ClaimsPrincipal user) =>
        new(_db, new FakeResultStore(), IntakeSettings.Default(), new AgentPollDispatch(), new FakeDaamsPermits(), new FakeTaskSigner())
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = user } }
        };

    private async Task<Guid> Submit(ClaimsPrincipal? user = null)
    {
        var task = FederatedTesProfile.BuildCodeTask("cohort_2024", Code, $"study-{Guid.NewGuid():N}", "tre-a|tre-b");
        FakeDaamsPermits.WithPermit(task);
        var tes = new TaskServiceApiController(_db, IntakeSettings.Default(), new AgentPollDispatch(), new FakeDaamsPermits(), new FakeTaskSigner())
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = user ?? Daams() } }
        };
        var created = Assert.IsType<OkObjectResult>(await tes.CreateTaskAsync(task, default));
        return Guid.Parse(((TesCreateTaskResponse)created.Value!).Id!);
    }

    private FederatedStudyVersion Stored(Guid id) => _db.FederatedStudyVersions.AsNoTracking().Include(v => v.Parts).Single(v => v.VersionId == id);

    private static void AssertError(IActionResult result, int status, string code)
    {
        var obj = Assert.IsAssignableFrom<ObjectResult>(result);
        Assert.Equal((status, code), (obj.StatusCode, Assert.IsType<FederatedApiError>(obj.Value).ErrorCode));
    }

    [Fact]
    public void The_halt_is_for_DAAMS_and_the_orchestrator_admin()
    {
        Assert.Equal("dare-control-admin,dare-federated-submitter",
            typeof(FederatedTaskController).GetMethod(nameof(FederatedTaskController.Halt))!.GetCustomAttribute<AuthorizeAttribute>()!.Roles);
    }

    [Fact]
    public async Task An_administrator_halt_stops_the_study_with_the_name_and_reason()
    {
        var id = await Submit();

        var result = await Studies(Daams()).Halt(id.ToString(), new FederatedHaltRequest { Type = "administrator", Administrator = "Ana Admin", Reason = "Misuse:\nexported data" });

        Assert.IsType<OkObjectResult>(result);
        var v = Stored(id);
        Assert.Equal((FederatedStudyOutcome.Canceled, "halted_by_administrator", "Ana Admin", "Misuse:\nexported data"),
            (v.Outcome, v.OutcomeReason, v.StoppedBy, v.StopReason));
        Assert.All(v.Parts, p => Assert.Equal(FederatedTaskPhase.Canceled, p.Phase));
        var view = FederatedStudyVersions.ToAudit(_db.FederatedStudyVersions.Include(x => x.Parts).ThenInclude(p => p.PhaseChanges).Single(x => x.VersionId == id));
        Assert.Equal(("Ana Admin", "Misuse:\nexported data"), (view.StoppedBy, view.StopReason));
        var audit = Assert.Single(_db.AuditLogs, a => a.LogType == LogType.FederatedStudyHalted);
        Assert.Contains("Ana Admin", audit.HistoricFormData);
        Assert.Contains("halted_by_administrator", audit.HistoricFormData);
    }

    [Theory]
    [InlineData("daams")]
    [InlineData("admin")]
    public async Task A_permit_revoked_halt_stops_the_study(string caller)
    {
        var id = await Submit();

        Assert.IsType<OkObjectResult>(await Studies(caller == "admin" ? Admin() : Daams())
            .Halt(id.ToString(), new FederatedHaltRequest { Type = "permit_revoked", Administrator = "ignored", Reason = "ignored" }));

        var v = Stored(id);
        Assert.Equal(("permit_revoked", (string?)null, (string?)null), (v.OutcomeReason, v.StoppedBy, v.StopReason));
    }

    public static TheoryData<FederatedHaltRequest?> Refused => new()
    {
        null,
        new FederatedHaltRequest { Type = "suspend" },
        new FederatedHaltRequest { Type = null },
        new FederatedHaltRequest { Type = "administrator", Reason = "misuse" },
        new FederatedHaltRequest { Type = "administrator", Administrator = "Ana" },
        new FederatedHaltRequest { Type = "administrator", Administrator = "Ana", Reason = "   " },
        new FederatedHaltRequest { Type = "administrator", Administrator = new string('a', 257), Reason = "misuse" },
        new FederatedHaltRequest { Type = "administrator", Administrator = "Ana", Reason = new string('r', 2001) },
        new FederatedHaltRequest { Type = "administrator", Administrator = "Ana", Reason = "mis\tuse" },
        new FederatedHaltRequest { Type = "administrator", Administrator = "A\nna", Reason = "misuse" },
        // The same characters as for permit numbers: nothing invisible, direction-changing or broken, and no space around a name.
        new FederatedHaltRequest { Type = "administrator", Administrator = "Ana\u202Enimda", Reason = "misuse" },
        new FederatedHaltRequest { Type = "administrator", Administrator = "Ana\u200B", Reason = "misuse" },
        new FederatedHaltRequest { Type = "administrator", Administrator = "Ana", Reason = "mis\u2028use" },
        new FederatedHaltRequest { Type = "administrator", Administrator = "Ana", Reason = "mis" + (char)0xD800 + "use" },
        new FederatedHaltRequest { Type = "administrator", Administrator = " Ana", Reason = "misuse" }
    };

    [Theory]
    [MemberData(nameof(Refused))]
    public async Task A_halt_that_breaks_the_rules_is_refused_and_changes_nothing(FederatedHaltRequest? body)
    {
        var id = await Submit();

        AssertError(await Studies(Daams()).Halt(id.ToString(), body), 400, "invalid_task");
        Assert.Null(Stored(id).Outcome);
    }

    [Fact]
    public async Task Another_submitters_study_is_not_found()
    {
        var id = await Submit(Daams("sub-a"));

        AssertError(await Studies(Daams("sub-b")).Halt(id.ToString(), new FederatedHaltRequest { Type = "permit_revoked" }), 404, "study_not_found");
        Assert.Null(Stored(id).Outcome);
    }

    [Fact]
    public async Task A_repeated_halt_changes_nothing()
    {
        var id = await Submit();
        await Studies(Daams()).Halt(id.ToString(), new FederatedHaltRequest { Type = "permit_revoked" });

        Assert.IsType<OkObjectResult>(await Studies(Daams()).Halt(id.ToString(), new FederatedHaltRequest { Type = "administrator", Administrator = "Ana", Reason = "x" }));

        Assert.Equal("permit_revoked", Stored(id).OutcomeReason);
        Assert.Single(_db.AuditLogs, a => a.LogType == LogType.FederatedStudyHalted);
    }

    [Fact]
    public async Task A_study_its_permit_already_stopped_is_left_as_it_is()
    {
        var id = await Submit();
        var v = _db.FederatedStudyVersions.Include(x => x.Parts).Single(x => x.VersionId == id);
        FederatedStudyVersions.RequestCancel(v, DateTime.UtcNow, new FederatedStop(FederatedStudyOutcomeReasons.PermitEnded, "ended"), FederatedActor.Orchestrator);
        _db.SaveChanges();

        Assert.IsType<OkObjectResult>(await Studies(Daams()).Halt(id.ToString(), new FederatedHaltRequest { Type = "permit_revoked" }));

        Assert.Equal("permit_ended", Stored(id).OutcomeReason);
        Assert.DoesNotContain(_db.AuditLogs, a => a.LogType == LogType.FederatedStudyHalted);
    }

    /// <summary>Every hospital released, but nothing is pooled yet: a revoked permit still stops it, and nothing is pooled.</summary>
    [Fact]
    public async Task A_study_waiting_to_be_pooled_is_stopped()
    {
        var id = await Submit();
        var v = _db.FederatedStudyVersions.Single(x => x.VersionId == id);
        (v.Outcome, v.OutcomeReason, v.OutcomeAt, v.ReadyAt) = (FederatedStudyOutcome.ReadyForAggregation, "all_final", DateTime.UtcNow, DateTime.UtcNow);
        _db.SaveChanges();

        Assert.IsType<OkObjectResult>(await Studies(Daams()).Halt(id.ToString(), new FederatedHaltRequest { Type = "permit_revoked" }));

        var stored = Stored(id);
        Assert.Equal((FederatedStudyOutcome.Canceled, "permit_revoked"), (stored.Outcome, stored.OutcomeReason));
    }

    [Fact]
    public async Task A_study_that_ended_otherwise_cant_be_halted()
    {
        var id = await Submit();
        var v = _db.FederatedStudyVersions.Single(x => x.VersionId == id);
        (v.Outcome, v.OutcomeAt) = (FederatedStudyOutcome.Aggregated, DateTime.UtcNow);
        _db.SaveChanges();

        AssertError(await Studies(Daams()).Halt(id.ToString(), new FederatedHaltRequest { Type = "permit_revoked" }), 409, "task_already_finished");
    }
}
