using System.Text;
using AcerToolkit.Lib.Ipc;
using Nerdbank.Streams;
using StreamJsonRpc;

namespace AcerToolkit.Tests;

public sealed class MessageSizeLimitStreamTests
{
    private static byte[] Message(string body, string? headers = null) =>
        Encoding.ASCII.GetBytes((headers ?? $"Content-Length: {body.Length}\r\n\r\n") + body);

    /// <summary>Reads <paramref name="data"/> through the limit a few bytes at a time, so the framing spans reads.</summary>
    private static byte[] ReadThrough(byte[] data, long limit)
    {
        using var stream = new MessageSizeLimitStream(new MemoryStream(data), limit);
        var read = new MemoryStream();
        var buffer = new byte[7];
        int n;
        while ((n = stream.Read(buffer, 0, buffer.Length)) > 0)
            read.Write(buffer, 0, n);
        return read.ToArray();
    }

    [Fact]
    public void Messages_up_to_the_limit_pass_through()
    {
        byte[] data = [.. Message(new string('a', 100)), .. Message("{}", "Content-Type: application/json\r\ncontent-length:  2\r\n\r\n"), .. Message("")];
        Assert.Equal(data, ReadThrough(data, 100));
    }

    [Fact]
    public void A_message_over_the_limit_fails_the_read()
    {
        var ex = Assert.Throws<InvalidDataException>(() => ReadThrough([.. Message("ok"), .. Message(new string('a', 101))], 100));
        Assert.Contains("101 bytes", ex.Message);
    }

    [Theory]
    [InlineData("Content-Type: application/json\r\n\r\n")]
    [InlineData("Content-Length: lots\r\n\r\n")]
    [InlineData("Content-Length: -5\r\n\r\n")]
    public void Headers_without_a_length_fail_the_read(string headers) =>
        Assert.Throws<InvalidDataException>(() => ReadThrough(Message("abc", headers), 100));

    [Fact]
    public void Headers_that_never_end_fail_the_read() =>
        Assert.Throws<InvalidDataException>(() => ReadThrough(Encoding.ASCII.GetBytes(new string('x', MessageSizeLimitStream.MaxHeaderBytes + 1)), 100));

    [Fact]
    public void Writes_pass_through()
    {
        var inner = new MemoryStream();
        using var stream = new MessageSizeLimitStream(inner, 10);
        stream.Write(Message(new string('a', 1000)));
        Assert.Equal(1000 + "Content-Length: 1000\r\n\r\n".Length, inner.Length);
    }

    [Fact]
    public async Task A_client_sending_too_much_is_cut_off_and_others_are_served()
    {
        var (serverEnd, clientEnd) = FullDuplexStream.CreatePair();
        using var server = ToolkitPipe.CreateRpc(new MessageSizeLimitStream(serverEnd, 1024));
        server.AddLocalRpcMethod("Echo", new Func<string, string>(text => text));
        server.StartListening();
        using var client = ToolkitPipe.CreateRpc(clientEnd);
        client.StartListening();

        Assert.Equal("hello", await client.InvokeAsync<string>("Echo", "hello").WaitAsync(TimeSpan.FromSeconds(10)));
        await Assert.ThrowsAnyAsync<ConnectionLostException>(() => client.InvokeAsync<string>("Echo", new string('x', 2000)).WaitAsync(TimeSpan.FromSeconds(10)));
    }
}
