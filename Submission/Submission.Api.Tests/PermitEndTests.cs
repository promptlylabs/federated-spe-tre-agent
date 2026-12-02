using Submission.Api.Services;
using Xunit;

namespace Submission.Api.Tests
{
    /// <summary>A permit is valid until the end of its last day in Lisbon, summer time and winter time alike.</summary>
    public class PermitEndTests
    {
        [Theory]
        [InlineData("2026-12-31", "2027-01-01T00:00:00Z")] // winter: Lisbon is UTC+0
        [InlineData("2026-07-15", "2026-07-15T23:00:00Z")] // summer: Lisbon is UTC+1
        [InlineData("2026-03-28", "2026-03-29T00:00:00Z")] // summer time starts at 01:00 UTC on 29 March: midnight is still UTC+0
        [InlineData("2026-10-24", "2026-10-24T23:00:00Z")] // winter time starts at 01:00 UTC on 25 October: midnight is still UTC+1
        public void The_end_is_midnight_after_the_last_day_in_Lisbon(string lastDay, string endUtc)
        {
            var end = PermitEnd.EndUtc(DateOnly.Parse(lastDay))!.Value;

            Assert.Equal((DateTimeKind.Utc, DateTime.Parse(endUtc).ToUniversalTime()), (end.Kind, end));
        }
    }
}
