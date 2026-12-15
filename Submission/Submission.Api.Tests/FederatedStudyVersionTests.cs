using FiveSafesTes.Core.Models.FederatedTasks;
using FiveSafesTes.Core.Models.Tes;
using Microsoft.EntityFrameworkCore;
using Newtonsoft.Json;
using Submission.Api.Services;
using Submission.Api.Repositories.DbContexts;
using Xunit;

namespace Submission.Api.Tests
{
    public class FederatedStudyVersionTests
    {
        private static readonly DateTime Submitted = new(2026, 11, 25, 9, 0, 0, DateTimeKind.Utc);

        private static FederatedStudyVersion VersionWith(FederatedStudyOutcome? outcome, params FederatedTaskPhase[] phases) => new()
        {
            SubmittedAt = Submitted,
            DeadlineAt = Submitted.AddDays(7),
            Outcome = outcome,
            Parts = phases.Select(p => new FederatedTask { Phase = p }).ToList()
        };

        [Theory]
        [InlineData(null, FederatedStudyVersionState.Open, FederatedTaskPhase.Released, FederatedTaskPhase.Failed)]
        [InlineData(FederatedStudyOutcome.Incomplete, FederatedStudyVersionState.Canceling, FederatedTaskPhase.Canceled, FederatedTaskPhase.Canceling)]
        [InlineData(FederatedStudyOutcome.ReadyForAggregation, FederatedStudyVersionState.Ended, FederatedTaskPhase.Released, FederatedTaskPhase.Released)]
        public void State_FollowsOutcomeAndParts(FederatedStudyOutcome? outcome, FederatedStudyVersionState expected, params FederatedTaskPhase[] phases)
        {
            Assert.Equal(expected, VersionWith(outcome, phases).State);
        }

        [Theory]
        [InlineData(null, null, false, TesState.RUNNINGEnum)]
        [InlineData(FederatedStudyOutcome.Incomplete, null, false, TesState.CANCELINGEnum)]
        [InlineData(FederatedStudyOutcome.ReadyForAggregation, null, true, TesState.RUNNINGEnum)]
        [InlineData(FederatedStudyOutcome.Aggregated, null, true, TesState.COMPLETEEnum)]
        [InlineData(FederatedStudyOutcome.Failed, "code_error", true, TesState.EXECUTORERROREnum)]
        [InlineData(FederatedStudyOutcome.Failed, "small_numbers", true, TesState.EXECUTORERROREnum)]
        [InlineData(FederatedStudyOutcome.Failed, "run_failed", true, TesState.SYSTEMERROREnum)]
        [InlineData(FederatedStudyOutcome.Failed, "aggregation_timeout", true, TesState.SYSTEMERROREnum)]
        [InlineData(FederatedStudyOutcome.Incomplete, null, true, TesState.CANCELEDEnum)]
        [InlineData(FederatedStudyOutcome.Canceled, null, true, TesState.CANCELEDEnum)]
        public void Version_state_maps_to_TES(FederatedStudyOutcome? outcome, string? code, bool partsFinal, TesState expected)
        {
            var version = VersionWith(outcome, FederatedTaskPhase.Released,
                partsFinal ? FederatedTaskPhase.Canceled : FederatedTaskPhase.Canceling);
            version.Sites = "tre-a|tre-b";
            version.AggregationErrorCode = code;

            Assert.Equal(expected, FederatedStudyVersions.ToTesTask(version).State);
        }

