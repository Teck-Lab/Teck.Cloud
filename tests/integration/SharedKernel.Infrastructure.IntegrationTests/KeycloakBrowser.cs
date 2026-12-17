using System.Globalization;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Identity.Protocol;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Playwright;
using Shouldly;
using Xunit;

namespace SharedKernel.Infrastructure.IntegrationTests;

internal sealed class KeycloakBrowser : IAsyncDisposable
{
    private readonly IPlaywright _playwright;
    private readonly IBrowser _browser;
    private readonly HttpClient _http = new();
    private readonly Uri _server;
    private readonly IdentityCallback _callback;
    private readonly string _redirect;
    private readonly string _password = RandomNumberGenerator.GetHexString(48);
    private readonly string _username = "mfa-" + Guid.NewGuid().ToString("N");
    private readonly List<string> _pageErrors = [];
    private readonly Lock _navigationLock = new();
    private readonly ConditionalWeakTable<IRequest, NavigationOwnership> _navigationOwners = [];
    private object? _authorizationAttempt;
    private IRequest? _latestNavigationRequest;
    private int? _navigationStatus;
    private string? _browserError;

    private KeycloakBrowser(IPlaywright playwright, IBrowser browser, IBrowserContext context, IPage page, Uri server, IdentityCallback callback, string redirect)
    {
        _playwright = playwright;
        _browser = browser;
        Context = context;
        Page = page;
        _server = server;
        _callback = callback;
        _redirect = redirect;
        page.PageError += (_, error) => _pageErrors.Add(error);
        page.Request += OnNavigationRequest;
        page.Response += OnNavigationResponse;
        page.RequestFailed += OnNavigationFailure;
    }

    internal IBrowserContext Context { get; }

    internal IPage Page { get; }

    internal Uri AccountAddress => new(_server, "realms/teck-local/account/");

    internal string UserId { get; private set; } = string.Empty;

    internal CancellationToken CallerCancellation { get; set; }

