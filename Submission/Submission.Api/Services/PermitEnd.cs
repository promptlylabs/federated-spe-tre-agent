using Serilog;

namespace Submission.Api.Services
{
    /// <summary>
    /// When a data permit ends: DAAMS's endDate is inclusive, so the permit is valid until midnight after its last day in
    /// Lisbon, summer time and winter time alike.
    /// </summary>
    public static class PermitEnd
    {
        private static readonly TimeZoneInfo? Lisbon = Find();

        /// <summary>False when the server has no time zone data for Europe/Lisbon: a permit's end can't be computed.</summary>
        public static bool LisbonKnown => Lisbon != null;

        /// <summary>Midnight after <paramref name="lastDay"/> in Lisbon, as UTC; null when Lisbon's time zone is unknown.</summary>
        public static DateTime? EndUtc(DateOnly lastDay) =>
            Lisbon == null ? null : TimeZoneInfo.ConvertTimeToUtc(lastDay.AddDays(1).ToDateTime(TimeOnly.MinValue), Lisbon);

        private static TimeZoneInfo? Find()
        {
            try
            {
                return TimeZoneInfo.FindSystemTimeZoneById("Europe/Lisbon");
            }
            catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
            {
                Log.Error(ex, "The time zone Europe/Lisbon is not available: studies under a permit with an end date are refused");
                return null;
            }
        }
    }
}
