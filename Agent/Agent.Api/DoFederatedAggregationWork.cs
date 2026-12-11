using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Agent.Api.FederatedTasks;
using Agent.Api.Models;
using FiveSafesTes.Core.Models.FederatedTasks;
using FiveSafesTes.Core.Models.Tes;
using Newtonsoft.Json;
using Serilog;

namespace Agent.Api
{
    /// <summary>
    /// The Agent in the aggregator role (FederatedTaskSettings:Role = Aggregator). Each poll takes the study versions ready
    /// for aggregation from Submission and moves each one step: check the code's hash and the image, scan the code with
    /// the orchestrator's own rules (the hospitals' rules may differ, and may be looser), stage the code and
    /// the hospitals' values, start <c>run-analysis --aggregate</c> in the same locked-down container as at a hospital,
    /// then collect its result.json and report the pooled document or a failure code. The container's output is never
    /// read (log driver none); the runner's own message goes to this Agent's log only, as at a hospital.
    /// </summary>
    public class DoFederatedAggregationWork : IDoFederatedTaskWork
    {
        private const string CodeFile = "code/analysis.py";
        private const string ResultsFile = "data/results.json";

        private static readonly string[] AggregateCommand =
            [FederatedTesProfile.RunAnalysisCommand, "--aggregate", FederatedTesProfile.CodePath, "/data/results.json", FederatedTesProfile.ResultPath];

        private readonly IFederatedTaskClient _client;
        private readonly ICodeRunner _runner;
        private readonly ICodeScanner _scanner;
        private readonly FederatedTaskSettings _settings;
        private readonly TimeProvider _clock;
        private readonly IResultCipher _cipher;

        public DoFederatedAggregationWork(
            IFederatedTaskClient client, ICodeRunner runner, ICodeScanner scanner, FederatedTaskSettings settings, TimeProvider clock,
            IResultCipher cipher)
        {
            _cipher = cipher;
            _client = client;
            _runner = runner;
            _scanner = scanner;
            _settings = settings;
            _clock = clock;
        }

        /// <summary>The aggregator gets no reviewer decisions.</summary>
        public Task ActOnDecision(string taskId) => Task.CompletedTask;

        public async Task Execute()
        {
            if (!_client.IsConfigured)
            {
                Log.Warning("Federated aggregation: the aggregator's service account is not configured (ConfigInputMethod Upload with ClientId, and PrivateKeyPath and KeyId or ClientSecret); not polling");
                return;
            }

            var jobs = await _client.GetPendingAggregationsAsync() ?? [];
            var pending = jobs.Select(j => j.VersionId.ToString("D")).ToHashSet(StringComparer.Ordinal);

            // A run whose version is no longer pending was reported (or the version was retried, timed out or decided
            // otherwise). Submission also leaves a version out for a poll when its storage is briefly down, so a run is
            // removed only once it is older than twice MaxRunMinutes, as a hospital Agent does; reported runs are removed
            // right after their report anyway. Staged data without a run is left from a start cut short.
            var staleAfter = TimeSpan.FromMinutes(2 * _settings.MaxRunMinutes);
            try
            {
                foreach (var run in await _runner.ListAsync(CancellationToken.None))
                {
                    if (!pending.Contains(run.TaskId) && _clock.GetUtcNow() - run.CreatedAt > staleAfter)
                    {
                        await _runner.RemoveAsync(run.TaskId, CancellationToken.None);
                    }
                }

                foreach (var id in await _runner.ListOrphanedTaskIdsAsync(CancellationToken.None))
                {
                    await _runner.RemoveAsync(id, CancellationToken.None);
                }
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Federated aggregation: old runs could not be removed this poll; they are tried again at the next poll");
            }

            foreach (var job in jobs)
            {
                try
                {
                    await ProcessAsync(job);
                }
                catch (Exception ex)
                {
                    Log.Error(ex, "Federated aggregation: study version {VersionId} could not be moved on this poll; it is tried again", job.VersionId);
                }
            }
        }