        [Fact]
        public void Version_task_carries_its_hospitals_and_no_result()
        {
            var submitted = FederatedTesProfile.BuildCodeTask("cohort_2024", "def site_analysis(df):\n    return {'n': 1}\n", "study-1", "tre-a|tre-b");
            var a = new FederatedTask { TaskId = Guid.NewGuid(), TreName = "tre-a", Phase = FederatedTaskPhase.Released, ResultSha256 = new string('a', 64) };
            var b = new FederatedTask { TaskId = Guid.NewGuid(), TreName = "tre-b", Phase = FederatedTaskPhase.RejectedAtOutputApproval };
            var version = new FederatedStudyVersion
            {
                VersionId = Guid.NewGuid(), StudyId = "study-1", Version = 3, Sites = "tre-a|tre-b", SubmittedAt = Submitted,
                DeadlineAt = Submitted.AddDays(7), TesTaskJson = JsonConvert.SerializeObject(submitted),
                Outcome = FederatedStudyOutcome.Aggregated, OutcomeReason = "all_final", OutcomeAt = Submitted.AddHours(1),
                PooledResultSha256 = new string('p', 64), Parts = [b, a]
            };

            var task = FederatedStudyVersions.ToTesTask(version);

            Assert.Equal(version.VersionId.ToString(), task.Id);
            Assert.Equal(submitted.Tags, task.Tags);
            Assert.Equal(submitted.Inputs![0].Content, task.Inputs![0].Content);
            Assert.Equal(Submitted, task.CreationTime);
            var metadata = task.Logs![0].Metadata!;
            Assert.Equal("study-1", metadata["study_id"]);
            Assert.Equal("3", metadata["version"]);
            Assert.Equal("ended", metadata["version_state"]);
            Assert.Equal("result_ready", metadata["outcome"]);
            Assert.Equal(new string('p', 64), metadata["result_sha256"]);
            Assert.Equal(a.TaskId.ToString(), metadata["hospital.tre-a.task_id"]);
            Assert.Equal("released", metadata["hospital.tre-a.phase"]);
            Assert.Equal("rejected_at_output_approval", metadata["hospital.tre-b.phase"]);
            // The hospitals in fed.sites order, and nothing about any result but the pooled hash.
            Assert.True(metadata.Keys.ToList().IndexOf("hospital.tre-a.task_id") < metadata.Keys.ToList().IndexOf("hospital.tre-b.task_id"));
            Assert.DoesNotContain(metadata, kv => kv.Value == new string('a', 64));
        }

        public static TheoryData<bool, FederatedTaskPhase[], FederatedStudyOutcome?, string?, FederatedTaskPhase[]> DecideCases => new()
        {
            // Both release.
            { false, [FederatedTaskPhase.Released, FederatedTaskPhase.Released],
                FederatedStudyOutcome.ReadyForAggregation, "all_final", [FederatedTaskPhase.Released, FederatedTaskPhase.Released] },
            // One rejects at output approval.
            { false, [FederatedTaskPhase.Released, FederatedTaskPhase.RejectedAtOutputApproval],
                FederatedStudyOutcome.Incomplete, "minimum_unreachable", [FederatedTaskPhase.Released, FederatedTaskPhase.RejectedAtOutputApproval] },
            // Early end: two rejected, the third can't make 2 on its own.
            { false, [FederatedTaskPhase.RejectedByInputChecks, FederatedTaskPhase.RejectedAtOutputApproval, FederatedTaskPhase.WaitingForOutputApproval],
                FederatedStudyOutcome.Incomplete, "minimum_unreachable",
                [FederatedTaskPhase.RejectedByInputChecks, FederatedTaskPhase.RejectedAtOutputApproval, FederatedTaskPhase.Canceling] },
            // Early end with a part no hospital picked up.
            { false, [FederatedTaskPhase.Failed, FederatedTaskPhase.Queued],
                FederatedStudyOutcome.Incomplete, "minimum_unreachable", [FederatedTaskPhase.Failed, FederatedTaskPhase.Canceled] },
            // Timeout with the minimum met.
            { true, [FederatedTaskPhase.Released, FederatedTaskPhase.Released, FederatedTaskPhase.WaitingForOutputApproval],
                FederatedStudyOutcome.ReadyForAggregation, "timeout",
                [FederatedTaskPhase.Released, FederatedTaskPhase.Released, FederatedTaskPhase.Canceling] },
            // Timeout below the minimum.
            { true, [FederatedTaskPhase.Released, FederatedTaskPhase.Queued],
                FederatedStudyOutcome.Incomplete, "timeout_below_minimum", [FederatedTaskPhase.Released, FederatedTaskPhase.Canceled] },
            // 2 released, one still working, before the deadline: wait.
            { false, [FederatedTaskPhase.Released, FederatedTaskPhase.Released, FederatedTaskPhase.Running],
                null, null, [FederatedTaskPhase.Released, FederatedTaskPhase.Released, FederatedTaskPhase.Running] },
            // 1 released, one still working, before the deadline: wait.
            { false, [FederatedTaskPhase.Released, FederatedTaskPhase.Running],
                null, null, [FederatedTaskPhase.Released, FederatedTaskPhase.Running] },
            // One hospital: its release is enough.
            { false, [FederatedTaskPhase.Released],
                FederatedStudyOutcome.ReadyForAggregation, "all_final", [FederatedTaskPhase.Released] },
            { false, [FederatedTaskPhase.RejectedAtOutputApproval],
                FederatedStudyOutcome.Incomplete, "minimum_unreachable", [FederatedTaskPhase.RejectedAtOutputApproval] },
            { true, [FederatedTaskPhase.Queued],
                FederatedStudyOutcome.Incomplete, "timeout_below_minimum", [FederatedTaskPhase.Canceled] },
            { false, [FederatedTaskPhase.Running],
                null, null, [FederatedTaskPhase.Running] },
        };

