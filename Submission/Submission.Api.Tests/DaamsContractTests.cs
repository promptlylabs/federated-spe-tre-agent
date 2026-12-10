using System.Text.RegularExpressions;
using FiveSafesTes.Core.Models.FederatedTasks;
using Xunit;

namespace Submission.Api.Tests
{
    /// <summary>
    /// What DAAMS reads is a contract: these tests fail when an error code is added, renamed or removed without the frozen
    /// list here and the table in docs/federated-tasks.md ("Error codes") changing with it.
    /// </summary>
    public class DaamsContractTests
    {
        private static readonly string[] Frozen =
        [
            "aggregate_missing", "aggregation_timeout", "ambiguous_dataset", "code_error", "code_hash_mismatch", "code_too_large",
            "dataset_not_found", "dataset_too_large", "image_not_approved", "internal_error", "invalid_dataset",
            "invalid_dataset_name", "invalid_key", "invalid_result", "invalid_schema", "invalid_signature", "invalid_task", "invalid_transition", "out_of_memory",
            "permit_expired", "permit_mismatch", "permit_missing", "permit_not_started", "permit_revoked", "permit_unavailable", "rejected_by_reviewer",
            "request_id_conflict", "result_changed_after_review", "result_not_found", "result_too_large", "result_unreadable", "run_failed",
            "schema_mismatch", "schema_not_found", "signing_unavailable", "small_numbers", "storage_unavailable", "study_not_found",
            "study_version_open", "task_already_finished", "task_already_reported", "task_busy", "task_canceling",
            "task_not_found", "timeout", "tre_renamed", "unknown_hospital", "unsafe_code"
        ];

        [Fact]
        public void The_error_codes_are_frozen()
        {
            Assert.Equal(Frozen, FederatedTaskErrorCodes.All.Order(StringComparer.Ordinal));
        }

        [Fact]
        public void The_docs_list_every_error_code()
        {
            var docs = File.ReadAllText(Path.Combine(RepoRoot(), "docs", "federated-tasks.md"));
            var section = docs[docs.IndexOf("### Error codes", StringComparison.Ordinal)..];
            section = section[..section.IndexOf("\n## ", StringComparison.Ordinal)];
            var listed = Regex.Matches(section, @"^\| `([a-z_]+)` \|", RegexOptions.Multiline).Select(m => m.Groups[1].Value);

            Assert.Equal(Frozen, listed.Order(StringComparer.Ordinal));
        }

        private static string RepoRoot()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null && !File.Exists(Path.Combine(dir.FullName, "docs", "federated-tasks.md"))) dir = dir.Parent;
            return dir?.FullName ?? throw new InvalidOperationException("repository root not found");
        }
    }
}
