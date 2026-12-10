using FiveSafesTes.Core.Models.Enums;

namespace Data_Egress_UI.Helpers
{
    /// <summary>A request's title: the study's name, else "Study <id>" for a federated request, else its own name.</summary>
    public static class RequestTitle
    {
        public static string For(FiveSafesTes.Core.Models.EgressSubmission egress) =>
            egress.Study?.Name is { Length: > 0 } name ? name
            : egress.IsFederated && egress.Study?.Id is { Length: > 0 } id ? $"Study {id}"
            : egress.Name is { Length: > 0 } own ? own
            : $"Request #{egress.EgressID()}";
    }

    /// <summary>How a request's status is shown: its words and the pill's colour (ok, warn, bad).</summary>
    public static class EgressStatusPill
    {
        public static (string Text, string Css) For(EgressStatus status) => status switch
        {
            EgressStatus.NotCompleted => ("Waiting for review", "warn"),
            EgressStatus.FullyApproved => ("Approved", "ok"),
            EgressStatus.FullyRejected => ("Rejected", "bad"),
            EgressStatus.PartiallyApproved => ("Partly approved", "warn"),
            _ => (status.ToString(), "neutral")
        };
    }
}
