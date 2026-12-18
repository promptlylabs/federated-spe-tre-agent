using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace Federated.IntegrationTests;

/// <summary>
/// Pooling a study's results. my-tre's Agent runs and its reviewer approves; the test stands in for
/// other-tre's Agent and releases a chosen result; then the sweep marks the version ready and the aggregator runs the
/// researcher's aggregate(). The no-network case runs as an Agent Docker test: the hospitals' code scan refuses socket.
/// </summary>
[Collection(StackCollection.Name)]
public class AggregationTests
{
    /// <summary>The sweep (15 s), an aggregator poll (1 min) and a run, which is slow under emulation on Apple silicon.</summary>
    private static readonly TimeSpan PoolWait = TimeSpan.FromMinutes(6);

    private readonly StackFixture stack;

    public AggregationTests(StackFixture stack) => this.stack = stack;

    /// <summary>
    /// Enqueues the code for both hospitals, releases other-tre's <paramref name="otherValue"/> (and ACRO evidence) and my-tre's own
    /// result, and waits for the outcome. other-tre's n keeps the pooled n at 10 or more unless a test wants it below.
    /// </summary>
    private async Task<(EnqueueOutcome Version, StudyView Ended)> PoolAsync(string code, JsonObject otherValue, JsonObject? otherAcro = null)
    {
        var studyId = $"study-{Guid.NewGuid():N}";
        var version = await stack.Submission.EnqueueCodeAsync("cohort_2024", code, sites: StackSettings.BothHospitals, studyId: studyId);
        Assert.Equal(200, version.Status);
        var otherTaskId = (await stack.Submission.GetStudyVersionAsync(version.VersionId!)).Hospitals.Single(h => h.Tre == StackSettings.OtherTre).TaskId;
        await stack.OtherTre.ReleaseAsync(otherTaskId, studyId, otherValue, otherAcro);

        var waiting = await Await.UntilSettledAsync(stack, version.Id!, Await.PhaseWait);
        Assert.Equal("waiting_for_output_approval", waiting.Phase);
        await stack.Egress.DecideAsync(version.Id!, approve: true, reason: null);
        var released = await Await.UntilAsync(stack, version.Id!, t => t.Phase != "waiting_for_output_approval", Await.PhaseWait);
        Assert.Equal("released", released.Phase);

        var ended = await Await.UntilStudyAsync(stack, version.VersionId!, s => s.Outcome is "result_ready" or "failed", PoolWait);
        return (version, ended);
    }

