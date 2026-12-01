namespace Submission.Api.Services.TaskSigning
{
    /// <summary>Signs the bytes of a task's signature (ES256): the key never leaves the signer.</summary>
    public interface ITaskSigner
    {
        /// <summary>The key's id (its version, as "task-signing:&lt;n&gt;") and the 64-byte signature, or null when signing failed (logged).</summary>
        Task<(string Kid, byte[] Signature)?> SignAsync(byte[] signingInput, CancellationToken ct);
    }
}
