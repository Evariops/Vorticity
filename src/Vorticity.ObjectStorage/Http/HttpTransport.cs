using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.IO;

namespace Vorticity.ObjectStorage.Http;

/// <summary>
/// A store's requests over the platform's <see cref="HttpClient"/>: its connections, the deadlines of
/// each attempt, and its retries with their budget. What a request means is the store's; when to send
/// it again is this class's.
/// </summary>
/// <remarks>
/// <para>
/// Each attempt builds its request afresh, signed for the moment it is sent, and is given a deadline
/// for the first byte of its answer, counted from the end of its body when it sends one: the body goes
/// under the stall deadline, pushed back by every slice the connection takes, so that a slow link
/// slows a put rather than failing it. An answer's body is read by the store's own code, under the
/// stall deadline too. A request that may be sent again (a read, a head, a listing, a delete, a put
/// whose outcome a head can prove) is retried on a service failure, a throttle, a connection lost or a
/// deadline missed, with exponential backoff and full jitter, while the store's budget allows. One that
/// may not is sent again only when it was not applied: throttled, or cut short before its body ended.
/// </para>
/// <para>
/// The handler is the platform's: it opens connections as it does for any client, under a deadline of
/// their own, reads to its end the short body of an answer whose status said all, closes rather than
/// drains a longer one abandoned before its end, follows no redirect and keeps no cookie.
/// </para>
/// </remarks>
internal sealed class HttpTransport : IAsyncDisposable
{
    private readonly HttpClient _client;

    // The flows that outlive the puts that started them, the abort of an upload whose start's answer was on its way.
    private readonly List<Task> _outlived = [];
    private readonly StoreTransportOptions _options;
    private readonly string _provider;
    private readonly Func<HttpResponseMessage, CancellationToken, ValueTask<ServiceError>> _readError;
    private readonly RetryBudget _budget = new RetryBudget();

    // How long the service takes to answer a read, which sends nothing.
    private readonly FirstByteWait _firstBytes = new FirstByteWait();
    private readonly ConcurrencyLimit _limit;

    // The process's budget, which the stores share, and this store's own rate under it, which its service's throttles halve.
    private readonly RequestBudget _requests;
    private readonly RequestBudget _rate;

    /// <summary>A transport for one store.</summary>
    /// <param name="options">Its connections, deadlines and retries.</param>
    /// <param name="provider">The provider's name, for the instruments' tags.</param>
    /// <param name="readError">Reads what the service said in a refusal's body.</param>
    /// <param name="handler">A handler to send through instead of the platform's, which tests give; the transport does not dispose it.</param>
    internal HttpTransport(
        StoreTransportOptions options,
        string provider,
        Func<HttpResponseMessage, CancellationToken, ValueTask<ServiceError>> readError,
        HttpMessageHandler? handler = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        _options = options;
        _provider = provider;
        _readError = readError;
        _client = handler is null
            ? new HttpClient(CreateHandler(options), disposeHandler: true)
            : new HttpClient(handler, disposeHandler: false);
        _client.Timeout = Timeout.InfiniteTimeSpan;
        _client.DefaultRequestVersion = HttpVersion.Version11;
        _client.DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower;
        _limit = new ConcurrencyLimit(options.MaxConnections, options.TimeProvider);
        _requests = options.RequestBudget ?? RequestBudget.Process;
        _rate = RequestBudget.ForStore(_requests.RequestsPerSecond, options.TimeProvider);
    }

    /// <summary>The budget's tokens left, for tests.</summary>
    internal int BudgetLeft => _budget.Tokens;

    /// <summary>The requests in flight the store allows now, halved by a throttle.</summary>
    internal int ConcurrencyLimit => _limit.Limit;

    /// <summary>The requests a second the store sends now at most, under the budget's, halved by a throttle.</summary>
    internal double RequestRate => _rate.CurrentRequestsPerSecond;