        [Theory]
        [MemberData(nameof(DecideCases))]
        public void Decide_follows_the_minimum_and_the_deadline(bool deadlinePassed, FederatedTaskPhase[] before,
            FederatedStudyOutcome? outcome, string? reason, FederatedTaskPhase[] after)
        {
            var version = VersionWith(null, before);
            var now = deadlinePassed ? version.DeadlineAt : version.DeadlineAt.AddMinutes(-1);

            var decided = FederatedStudyOutcomes.Decide(version, now);

            Assert.Equal(outcome is not null, decided);
            Assert.Equal(outcome, version.Outcome);
            Assert.Equal(reason, version.OutcomeReason);
            Assert.Equal(after, version.Parts.Select(p => p.Phase));
            Assert.Equal(outcome is null ? null : now, version.OutcomeAt);
            Assert.Equal(outcome == FederatedStudyOutcome.ReadyForAggregation ? now : null, version.ReadyAt);
            if (reason is "minimum_unreachable" or "timeout_below_minimum")
            {
                // One hospital needs its own release; several need 2.
                Assert.Contains(before.Length == 1 ? "at least 1" : "at least 2", version.OutcomeMessage);
            }
            if (reason == "minimum_unreachable")
            {
                // A released hospital has not "still" to release: the count covers both.
                Assert.Contains("released or can still release", version.OutcomeMessage);
            }
        }

        [Theory]
        [InlineData(FederatedStudyOutcome.ReadyForAggregation, 1440, true)]
        [InlineData(FederatedStudyOutcome.ReadyForAggregation, 1439, false)]
        [InlineData(FederatedStudyOutcome.Aggregated, 2000, false)]
        [InlineData(FederatedStudyOutcome.Incomplete, 2000, false)]
        public void TimeOutAggregation_fails_only_ready_versions_past_the_limit(FederatedStudyOutcome outcome, int minutesReady, bool timedOut)
        {
            var version = VersionWith(outcome, FederatedTaskPhase.Released, FederatedTaskPhase.Released);
            var now = Submitted.AddDays(1);
            version.ReadyAt = now.AddMinutes(-minutesReady);

            Assert.Equal(timedOut, FederatedStudyOutcomes.TimeOutAggregation(version, now, 1440));

            Assert.Equal(timedOut ? FederatedStudyOutcome.Failed : outcome, version.Outcome);
            Assert.Equal(timedOut ? "aggregation_timeout" : null, version.AggregationErrorCode);
            Assert.Equal(timedOut ? now : null, version.OutcomeAt);
        }

        [Fact]
        public void Decide_changes_nothing_once_there_is_an_outcome()
        {
            var version = VersionWith(FederatedStudyOutcome.Canceled, FederatedTaskPhase.Released, FederatedTaskPhase.Canceling);

            Assert.False(FederatedStudyOutcomes.Decide(version, version.DeadlineAt.AddDays(1)));
            Assert.Equal(FederatedStudyOutcome.Canceled, version.Outcome);
            Assert.Null(version.OutcomeAt);
        }

