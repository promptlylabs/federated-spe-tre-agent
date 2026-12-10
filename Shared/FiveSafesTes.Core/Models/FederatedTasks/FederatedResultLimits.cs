using System.Text.RegularExpressions;

namespace FiveSafesTes.Core.Models.FederatedTasks
{
    public static class FederatedResultLimits
    {
        /// <summary>A release's Signature: a compact ES256 JWS over a few short claims is under 1 KB; anything this long is refused.</summary>
        public const int MaxSignatureLength = 4096;

        // The Agent checks a result document against this limit before it saves it, so a file over
        // MaxReportRequestBytes, which Submission refuses as invalid_task, is never sent.
        public const int MaxResultBytes = 65536;
        public const int MaxReportRequestBytes = 73728;

        /// <summary>
        /// A released result as sent: the crypt4gh encryption of a document of at most <see cref="MaxResultBytes"/> (its
        /// header plus 28 bytes per 64 KiB segment), so a little more than the document.
        /// </summary>
        public const int MaxEncryptedResultBytes = MaxResultBytes + 1024;
        public const int MaxErrorMessageLength = 512;
        public const int MaxJsonDepth = 16;

        /// <summary>
        /// Longest string field in a result document. Enqueue applies it to the tags copied into the document
        /// (fed.sites, fed.study_id), so a task that could never be reported is never queued.
        /// </summary>
        public const int MaxStringLength = 1024;

        public static readonly Regex ErrorCodePattern = new(@"^[a-z_]{1,64}\z", RegexOptions.Compiled);

        /// <summary>Null or empty is valid; otherwise at most 512 chars and no control characters.</summary>
        public static bool IsValidErrorMessage(string? message)
        {
            if (string.IsNullOrEmpty(message))
            {
                return true;
            }

            return message.Length <= MaxErrorMessageLength && !message.Any(char.IsControl);
        }

        public static string TruncateErrorMessage(string message) =>
            message.Length <= MaxErrorMessageLength ? message : message[..MaxErrorMessageLength];
    }
}
