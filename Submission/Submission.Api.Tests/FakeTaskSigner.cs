using System.Security.Cryptography;
using Submission.Api.Services.TaskSigning;

namespace Submission.Api.Tests
{
    /// <summary>Stands in for Vault Transit: signs with a key of its own (ES256, r‖s), or fails when told to.</summary>
    public sealed class FakeTaskSigner : ITaskSigner
    {
        public const string Kid = "task-signing:1";
        public ECDsa Key { get; } = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        public bool Fail { get; set; }

        public IReadOnlyDictionary<string, ECDsa> Trusted => new Dictionary<string, ECDsa> { [Kid] = Key };

        public Task<string?> CurrentKeyIdAsync(CancellationToken ct) => Task.FromResult<string?>(Fail ? null : Kid);

        public Task<byte[]?> SignAsync(string keyId, byte[] signingInput, CancellationToken ct) =>
            Task.FromResult<byte[]?>(Fail || keyId != Kid ? null : Key.SignData(signingInput, HashAlgorithmName.SHA256));
    }
}