    [SkippableFact]
    public async Task Two_hospitals_are_pooled()
    {
        stack.EnsureReady();

        var (version, ended) = await PoolAsync(Code.MeanAge, new JsonObject { ["n"] = 20, ["mean_age"] = 30.0 });

        Assert.Equal("result_ready", ended.Outcome);
        // my-tre's result leaves the hospital encrypted to the aggregator: GetTaskResult serves only those bytes, not JSON.
        var mine = (await stack.Submission.GetResultAsync(version.Id!))!.Bytes;
        Assert.Equal("crypt4gh", Encoding.ASCII.GetString(mine, 0, 8));
        Assert.ThrowsAny<JsonException>(() => JsonDocument.Parse(mine));
        // Its n, as the aggregator read it and the research environment's reviewer sees it: a number, or "<10" when below the minimum.
        var (_, tes) = await stack.Submission.TesAsync(HttpMethod.Get, $"/v1/tasks/{version.VersionId}?view=BASIC");
        var shownN = tes!["logs"]![0]!["metadata"]![$"hospital.{StackSettings.Tre}.n"]!.GetValue<string>();
        var pooledBytes = await stack.Results.GetPooledAsync(version.VersionId!);
        Assert.NotNull(pooledBytes);
        Assert.Equal(ended.PooledResultSha256, SubmissionClient.CodeSha256Bytes(pooledBytes));
        var pooled = JsonDocument.Parse(pooledBytes).RootElement;
        Assert.Equal(2, pooled.GetProperty("sites").GetInt32());
        var value = pooled.GetProperty("result").GetProperty("value");
        var myN = value.GetProperty("n").GetInt32() - 20;
        Assert.True(myN > 0);
        Assert.Equal(myN < 10 ? "<10" : myN.ToString(), shownN);
        // my-tre's own mean can't be read here any more (only the aggregator decrypts it); the pooled mean combines it.
        Assert.True(double.IsFinite(value.GetProperty("mean_age").GetDouble()));

        // The pooled result read back, hash checked, and the audit trail of how it was produced.
        var (status, served) = await stack.Submission.GetStudyResultAsync(version.VersionId!);
        Assert.Equal(200, status);
        Assert.Equal(pooledBytes, served);
        var audit = await stack.Submission.GetStudyAuditAsync(version.VersionId!);
        Assert.Equal("orchestrator-admin", audit["submitted_by"]!.GetValue<string>());
        Assert.Equal(ended.PooledResultSha256, audit["result_sha256"]!.GetValue<string>());
        Assert.NotNull(audit["aggregation_started_at"]?.GetValue<string>());
        // Written by the real stack: the submitter and the aggregator's service account, from their tokens.
        // my-tre's clean-up report, the orchestrator's decision, the aggregation's start and the reads above are in it too;
        // checked below.
        var log = audit["audit_log"]!.AsArray()
            .Where(e => e!["type"]!.GetValue<string>() is not ("cleanup_reported" or "outcome_decided" or "aggregation_started" or "result_read" or "hospital_result_read"))
            .ToList();
        Assert.Equal(new[] { ("study_submitted", "orchestrator-admin"), ("pooled_result_stored", "service-account-federated-aggregator") },
            log.Select(e => (e!["type"]!.GetValue<string>(), e["user"]!.GetValue<string>())));
        Assert.Contains(ended.PooledResultSha256!, log[1]!["details"]!.GetValue<string>());
        var read = Assert.Single(audit["trail"]!.AsArray(), i => i!["type"]!.GetValue<string>() == "result_read")!;
        Assert.Equal(("user", "orchestrator-admin"), (read["actor"]!["kind"]!.GetValue<string>(), read["actor"]!["name"]!.GetValue<string>()));
        Assert.Contains(ended.PooledResultSha256!, read["details"]!.GetValue<string>());
        Assert.Equal("aggregator", audit["trail"]!.AsArray().Single(i => i!["type"]!.GetValue<string>() == "pooled_result_stored")!["actor"]!["kind"]!.GetValue<string>());
        var hospitals = audit["hospitals"]!.AsArray();
        Assert.Equal(new[] { StackSettings.Tre, StackSettings.OtherTre }, hospitals.Select(h => h!["tre"]!.GetValue<string>()));
        Assert.All(hospitals, h =>
        {
            Assert.Matches("^[0-9a-f]{64}$", h!["result_ciphertext_sha256"]!.GetValue<string>());
            Assert.Null(h["result_sha256"]);
            Assert.Equal("released", h["phases"]!.AsArray().Last()!["phase"]!.GetValue<string>());
            Assert.True(h["contributed"]!.GetValue<bool>());
            Assert.StartsWith("SHA256:", h["key_fingerprint"]!.GetValue<string>());
        });
        // Spec TC-22: a hospital compares what it released, as it kept it, with the audit trail: the same file hash, the
        // same signature, made with its own key.
        var (otherCiphertextSha, otherSignature) = stack.OtherTre.LastRelease!.Value;
        var other = hospitals.Single(h => h!["tre"]!.GetValue<string>() == StackSettings.OtherTre)!;
        Assert.Equal((otherCiphertextSha, otherSignature, NodeKeys.OtherTreKid),
            (other["result_ciphertext_sha256"]!.GetValue<string>(), other["signature"]!.GetValue<string>(), other["signature_kid"]!.GetValue<string>()));

        // my-tre's Agent reports its clean-up at a poll after the release: the dataset copy deleted, the released result kept.
        var cleanup = await MyCleanupAsync(version.VersionId!);
        Assert.Equal(new[] { ("dataset_copy", "deleted"), ("result", "kept") },
            cleanup.Select(i => (i!["item"]!.GetValue<string>(), i["action"]!.GetValue<string>())).OrderBy(x => x.Item1));
    }

    /// <summary>Polls GetStudyAudit until my-tre's clean-up is in it, triggering the Agent's poll every 15 s.</summary>
    private async Task<JsonArray> MyCleanupAsync(string versionId)
    {
        var until = DateTime.UtcNow + Await.PhaseWait;
        while (true)
        {
            await stack.Agent.TriggerAsync();
            var audit = await stack.Submission.GetStudyAuditAsync(versionId);
            var mine = audit["hospitals"]!.AsArray().Single(h => h!["tre"]!.GetValue<string>() == StackSettings.Tre);
            if (mine!["cleanup"] is JsonArray cleanup) return cleanup;
            if (DateTime.UtcNow > until) throw new TimeoutException($"study version {versionId}: no clean-up from my-tre after {Await.PhaseWait}");
            await Task.Delay(TimeSpan.FromSeconds(15));
        }
    }

