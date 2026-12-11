using System.Text.Json.Nodes;
using Xunit;

namespace Federated.IntegrationTests;

/// <summary>
/// The standard GA4GH TES routes for federated studies, called as DAAMS calls them: submit, follow and cancel a
/// study version; refusals store nothing; a repeated fed.request_id gives the same study; no anonymous access.
/// </summary>
[Collection(StackCollection.Name)]
public class TesApiTests
{
    private readonly StackFixture stack;

    public TesApiTests(StackFixture stack) => this.stack = stack;

    [SkippableFact]
    public async Task A_study_is_submitted_followed_and_cancelled_through_TES()
    {
        stack.EnsureReady();

        var (created, body) = await stack.Submission.TesAsync(HttpMethod.Post, "/v1/tasks", SubmissionClient.CodeTask("cohort_2024", Code.CountRows));
        Assert.Equal(200, created);
        var id = body!["id"]!.GetValue<string>();

        var (got, task) = await stack.Submission.TesAsync(HttpMethod.Get, $"/v1/tasks/{id}?view=BASIC");
        Assert.Equal(200, got);
        Assert.Equal("RUNNING", task!["state"]!.GetValue<string>());
        var metadata = task["logs"]![0]!["metadata"]!;
        Assert.NotNull(metadata[$"hospital.{StackSettings.Tre}.task_id"]);
        Assert.NotNull(metadata[$"hospital.{StackSettings.OtherTre}.task_id"]);
        Assert.Null(task["inputs"]![0]!["content"]);   // BASIC leaves the code out

        var (cancelled, _) = await stack.Submission.TesAsync(HttpMethod.Post, $"/v1/tasks/{id}:cancel");
        Assert.Equal(200, cancelled);
        var (_, after) = await stack.Submission.TesAsync(HttpMethod.Get, $"/v1/tasks/{id}");
        Assert.Contains(after!["state"]!.GetValue<string>(), new[] { "CANCELING", "CANCELED" });
    }

    [SkippableFact]
    public async Task An_unapproved_image_is_refused_and_nothing_stored()
    {
        stack.EnsureReady();
        var (_, before) = await stack.Submission.TesAsync(HttpMethod.Get, "/v1/tasks?view=MINIMAL&page_size=2047");

        var (status, error) = await stack.Submission.TesAsync(HttpMethod.Post, "/v1/tasks",
            SubmissionClient.CodeTask("cohort_2024", Code.CountRows, image: "python:3.12"));

        Assert.Equal((400, "image_not_approved"), (status, error!["error_code"]!.GetValue<string>()));
        var (_, after) = await stack.Submission.TesAsync(HttpMethod.Get, "/v1/tasks?view=MINIMAL&page_size=2047");
        Assert.Equal(before!["tasks"]!.AsArray().Count, after!["tasks"]!.AsArray().Count);
    }

    [SkippableFact]
    public async Task A_repeated_request_id_gives_the_same_study()
    {
        stack.EnsureReady();
        var task = SubmissionClient.CodeTask("cohort_2024", Code.CountRows);
        task["tags"]!["fed.request_id"] = $"daams-{Guid.NewGuid():N}";

        var (_, first) = await stack.Submission.TesAsync(HttpMethod.Post, "/v1/tasks", task);
        var (status, again) = await stack.Submission.TesAsync(HttpMethod.Post, "/v1/tasks", JsonNode.Parse(task.ToJsonString())!.AsObject());

        Assert.Equal(200, status);
        Assert.Equal(first!["id"]!.GetValue<string>(), again!["id"]!.GetValue<string>());
        await stack.Submission.TesAsync(HttpMethod.Post, $"/v1/tasks/{first["id"]!.GetValue<string>()}:cancel");
    }

    /// <summary>DAAMS's timeline: a study's versions under its permit, read from Postgres, newest first.</summary>
    [SkippableFact]
    public async Task Versions_are_listed_by_permit_and_study()
    {
        stack.EnsureReady();
        var studyId = $"study-{Guid.NewGuid():N}";
        var task = SubmissionClient.CodeTask("cohort_2024", Code.CountRows, studyId: studyId);
        var (_, v1) = await stack.Submission.TesAsync(HttpMethod.Post, "/v1/tasks", task);
        var first = v1!["id"]!.GetValue<string>();
        await stack.Submission.TesAsync(HttpMethod.Post, $"/v1/tasks/{first}:cancel");
        var (_, v2) = await stack.Submission.TesAsync(HttpMethod.Post, "/v1/tasks", JsonNode.Parse(task.ToJsonString())!.AsObject());
        var second = v2!["id"]!.GetValue<string>();

        var (status, listed) = await stack.Submission.TesAsync(HttpMethod.Get,
            $"/v1/tasks?view=BASIC&tag_key=fed.permit_id&tag_value={StackSettings.ActivePermit}&tag_key=fed.study_id&tag_value={studyId}");
        await stack.Submission.TesAsync(HttpMethod.Post, $"/v1/tasks/{second}:cancel");

        Assert.Equal(200, status);
        var tasks = listed!["tasks"]!.AsArray();
        Assert.Equal([second, first], tasks.Select(t => t!["id"]!.GetValue<string>()));
        Assert.Equal(["2", "1"], tasks.Select(t => t!["logs"]![0]!["metadata"]!["version"]!.GetValue<string>()));
    }