    /// <summary>
    /// A token for a request that its caller's giving up must not cut short, the start of an upload, which its answer
    /// alone names: cancelled by nothing until <see cref="Outlive"/> gives it the abort's deadline.
    /// </summary>
    internal CancellationTokenSource Outliving() => new CancellationTokenSource(Timeout.InfiniteTimeSpan, _options.TimeProvider);

    /// <summary>
    /// A deadline <paramref name="after"/> from now on the options' clock, as every other wait of the transport, cancelled
    /// too by <paramref name="cancellationToken"/> through <paramref name="joined"/>, which the caller disposes before it:
    /// a linked source keeps the system's clock, which a test's cannot move.
    /// </summary>
    private CancellationTokenSource Deadline(TimeSpan after, CancellationToken cancellationToken, out CancellationTokenRegistration joined)
    {
        CancellationTokenSource deadline = new CancellationTokenSource(after, _options.TimeProvider);
        joined = cancellationToken.UnsafeRegister(static source => ((CancellationTokenSource)source!).Cancel(), deadline);
        return deadline;
    }

    /// <summary>The stall deadline of a body's read, as <see cref="Deadline"/> makes one.</summary>
    private CancellationTokenSource Stall(CancellationToken cancellationToken, out CancellationTokenRegistration joined) =>
        Deadline(_options.StallTimeout, cancellationToken, out joined);

    /// <summary>
    /// Gives a token of <see cref="Outliving"/> the abort's deadline from now, its caller having given up, and keeps
    /// <paramref name="flow"/>, what goes on under it past the caller, to be awaited as the transport closes.
    /// </summary>
    internal void Outlive(CancellationTokenSource outliving, Task flow)
    {
        outliving.CancelAfter(_options.AbortTimeout);
        lock (_outlived)
        {
            _outlived.RemoveAll(static ended => ended.IsCompleted);
            _outlived.Add(flow);
        }
    }

    /// <summary>
    /// Waits for the flows that outlive the puts that started them, each under the abort's deadline, then closes the
    /// connections: an abort is sent before the client it goes through is gone.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        Task[] outlived;
        lock (_outlived)
        {
            outlived = [.. _outlived];
            _outlived.Clear();
        }

