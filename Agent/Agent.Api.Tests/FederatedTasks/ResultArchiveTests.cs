using System.Formats.Tar;
using System.Text;
using Agent.Api.FederatedTasks;
using Xunit;

namespace Agent.Api.Tests.FederatedTasks;

/// <summary>Reading result.json out of the tar archive Docker returns for /outputs/result.json.</summary>
public class ResultArchiveTests
{
    private static MemoryStream Archive(string name, byte[] content)
    {
        var tar = new MemoryStream();
        using (var writer = new TarWriter(tar, leaveOpen: true))
        {
            writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, name) { DataStream = new MemoryStream(content) });
        }

        tar.Position = 0;
        return tar;
    }

    /// <summary>Like Docker.DotNet's chunked response stream: a zero-length read throws EndOfStreamException.</summary>
    private sealed class NoZeroLengthReads(Stream inner) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count) =>
            count == 0 ? throw new EndOfStreamException() : inner.Read(buffer, offset, count);

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
            count == 0 ? throw new EndOfStreamException() : inner.ReadAsync(buffer, offset, count, ct);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(8)]
    [InlineData(1000)]
    [InlineData(65_536)]
    public async Task Reads_the_file_without_a_zero_length_read(int size)
    {
        var content = Encoding.ASCII.GetBytes(new string('x', size));

        var read = await DockerCodeRunner.ReadResultArchiveAsync(
            new NoZeroLengthReads(Archive("result.json", content)), 65_536, CancellationToken.None);

        Assert.False(read.TooLarge);
        Assert.Equal(content, read.Bytes);
    }

    [Fact]
    public async Task A_file_over_the_limit_is_too_large()
    {
        var read = await DockerCodeRunner.ReadResultArchiveAsync(
            new NoZeroLengthReads(Archive("result.json", new byte[11])), 10, CancellationToken.None);

        Assert.True(read.TooLarge);
        Assert.Null(read.Bytes);
    }
}