    // A result the aggregator can't decrypt is never pooled: the study fails with a fixed code and nothing is released.
    [SkippableFact]
    public async Task A_result_encrypted_to_another_key_fails_the_study()
    {
        stack.EnsureReady();
        var studyId = $"study-{Guid.NewGuid():N}";
        var version = await stack.Submission.EnqueueCodeAsync("cohort_2024", Code.MeanAge, sites: StackSettings.BothHospitals, studyId: studyId);
        var otherTaskId = (await stack.Submission.GetStudyVersionAsync(version.VersionId!)).Hospitals.Single(h => h.Tre == StackSettings.OtherTre).TaskId;
        await stack.OtherTre.ReleaseAsync(otherTaskId, studyId, new JsonObject { ["n"] = 20, ["mean_age"] = 30.0 },
            publicKey: await Crypt4gh.OtherPublicKeyAsync());
        await Await.UntilSettledAsync(stack, version.Id!, Await.PhaseWait);
        await stack.Egress.DecideAsync(version.Id!, approve: true, reason: null);

        var ended = await Await.UntilStudyAsync(stack, version.VersionId!, s => s.Outcome is "result_ready" or "failed", PoolWait);

        Assert.Equal(("failed", "result_unreadable"), (ended.Outcome, ended.AggregationErrorCode));
        Assert.Null(await stack.Results.GetPooledAsync(version.VersionId!));
    }

    // A release signed with a key the hospital doesn't hold is refused at once. One signed with the hospital's own key, which
    // is then removed as compromised before pooling, is never pooled: the study fails. A spare key of other-tre is used, so
    // other-tre:1 (its login) is left alone.
    [SkippableFact]
    public async Task A_release_with_a_bad_signature_is_refused_and_a_compromised_key_fails_the_study()
    {
        stack.EnsureReady();
        var studyId = $"study-{Guid.NewGuid():N}";
        var version = await stack.Submission.EnqueueCodeAsync("cohort_2024", Code.MeanAge, sites: StackSettings.BothHospitals, studyId: studyId);
        var otherTaskId = (await stack.Submission.GetStudyVersionAsync(version.VersionId!)).Hospitals.Single(h => h.Tre == StackSettings.OtherTre).TaskId;
        var value = new JsonObject { ["n"] = 20, ["mean_age"] = 30.0 };
        await stack.OtherTre.ProgressAsync(otherTaskId);

        using var stranger = System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256);
        Assert.Equal((400, "invalid_signature"), await stack.OtherTre.ReportReleaseAsync(otherTaskId, studyId, value, stranger, NodeKeys.OtherTreKid));

