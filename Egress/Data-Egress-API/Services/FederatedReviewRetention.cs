using Data_Egress_API.Repositories.DbContexts;
using FiveSafesTes.Core.Models;
using Microsoft.EntityFrameworkCore;
using Serilog;

namespace Data_Egress_API.Services
{
    /// <summary>How long the Egress app keeps a federated request's result and code once no one can still decide on it.</summary>
    public class FederatedReviewSettings
    {
        public const string SectionName = "FederatedReviewSettings";

        /// <summary>
        /// Days the plaintext result and the researcher's code are kept after the decision reached the Agent, or after
        /// a decision the TRE refused for good, so a reviewer can look back at a recent decision. 0 or less clears them
        /// at the next run. A request the TRE withdrew before a decision is cleared at the next run.
        /// </summary>
        public int KeepResultDays { get; set; } = 30;
    }

    /// <summary>
    /// Clears the plaintext result and the researcher's code of federated requests no one can still decide on. The
    /// request, its decision, reason and the result's SHA-256 stay, so the history still says what was decided on which bytes.
    /// </summary>
    public static class FederatedReviewRetention
    {
        /// <summary>Clears every ended request past its keep time; returns how many were cleared. Saves.</summary>
        public static async Task<int> ClearEndedAsync(ApplicationDbContext db, DateTime nowUtc, int keepDays, CancellationToken ct)
        {
            var before = nowUtc.AddDays(-Math.Max(0, keepDays));
            var ended = await db.EgressSubmissions
                .Where(x => x.Kind == EgressSubmission.FederatedKind && (x.ResultContent != null || x.Code != null))
                // Delivered, or closed by the TRE: no decision can still be made or sent. A closed request without a
                // decision (withdrawn) has no decision time and nothing to look back at.
                .Where(x => (x.DecisionDelivered || x.TreClosedReason != null) && (x.Completed == null || x.Completed <= before))
                .ToListAsync(ct);

            foreach (var row in ended)
            {
                row.ResultContent = null;
                row.Code = null;
            }

            if (ended.Count > 0)
            {
                await db.SaveChangesAsync(ct);
                Log.Information("{Function} Cleared the result and code of {Count} ended federated request(s)", "ClearEnded", ended.Count);
            }

            return ended.Count;
        }
    }

    /// <summary>Every hour (and at startup), clears the result and code of the federated requests past their keep time.</summary>
    public sealed class EndedReviewCleanup(IServiceScopeFactory scopes, FederatedReviewSettings settings) : BackgroundService
    {
        private static readonly TimeSpan Interval = TimeSpan.FromHours(1);

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            using var timer = new PeriodicTimer(Interval);
            do
            {
                try
                {
                    using var scope = scopes.CreateScope();
                    var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
                    await FederatedReviewRetention.ClearEndedAsync(db, DateTime.UtcNow, settings.KeepResultDays, stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    Log.Error(ex, "{Function} Crashed", "EndedReviewCleanup");
                }
            } while (await timer.WaitForNextTickAsync(stoppingToken));
        }
    }
}