        // Each catches what an abort may meet, and counts an upload it leaves: nothing is left to observe.
        await Task.WhenAll(outlived).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        _client.Dispose();
    }

    /// <summary>
    /// Sends a request built by <paramref name="build"/> and hands its answer to
    /// <paramref name="consume"/>, sending it again while a failure may be cured and the budget allows.
    /// </summary>
    /// <typeparam name="TState">What the request is built from, passed to both delegates so that neither captures it.</typeparam>
    /// <typeparam name="TResult">What <paramref name="consume"/> makes of the answer.</typeparam>
    /// <param name="operation">The operation, for the instruments and the messages.</param>
    /// <param name="state">What the request is built from.</param>
    /// <param name="build">Builds one attempt's request, signed.</param>
    /// <param name="consume">
    /// Reads an answer whose status is not a service failure, body included, and maps it; throws
    /// <see cref="StoreRetryException"/> to ask for another attempt. The transport disposes the answer.
    /// </param>
    /// <param name="idempotent">Whether the request may be sent again after it may have reached the service.</param>
    /// <param name="cancellationToken">Cancels the request and its retries.</param>
    /// <returns>What <paramref name="consume"/> returned.</returns>
    /// <exception cref="ObjectStoreException">The service failed, or the connection did, past the attempts or the budget.</exception>
    internal async ValueTask<TResult> SendAsync<TState, TResult>(
        string operation,
        TState state,
        Func<TState, CancellationToken, ValueTask<HttpRequestMessage>> build,
        Func<HttpResponseMessage, TState, CancellationToken, ValueTask<TResult>> consume,
        bool idempotent,
        CancellationToken cancellationToken)
    {
        for (int attempt = 1; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int cost;
            string failure;
            Exception? cause = null;
            ServiceError? refused = null;
            HttpResponseMessage? response = null;
            bool notApplied = false;
            bool goesAtOnce = false;
            await _limit.EnterAsync(cancellationToken).ConfigureAwait(false);
            int episode = _limit.Episode;

            // The store's place and its turn first, then the process's: the budget every store of the process shares.
            try
            {
                await _rate.EnterAsync(cancellationToken).ConfigureAwait(false);
                await _requests.EnterAsync(cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                _limit.Exit();
                throw;
            }

            int budgeted = _rate.Episode;
            long started = _options.TimeProvider.GetTimestamp();
            TimeSpan wait = attempt == 1 && idempotent && _options.MaxAttempts > 1 ? _firstBytes.Of(_options.FirstByteTimeout) : _options.FirstByteTimeout;
            try
            {
                (response, bool isRead) = await FirstByteAsync(state, build, wait, cancellationToken).ConfigureAwait(false);
                TimeSpan elapsed = _options.TimeProvider.GetElapsedTime(started);
                StoreTelemetry.FirstByteAfter(elapsed.TotalMilliseconds, operation, _provider);
                if (isRead)
                {
                    _firstBytes.Answered(elapsed);
                }

                int status = (int)response.StatusCode;
                StoreTelemetry.Request(operation, _provider, status);
                if (!ServiceError.IsRetryable(status))
                {
                    TResult result = await consume(response, state, cancellationToken).ConfigureAwait(false);
                    _budget.Succeeded();
                    _limit.Succeeded();
                    _rate.Succeeded();
                    return result;
                }

                ServiceError error = await _readError(response, cancellationToken).ConfigureAwait(false);
                refused = error;
                if (error.IsThrottle)
                {
                    // A throttle refuses a request before the service applies it: even one that may not
                    // be sent twice goes again, without asking the service what became of it.
                    StoreTelemetry.Throttled();
                    _limit.Throttled(episode);
                    _rate.Throttled(budgeted);
                    notApplied = true;
                }

                failure = error.ToString();
                cost = RetryBudget.RetryCost;
            }
            catch (StoreRetryException retry)
            {
                failure = retry.Message;
                cause = retry.InnerException ?? retry;
                cost = retry.Cost;
                notApplied = retry.NotApplied;
            }
            catch (OperationCanceledException timeout) when (!cancellationToken.IsCancellationRequested)
            {
                StoreTelemetry.Request(operation, _provider, 0);
                failure = $"no answer within {wait.TotalSeconds:0.###} s";
                cause = timeout;
                cost = RetryBudget.TimeoutCost;
                goesAtOnce = wait < _options.FirstByteTimeout;
            }
            catch (Exception lost) when (lost is HttpRequestException or IOException or SocketException)
            {
                StoreTelemetry.Request(operation, _provider, 0);
                failure = lost.Message;
                cause = lost;
                cost = RetryBudget.RetryCost;
            }
            finally
            {
                response?.Dispose();
                _requests.Exit();
                _limit.Exit();
            }

            if (!idempotent && !notApplied)
            {
                // The request may have been applied: its store asks the service what became of it.
                throw new StoreAnswerLostException($"{operation} failed after it may have reached the service: {failure}", cause ?? new IOException(failure));
            }

            if (attempt >= _options.MaxAttempts || (cost > 0 && !_budget.TrySpend(cost)))
            {
                string why = attempt >= _options.MaxAttempts ? $"after {attempt} attempts" : "the store's retry budget is spent";
                throw new ObjectStoreException($"{operation} failed {why}: {failure}", cause ?? new IOException(failure))
                {
                    StatusCode = refused?.Status ?? 0,
                    ErrorCode = refused?.Code,
                    RequestId = refused?.RequestId,
                };
            }

            StoreTelemetry.Retried();
            await DelayAsync(cost == 0 || goesAtOnce ? 0 : attempt, refused, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Sends one attempt's request and waits for its answer's headers, and whether it sent no body: <paramref name="wait"/> then,
    /// or, for a body of the store's, under the stall deadline while the body goes and the first-byte deadline from its end.
    /// </summary>
    /// <exception cref="StoreRetryException">The deadline passed before the body ended, so the service never applied it.</exception>
    private async ValueTask<(HttpResponseMessage Response, bool IsRead)> FirstByteAsync<TState>(
        TState state, Func<TState, CancellationToken, ValueTask<HttpRequestMessage>> build, TimeSpan wait, CancellationToken cancellationToken)
    {
        HttpRequestMessage request = await build(state, cancellationToken).ConfigureAwait(false);
        SequenceContent? body = request.Content as SequenceContent;

        bool isRead = request.Content is null;
        using CancellationTokenSource deadline = Deadline(isRead ? wait : _options.FirstByteTimeout, cancellationToken, out CancellationTokenRegistration joined);
        using CancellationTokenRegistration held = joined;
        body?.Watch(deadline, _options.StallTimeout, _options.FirstByteTimeout);
        try
        {
            return (await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false), isRead);
        }
        catch (OperationCanceledException missed) when (!cancellationToken.IsCancellationRequested && body is { Complete: false })
        {
            long sent = body.Sent;
            throw new StoreRetryException(
                sent == 0
                    ? $"no connection took the body within {_options.FirstByteTimeout.TotalSeconds:0.###} s"
                    : $"the body stalled for {_options.StallTimeout.TotalSeconds:0.###} s after {sent} of {body.Length} bytes",
                RetryBudget.TimeoutCost,
                missed,
                notApplied: true);
        }
        catch (Exception lost) when (lost is HttpRequestException or IOException or SocketException && body is { Complete: false })
        {
            throw new StoreRetryException($"the connection failed after {body.Sent} of {body.Length} bytes of the body: {lost.Message}", RetryBudget.RetryCost, lost, notApplied: true);
        }
        finally
        {
            body?.Release();
            request.Dispose();
        }
    }

    /// <summary>
    /// Sends a request that gives an upload up, under a deadline of its own rather than the caller's
    /// token, which may be what gave it up. The upload is aborted when the service answers in time,
    /// and left to the bucket's lifecycle rule otherwise: its failure gives way to the one on its way
    /// out, and the upload left is counted (<c>vortex.store.uploads_left</c>).
    /// </summary>
    internal async ValueTask GiveUpAsync<TState>(string operation, TState state, Func<TState, CancellationToken, ValueTask<HttpRequestMessage>> build)
    {
        using CancellationTokenSource deadline = new CancellationTokenSource(_options.AbortTimeout, _options.TimeProvider);
        try
        {
            await SendAsync(
                operation,
                state,
                build,
                static (response, _, _) => new ValueTask<bool>(response.IsSuccessStatusCode || response.StatusCode == HttpStatusCode.NotFound),
                idempotent: true,
                deadline.Token).ConfigureAwait(false);
        }
        catch (Exception abandoned) when (abandoned is ObjectStoreException or StoreAnswerLostException or OperationCanceledException)
        {
            StoreTelemetry.UploadLeft();
        }
    }

    /// <summary>
    /// Waits before attempt <paramref name="attempt"/> + 1 of a request the store retries itself, a
    /// conditional put whose outcome it learned; spends the budget's tokens and says whether it may.
    /// </summary>
    internal async ValueTask<bool> RetryAfterAsync(int attempt, CancellationToken cancellationToken)
    {
        if (attempt >= _options.MaxAttempts || !_budget.TrySpend(RetryBudget.RetryCost))
        {
            return false;
        }

        StoreTelemetry.Retried();
        await DelayAsync(attempt, null, cancellationToken).ConfigureAwait(false);
        return true;
    }

    private async ValueTask DelayAsync(int attempt, ServiceError? refused, CancellationToken cancellationToken)
    {
        TimeSpan delay = attempt == 0 ? TimeSpan.Zero : Backoff(attempt, refused);
        if (delay > TimeSpan.Zero)
        {
            await Task.Delay(delay, _options.TimeProvider, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Reads an answer's body into <paramref name="destination"/> until it ends or the destination is
    /// full, under the stall deadline. The answer's disposal closes the body.
    /// </summary>
    /// <returns>The bytes read.</returns>
    /// <exception cref="StoreRetryException">The body stalled or its connection failed.</exception>
    internal async ValueTask<int> ReadBodyAsync(HttpResponseMessage response, Memory<byte> destination, CancellationToken cancellationToken)
    {
        int total = 0;
        try
        {
            Stream body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using CancellationTokenSource stall = Stall(cancellationToken, out CancellationTokenRegistration joined);
            using CancellationTokenRegistration held = joined;
            while (total < destination.Length)
            {
                int read = await body.ReadAsync(destination[total..], stall.Token).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                total += read;
                stall.CancelAfter(_options.StallTimeout);
            }
        }
        catch (OperationCanceledException stalled) when (!cancellationToken.IsCancellationRequested)
        {
            throw new StoreRetryException($"the body stalled for {_options.StallTimeout.TotalSeconds:0.###} s after {total} bytes", RetryBudget.TimeoutCost, stalled);
        }
        catch (Exception lost) when (lost is HttpRequestException or IOException)
        {
            throw new StoreRetryException($"the body failed after {total} bytes: {lost.Message}", RetryBudget.RetryCost, lost);
        }

        StoreTelemetry.Read(total);
        return total;
    }

    /// <summary>
    /// Writes an answer's body to <paramref name="destination"/> as it arrives, <paramref name="length"/> bytes at most, each
    /// counted in <paramref name="progress"/> once written, under the stall deadline: the attempt that follows a body cut
    /// short asks for the bytes after those. The answer's disposal closes the body. A failure to write the destination is
    /// its own, never retried: only the body's are.
    /// </summary>
    /// <exception cref="StoreRetryException">The body stalled or its connection failed.</exception>
    internal async ValueTask CopyBodyAsync(HttpResponseMessage response, Stream destination, long length, CopyProgress progress, CancellationToken cancellationToken)
    {
        long copied = 0;
        bool writing = false;
        byte[] block = VortexBytePool.Instance.Rent((int)Math.Min(CopyBlockBytes, Math.Max(length, 1)));
        try
        {
            Stream body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using CancellationTokenSource stall = Stall(cancellationToken, out CancellationTokenRegistration joined);
            using CancellationTokenRegistration held = joined;
            while (copied < length)
            {
                int read = await body.ReadAsync(block.AsMemory(0, (int)Math.Min(block.Length, length - copied)), stall.Token).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                writing = true;
                await destination.WriteAsync(block.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                writing = false;
                copied += read;
                progress.Written += read;
                stall.CancelAfter(_options.StallTimeout);
            }
        }
        catch (OperationCanceledException stalled) when (!writing && !cancellationToken.IsCancellationRequested)
        {
            throw new StoreRetryException($"the body stalled for {_options.StallTimeout.TotalSeconds:0.###} s after {copied} bytes", RetryBudget.TimeoutCost, stalled);
        }
        catch (Exception lost) when (!writing && lost is HttpRequestException or IOException)
        {
            throw new StoreRetryException($"the body failed after {copied} bytes: {lost.Message}", RetryBudget.RetryCost, lost);
        }
        finally
        {
            VortexBytePool.Instance.Return(block);
            StoreTelemetry.Read(copied);
        }
    }

    /// <summary>The bytes a copy reads from a body and writes at a time.</summary>
    private const int CopyBlockBytes = 1 << 20;

    /// <summary>Reads a small body whole, up to <paramref name="limit"/> bytes, into a pooled array the caller returns.</summary>
    /// <exception cref="StoreRetryException">The body stalled or its connection failed.</exception>
    /// <exception cref="ObjectStoreException">The body is longer than <paramref name="limit"/>.</exception>
    internal async ValueTask<(byte[] Bytes, int Length)> ReadSmallBodyAsync(HttpResponseMessage response, int limit, CancellationToken cancellationToken)
    {
        long? announced = response.Content.Headers.ContentLength;
        if (announced > limit)
        {
            throw new ObjectStoreException($"An answer of {announced} bytes is past the {limit} this store reads.");
        }

        byte[] bytes = VortexBytePool.Instance.Rent((int)Math.Min(announced ?? 16_384, limit) + 1);
        int length = 0;
        try
        {
            while (true)
            {
                int read = await ReadBodyAsync(response, bytes.AsMemory(length), cancellationToken).ConfigureAwait(false);
                length += read;

                // The pool hands an array longer than asked: the limit is the bytes read, whether they filled it or not.
                if (length > limit)
                {
                    throw new ObjectStoreException($"An answer past {limit} bytes is longer than this store reads.");
                }

                if (length < bytes.Length)
                {
                    return (bytes, length);
                }

                byte[] larger = VortexBytePool.Instance.Rent(Math.Min(bytes.Length * 2, limit + 1));
                bytes.AsSpan(0, length).CopyTo(larger);
                VortexBytePool.Instance.Return(bytes);
                bytes = larger;
            }
        }
        catch
        {
            VortexBytePool.Instance.Return(bytes);
            throw;
        }
    }

    /// <summary>The delay before attempt <paramref name="attempt"/> + 1: full jitter over an exponential ceiling, at least what <c>Retry-After</c> asked.</summary>
    private TimeSpan Backoff(int attempt, ServiceError? refused)
    {
        double ceiling = Math.Min(_options.RetryMaxDelay.TotalMilliseconds, _options.RetryBaseDelay.TotalMilliseconds * Math.Pow(2, attempt - 1));
        TimeSpan delay = TimeSpan.FromMilliseconds(Random.Shared.NextDouble() * ceiling);
        if (refused is { RetryAfter: { } after } && after > delay)
        {
            delay = after < _options.RetryMaxDelay ? after : _options.RetryMaxDelay;
        }

        return delay;
    }

    /// <summary>
    /// What is left of a body at most for its connection to be read to the end of it, and used again, once the answer is
    /// done with: the message beside a refusal, or beside the 404 of a key no object is under, a few hundred bytes that often
    /// arrive after the headers. A connection closed for them costs the next request a new one, two or three round trips
    /// where it is TLS. An announced length says more is left before anything is read, and closes the connection at once; a
    /// body in chunks announces none, and is read this far, within <see cref="DrainTimeout"/>.
    /// </summary>
    private const int DrainBytes = 64 << 10;

    /// <summary>How long a connection waits at most for the rest of a body nobody reads: the caller has its answer, and only the connection waits.</summary>
    private static readonly TimeSpan DrainTimeout = TimeSpan.FromSeconds(1);

    /// <summary>
    /// The platform's handler, set for object stores: its pool follows the service's name resolution,
    /// a connection that takes too long to open is given up, and a body abandoned is closed rather than
    /// drained past <see cref="DrainBytes"/>. Which address a new connection takes is the platform's choice.
    /// </summary>
    private static SocketsHttpHandler CreateHandler(StoreTransportOptions options) => new SocketsHttpHandler
    {
        MaxConnectionsPerServer = options.MaxConnections,
        ConnectTimeout = options.ConnectTimeout,
        PooledConnectionIdleTimeout = TimeSpan.FromSeconds(20),
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        UseCookies = false,
        AutomaticDecompression = DecompressionMethods.None,
        AllowAutoRedirect = false,
        MaxResponseDrainSize = DrainBytes,
        ResponseDrainTimeout = DrainTimeout,
        Expect100ContinueTimeout = TimeSpan.FromSeconds(1),
        UseProxy = true,
        Proxy = options.Proxy,
        SslOptions = new SslClientAuthenticationOptions
        {
            EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
        },
    };
}