        using var spare = System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256);
        var kid = await stack.Submission.RegisterKeyAsync(StackSettings.OtherTre, spare);
        Assert.Equal((200, (string?)null), await stack.OtherTre.ReportReleaseAsync(otherTaskId, studyId, value, spare, kid));
        await stack.Submission.RemoveKeyAsync(kid, "compromised");

        await Await.UntilSettledAsync(stack, version.Id!, Await.PhaseWait);
        await stack.Egress.DecideAsync(version.Id!, approve: true, reason: null);
        var ended = await Await.UntilStudyAsync(stack, version.VersionId!, s => s.Outcome is "result_ready" or "failed", PoolWait);

        Assert.Equal(("failed", "invalid_signature"), (ended.Outcome, ended.AggregationErrorCode));
        Assert.Null(await stack.Results.GetPooledAsync(version.VersionId!));
    }

    [SkippableFact]
    public async Task Aggregate_that_raises_fails_the_study()
    {
        stack.EnsureReady();

        var (version, ended) = await PoolAsync(Code.AggregateRaises, new JsonObject { ["n"] = 20 });

        Assert.Equal(("failed", "code_error"), (ended.Outcome, ended.AggregationErrorCode));
        // The line of aggregate() that raised (line 6 of Code.AggregateRaises), and nothing of the exception itself.
        Assert.Equal("aggregate() could not be imported, is missing, or raised an exception (analysis.py line 6)", ended.OutcomeMessage);
        // And in its own field on TES, next to error_code, for DAAMS.
        var (_, task) = await stack.Submission.TesAsync(HttpMethod.Get, $"/v1/tasks/{version.VersionId}?view=BASIC");
        Assert.Equal("6", task!["logs"]![0]!["metadata"]!["error_line"]!.GetValue<string>());
        Assert.Null(ended.PooledResultSha256);
        Assert.Null(await stack.Results.GetPooledAsync(version.VersionId!));
    }

    [SkippableFact]
    public async Task Code_without_aggregate_is_refused_at_intake()
    {
        stack.EnsureReady();

        var outcome = await stack.Submission.EnqueueCodeAsync("cohort_2024", Code.NoAggregate);

        Assert.Equal((400, "aggregate_missing"), (outcome.Status, outcome.ErrorCode));
    }

    /// <summary>
    /// A study that names only my-tre. Its reviewer is told the result is released on its own, and with no
    /// aggregate() the aggregator releases my-tre's result as it is. A dataset of 12 people, so the n minimum of 10 passes.
    /// </summary>
    [SkippableFact]
    public async Task One_hospital_study_releases_its_result_on_its_own()
    {
        stack.EnsureReady();
        var dataset = $"single_{Guid.NewGuid():N}";
        await stack.CoverAsync(StackSettings.Tre, dataset);
        try
        {
            await stack.Storage.PutDatasetFileAsync(dataset, "cohort.csv",
                "age,sex\n" + string.Concat(Enumerable.Range(0, 12).Select(i => $"{30 + i},{(i % 2 == 0 ? "F" : "M")}\n")));
            await stack.Storage.PutDatasetFileAsync(dataset, "schema.json",
                """{"columns": [{"name": "age", "type": "integer"}, {"name": "sex", "type": "string"}]}""");
            var version = await stack.Submission.EnqueueCodeAsync(dataset, Code.NoAggregate, sites: StackSettings.Tre);
            Assert.Equal(200, version.Status);

            var waiting = await Await.UntilSettledAsync(stack, version.Id!, Await.PhaseWait);
            Assert.Equal("waiting_for_output_approval", waiting.Phase);
            Assert.Equal(1, (await stack.Egress.GetStudyAsync(version.Id!))["hospitals"]!.GetValue<int>());
            await stack.Egress.DecideAsync(version.Id!, approve: true, reason: null);

            var ended = await Await.UntilStudyAsync(stack, version.VersionId!, s => s.Outcome is "result_ready" or "failed", PoolWait);
            Assert.Equal("result_ready", ended.Outcome);
            // The hospital's own result reaches the orchestrator encrypted; only the aggregator read it to release it on its own.
            var mine = (await stack.Submission.GetResultAsync(version.Id!))!.Bytes;
            Assert.Equal("crypt4gh", Encoding.ASCII.GetString(mine, 0, 8));
            var pooled = JsonDocument.Parse((await stack.Results.GetPooledAsync(version.VersionId!))!).RootElement;
            Assert.Equal(1, pooled.GetProperty("sites").GetInt32());
            Assert.Equal(12, pooled.GetProperty("result").GetProperty("n").GetInt32());
        }
        finally
        {
            await stack.Storage.DeleteDatasetAsync(dataset);
        }
    }

    /// <summary>
    /// Small numbers: my-tre's dev cohort has 2 F and 1 M; other-tre releases 9 F and 3 M. Pooled: M 4 is withheld, and F 11
    /// with it (else M would be the pooled n minus F); aggregate()'s value is marked as not checked for small numbers.
    /// </summary>
    [SkippableFact]
    public async Task Acro_tables_are_pooled_and_small_cells_withheld()
    {
        stack.EnsureReady();
        var otherAcro = JsonNode.Parse("""{"tables":[{"method":"pivot_table","statistic":"count","rows":["F","M"],"columns":["age"],"count":[[9],[3]]}]}""")!.AsObject();

        var (version, ended) = await PoolAsync(Code.AcroCountBySex, new JsonObject { ["n"] = 12 }, otherAcro);

        Assert.Equal("result_ready", ended.Outcome);
        var result = JsonDocument.Parse((await stack.Results.GetPooledAsync(version.VersionId!))!).RootElement.GetProperty("result");
        var table = result.GetProperty("tables")[0];
        Assert.Equal("""["F","M"]""", table.GetProperty("rows").GetRawText());
        Assert.Equal("[[null],[null]]", table.GetProperty("cells").GetRawText());
        Assert.Equal("""{"minimum":10,"withheldCells":2,"valueChecked":false}""", result.GetProperty("checks").GetRawText());
        Assert.Equal(15, result.GetProperty("value").GetProperty("n").GetInt32());
    }

    [SkippableFact]
    public async Task A_pooled_n_below_the_minimum_fails_the_study()
    {
        stack.EnsureReady();

        var (version, ended) = await PoolAsync(Code.CountRows, new JsonObject { ["n"] = 2 });

        Assert.Equal(("failed", "small_numbers"), (ended.Outcome, ended.AggregationErrorCode));
        Assert.Null(await stack.Results.GetPooledAsync(version.VersionId!));
    }
}
