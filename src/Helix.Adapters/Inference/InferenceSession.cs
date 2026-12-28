using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Serialization.Metadata;
using Helix;
using Helix.Adapters.Contracts;
using Helix.Adapters.Storage;
using Helix.Adapters.Vision;

namespace Helix.Adapters.Inference;

/// <summary>
/// Invocation-scoped inference context. Records telemetry, applies retry and circuit policy,
/// and reuses committed responses from the extraction store.
/// </summary>
public sealed class InferenceSession : IAsyncDisposable, IDisposable
{
    private readonly InferenceRuntime _runtime;
    private readonly RecordStore? _store;
    private readonly ResilienceSettings _resilience;
    private readonly Action<InferenceTelemetry>? _telemetry;
    private readonly SemaphoreSlim[] _gates;
    private readonly CancellationTokenSource _lifetime;
    private readonly HttpMethod[] _methods = [HttpMethod.Post];
    private long _sequence;
    private int _callbackFailures;
    private int _disposed;

    internal InferenceSession(
        InferenceRuntime runtime,
        HelixConfiguration config,
        RecordStore? store,
        CancellationToken cancellationToken)
    {
        _runtime = runtime;
        Configuration = config;
        _store = store;
        _resilience = InferencePolicy.ResolveResilience(config);
        _telemetry = config.InferenceTelemetry;
        var parallelism = InferencePolicy.ResolveParallelism(config);
        _gates =
        [
            new SemaphoreSlim(parallelism, parallelism),
            new SemaphoreSlim(parallelism, parallelism)
        ];
        _lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
    }

    public HelixConfiguration Configuration { get; }

    /// <summary>Number of telemetry callback exceptions isolated during this session.</summary>
    public int CallbackFailures => Volatile.Read(ref _callbackFailures);