        private async Task ProcessAsync(FederatedAggregationJob job)
        {
            var id = job.VersionId.ToString("D");
            // First, on every poll: decrypt each hospital's result and check it is the one its reviewer approved. Only the
            // aggregator can do this; nothing else about the version is looked at before.
            _figures = null;
            if (!await OpenAsync(job, id))
            {
                return;
            }

            var state = await _runner.GetAsync(id, CancellationToken.None);
            var limit = TimeSpan.FromMinutes(_settings.MaxRunMinutes);
            switch (state.Status)
            {
                case CodeRunStatus.None:
                    await StartAsync(job, id);
                    return;

                case CodeRunStatus.Running:
                    if (state.StartedAt is { } started && _clock.GetUtcNow() - started >= limit)
                    {
                        await _runner.StopAsync(id, CancellationToken.None);
                        Log.Information("Federated aggregation: stopped the run of study version {VersionId} after {Minutes} minutes", id, _settings.MaxRunMinutes);
                        await ReportAndRemoveAsync(job, id, FederatedTaskErrorCodes.Timeout, null);
                    }

                    return;

                case CodeRunStatus.Exited:
                    if (state.StartedAt is { } s && state.FinishedAt is { } f && f - s >= limit)
                    {
                        await ReportAndRemoveAsync(job, id, FederatedTaskErrorCodes.Timeout, null);
                        return;
                    }

                    var (code, pooled) = await CollectAsync(job, id, state);
                    await ReportAndRemoveAsync(job, id, code, pooled, _failedLine);
                    return;

                default:
                    // Created: a start that failed part-way. The next poll starts it again.
                    await _runner.RemoveAsync(id, CancellationToken.None);
                    return;
            }
        }

        private async Task StartAsync(FederatedAggregationJob job, string id)
        {
            var task = JsonConvert.DeserializeObject<TesTask>(job.TesTaskJson);
            var code = task?.Inputs?.FirstOrDefault(i => i.Path == FederatedTesProfile.CodePath)?.Content;
            var sha = code == null ? null : Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(code)));
            if (sha == null || sha != job.CodeSha256 || task!.Tags?.GetValueOrDefault(FederatedTesProfile.CodeSha256Tag) != sha)
            {
                Log.Error("Federated aggregation: the stored code of study version {VersionId} does not match its hash; it is not run", id);
                await SendAsync(new FederatedAggregationReport(id, FederatedAggregationPhases.Failed, FederatedTaskErrorCodes.InvalidTask), null);
                return;
            }

            // The hospitals' own n, not aggregate()'s: a study too small to release is refused before any code runs.
            if (PooledN(job.ResultsJson) is var pooledN && pooledN < _settings.PooledMinimum)
            {
                Log.Warning("Federated aggregation: study version {VersionId} pools {N} people, below the minimum of {Minimum}; it is not run",
                    id, pooledN, _settings.PooledMinimum);
                await SendAsync(new FederatedAggregationReport(id, FederatedAggregationPhases.Failed, FederatedTaskErrorCodes.SmallNumbers), null);
                return;
            }

            // One hospital and no aggregate(): nothing to combine, so the hospital's result is released as it is, with the same
            // checks as a pooled result (the ACRO tables pooled from it, value not checked). No code runs, so the image check
            // and the scan, which guard running it here, don't apply. Both the study (fed.sites) and the results must name
            // one hospital, so a study with several is never released from one result even if it were ready with one.
            var oneHospital = FederatedTesProfile.Parse(task).Spec?.Sites.Count == 1;
            using (var results = JsonDocument.Parse(job.ResultsJson))
            {
                if (oneHospital && results.RootElement.GetArrayLength() == 1 && !FederatedCode.DefinesAggregate(code))
                {
                    var value = results.RootElement[0];
                    var n = value.TryGetProperty("n", out var nElement) && nElement.TryGetInt64(out var count) ? count : 0;
                    var (failure, pooled) = BuildPooled(job, id, n, value, 1, _clock.GetUtcNow());
                    Log.Information("Federated aggregation: study version {VersionId} has one hospital and no aggregate(); its result is released as it is", id);
                    await ReportAndRemoveAsync(job, id, failure, pooled);
                    return;
                }
            }

            var image = task.Executors?.FirstOrDefault()?.Image;
            if (image == null || !_settings.ApprovedImages.Contains(image, StringComparer.Ordinal))
            {
                Log.Error("Federated aggregation: study version {VersionId} asks for image {Image}, which is not in ApprovedImages; it is not run", id, image);
                await SendAsync(new FederatedAggregationReport(id, FederatedAggregationPhases.Failed, FederatedTaskErrorCodes.ImageNotApproved), null);
                return;
            }

