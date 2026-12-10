using System.Diagnostics;
using System.Text;
using Agent.Api.FederatedTasks;
using Agent.Api.Models;
using FiveSafesTes.Core.Models.FederatedTasks;
using Xunit;

namespace Agent.Api.Tests.FederatedTasks;

/// <summary>
/// The crypt4gh CLI round trip, with keys made by crypt4gh-keygen. Skipped where the CLI isn't installed (the Agent image
/// has it; the test command installs it: see the ANZE-6226 plan).
/// </summary>
public sealed class Crypt4ghCipherTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("c4gh-test").FullName;
    private static readonly string? Bin = FindOnPath("crypt4gh");

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private static string? FindOnPath(string name) =>
        (Environment.GetEnvironmentVariable("PATH") ?? "").Split(':').Select(d => Path.Combine(d, name)).FirstOrDefault(File.Exists);

    /// <summary>A key pair with this passphrase (keygen reads it twice from stdin).</summary>
    private (string Sk, string Pk) KeyPair(string name, string passphrase)
    {
        var sk = Path.Combine(_dir, name + ".sec");
        var pk = Path.Combine(_dir, name + ".pub");
        var start = new ProcessStartInfo(Bin! + "-keygen") { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in new[] { "-f", "--sk", sk, "--pk", pk }) start.ArgumentList.Add(a);
        using var p = Process.Start(start)!;
        p.StandardInput.Write($"{passphrase}\n{passphrase}\n");
        p.StandardInput.Close();
        p.WaitForExit();
        Assert.Equal(0, p.ExitCode);
        return (sk, pk);
    }

    private static Crypt4ghCipher Cipher(string? pk, string? sk = null, string? passphrase = null) => new(new FederatedTaskSettings
    {
        Crypt4ghPath = Bin!, AggregatorPublicKeyPath = pk, AggregatorPrivateKeyPath = sk, AggregatorKeyPassphrase = passphrase
    });

    private static readonly byte[] Result = Encoding.UTF8.GetBytes("{\"schemaVersion\":1,\"result\":{\"kind\":\"analysis\",\"n\":12}}");

    [SkippableFact]
    public async Task A_result_encrypted_to_the_aggregator_decrypts_to_the_same_bytes()
    {
        Skip.If(Bin == null, "crypt4gh is not installed");
        var (sk, pk) = KeyPair("aggregator", "pw");

        var encrypted = await Cipher(pk).EncryptAsync(Result, CancellationToken.None);

        Assert.NotEqual(Result, encrypted);
        Assert.Equal("crypt4gh", Encoding.ASCII.GetString(encrypted, 0, 8));
        Assert.Equal(Result, await Cipher(null, sk, "pw").DecryptAsync(encrypted, CancellationToken.None));
    }

    [SkippableFact]
    public async Task A_result_encrypted_to_another_key_does_not_decrypt()
    {
        Skip.If(Bin == null, "crypt4gh is not installed");
        var (sk, _) = KeyPair("aggregator", "pw");
        var (_, otherPk) = KeyPair("other", "pw");

        var encrypted = await Cipher(otherPk).EncryptAsync(Result, CancellationToken.None);

        Assert.Null(await Cipher(null, sk, "pw").DecryptAsync(encrypted, CancellationToken.None));
    }

    // A result near the size limit is larger than the pipe's buffer: with another key the CLI stops reading early, and the
    // result must still read as unreadable, not break the poll.
    [SkippableFact]
    public async Task A_large_result_encrypted_to_another_key_does_not_decrypt()
    {
        Skip.If(Bin == null, "crypt4gh is not installed");
        var (sk, _) = KeyPair("aggregator", "pw");
        var (_, otherPk) = KeyPair("other", "pw");
        var large = Enumerable.Repeat((byte)'x', FederatedResultLimits.MaxResultBytes).ToArray();

        var encrypted = await Cipher(otherPk).EncryptAsync(large, CancellationToken.None);

        Assert.Null(await Cipher(null, sk, "pw").DecryptAsync(encrypted, CancellationToken.None));
    }

    // A CLI that hangs is stopped after the time limit, so it can't hold up the poll; the work is tried again later.
    [Fact]
    public async Task A_hung_cli_is_stopped_after_the_time_limit()
    {
        var script = Path.Combine(_dir, "hang.sh");
        await File.WriteAllTextAsync(script, "#!/bin/sh\nsleep 30\n");
        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var key = Path.Combine(_dir, "key");
        await File.WriteAllTextAsync(key, "not a key");
        var cipher = new Crypt4ghCipher(new FederatedTaskSettings
        {
            Crypt4ghPath = script, Crypt4ghTimeoutSeconds = 1, AggregatorPublicKeyPath = key, AggregatorPrivateKeyPath = key
        });
        var watch = System.Diagnostics.Stopwatch.StartNew();

        await Assert.ThrowsAsync<ResultCipherException>(() => cipher.EncryptAsync(Result, CancellationToken.None));
        await Assert.ThrowsAsync<ResultCipherException>(() => cipher.DecryptAsync(Result, CancellationToken.None));

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10));
    }

    [SkippableFact]
    public async Task Without_the_public_key_nothing_is_encrypted()
    {
        Skip.If(Bin == null, "crypt4gh is not installed");

        await Assert.ThrowsAsync<ResultCipherException>(() => Cipher(Path.Combine(_dir, "missing.pub")).EncryptAsync(Result, CancellationToken.None));
        await Assert.ThrowsAsync<ResultCipherException>(() => Cipher(null).EncryptAsync(Result, CancellationToken.None));
    }
}
