using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SharedKernel.Api.TestHost;
using Shouldly;
using Xunit;

namespace SharedKernel.Infrastructure.IntegrationTests;

/// <summary>Verifies the opt-in public problem pipeline on real HTTP endpoints.</summary>
[Collection(TelemetryGroup.Name)]
public sealed class PublicProblemTests
{
    /// <summary>Eligible operations map known and unexpected failures without exposing input or private details.</summary>
    /// <returns>The failure translation assertions.</returns>
    [Fact]
    public async Task EligibleOperationsMapDependencyAndUnexpectedFailuresSafely()
    {
        var ct = TestContext.Current.CancellationToken;
        using var capture = new CaptureLoggerProvider();
        await using var original = new WebApplicationFactory<ProbeEndpoint>();
        await using var factory = original.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.AddSingleton<ILoggerFactory>(_ => LoggerFactory.Create(logging => logging.AddProvider(capture)))));
        using var client = factory.CreateClient();

        var dependency = await client.GetAsync(new Uri("/public-problem-probe?mode=dependency", UriKind.Relative), ct).ConfigureAwait(true);
        dependency.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
        dependency.Content.Headers.ContentType?.MediaType.ShouldBe("application/problem+json");
        var dependencyBody = await dependency.Content.ReadAsStringAsync(ct).ConfigureAwait(true);
        dependencyBody.ShouldNotContain("fixture-dependency-private-marker", Case.Sensitive);
        using (var problem = JsonDocument.Parse(dependencyBody))
        {
            problem.RootElement.GetProperty("status").GetInt32().ShouldBe(503);
            problem.RootElement.GetProperty("code").GetString().ShouldBe("dependency_unavailable");
            problem.RootElement.GetProperty("title").GetString().ShouldNotBeNullOrWhiteSpace();
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri("/public-problem-probe?mode=unexpected&secret=private-query-secret", UriKind.Relative));
        request.Headers.Add("X-Fixture-Secret", "private-request-secret");
        using var unexpected = await client.SendAsync(request, ct).ConfigureAwait(true);
        unexpected.StatusCode.ShouldBe(HttpStatusCode.InternalServerError);
        unexpected.Content.Headers.ContentType?.MediaType.ShouldBe("application/problem+json");
        var body = await unexpected.Content.ReadAsStringAsync(ct).ConfigureAwait(true);
        body.ShouldNotContain("fixture-unexpected-private-marker", Case.Sensitive);
        body.ShouldNotContain("fixture-tenant-private-marker", Case.Sensitive);
        body.ShouldNotContain("private-request-secret", Case.Sensitive);
        body.ShouldNotContain("private-query-secret", Case.Sensitive);
        string traceId;
        using (var problem = JsonDocument.Parse(body))
        {
            problem.RootElement.GetProperty("status").GetInt32().ShouldBe(500);
            problem.RootElement.TryGetProperty("code", out _).ShouldBeFalse();
            problem.RootElement.GetProperty("title").GetString().ShouldNotBeNullOrWhiteSpace();
            var observedTraceId = problem.RootElement.GetProperty("traceId").GetString();
            observedTraceId.ShouldNotBeNullOrWhiteSpace();
            traceId = observedTraceId;
        }

        AssertUnexpectedDiagnostic(capture, traceId);

        var tooLarge = await client.GetAsync(new Uri("/public-problem-probe?mode=payload-too-large", UriKind.Relative), ct).ConfigureAwait(true);
        tooLarge.StatusCode.ShouldBe(HttpStatusCode.RequestEntityTooLarge);
        (await tooLarge.Content.ReadAsStringAsync(ct).ConfigureAwait(true)).ShouldBeEmpty();
    }

    /// <summary>Caller cancellation is not converted into a dependency problem or an unexpected diagnostic.</summary>
    /// <returns>The cancellation assertion.</returns>
    [Fact]
    public async Task CallerCancellationDoesNotSynthesizeAProblem()
    {
        var ct = TestContext.Current.CancellationToken;
        using var capture = new CaptureLoggerProvider();
        await using var original = new WebApplicationFactory<ProbeEndpoint>();
        await using var factory = original.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.AddSingleton<ILoggerFactory>(_ => LoggerFactory.Create(logging => logging.AddProvider(capture)))));
        using var client = factory.CreateClient();
        var state = factory.Services.GetRequiredService<PublicProblemProbeState>();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var request = client.GetAsync(new Uri("/public-problem-probe?mode=cancel", UriKind.Relative), timeout.Token);