            var scan = await _scanner.ScanAsync(code!, CancellationToken.None);
            switch (scan.Kind)
            {
                case CodeScanKind.RulesUnavailable:
                    // The orchestrator's config, not the researcher's code: wait until the rule file is fixed.
                    Log.Error("Federated aggregation: the code-scan rules are unavailable ({Detail}); study version {VersionId} waits", scan.Detail, id);
                    return;
                case CodeScanKind.ScannerFailed:
                    Log.Error("Federated aggregation: the code scan of study version {VersionId} could not run: {Detail}", id, scan.Detail);
                    await SendAsync(new FederatedAggregationReport(id, FederatedAggregationPhases.Failed, FederatedTaskErrorCodes.InternalError), null);
                    return;
                case CodeScanKind.Findings:
                    Log.Warning("Federated aggregation: the code scan (rules {RulesVersion}) refused study version {VersionId}: {Findings}",
                        scan.RulesVersion, id, CodeScanMessages.Format(scan.Findings));
                    await SendAsync(new FederatedAggregationReport(id, FederatedAggregationPhases.Failed, FederatedTaskErrorCodes.UnsafeCode), null);
                    return;
            }

            if ((await _runner.ListAsync(CancellationToken.None)).Count >= _settings.MaxConcurrentRuns)
            {
                return;
            }

            var running = await SendAsync(new FederatedAggregationReport(id, FederatedAggregationPhases.Running, null), null);
            if (running.StatusCode != 200)
            {
                Log.Warning("Federated aggregation: Submission answered {Status} to running for study version {VersionId}; it is not started", running.StatusCode, id);
                return;
            }

