using FiveSafesTes.Core.Models;
using FiveSafesTes.Core.Models.Enums;
using Data_Egress_API.Repositories.DbContexts;
using Data_Egress_API.Services;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Data_Egress_API.Tests;

// The Egress app holds a hospital's plaintext result and the researcher's code only while someone may still need them:
// until the decision has reached the Agent and KeepResultDays have passed, or until the TRE closed the request.
public class FederatedReviewRetentionTests
{
    private static readonly DateTime Now = new(2026, 12, 11, 12, 0, 0, DateTimeKind.Utc);
    private readonly string _dbName = Guid.NewGuid().ToString();

    private ApplicationDbContext NewDb() =>
        new(new DbContextOptionsBuilder<ApplicationDbContext>().UseInMemoryDatabase(_dbName).Options);

    private int Seed(string state, string? kind = EgressSubmission.FederatedKind)
    {
        using var db = NewDb();
        var row = new EgressSubmission
        {
            SubmissionId = Guid.NewGuid().ToString(),
            Kind = kind,
            Code = "print('hello')",
            ResultContent = "{\"n\":12}",
            ResultSha256 = "3f2a9c",
            Status = state == "waiting" ? EgressStatus.NotCompleted : EgressStatus.FullyApproved,
            Files = new List<EgressFile>()
        };
        switch (state)
        {
            case "delivered 31 days ago": row.Completed = Now.AddDays(-31); row.DecisionDelivered = true; break;
            case "delivered 29 days ago": row.Completed = Now.AddDays(-29); row.DecisionDelivered = true; break;
            case "decided, not delivered": row.Completed = Now.AddDays(-31); break;
            case "withdrawn": row.Status = EgressStatus.NotCompleted; row.TreClosedReason = "task cancelled"; break;
            case "refused 31 days ago": row.Completed = Now.AddDays(-31); row.TreClosedReason = "refused"; break;
            case "refused 29 days ago": row.Completed = Now.AddDays(-29); row.TreClosedReason = "refused"; break;
        }
        db.EgressSubmissions.Add(row);
        db.SaveChanges();
        return row.Id;
    }

    [Theory]
    [InlineData("delivered 31 days ago", true)]
    [InlineData("delivered 29 days ago", false)]
    [InlineData("decided, not delivered", false)]
    [InlineData("waiting", false)]
    [InlineData("withdrawn", true)]
    [InlineData("refused 31 days ago", true)]
    [InlineData("refused 29 days ago", false)]
    public async Task Result_and_code_are_cleared_only_once_no_one_needs_them(string state, bool cleared)
    {
        var id = Seed(state);

        using (var db = NewDb())
        {
            await FederatedReviewRetention.ClearEndedAsync(db, Now, keepDays: 30, default);
        }

        var row = NewDb().EgressSubmissions.Single(x => x.Id == id);
        Assert.Equal(cleared, row.ResultContent == null);
        Assert.Equal(cleared, row.Code == null);
        // The request, its decision and the hash stay, so the history still says what was decided on which bytes.
        Assert.Equal("3f2a9c", row.ResultSha256);
        Assert.Equal(cleared, row.ContentCleared);
    }

    [Fact]
    public async Task Native_requests_are_never_touched()
    {
        var id = Seed("delivered 31 days ago", kind: null);

        using (var db = NewDb())
        {
            await FederatedReviewRetention.ClearEndedAsync(db, Now, keepDays: 30, default);
        }

        Assert.NotNull(NewDb().EgressSubmissions.Single(x => x.Id == id).ResultContent);
    }
}