    [SkippableFact]
    public async Task Anonymous_callers_are_refused()
    {
        stack.EnsureReady();

        var (status, _) = await stack.Submission.TesAsync(HttpMethod.Get, "/v1/tasks", anonymous: true);

        Assert.Equal(401, status);
    }

    /// <summary>
    /// A hospital's human admin (role tre-admin, not the TRE's Agent service account) gets neither a hospital's view nor
    /// the orchestrator admin's view of every study.
    /// </summary>
    [SkippableFact]
    public async Task A_hospitals_human_admin_cannot_read_studies()
    {
        stack.EnsureReady();

        Assert.Equal(403, await stack.Submission.TesStatusAsAsync("tre-admin-my-tre", "TreAgent1!", "/v1/tasks?view=FULL"));
    }

    /// <summary>
    /// DAAMS with its own client and the submitter role, no admin rights: it submits a study for my-tre, follows it to its result
    /// and fetches it, but can't read the hospital's own result or the audit. A dataset of 12 people, so the n minimum passes.
    /// </summary>
    [SkippableFact]
    public async Task Daams_submits_follows_and_fetches_its_single_hospital_result()
    {
        stack.EnsureReady();
        var dataset = $"daams_{Guid.NewGuid():N}";
        await stack.CoverAsync(StackSettings.Tre, dataset);
        try
        {
            await stack.Storage.PutDatasetFileAsync(dataset, "cohort.csv",
                "age,sex\n" + string.Concat(Enumerable.Range(0, 12).Select(i => $"{30 + i},{(i % 2 == 0 ? "F" : "M")}\n")));
            await stack.Storage.PutDatasetFileAsync(dataset, "schema.json",
                """{"columns": [{"name": "age", "type": "integer"}, {"name": "sex", "type": "string"}]}""");

            var (created, body) = await stack.Daams.TesAsync(HttpMethod.Post, "/v1/tasks",
                SubmissionClient.CodeTask(dataset, Code.NoAggregate, sites: StackSettings.Tre));
            Assert.Equal(200, created);
            var versionId = body!["id"]!.GetValue<string>();
            var (_, followed) = await stack.Daams.TesAsync(HttpMethod.Get, $"/v1/tasks/{versionId}?view=BASIC");
            var partId = followed!["logs"]![0]!["metadata"]![$"hospital.{StackSettings.Tre}.task_id"]!.GetValue<string>();

            Assert.Equal("waiting_for_output_approval", (await Await.UntilSettledAsync(stack, partId, Await.PhaseWait)).Phase);
            await stack.Egress.DecideAsync(partId, approve: true, reason: null);
            Assert.Equal("result_ready", (await Await.UntilStudyAsync(stack, versionId, s => s.Outcome is "result_ready" or "failed", TimeSpan.FromMinutes(6))).Outcome);

            var (_, ended) = await stack.Daams.TesAsync(HttpMethod.Get, $"/v1/tasks/{versionId}?view=BASIC");
            var metadata = ended!["logs"]![0]!["metadata"]!;
            Assert.Equal("result_ready", metadata["outcome"]!.GetValue<string>());
            Assert.Equal("12", metadata[$"hospital.{StackSettings.Tre}.n"]!.GetValue<string>()); // for the research environment's reviewer: 12 people, at or above the minimum
            var (status, bytes) = await stack.Daams.GetStudyResultAsync(versionId);
            Assert.Equal(200, status);
            Assert.Equal(metadata["result_sha256"]!.GetValue<string>(), SubmissionClient.CodeSha256Bytes(bytes!));

            using var hospitalResult = await stack.Daams.SendAsync(HttpMethod.Get, $"/api/FederatedTask/GetTaskResult?id={partId}");
            Assert.Equal(403, (int)hospitalResult.StatusCode);
            using var audit = await stack.Daams.SendAsync(HttpMethod.Get, $"/api/FederatedTask/GetStudyAudit?id={versionId}");
            Assert.Equal(403, (int)audit.StatusCode);
        }
        finally
        {
            await stack.Storage.DeleteDatasetAsync(dataset);
        }
    }

