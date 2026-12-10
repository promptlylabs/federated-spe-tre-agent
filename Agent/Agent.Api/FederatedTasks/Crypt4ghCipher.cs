using System.Diagnostics;
using Agent.Api.Models;
using Serilog;

namespace Agent.Api.FederatedTasks
{
    /// <summary>
    /// Encrypts a hospital's released result so only the aggregator can read it, and decrypts it at the aggregator. GA4GH
    /// crypt4gh, through its reference CLI: no cryptography of our own.
    /// </summary>
    public interface IResultCipher
    {
        /// <summary>To the aggregator's public key. Throws <see cref="ResultCipherException"/> without the key or when the CLI fails.</summary>
        Task<byte[]> EncryptAsync(byte[] plaintext, CancellationToken ct);

        /// <summary>
        /// With the aggregator's private key. Null when the bytes can't be decrypted with it (another key, a damaged file, a
        /// wrong passphrase); throws <see cref="ResultCipherException"/> when the key is missing or the CLI can't run.
        /// </summary>
        Task<byte[]?> DecryptAsync(byte[] ciphertext, CancellationToken ct);
    }

    public sealed class ResultCipherException(string message) : Exception(message);

    /// <summary>Runs the crypt4gh CLI with the bytes on stdin and stdout: nothing is written to disk.</summary>
    public sealed class Crypt4ghCipher(FederatedTaskSettings settings) : IResultCipher
    {
        public async Task<byte[]> EncryptAsync(byte[] plaintext, CancellationToken ct)
        {
            var key = settings.AggregatorPublicKeyPath;
            if (string.IsNullOrWhiteSpace(key) || !File.Exists(key))
                throw new ResultCipherException("FederatedTaskSettings:AggregatorPublicKeyPath is not set or the file does not exist");

            var (code, output, error) = await RunAsync(["encrypt", "--recipient_pk", key], plaintext, null, ct);
            if (code != 0 || output.Length == 0)
                throw new ResultCipherException($"crypt4gh encrypt failed (exit {code}): {LastLine(error)}");
            return output;
        }

        public async Task<byte[]?> DecryptAsync(byte[] ciphertext, CancellationToken ct)
        {
            var key = settings.AggregatorPrivateKeyPath;
            if (string.IsNullOrWhiteSpace(key) || !File.Exists(key))
                throw new ResultCipherException("FederatedTaskSettings:AggregatorPrivateKeyPath is not set or the file does not exist");

            var (code, output, error) = await RunAsync(["decrypt", "--sk", key], ciphertext, settings.AggregatorKeyPassphrase, ct);
            if (code == 0) return output;
            // The CLI's own message (never the data): the key doesn't match, the file is damaged, or the passphrase is wrong.
            Log.Warning("Federated tasks: crypt4gh could not decrypt a result (exit {Code}): {Error}", code, LastLine(error));
            return null;
        }

        private async Task<(int Code, byte[] Output, string Error)> RunAsync(string[] args, byte[] input, string? passphrase, CancellationToken ct)
        {
            var start = new ProcessStartInfo(settings.Crypt4ghPath)
            {
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false
            };
            foreach (var a in args) start.ArgumentList.Add(a);
            start.Environment.Remove("C4GH_PASSPHRASE");
            if (passphrase != null) start.Environment["C4GH_PASSPHRASE"] = passphrase;

            using var process = new Process { StartInfo = start };
            try
            {
                process.Start();
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                throw new ResultCipherException($"crypt4gh at {settings.Crypt4ghPath} could not be started: {ex.Message}");
            }

            using var output = new MemoryStream();
            var copy = process.StandardOutput.BaseStream.CopyToAsync(output, ct);
            var error = process.StandardError.ReadToEndAsync(ct);
            await process.StandardInput.BaseStream.WriteAsync(input, ct);
            process.StandardInput.Close();
            await Task.WhenAll(copy, error);
            await process.WaitForExitAsync(ct);
            return (process.ExitCode, output.ToArray(), await error);
        }

        private static string LastLine(string text) =>
            text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault() ?? "";
    }
}