        [Fact]
        public void TesTaskJson_CannotChangeAfterSave()
        {
            using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
            var version = new FederatedStudyVersion { VersionId = Guid.NewGuid(), StudyId = "s", Version = 1, TesTaskJson = "{}" };
            db.FederatedStudyVersions.Add(version);
            db.SaveChanges();

            db.Entry(version).Property(x => x.TesTaskJson).CurrentValue = "{\"x\":1}";

            var error = Assert.Throws<InvalidOperationException>(() => db.SaveChanges());
            Assert.Contains("TesTaskJson", error.Message);
        }

        // Each released hospital's n is shown to DAAMS for the research environment's reviewer, as "<minimum" when below the minimum; nothing for a
        // hospital that hasn't released, or whose n wasn't kept. The pooled n is the sum of the released ones, so when exactly one
        // is below the minimum, the next-smallest is also hidden ("masked"): subtraction then only gives the sum of two.
        [Theory]
        [InlineData(10, "120,50", "120,50")]
        [InlineData(10, "120,4", "masked,<10")]
        [InlineData(10, "120,50,4", "120,masked,<10")]
        [InlineData(10, "120,10,50,4", "120,masked,50,<10")]   // 10 is at the minimum, not below it, and the next-smallest
        [InlineData(10, "120,4,3", "120,<10,<10")]             // two below: subtraction only gives their sum
        [InlineData(10, "4", "<10")]                           // one hospital: its result is released on its own anyway
        [InlineData(5, "120,4,10", "120,<5,masked")]
        public void Each_released_hospitals_n_is_shown_masked_below_the_minimum(int minimum, string ns, string expected)
        {
            var values = ns.Split(',').Select(long.Parse).ToList();
            var sites = Enumerable.Range(0, values.Count).Select(i => $"h{i}").ToList();
            var version = new FederatedStudyVersion
            {
                VersionId = Guid.NewGuid(), StudyId = "study-1", Version = 1, Sites = string.Join('|', sites), SubmittedAt = Submitted,
                DeadlineAt = Submitted.AddDays(7), TesTaskJson = "{}", Outcome = FederatedStudyOutcome.ReadyForAggregation,
                Parts = sites.Select((tre, i) => new FederatedTask { TaskId = Guid.NewGuid(), TreName = tre, Phase = FederatedTaskPhase.Released, ResultN = values[i] }).ToList()
            };

            var metadata = FederatedStudyVersions.ToTesTask(version, minimum).Logs![0].Metadata!;

            Assert.Equal(expected, string.Join(',', sites.Select(tre => metadata[$"hospital.{tre}.n"])));
        }

        /// <summary>
        /// Shown only once the version has an outcome, when no other hospital can release: a figure shown earlier could be
        /// masked by a later release, and subtracting it from the pooled n would undo the masking.
        /// </summary>
        [Fact]
        public void No_n_is_shown_before_the_outcome_or_for_a_hospital_that_hasnt_released_or_whose_n_wasnt_kept()
        {
            FederatedTask Part(string tre, FederatedTaskPhase phase, long? n) =>
                new() { TaskId = Guid.NewGuid(), TreName = tre, Phase = phase, ResultN = n };
            var version = new FederatedStudyVersion
            {
                VersionId = Guid.NewGuid(), StudyId = "study-1", Version = 1, Sites = "a|d|e|f", SubmittedAt = Submitted,
                DeadlineAt = Submitted.AddDays(7), TesTaskJson = "{}",
                Parts = [Part("a", FederatedTaskPhase.Released, 120), Part("d", FederatedTaskPhase.Released, null),
                    Part("e", FederatedTaskPhase.Running, 4), Part("f", FederatedTaskPhase.RejectedAtOutputApproval, 4)]
            };

            Assert.DoesNotContain(FederatedStudyVersions.ToTesTask(version).Logs![0].Metadata!.Keys, k => k.EndsWith(".n"));

            version.Outcome = FederatedStudyOutcome.ReadyForAggregation;
            var metadata = FederatedStudyVersions.ToTesTask(version).Logs![0].Metadata!;

            Assert.Equal("120", metadata["hospital.a.n"]);
            Assert.False(metadata.ContainsKey("hospital.d.n") || metadata.ContainsKey("hospital.e.n") || metadata.ContainsKey("hospital.f.n"));
        }
    }
}