            var (cpu, memory, tmp) = CodeExecution.LimitsFor(id, task.Resources, _settings);
            using var codeStream = new MemoryStream(Encoding.UTF8.GetBytes(code!));
            using var resultsStream = new MemoryStream(Encoding.UTF8.GetBytes(job.ResultsJson));
            await _runner.StartAsync(new CodeRunRequest(id, image, "", null,
                [new StagedFile(CodeFile, codeStream), new StagedFile(ResultsFile, resultsStream)],
                cpu, memory, tmp, AggregateCommand), CancellationToken.None);
            Log.Information("Federated aggregation: started pooling study version {VersionId}", id);
        }

        /// <summary>The sum of the hospitals' n (Submission checked each is a non-negative integer when it was reported).</summary>
        private static long PooledN(string resultsJson)
        {
            using var results = JsonDocument.Parse(resultsJson);
            return results.RootElement.EnumerateArray()
                .Sum(r => r.TryGetProperty("n", out var n) && n.TryGetInt64(out var value) ? value : 0);
        }

        /// <summary>The failure code, or null with the pooled document.</summary>
        /// <summary>The researcher's line that failed, read from the runner's code_error message by the last CollectAsync.</summary>
        private int? _failedLine;

        private static readonly System.Text.RegularExpressions.Regex LineAtEnd = new(@"\bline (\d{1,9})$");

        private async Task<(string? Code, byte[]? Pooled)> CollectAsync(FederatedAggregationJob job, string id, CodeRunState state)
        {
            _failedLine = null;
            var file = await _runner.ReadResultAsync(id, CodeExecution.MaxResultFileBytes, CancellationToken.None);
            if (file.TooLarge)
            {
                return (FederatedTaskErrorCodes.ResultTooLarge, null);
            }

            if (file.Bytes == null)
            {
                Log.Warning("Federated aggregation: the run of study version {VersionId} ended without result.json (exit code {ExitCode}, out of memory {Oom})",
                    id, state.ExitCode, state.OomKilled);
                return (state.OomKilled ? FederatedTaskErrorCodes.OutOfMemory : FederatedTaskErrorCodes.RunFailed, null);
            }

            JsonElement root;
            try
            {
                using var parsed = JsonDocument.Parse(file.Bytes, new JsonDocumentOptions { MaxDepth = FederatedResultLimits.MaxJsonDepth });
                root = parsed.RootElement.Clone();
            }
            catch (System.Text.Json.JsonException)
            {
                return Invalid(id, "it is not valid JSON");
            }

            var status = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("status", out var st) && st.ValueKind == JsonValueKind.String
                ? st.GetString()
                : null;
            if (status == "error")
            {
                var code = root.TryGetProperty("code", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null;
                var runnerMessage = root.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null;
                Log.Warning("Federated aggregation: the run of study version {VersionId} failed with {Code}: {RunnerMessage}", id, code, runnerMessage);
                // Only the line number of a code_error is passed on: the runner's message also names the exception type,
                // which the researcher's code can choose, so its text stays in this log.
                if (code == FederatedTaskErrorCodes.CodeError && runnerMessage != null && LineAtEnd.Match(runnerMessage) is { Success: true } match
                    && int.TryParse(match.Groups[1].Value, out var line) && line > 0)
                {
                    _failedLine = line;
                }

                // The aggregator wrote results.json itself, so a runner that can't read it is the orchestrator's fault.
                return code == "invalid_dataset" ? (FederatedTaskErrorCodes.InternalError, null)
                    : code != null && FederatedAggregationPhases.FailureCodes.Contains(code) && RunErrorMessages.ForRunnerCode(code) != null ? (code, null)
                    : Invalid(id, "it is an error with a code the aggregator does not accept");
            }

            if (status != "ok")
            {
                return Invalid(id, "it has no known status");
            }

            if (!root.TryGetProperty("n", out var nElement) || !nElement.TryGetInt64(out var n) || n < 0
                || !root.TryGetProperty("result", out var value) || value.ValueKind != JsonValueKind.Object
                || !value.TryGetProperty("n", out var valueN) || !valueN.TryGetInt64(out var dictN) || dictN != n)
            {
                return Invalid(id, "n is not a non-negative integer equal to result.n");
            }

            int sites;
            using (var results = JsonDocument.Parse(job.ResultsJson))
            {
                sites = results.RootElement.GetArrayLength();
            }

            // When the run finished, not when it was collected: a report sent again is the same bytes, stored under the same key.
            return BuildPooled(job, id, n, value, sites, state.FinishedAt ?? _clock.GetUtcNow());
        }

        /// <summary>
        /// The pooled document from the released value and n, with the ACRO tables pooled here, in the aggregator's own
        /// process (the researcher's code has no part in it), checked as Submission will. The failure code, or null with the
        /// document.
        /// </summary>
        private (string? Code, byte[]? Pooled) BuildPooled(FederatedAggregationJob job, string id, long n, JsonElement value, int sites,
            DateTimeOffset completedAt)
        {
            AcroPoolingResult tables;
            try
            {
                tables = AcroPooling.Pool(job.EvidenceJson, _settings.PooledMinimum);
            }
            catch (AcroPoolingException e)
            {
                return Invalid(id, e.Message);
            }

            var pooled = new FederatedPooledResultDocument
            {
                StudyId = job.StudyId,
                Version = job.Version,
                VersionId = job.VersionId,
                CodeSha256 = job.CodeSha256,
                Sites = sites,
                CompletedAt = completedAt,
                Notes = FederatedPooledResultDocument.NotesFor(sites),
                Result = new FederatedPooledResult
                {
                    N = n, Value = value.Clone(), Tables = tables.Tables,
                    Checks = new FederatedPooledChecks { Minimum = _settings.PooledMinimum, WithheldCells = tables.WithheldCells, ValueChecked = false }
                }
            }.Serialize();

            if (pooled.Length > FederatedResultLimits.MaxResultBytes)
            {
                Log.Warning("Federated aggregation: the pooled result of study version {VersionId} is {Bytes} bytes, over the limit", id, pooled.Length);
                return (FederatedTaskErrorCodes.ResultTooLarge, null);
            }

            // Checked as Submission will, so a document it would refuse fails here with a code instead of being re-sent.
            var version = new FederatedStudyVersion { VersionId = job.VersionId, StudyId = job.StudyId, Version = job.Version, CodeSha256 = job.CodeSha256 };
            if (FederatedPooledResultDocument.Validate(pooled, version, sites) is { } problem)
            {
                return Invalid(id, problem);
            }

            return (null, pooled);
        }

        private static (string, byte[]?) Invalid(string id, string reason)
        {
            Log.Warning("Federated aggregation: the result.json of study version {VersionId} is not accepted: {Reason}", id, reason);
            return (FederatedTaskErrorCodes.InvalidResult, null);
        }

        /// <summary>Each hospital's n and hashes, read from its decrypted result, sent with every report on the version.</summary>
        private List<FederatedHospitalFigures>? _figures;

        private Task<FederatedReportOutcome> SendAsync(FederatedAggregationReport report, byte[]? file) =>
            _client.ReportAggregationAsync(report with { Hospitals = _figures }, file);

        /// <summary>
        /// Decrypts each hospital's result, checks it against the hash its reviewer approved and validates it as Submission
        /// did, then builds the values and evidence the pooling reads. False after reporting the version failed:
        /// result_unreadable (another key, a damaged file, a different hash) or invalid_result. The plaintexts stay in memory.
        /// </summary>
        private async Task<bool> OpenAsync(FederatedAggregationJob job, string id)
        {
            var values = new List<string>();
            var evidence = new List<string>();
            var figures = new List<FederatedHospitalFigures>();
            foreach (var result in job.Results)
            {
                byte[]? plain;
                byte[] ciphertext = [];
                try
                {
                    ciphertext = Convert.FromBase64String(result.CiphertextBase64);
                    plain = await _cipher.DecryptAsync(ciphertext, CancellationToken.None);
                }
                catch (FormatException)
                {
                    plain = null;
                }

                if (plain == null || Convert.ToHexStringLower(SHA256.HashData(plain)) != result.ResultSha256)
                {
                    Log.Error("Federated aggregation: the result of {Tre} (task {TaskId}) in study version {VersionId} could not be decrypted or does not match the hash its reviewer approved",
                        result.Tre, result.TaskId, id);
                    await ReportAndRemoveAsync(job, id, FederatedTaskErrorCodes.ResultUnreadable, null);
                    return false;
                }

                var row = new FederatedTask
                {
                    TaskId = result.TaskId, TreName = result.Tre, StudyId = job.StudyId, Operation = result.Operation, Dataset = result.Dataset
                };
                var validation = FederatedResultDocumentJson.Validate(plain, row);
                if (!validation.IsValid)
                {
                    Log.Error("Federated aggregation: the result of {Tre} (task {TaskId}) in study version {VersionId} is not a valid result document: {Reason}",
                        result.Tre, result.TaskId, id, validation.Message);
                    await ReportAndRemoveAsync(job, id, FederatedTaskErrorCodes.InvalidResult, null);
                    return false;
                }

                // The hospital's signature must hold over exactly what was decrypted, by a key not removed as compromised.
                var problem = result.KeyCompromised ? "its key was removed as compromised" : SignatureProblem(result, ciphertext, validation.DatasetSha256);
                if (problem != null)
                {
                    Log.Error("Federated aggregation: the result of {Tre} (task {TaskId}) in study version {VersionId} is not trusted: {Problem}",
                        result.Tre, result.TaskId, id, problem);
                    await ReportAndRemoveAsync(job, id, FederatedTaskErrorCodes.InvalidSignature, null);
                    return false;
                }

                using var doc = JsonDocument.Parse(plain);
                var parsed = doc.RootElement.GetProperty("result");
                values.Add(parsed.GetProperty("value").GetRawText());
                evidence.Add(parsed.TryGetProperty("acro", out var acro) ? acro.GetRawText() : "null");
                figures.Add(new FederatedHospitalFigures
                {
                    TaskId = result.TaskId, N = validation.AnalysisDocument!.Result.N, DatasetSha256 = validation.DatasetSha256,
                    AcroEvidenceSha256 = validation.AcroEvidenceSha256
                });
            }

            job.ResultsJson = "[" + string.Join(",", values) + "]";
            job.EvidenceJson = "[" + string.Join(",", evidence) + "]";
            _figures = figures;
            return true;
        }

        /// <summary>
        /// Null when the release's signature verifies with its key over this ciphertext and dataset hash. The plaintext is
        /// checked against the approved hash on its own; the signature never carries it.
        /// </summary>
        private static string? SignatureProblem(FederatedEncryptedResult result, byte[] ciphertext, string? datasetSha256)
        {
            if (result.SignatureKid is null || FederatedKeys.ReadPublicJwk(result.KeyJwk) is not { } jwk) return "its signing key is unknown";
            using var key = FederatedKeys.ToEcdsa(jwk);
            var expected = ReleaseStatement.Claims(result.TaskId.ToString(), result.Tre, Convert.ToHexStringLower(SHA256.HashData(ciphertext)),
                datasetSha256, 0);
            expected.Remove("iat");
            return ReleaseStatement.Verify(result.Signature, new Dictionary<string, ECDsa> { [result.SignatureKid] = key }, expected, out _);
        }

        /// <summary>Reports, then removes the run once Submission took the report or no longer wants one.</summary>
        private async Task ReportAndRemoveAsync(FederatedAggregationJob job, string id, string? failureCode, byte[]? pooled, int? failedLine = null)
        {
            var report = failureCode == null
                ? new FederatedAggregationReport(id, FederatedAggregationPhases.Aggregated, null)
                : new FederatedAggregationReport(id, FederatedAggregationPhases.Failed, failureCode,
                    failureCode == FederatedTaskErrorCodes.CodeError ? failedLine : null);
            var outcome = await SendAsync(report, pooled);
            if (outcome.StatusCode is 200 or 409)
            {
                await _runner.RemoveAsync(id, CancellationToken.None);
                Log.Information("Federated aggregation: study version {VersionId} reported {Phase}{Code}", id, report.Phase,
                    failureCode == null ? "" : " " + failureCode);
            }
            else
            {
                Log.Warning("Federated aggregation: Submission answered {Status} to the report of study version {VersionId}; it is sent again at the next poll",
                    outcome.StatusCode, id);
            }
        }
    }
}
