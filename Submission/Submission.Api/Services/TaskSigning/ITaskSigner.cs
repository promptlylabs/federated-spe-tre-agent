namespace Submission.Api.Services.TaskSigning
{
    /// <summary>Signs the bytes of a task's signature (ES256): the key never leaves the signer.</summary>
    public interface ITaskSigner
    {
        /// <summary>The id of the key version that signs now ("task-signing:&lt;n&gt;"), which goes in the signed header; null when the signer can't be reached (logged).</summary>
        Task<string?> CurrentKeyIdAsync(CancellationToken ct);

        /// <summary>The 64-byte signature (r‖s) by exactly that key version, or null when signing failed (logged).</summary>
        Task<byte[]?> SignAsync(string keyId, byte[] signingInput, CancellationToken ct);
    }
}
