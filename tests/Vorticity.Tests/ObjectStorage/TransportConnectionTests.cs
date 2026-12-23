// What the transport does with the connection of an answer whose body nobody read, over plain HTTP against a server of the
// test's own, which counts the connections it accepts: a short body that arrives after its headers is read to its end and
// the connection used again, and a long one closes it with most of the body unread.
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.IO;
using Vorticity.ObjectStorage;
using Vorticity.ObjectStorage.Credentials;
using Vorticity.ObjectStorage.Http;
using Xunit;

namespace Vorticity.Tests.ObjectStorage;

public sealed class TransportConnectionTests
{
    private const string Missing = "<Error><Code>NoSuchKey</Code><Message>The specified key does not exist.</Message></Error>";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// Reads of a key no object is under, each 404 with its message sent once the reader has its answer, in chunks as S3
    /// sends it or with its length: the reads share a few connections, where each closed its own.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnswersWhoseShortBodyIsLeftUnreadShareTheirConnections(bool chunked)
    {
        const int Reads = 40;
        using SemaphoreSlim answered = new SemaphoreSlim(0);
        await using LoopbackServer server = new LoopbackServer(async (stream, closing) =>
        {
            await SendAsync(stream, "HTTP/1.1 404 Not Found\r\nContent-Type: application/xml\r\n"
                + (chunked ? "Transfer-Encoding: chunked\r\n\r\n" : $"Content-Length: {Missing.Length}\r\n\r\n"), closing);
            await answered.WaitAsync(closing);
            await SendAsync(stream, chunked ? $"{Missing.Length:x}\r\n{Missing}\r\n0\r\n\r\n" : Missing, closing);
        });
        await using S3ObjectStore store = new S3ObjectStore(new S3StoreOptions
        {
            Bucket = "lake",
            Region = "eu-west-3",
            Endpoint = server.Address,
            Credentials = StoreCredentials.AccessKey(S3Emulator.AccessKey, S3Emulator.Secret),
            Transport = new StoreTransportOptions { Proxy = new WebProxy() },
        });

        for (int i = 0; i < Reads; i++)
        {
            Assert.Null(await store.ReadIfPresentAsync($"commit/{i}", 0, new byte[64], null, Ct));
            answered.Release();
        }

        // A read sent before the connection of the one before it is back opens another, which the reads after it use too.
        Assert.InRange(server.Accepted, 1, Reads / 4);
    }

    /// <summary>
    /// A body of 64 MiB nobody reads past its headers: the connection closes with most of it unsent, and the next request
    /// opens another.
    /// </summary>
    [Fact]
    public async Task ALongBodyLeftUnreadClosesItsConnection()
    {
        const long Length = 64L << 20;
        TaskCompletionSource<long> sent = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using LoopbackServer server = new LoopbackServer(async (stream, closing) =>
        {
            if (sent.Task.IsCompleted)
            {
                await SendAsync(stream, "HTTP/1.1 200 OK\r\nContent-Length: 0\r\n\r\n", closing);
                return;
            }

            await SendAsync(stream, $"HTTP/1.1 200 OK\r\nContent-Length: {Length}\r\n\r\n", closing);
            long written = 0;
            try
            {
                for (byte[] block = new byte[64 << 10]; written < Length; written += block.Length)
                {
                    await stream.WriteAsync(block, closing);
                }
            }
            finally
            {
                sent.TrySetResult(written);
            }
        });
        await using HttpTransport transport = new HttpTransport(
            new StoreTransportOptions { Proxy = new WebProxy() }, "loopback", static (_, _) => throw new InvalidOperationException("Nothing is refused."));

        Assert.Equal(HttpStatusCode.OK, await StatusAsync());
        long abandoned = await sent.Task.WaitAsync(Ct);
        Assert.True(abandoned < Length, $"{abandoned} bytes of a body nobody reads were sent");
        Assert.Equal(HttpStatusCode.OK, await StatusAsync());
        Assert.Equal(2, server.Accepted);

        // The status alone, the answer given back with its body unread.
        async Task<HttpStatusCode> StatusAsync() => await transport.SendAsync(
            "GetObject",
            server.Address,
            static (address, _) => new ValueTask<HttpRequestMessage>(new HttpRequestMessage(HttpMethod.Get, address)),
            static (response, _, _) => new ValueTask<HttpStatusCode>(response.StatusCode),
            idempotent: true,
            Ct);
    }

    private static ValueTask SendAsync(NetworkStream stream, string text, CancellationToken cancellationToken) =>
        stream.WriteAsync(Encoding.ASCII.GetBytes(text), cancellationToken);

    /// <summary>
    /// A server of HTTP/1.1 on the loopback, for requests without a body: it counts the connections it accepts, and has the
    /// test write the answer of each request on its connection, which it keeps until the client closes it.
    /// </summary>
    private sealed class LoopbackServer : IAsyncDisposable
    {
        private readonly Socket _listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        private readonly CancellationTokenSource _closing = new CancellationTokenSource();
        private readonly Func<NetworkStream, CancellationToken, Task> _answer;
        private readonly Task _serving;
        private int _accepted;

        internal LoopbackServer(Func<NetworkStream, CancellationToken, Task> answer)
        {
            _answer = answer;
            _listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            _listener.Listen();
            Address = new Uri($"http://{_listener.LocalEndPoint}/");
            _serving = ServeAsync();
        }

        internal Uri Address { get; }

        internal int Accepted => Volatile.Read(ref _accepted);

        public async ValueTask DisposeAsync()
        {
            await _closing.CancelAsync();
            await _serving.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            _listener.Dispose();
            _closing.Dispose();
        }

        private async Task ServeAsync()
        {
            List<Task> connections = [];
            try
            {
                while (true)
                {
                    Socket connection = await _listener.AcceptAsync(_closing.Token);
                    Interlocked.Increment(ref _accepted);
                    connections.Add(AnswerAsync(connection));
                }
            }
            finally
            {
                // Each ends as its client closes it, or as the server does.
                await Task.WhenAll(connections).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }

        private async Task AnswerAsync(Socket connection)
        {
            connection.NoDelay = true;
            await using NetworkStream stream = new NetworkStream(connection, ownsSocket: true);
            byte[] request = new byte[16 << 10];
            int length = 0;
            while (await stream.ReadAsync(request.AsMemory(length), _closing.Token) is int read and > 0)
            {
                length += read;
                if (request.AsSpan(0, length).EndsWith("\r\n\r\n"u8))
                {
                    length = 0;
                    await _answer(stream, _closing.Token);
                }
            }
        }
    }
}