    /// <summary>Two submitters on one orchestrator: each sees and cancels only its own studies; the other's are not found.</summary>
    [SkippableFact]
    public async Task Two_submitters_see_only_their_own_studies()
    {
        stack.EnsureReady();
        var (_, a) = await stack.Daams.TesAsync(HttpMethod.Post, "/v1/tasks", SubmissionClient.CodeTask("cohort_2024", Code.CountRows));
        var (_, b) = await stack.DaamsB.TesAsync(HttpMethod.Post, "/v1/tasks", SubmissionClient.CodeTask("cohort_2024", Code.CountRows));
        var mine = a!["id"]!.GetValue<string>();
        var theirs = b!["id"]!.GetValue<string>();
        try
        {
            var (_, listed) = await stack.Daams.TesAsync(HttpMethod.Get, $"/v1/tasks?tag_key=fed.permit_id&tag_value={StackSettings.ActivePermit}&page_size=2000");
            var ids = listed!["tasks"]!.AsArray().Select(t => t!["id"]!.GetValue<string>()).ToList();
            Assert.Contains(mine, ids);
            Assert.DoesNotContain(theirs, ids);

            var (got, error) = await stack.Daams.TesAsync(HttpMethod.Get, $"/v1/tasks/{theirs}");
            Assert.Equal((404, "task_not_found"), (got, error!["error_code"]!.GetValue<string>()));
            var (cancelled, _) = await stack.Daams.TesAsync(HttpMethod.Post, $"/v1/tasks/{theirs}:cancel");
            Assert.Equal(404, cancelled);
            var (_, still) = await stack.DaamsB.TesAsync(HttpMethod.Get, $"/v1/tasks/{theirs}");
            Assert.Equal("RUNNING", still!["state"]!.GetValue<string>());
        }
        finally
        {
            await stack.Daams.TesAsync(HttpMethod.Post, $"/v1/tasks/{mine}:cancel");
            await stack.DaamsB.TesAsync(HttpMethod.Post, $"/v1/tasks/{theirs}:cancel");
        }
    }

    /// <summary>
    /// A permit number written by hand in Lake Admin, with a space and a slash ("Pedido Dev 1/2026" in the fake DAAMS): the
    /// orchestrator sends it to DAAMS as one path segment (the slash as %2F) and accepts the study.
    /// </summary>
    [SkippableFact]
    public async Task A_hand_written_permit_number_is_checked_with_DAAMS()
    {
        stack.EnsureReady();
        var task = SubmissionClient.CodeTask("cohort_2024", Code.CountRows);
        task["tags"]!["fed.permit_id"] = "Pedido Dev 1/2026";

        var (created, body) = await stack.Daams.TesAsync(HttpMethod.Post, "/v1/tasks", task);

        Assert.Equal(200, created);
        await stack.Daams.TesAsync(HttpMethod.Post, $"/v1/tasks/{body!["id"]!.GetValue<string>()}:cancel");
    }

    /// <summary>
    /// DAAMS stops studies three ways, and each says who and why on TES: the researcher cancels through TES; DAAMS's
    /// administrator halts with a name and a reason; Lake Admin halts when the permit is revoked.
    /// </summary>
    [SkippableFact]
    public async Task Each_stop_says_who_stopped_the_study()
    {
        stack.EnsureReady();
        async Task<string> Submit()
        {
            var (created, body) = await stack.Daams.TesAsync(HttpMethod.Post, "/v1/tasks", SubmissionClient.CodeTask("cohort_2024", Code.CountRows));
            Assert.Equal(200, created);
            return body!["id"]!.GetValue<string>();
        }
        async Task<JsonNode> Metadata(string id) =>
            (await stack.Daams.TesAsync(HttpMethod.Get, $"/v1/tasks/{id}?view=BASIC")).Body!["logs"]![0]!["metadata"]!;
        async Task<int> Halt(string id, JsonObject body)
        {
            using var response = await stack.Daams.SendAsync(HttpMethod.Post, $"/api/FederatedTask/Halt?id={id}",
                new StringContent(body.ToJsonString(), System.Text.Encoding.UTF8, "application/json"));
            return (int)response.StatusCode;
        }

        var cancelled = await Submit();
        Assert.Equal(200, (await stack.Daams.TesAsync(HttpMethod.Post, $"/v1/tasks/{cancelled}:cancel")).Status);
        Assert.Equal("canceled_by_researcher", (await Metadata(cancelled))["outcome_reason"]!.GetValue<string>());

        var halted = await Submit();
        Assert.Equal(200, await Halt(halted, new JsonObject { ["type"] = "administrator", ["administrator"] = "Ana Admin", ["reason"] = "Misuse of the data" }));
        var metadata = await Metadata(halted);
        Assert.Equal(("halted_by_administrator", "Ana Admin", "Misuse of the data"),
            (metadata["outcome_reason"]!.GetValue<string>(), metadata["stopped_by"]!.GetValue<string>(), metadata["stop_reason"]!.GetValue<string>()));

        var revoked = await Submit();
        Assert.Equal(200, await Halt(revoked, new JsonObject { ["type"] = "permit_revoked" }));
        Assert.Equal("permit_revoked", (await Metadata(revoked))["outcome_reason"]!.GetValue<string>());
    }
}