    /// <summary>Creates a vision client that shares this session's HTTP policy and telemetry.</summary>
    public IVisionClient CreateVisionClient(VisionEndpoint endpoint, string role, string? customPrompt)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(endpoint);
        if (string.IsNullOrWhiteSpace(role))
            throw new HelixException(HelixErrorKind.InvalidConfiguration, "Vision endpoint role is required.");
        return new VisionClient(this, endpoint, role, customPrompt);
    }

    /// <summary>Creates an embeddings client for the configured embedding endpoint.</summary>
    public IEmbeddingClient CreateEmbeddingClient()
    {
        ThrowIfDisposed();
        var endpoint = Configuration.Embeddings;
        if (endpoint is null ||
            string.IsNullOrWhiteSpace(endpoint.BaseUrl) ||
            string.IsNullOrWhiteSpace(endpoint.Model))
        {
            throw new HelixException(
                HelixErrorKind.InvalidConfiguration,
                "Embedding endpoint base URL and model name are required.");
        }

        InferencePolicy.NormalizeDimensions(endpoint.Dimensions);
        return new EmbeddingClient(this, endpoint);
    }

    /// <summary>
    /// Returns a committed response for <paramref name="requestId"/> when the store already holds one.
    /// Otherwise persists the request, invokes <paramref name="execute"/>, and commits the response.
    /// </summary>
    public async Task<TResponse> ExecuteCachedAsync<TRequest, TResponse>(
        string requestId,
        TRequest request,
        JsonTypeInfo<TRequest> requestType,
        JsonTypeInfo<TResponse> responseType,
        Func<CancellationToken, Task<TResponse>> execute,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentException.ThrowIfNullOrWhiteSpace(requestId);
        ArgumentNullException.ThrowIfNull(requestType);
        ArgumentNullException.ThrowIfNull(responseType);
        ArgumentNullException.ThrowIfNull(execute);

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, cancellationToken);
        var token = linked.Token;
        token.ThrowIfCancellationRequested();

        if (_store is not null)
        {
            var cached = await _store.GetAsync(StoreKeys.Inference(requestId), responseType, token).ConfigureAwait(false);
            if (cached is not null)
                return cached;
            await _store.PutAsync(StoreKeys.Request(requestId), request, requestType, token).ConfigureAwait(false);
        }

        var response = await execute(token).ConfigureAwait(false);
        if (_store is not null)
        {
            await _store.PutAsync(StoreKeys.Inference(requestId), response, responseType, token).ConfigureAwait(false);
            await _store.FlushAsync(token).ConfigureAwait(false);
        }
        return response;
    }

    /// <summary>Returns the runtime health snapshot for endpoints used by this process.</summary>
    public InferenceHealthSnapshot GetHealth()
    {
        ThrowIfDisposed();
        return _runtime.GetHealth();
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        await Task.Run(DisposeCore).ConfigureAwait(false);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        DisposeCore();
    }

    internal EndpointSlot ResolveSlot(string baseUrl, string model, string? apiKey) =>
        _runtime.GetOrCreateSlot(InferencePolicy.CreateKey(baseUrl, model, apiKey), _resilience);

    internal int RetryLimit(int endpointRetryLimit) =>
        endpointRetryLimit >= 0 ? endpointRetryLimit : Math.Max(0, _resilience.RetryLimit);

    internal async Task<InferenceHttpResult> SendJsonAsync(
        InferenceKind kind,
        string role,
        string model,
        EndpointSlot slot,
        Uri uri,
        string apiKey,
        string jsonBody,
        TimeSpan timeout,
        int retryLimit,
        int inputCount,
        int dimensions,
        string requestId,
        HelixErrorKind failureKind,
        CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, cancellationToken);
        var token = linked.Token;
        var gate = _gates[(int)kind];
        var queued = Stopwatch.GetTimestamp();
        await gate.WaitAsync(token).ConfigureAwait(false);
        var queueMs = Stopwatch.GetElapsedTime(queued).TotalMilliseconds;
        try
        {
            return await SendCoreAsync(
                kind, role, model, slot, uri, apiKey, jsonBody, timeout, retryLimit,
                inputCount, dimensions, requestId, failureKind, queueMs, token).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<InferenceHttpResult> SendCoreAsync(
        InferenceKind kind,
        string role,
        string model,
        EndpointSlot slot,
        Uri uri,
        string apiKey,
        string jsonBody,
        TimeSpan timeout,
        int retryLimit,
        int inputCount,
        int dimensions,
        string requestId,
        HelixErrorKind failureKind,
        double queueMs,
        CancellationToken cancellationToken)
    {
        var attempts = Math.Max(1, retryLimit + 1);
        var budget = InferencePolicy.RetryBudget(timeout, retryLimit, _resilience.MaxRetryDelay);
        var started = Stopwatch.GetTimestamp();
        var requestBytes = Encoding.UTF8.GetByteCount(jsonBody);
        Exception? last = null;
        var probeHeld = false;

        for (var attempt = 1; attempt <= attempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            CircuitState circuit;
            try
            {
                circuit = slot.Circuit.Enter();
                probeHeld = circuit == CircuitState.HalfOpen;
            }
            catch (HelixException ex) when (ex.Kind == HelixErrorKind.CircuitOpen)
            {
                await RecordAsync(
                    kind, role, model, requestId, attempt, 0, false, 0, queueMs,
                    requestBytes, 0, inputCount, 0, 0, dimensions, false,
                    CircuitState.Open, "circuit open", cancellationToken).ConfigureAwait(false);
                throw;
            }

            var attemptStarted = Stopwatch.GetTimestamp();
            InferenceHttpResult? result = null;
            var status = 0;
            string error = "";
            var retryable = false;
            TimeSpan? retryAfter = null;
            var succeeded = false;

            try
            {
                result = await PostAsync(slot.Http, uri, apiKey, jsonBody, timeout, cancellationToken).ConfigureAwait(false);
                status = result.StatusCode;
                retryAfter = result.RetryAfter;
                succeeded = status is >= 200 and <= 299;
                if (!succeeded)
                {
                    var decision = InferencePolicy.ClassifyStatus(status);
                    retryable = decision.Retry;
                    error = retryable
                        ? $"Endpoint returned {status}."
                        : $"Endpoint rejected the request with {status}.";
                    last = new InferenceFailureException(failureKind, error, status, result.Body);
                    if (InferencePolicy.IsBatchRejection(status, result.Body))
                        slot.Circuit.Succeed();
                    else
                        slot.Circuit.Fail();
                    probeHeld = false;
                }
                else
                {
                    slot.Circuit.Succeed();
                    probeHeld = false;
                }
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                retryable = true;
                error = "Endpoint timed out.";
                last = new HelixException(failureKind, error);
                slot.Circuit.Fail();
                probeHeld = false;
            }
            catch (HttpRequestException ex)
            {
                retryable = true;
                error = "Endpoint network request failed.";
                last = new HelixException(failureKind, error, ex);
                slot.Circuit.Fail();
                probeHeld = false;
            }
            catch (OperationCanceledException)
            {
                if (probeHeld)
                    slot.Circuit.AbandonProbe();
                throw;
            }

            var durationMs = Stopwatch.GetElapsedTime(attemptStarted).TotalMilliseconds;
            var elapsed = Stopwatch.GetElapsedTime(started);
            var willRetry = !succeeded && retryable && attempt < attempts && elapsed < budget;
            var usage = result?.Usage ?? default;
            await RecordAsync(
                kind, role, model, requestId, attempt, status, succeeded, durationMs, queueMs,
                requestBytes, result?.ResponseBytes ?? 0, inputCount, usage.InputTokens, usage.OutputTokens,
                dimensions, willRetry, slot.Circuit.State, succeeded ? "" : error, cancellationToken).ConfigureAwait(false);

            if (succeeded && result is not null)
                return result;

            if (!retryable && last is InferenceFailureException failure)
                throw failure;

            if (!willRetry)
                throw ToHelix(last, failureKind, error);

            var delay = InferencePolicy.ComputeDelay(
                attempt - 1,
                _resilience.InitialRetryDelay,
                _resilience.MaxRetryDelay,
                retryAfter);
            var remaining = budget - Stopwatch.GetElapsedTime(started);
            if (remaining <= TimeSpan.Zero)
            {
                throw ToHelix(last, failureKind, "Endpoint retry budget was exhausted.");
            }
            if (delay > remaining)
                delay = remaining;
            await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
        }

        throw ToHelix(last, failureKind, "Endpoint call failed.");
    }

    private static HelixException ToHelix(Exception? last, HelixErrorKind failureKind, string error) =>
        last switch
        {
            InferenceFailureException failure => failure.ToHelixException(),
            HelixException helix => helix,
            _ => new HelixException(failureKind, string.IsNullOrEmpty(error) ? "Endpoint call failed." : error, last)
        };

    private async Task<InferenceHttpResult> PostAsync(
        HttpClient http,
        Uri uri,
        string apiKey,
        string jsonBody,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeout);
        using var message = new HttpRequestMessage(_methods[0], uri);
        if (!string.IsNullOrWhiteSpace(apiKey))
            message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        message.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");

        using var response = await http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
        var responseBytes = response.Content.Headers.ContentLength ?? Encoding.UTF8.GetByteCount(body);
        return new InferenceHttpResult(
            (int)response.StatusCode,
            body,
            Encoding.UTF8.GetByteCount(jsonBody),
            responseBytes,
            InferencePolicy.ReadUsage(body),
            InferencePolicy.ReadRetryAfter(response.Headers));
    }

    private async Task RecordAsync(
        InferenceKind kind,
        string role,
        string model,
        string requestId,
        int attempt,
        int statusCode,
        bool succeeded,
        double durationMs,
        double queueMs,
        long requestBytes,
        long responseBytes,
        int inputCount,
        long inputTokens,
        long outputTokens,
        int dimensions,
        bool willRetry,
        CircuitState circuit,
        string error,
        CancellationToken cancellationToken)
    {
        var telemetry = new InferenceTelemetry
        {
            Sequence = Interlocked.Increment(ref _sequence),
            Kind = kind,
            Endpoint = role,
            Model = model,
            RequestId = requestId,
            Attempt = attempt,
            StatusCode = statusCode,
            Succeeded = succeeded,
            DurationMilliseconds = durationMs,
            QueueMilliseconds = queueMs,
            RequestBytes = requestBytes,
            ResponseBytes = responseBytes,
            InputCount = inputCount,
            InputTokens = inputTokens,
            OutputTokens = outputTokens,
            Dimensions = dimensions,
            WillRetry = willRetry,
            Circuit = circuit,
            Error = error
        };

        if (_store is not null)
        {
            await _store.PutAsync(
                StoreKeys.Telemetry(telemetry.Sequence),
                telemetry,
                StoreJson.Default.InferenceTelemetry,
                cancellationToken).ConfigureAwait(false);
        }

        if (_telemetry is null)
            return;
        try
        {
            _telemetry(telemetry);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Interlocked.Increment(ref _callbackFailures);
        }
    }

    private void DisposeCore()
    {
        List<Exception>? errors = null;
        foreach (var resource in new IDisposable[] { _gates[0], _gates[1], _lifetime })
        {
            try { resource.Dispose(); }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                (errors ??= []).Add(ex);
            }
        }
        if (errors is not null)
            throw new AggregateException(errors);
    }

    private void ThrowIfDisposed() =>
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
}