#pragma warning disable VSTHRD003 // Test-owned probe signals are awaited under bounded deadlines.
        await state.Entered.WaitAsync(TimeSpan.FromSeconds(10), ct).ConfigureAwait(true);
#pragma warning restore VSTHRD003
        await timeout.CancelAsync().ConfigureAwait(true);
#pragma warning disable VSTHRD003 // Test-owned request task is awaited after the probe entered and cancellation was requested.
        _ = await Should.ThrowAsync<OperationCanceledException>(() => request).ConfigureAwait(true);
#pragma warning restore VSTHRD003
#pragma warning disable VSTHRD003 // Test-owned probe signals are awaited under bounded deadlines.
        var completion = await state.Completed.WaitAsync(TimeSpan.FromSeconds(10), ct).ConfigureAwait(true);
#pragma warning restore VSTHRD003
        completion.StatusCode.ShouldBe(StatusCodes.Status499ClientClosedRequest);
        completion.ResponseStarted.ShouldBeFalse();
        capture.Entries.Where(entry =>
            string.Equals(entry.Category, "SharedKernel.Infrastructure.Http.PublicProblemExceptionHandler", StringComparison.Ordinal)).ShouldBeEmpty();
    }

    /// <summary>The production Serilog enrichers do not attach tenant data to the unexpected-operation diagnostic.</summary>
    /// <returns>The enriched diagnostic assertion task.</returns>
    [Fact]
    public async Task UnexpectedPublicOperationDiagnosticExcludesEnrichedTenantData()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var console = new StringWriter(CultureInfo.InvariantCulture);
        var previous = Console.Out;
        Console.SetOut(console);
        try
        {
            await using var factory = new WebApplicationFactory<ProbeEndpoint>();
            using var client = factory.CreateClient();
            using var response = await client.GetAsync(new Uri("/public-problem-probe?mode=unexpected", UriKind.Relative), ct).ConfigureAwait(true);
            response.StatusCode.ShouldBe(HttpStatusCode.InternalServerError);
            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(true);
            using var problem = JsonDocument.Parse(body);
            var traceId = problem.RootElement.GetProperty("traceId").GetString() ?? string.Empty;
            traceId.ShouldNotBeNullOrWhiteSpace();

            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(10));
            var output = console.ToString();
            while (!output.Contains("Unhandled exception while serving a public operation", StringComparison.Ordinal)
                || !output.Contains(traceId, StringComparison.Ordinal))
            {
                await Task.Delay(25, deadline.Token).ConfigureAwait(true);
                output = console.ToString();
            }

            var line = output.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Where(candidate => candidate.Contains("Unhandled exception while serving a public operation", StringComparison.Ordinal)
                    && candidate.Contains(traceId, StringComparison.Ordinal))
                .ShouldHaveSingleItem();
            line.ShouldNotContain("fixture-tenant-private-marker", Case.Sensitive);
            line.ShouldNotContain("TenantId", Case.Sensitive);
        }
        finally
        {
            Console.SetOut(previous);
        }
    }

    /// <summary>Only matched, metadata-selected operations receive empty auth bodies or mapped failures.</summary>
    /// <returns>The routing and status-page assertions.</returns>
    [Fact]
    public async Task StatusPagesTouchOnlyEligibleEmptyResponses()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var factory = new WebApplicationFactory<ProbeEndpoint>();
        using var client = factory.CreateClient();

        using var empty401 = await client.GetAsync(new Uri("/public-problem-probe?mode=auth-401-empty", UriKind.Relative), ct).ConfigureAwait(true);
        empty401.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        empty401.Content.Headers.ContentType?.MediaType.ShouldBe("application/problem+json");
        empty401.Headers.WwwAuthenticate.ShouldNotBeEmpty();
        using (var problem = JsonDocument.Parse(await empty401.Content.ReadAsStringAsync(ct).ConfigureAwait(true)))
        {
            problem.RootElement.GetProperty("code").GetString().ShouldBe("unauthenticated");
        }

        using var empty403 = await client.GetAsync(new Uri("/public-problem-probe?mode=auth-403-empty", UriKind.Relative), ct).ConfigureAwait(true);
        empty403.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        using (var problem = JsonDocument.Parse(await empty403.Content.ReadAsStringAsync(ct).ConfigureAwait(true)))
        {
            problem.RootElement.GetProperty("code").GetString().ShouldBe("forbidden");
        }

        using var written401 = await client.GetAsync(new Uri("/public-problem-probe?mode=auth-401-written", UriKind.Relative), ct).ConfigureAwait(true);
        written401.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        written401.Content.Headers.ContentType?.MediaType.ShouldBe("application/json");
        (await written401.Content.ReadAsStringAsync(ct).ConfigureAwait(true)).ShouldBe("{\"existing\":true}");

        using var unlisted = await client.GetAsync(new Uri("/unlisted-problem-probe", UriKind.Relative), ct).ConfigureAwait(true);
        unlisted.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        unlisted.Headers.WwwAuthenticate.ShouldNotBeEmpty();
        (await unlisted.Content.ReadAsStringAsync(ct).ConfigureAwait(true)).ShouldBeEmpty();

        using var missing = await client.GetAsync(new Uri("/v1/not-a-route", UriKind.Relative), ct).ConfigureAwait(true);
        missing.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await missing.Content.ReadAsStringAsync(ct).ConfigureAwait(true)).ShouldBeEmpty();
    }

    private static void AssertUnexpectedDiagnostic(CaptureLoggerProvider capture, string traceId)
    {
        var diagnostic = capture.Entries
            .Where(entry => string.Equals(entry.Category, "SharedKernel.Infrastructure.Http.PublicProblemExceptionHandler", StringComparison.Ordinal))
            .ShouldHaveSingleItem();
        diagnostic.Level.ShouldBe(LogLevel.Error);
        diagnostic.EventId.Name.ShouldBe("UnhandledPublicOperationException");
        diagnostic.Exception.ShouldBeNull();
        diagnostic.State.ShouldNotContainKey("Exception");
        diagnostic.State["TraceId"].ShouldBe(traceId);
        diagnostic.State.Keys.ShouldBe(["TraceId", "{OriginalFormat}"], ignoreOrder: true);
        diagnostic.Message.ShouldContain(traceId, Case.Sensitive);
        diagnostic.Message.ShouldNotContain("fixture-unexpected-private-marker", Case.Sensitive);
        diagnostic.Message.ShouldNotContain("fixture-tenant-private-marker", Case.Sensitive);
        diagnostic.Message.ShouldNotContain("private-request-secret", Case.Sensitive);
        diagnostic.Message.ShouldNotContain("private-query-secret", Case.Sensitive);
    }

    private sealed class CaptureLoggerProvider : ILoggerProvider
    {
        private readonly ConcurrentQueue<LogEntry> _entries = new();

        internal IReadOnlyList<LogEntry> Entries => [.. _entries];

        public ILogger CreateLogger(string categoryName) => new CaptureLogger(this, categoryName);

        public void Dispose()
        {
        }

        private sealed class CaptureLogger(CaptureLoggerProvider owner, string category) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(
                LogLevel logLevel,
                EventId eventId,
                TState state,
                Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                ArgumentNullException.ThrowIfNull(formatter);
                var fields = new Dictionary<string, object?>(StringComparer.Ordinal);
                if (state is IEnumerable<KeyValuePair<string, object?>> pairs)
                {
                    foreach (var pair in pairs)
                    {
                        fields[pair.Key] = pair.Value;
                    }
                }

                owner._entries.Enqueue(new LogEntry(category, logLevel, eventId, exception, fields, formatter(state, exception)));
            }
        }

        internal sealed record LogEntry(
            string Category,
            LogLevel Level,
            EventId EventId,
            Exception? Exception,
            IReadOnlyDictionary<string, object?> State,
            string Message);
    }
}
