using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using System.Reflection;
using FiveSafesTes.Core.Models.Enums;

namespace FiveSafesTes.Core.Models
{
    public class EgressSubmission
    {
        public int Id { get; set; }
        public string? SubmissionId { get; set; }
        public EgressStatus Status { get; set; }
        public string? OutputBucket { get; set; }

       

        public DateTime? Completed { get; set; }
        public string? Reviewer { get; set; }
        public virtual List<EgressFile> Files { get; set; }

        public string? tesId { get; set; }

        public string? Name { get; set; } 

        // Federated review context (set by the TRE Agent; null on native egress rows).
        public string? Kind { get; set; }
        public virtual FederatedStudy? Study { get; set; }
        public string? Code { get; set; }
        public string? ResultContent { get; set; }
        public string? ResultSha256 { get; set; }
        public string? DecisionReason { get; set; }
        public bool DecisionDelivered { get; set; }
        /// <summary>
        /// Set when the TRE closed the request: it withdrew it before a decision, or it refused the decision for good.
        /// A closed request cannot be decided and its decision is not sent again.
        /// </summary>
        public string? TreClosedReason { get; set; }

        public const string FederatedKind = "federated";

        [NotMapped]
        public bool IsFederated => Kind == FederatedKind;

        /// <summary>
        /// True once the Egress app cleared the result and the code of this ended federated request (FederatedReviewSettings).
        /// A registered request always has a result, so a federated row without one was cleared.
        /// </summary>
        [NotMapped]
        public bool ContentCleared => IsFederated && ResultContent == null;
        
        public string EgressStatusDisplay
        {
            get
            {
                var enumType = typeof(EgressStatus);
                var memberInfo = enumType.GetMember(Status.ToString());
                var displayAttribute = memberInfo.FirstOrDefault()?.GetCustomAttribute<DisplayAttribute>();

                return displayAttribute?.Name ?? Status.ToString();
            }
        }

        public string EgressID()
        {
            if (string.IsNullOrEmpty(tesId))
            {
                return SubmissionId;
            }
            else
            {
                return tesId;
            }
        }
    }
}
