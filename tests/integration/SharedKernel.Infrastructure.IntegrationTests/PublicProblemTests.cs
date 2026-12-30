using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SharedKernel.Api.TestHost;
using Shouldly;
using Xunit;

namespace SharedKernel.Infrastructure.IntegrationTests;

/// <summary>Verifies the opt-in public problem pipeline on real HTTP endpoints.</summary>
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

        var matching = capture.Messages.Where(message =>
            string.Equals(message.Category, "SharedKernel.Infrastructure.Http.PublicProblemExceptionHandler", StringComparison.Ordinal)).ToArray();
        matching.Length.ShouldBe(1);
        matching[0].Message.ShouldContain(traceId, Case.Sensitive);
        matching[0].Message.ShouldNotContain("fixture-unexpected-private-marker", Case.Sensitive);
        matching[0].Message.ShouldNotContain("private-request-secret", Case.Sensitive);
        matching[0].Message.ShouldNotContain("private-query-secret", Case.Sensitive);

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
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMilliseconds(150));
        _ = await Should.ThrowAsync<OperationCanceledException>(() =>
            client.GetAsync(new Uri("/public-problem-probe?mode=cancel", UriKind.Relative), timeout.Token)).ConfigureAwait(true);
        capture.Messages.Where(message =>
            string.Equals(message.Category, "SharedKernel.Infrastructure.Http.PublicProblemExceptionHandler", StringComparison.Ordinal)).ShouldBeEmpty();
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

    private sealed class CaptureLoggerProvider : ILoggerProvider
    {
        private readonly ConcurrentQueue<LogEntry> _entries = new();

        internal IReadOnlyList<(string Category, string Message)> Messages => [.. _entries.Select(entry => (entry.Category, entry.Message))];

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
                owner._entries.Enqueue(new LogEntry(category, formatter(state, exception)));
            }
        }

        private sealed record LogEntry(string Category, string Message);
    }
}
