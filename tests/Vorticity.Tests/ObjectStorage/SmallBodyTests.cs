// A store reads a service's small answers, a listing's page, an error, a token, whole into a pooled array, up to a limit
// that keeps a hostile or broken service from making it hold more. The pool hands arrays longer than asked, so the limit is
// the bytes read, never the array's length.
using System;
using System.IO.Pipelines;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using Vorticity.IO;
using Vorticity.ObjectStorage;
using Vorticity.ObjectStorage.Http;
using Xunit;

namespace Vorticity.Tests.ObjectStorage;

public sealed class SmallBodyTests
{
    [Theory]
    [InlineData(1_000, 1_000, true)]
    [InlineData(1_000, 1_001, false)]
    [InlineData(1_000, 1_010, false)]
    [InlineData(1_000, 1_500, false)]
    [InlineData(100_000, 100_100, false)]
    public async Task ABodyOfNoAnnouncedLengthIsReadUpToItsLimitAndNoFurther(int limit, int length, bool taken)
    {
        await using HttpTransport transport = new HttpTransport(new StoreTransportOptions(), "test", (_, _) => ValueTask.FromResult(default(ServiceError)));
        Pipe body = new Pipe(new PipeOptions(pauseWriterThreshold: 0));
        await body.Writer.WriteAsync(new byte[length], TestContext.Current.CancellationToken);
        await body.Writer.CompleteAsync();
        using HttpResponseMessage response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(body.Reader.AsStream()) };
        Assert.Null(response.Content.Headers.ContentLength);

        if (taken)
        {
            (byte[] bytes, int read) = await transport.ReadSmallBodyAsync(response, limit, TestContext.Current.CancellationToken);
            Assert.Equal(length, read);
            VortexBytePool.Instance.Return(bytes);
            return;
        }

        ObjectStoreException refused = await Assert.ThrowsAsync<ObjectStoreException>(
            async () => await transport.ReadSmallBodyAsync(response, limit, TestContext.Current.CancellationToken));
        Assert.Contains($"past {limit} bytes", refused.Message, StringComparison.Ordinal);
    }
}