    private CancellationToken EffectiveCancellation => CallerCancellation.CanBeCanceled ? CallerCancellation : TestContext.Current.CancellationToken;

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        _http.Dispose();
        await _browser.DisposeAsync().ConfigureAwait(false);
        _playwright.Dispose();
        await _callback.DisposeAsync().ConfigureAwait(false);
    }

    internal static async Task<KeycloakBrowser> CreateAsync(KeycloakFixture fixture, string? requiredAction = null)
    {
        var playwright = await Playwright.CreateAsync().ConfigureAwait(false);
        var browser = await playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions
        {
            Headless = true,
            Channel = Environment.GetEnvironmentVariable("TECK_PLAYWRIGHT_CHANNEL"),
        }).ConfigureAwait(false);
        var context = await browser.NewContextAsync().ConfigureAwait(false);
        var page = await context.NewPageAsync().ConfigureAwait(false);
        page.SetDefaultTimeout(20000);
        var server = new UriBuilder(fixture.ServerAddress) { Host = "localhost" }.Uri;
        var callback = await IdentityCallback.StartAsync(TestContext.Current.CancellationToken).ConfigureAwait(false);
        var redirect = callback.RedirectUri;
        var result = new KeycloakBrowser(playwright, browser, context, page, server, callback, redirect);
        foreach (var client in new[] { "teck-web", "teck-admin" })
        {
            using var clients = await fixture.AdminAsync(HttpMethod.Get, "clients?clientId=" + client, body: null, TestContext.Current.CancellationToken).ConfigureAwait(false);
            var id = clients.RootElement[0].GetProperty("id").GetString();
            using var updated = await fixture.AdminAsync(HttpMethod.Put, "clients/" + id, new JsonObject { ["redirectUris"] = new JsonArray(redirect) }, TestContext.Current.CancellationToken).ConfigureAwait(false);
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(fixture.ServerAddress, "admin/realms/teck-local/users"));
        request.Headers.Authorization = await fixture.AdminAuthorizationAsync(TestContext.Current.CancellationToken).ConfigureAwait(false);
        var user = JsonSerializer.Serialize(new
        {
            username = result._username,
            enabled = true,
            email = result._username + "@example.test",
            emailVerified = true,
            firstName = "MFA",
            lastName = "Fixture",
            requiredActions = requiredAction is null ? Array.Empty<string>() : [requiredAction],
            credentials = new[] { new { type = "password", value = result._password, temporary = false } },
        });
        request.Content = new StringContent(user, Encoding.UTF8, "application/json");
        using var response = await result._http.SendAsync(request, TestContext.Current.CancellationToken).ConfigureAwait(false);
        _ = response.EnsureSuccessStatusCode();
        result.UserId = response.Headers.Location!.Segments[^1];
        return result;
    }

    internal async Task<Dictionary<string, string>> AuthorizeAsync(string client = "teck-admin", string? maximumAge = null, string scope = "openid")
    {
        var cancellationToken = EffectiveCancellation;
        cancellationToken.ThrowIfCancellationRequested();
        var verifier = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        var redirect = _redirect;
        var query = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["client_id"] = client,
            ["redirect_uri"] = redirect,
            ["response_type"] = "code",
            ["scope"] = scope,
            ["code_challenge"] = WebEncoders.Base64UrlEncode(SHA256.HashData(Encoding.UTF8.GetBytes(verifier))),
            ["code_challenge_method"] = "S256",

            // The admin's minimum must resist this explicit downgrade attempt.
            ["acr_values"] = "1",
        };
        if (maximumAge is not null)
        {
            query["max_age"] = maximumAge;
        }

        var url = QueryHelpers.AddQueryString(new Uri(_server, "realms/teck-local/protocol/openid-connect/auth").AbsoluteUri, query);
        var attempt = new object();
        lock (_navigationLock)
        {
            _authorizationAttempt = attempt;
            ResetLatestNavigation(request: null);
        }

        try
        {
            _ = await Page.GotoAsync(url).ConfigureAwait(false);
        }
        catch (Exception exception) when (IsBrowserFailure(exception))
        {
            throw await BrowserFailureAsync("authorize", attempt, exception, cancellationToken).ConfigureAwait(false);
        }

        cancellationToken.ThrowIfCancellationRequested();
        return new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["grant_type"] = "authorization_code",
            ["client_id"] = client,
            ["redirect_uri"] = redirect,
            ["code_verifier"] = verifier,
        };
    }

    internal async Task PasswordAsync(string? organizationAlias = null)
    {
        var cancellationToken = EffectiveCancellation;
        cancellationToken.ThrowIfCancellationRequested();
        var attempt = CurrentAttempt();
        try
        {
            await Page.Locator("input[name=username], input[name=password]").First.WaitForAsync().ConfigureAwait(false);
            if (await Page.Locator("input[name=password]").CountAsync().ConfigureAwait(false) == 0)
            {
                await Page.Locator("input[name=username]").FillAsync(_username).ConfigureAwait(false);
                await Page.Locator("button[type=submit]").First.ClickAsync().ConfigureAwait(false);
            }

            if (organizationAlias is not null)
            {
                var chooser = await Page.WaitForFunctionAsync("() => window.kcContext?.pageId === 'select-organization.ftl'").ConfigureAwait(false);
                await chooser.DisposeAsync().ConfigureAwait(false);
                string.Equals(new Uri(Page.Url).AbsolutePath, "/mfa-callback", StringComparison.Ordinal).ShouldBeFalse();
                await Page.GetByText(organizationAlias, new PageGetByTextOptions { Exact = true }).ClickAsync().ConfigureAwait(false);
            }

            await Page.Locator("input[name=password]").WaitForAsync().ConfigureAwait(false);
            if (await Page.Locator("input[name=username]").CountAsync().ConfigureAwait(false) > 0)
            {
                await Page.Locator("input[name=username]").FillAsync(_username).ConfigureAwait(false);
            }

            await Page.Locator("input[name=password]").FillAsync(_password).ConfigureAwait(false);
            await Page.Locator("button[type=submit]").First.ClickAsync().ConfigureAwait(false);
        }
        catch (Exception exception) when (IsBrowserFailure(exception))
        {
            throw await BrowserFailureAsync("password", attempt, exception, cancellationToken).ConfigureAwait(false);
        }

        cancellationToken.ThrowIfCancellationRequested();
    }

    internal async Task<JsonDocument> ClaimsAsync(Dictionary<string, string> fields)
    {
        var cancellationToken = EffectiveCancellation;
        cancellationToken.ThrowIfCancellationRequested();
        var attempt = CurrentAttempt();
        try
        {
            await Page.WaitForURLAsync("**/mfa-callback?**").ConfigureAwait(false);
        }
        catch (Exception exception) when (IsBrowserFailure(exception))
        {
            throw await BrowserFailureAsync("callback", attempt, exception, cancellationToken).ConfigureAwait(false);
        }

        cancellationToken.ThrowIfCancellationRequested();
        fields["code"] = QueryHelpers.ParseQuery(new Uri(Page.Url).Query)["code"].ToString();
        using var content = new FormUrlEncodedContent(fields);
        using var response = await _http.PostAsync(new Uri(_server, "realms/teck-local/protocol/openid-connect/token"), content, cancellationToken).ConfigureAwait(false);
        _ = response.EnsureSuccessStatusCode();
        using var tokens = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
        var token = tokens.RootElement.GetProperty("access_token").GetString()!;

        // Browser assertions inspect the actual issuer response; downstream signature validation is covered by the assembled gateway/service suite.
        return JsonDocument.Parse(WebEncoders.Base64UrlDecode(token.Split('.')[1]));
    }

    internal async Task SubmitFactorAsync(string field, string value)
    {
        var cancellationToken = EffectiveCancellation;
        cancellationToken.ThrowIfCancellationRequested();
        var attempt = CurrentAttempt();
        try
        {
            await Page.Locator("input[name=" + field + "]").FillAsync(value).ConfigureAwait(false);
            await Page.Locator("#kc-login").ClickAsync().ConfigureAwait(false);
        }
        catch (Exception exception) when (IsBrowserFailure(exception))
        {
            throw await BrowserFailureAsync("factor", attempt, exception, cancellationToken).ConfigureAwait(false);
        }

        cancellationToken.ThrowIfCancellationRequested();
    }

    internal async Task AssertNativeErrorAsync(string pageId)
    {
        var handle = await Page.WaitForFunctionAsync("expected => window.kcContext?.pageId === expected && window.kcContext?.message?.type === 'error'", pageId).ConfigureAwait(false);
        await handle.DisposeAsync().ConfigureAwait(false);
        string.Equals(new Uri(Page.Url).AbsolutePath, "/mfa-callback", StringComparison.Ordinal).ShouldBeFalse();
    }

    internal void AssertNoScriptErrors() => _pageErrors.ShouldBeEmpty();

    private static bool IsBrowserFailure(Exception exception) => exception is PlaywrightException or TimeoutException or InvalidOperationException;

    private static string? AllowlistedBrowserError(string? error)
    {
        const string prefix = "net::";
        var token = error?.StartsWith(prefix, StringComparison.Ordinal) == true ? error[prefix.Length..] : error;
        return token switch
        {
            "ERR_ABORTED" or "ERR_ADDRESS_UNREACHABLE" or "ERR_CONNECTION_ABORTED" or "ERR_CONNECTION_CLOSED" or
            "ERR_CONNECTION_FAILED" or "ERR_CONNECTION_REFUSED" or "ERR_CONNECTION_RESET" or "ERR_CONNECTION_TIMED_OUT" or
            "ERR_EMPTY_RESPONSE" or "ERR_FAILED" or "ERR_INTERNET_DISCONNECTED" or "ERR_NAME_NOT_RESOLVED" or
            "ERR_NETWORK_CHANGED" or "ERR_TIMED_OUT" => token,
            _ => null,
        };
    }

    private static string? ExtractBrowserError(string? detail)
    {
        const string marker = "net::";
        if (detail is null)
        {
            return null;
        }

        var index = detail.IndexOf(marker, StringComparison.Ordinal);
        if (index < 0)
        {
            return AllowlistedBrowserError(detail);
        }

        var start = index + marker.Length;
        var end = start;
        while (end < detail.Length && (char.IsAsciiLetterUpper(detail[end]) || char.IsAsciiDigit(detail[end]) || detail[end] == '_'))
        {
            end++;
        }

        return AllowlistedBrowserError(end > start ? detail[start..end] : null);
    }

    private static IFrame? NavigationFrame(IRequest request)
    {
        try
        {
            return request.Frame;
        }
        catch (PlaywrightException)
        {
            // Playwright may report a navigation before its frame is available.
            return null;
        }
    }

    private object? CurrentAttempt()
    {
        lock (_navigationLock)
        {
            return _authorizationAttempt;
        }
    }

    private void OnNavigationRequest(object? sender, IRequest request)
    {
        if (!request.IsNavigationRequest)
        {
            return;
        }

        lock (_navigationLock)
        {
            if (_authorizationAttempt is not { } attempt)
            {
                return;
            }

            var frame = NavigationFrame(request);
            if (frame is not null && !ReferenceEquals(frame, Page.MainFrame))
            {
                return;
            }

            var predecessor = request.RedirectedFrom;
            if (predecessor is not null && _navigationOwners.TryGetValue(predecessor, out var owner) && !ReferenceEquals(owner.Attempt, attempt))
            {
                // Keep only weak ownership tags for late redirects from superseded attempts.
                _navigationOwners.Add(request, owner);
                return;
            }

            var attributable = frame is not null && (predecessor is null || (_navigationOwners.TryGetValue(predecessor, out var prior) && prior.Attributable));
            _navigationOwners.Add(request, new NavigationOwnership(attempt, attributable));
            ResetLatestNavigation(attributable ? request : null);
        }
    }

    private void ResetLatestNavigation(IRequest? request)
    {
        _latestNavigationRequest = request;
        _navigationStatus = null;
        _browserError = null;
    }

    private void OnNavigationResponse(object? sender, IResponse response)
    {
        var request = response.Request;
        if (!request.IsNavigationRequest)
        {
            return;
        }

        lock (_navigationLock)
        {
            if (ReferenceEquals(request, _latestNavigationRequest) &&
                _navigationOwners.TryGetValue(request, out var owner) &&
                ReferenceEquals(owner.Attempt, _authorizationAttempt))
            {
                _navigationStatus = response.Status;
            }
        }
    }

    private void OnNavigationFailure(object? sender, IRequest request)
    {
        if (!request.IsNavigationRequest)
        {
            return;
        }

        lock (_navigationLock)
        {
            if (ReferenceEquals(request, _latestNavigationRequest) &&
                _navigationOwners.TryGetValue(request, out var owner) &&
                ReferenceEquals(owner.Attempt, _authorizationAttempt))
            {
                _browserError = AllowlistedBrowserError(request.Failure);
            }
        }
    }

    private async Task<Exception> BrowserFailureAsync(string stage, object? attempt, Exception exception, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string? browserError = null;
        int? navigationStatus = null;
        lock (_navigationLock)
        {
            if (ReferenceEquals(attempt, _authorizationAttempt))
            {
                browserError = _browserError;
                navigationStatus = _navigationStatus;
            }
        }

        browserError ??= ExtractBrowserError(exception.Message);
        var readiness = await _callback.ProbeReadinessAsync(cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        var listener = readiness switch
        {
            IdentityCallback.Readiness.Ready => "ready",
            IdentityCallback.Readiness.NotReady => "not-ready",
            IdentityCallback.Readiness.Unknown => "unknown",
            _ => "unknown",
        };
        var message = $"Keycloak browser failure: stage={stage}; browserError={browserError ?? "unavailable"}; navigationStatus={navigationStatus?.ToString(CultureInfo.InvariantCulture) ?? "unavailable"}; callbackListener={listener}";
        return exception switch
        {
            TimeoutException => new TimeoutException(message),
            PlaywrightException => new PlaywrightException(message),
            _ => new InvalidOperationException(message),
        };
    }

    private sealed record NavigationOwnership(object Attempt, bool Attributable);
}
