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
    private const string RealmPath = "/realms/teck-local";

    private readonly IPlaywright _playwright;
    private readonly IBrowser _browser;
    private readonly HttpClient _http = new();
    private readonly Uri _server;
    private readonly IdentityCallback _callback;
    private readonly Uri _redirect;
    private readonly string _password = RandomNumberGenerator.GetHexString(48);
    private readonly string _username = "mfa-" + Guid.NewGuid().ToString("N");
    private readonly CancellationToken _runnerCancellation = TestContext.Current.CancellationToken;
    private readonly List<string> _pageErrors = [];
    private readonly Lock _navigationLock = new();
    private readonly ConditionalWeakTable<IRequest, NavigationOwnership> _navigationOwners = [];
    private NavigationBoundary _navigationBoundary;
    private IRequest? _latestNavigationRequest;
    private int? _navigationStatus;
    private string? _navigationPath;
    private string _signInClient = "other";
    private bool? _navigationHasQuery;
    private string? _browserError;
    private bool _hasAttributableNavigationRequest;
    private bool _hasAmbiguousNavigationRequest;
    private bool _callbackTargeted;

    private KeycloakBrowser(IPlaywright playwright, IBrowser browser, IBrowserContext context, IPage page, Uri server, IdentityCallback callback, string redirect)
    {
        _playwright = playwright;
        _browser = browser;
        Context = context;
        Page = page;
        _server = server;
        _callback = callback;
        _redirect = new Uri(redirect);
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
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_runnerCancellation, CallerCancellation);
        var cancellationToken = cancellation.Token;
        cancellationToken.ThrowIfCancellationRequested();
        var boundary = StartNavigationBoundary(newAttempt: true);

        // Only fixed labels can appear in the sanitized CI diagnostics.
        _signInClient = client switch
        {
            "teck-web" => "customer",
            "teck-admin" => "admin",
            _ => "other",
        };
        var verifier = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        var redirect = _redirect.AbsoluteUri;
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
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            _ = await RunBrowserActionAsync(() => Page.GotoAsync(url), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (IsBrowserFailure(exception))
        {
            throw await BrowserFailureAsync("authorize", boundary, exception, cancellationToken).ConfigureAwait(false);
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
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_runnerCancellation, CallerCancellation);
        var cancellationToken = cancellation.Token;
        cancellationToken.ThrowIfCancellationRequested();
        var boundary = StartNavigationBoundary(newAttempt: false);
        var step = "form";
        try
        {
            var form = Page.Locator("#kc-form-login");
            var username = form.Locator("input[name=username]");
            var password = form.Locator("input[name=password]");
            var submit = form.Locator("button[type=submit]");

            // Only the identifier-first template permits a submission without a credential.
            var template = await RunBrowserActionAsync(
                () => form.EvaluateAsync<string>("() => window.kcContext.pageId"), cancellationToken).ConfigureAwait(false);
            if (string.Equals(template, "login-username.ftl", StringComparison.Ordinal))
            {
                boundary = StartNavigationBoundary(newAttempt: false);
                step = "identify";
                await RunBrowserActionAsync(() => username.FillAsync(_username), cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                await RunBrowserActionAsync(() => submit.ClickAsync(), cancellationToken).ConfigureAwait(false);
            }

            if (organizationAlias is not null)
            {
                step = "organization";
                var chooser = await RunBrowserActionAsync(
                    () => Page.WaitForFunctionAsync("() => window.kcContext?.pageId === 'select-organization.ftl'"), cancellationToken).ConfigureAwait(false);
                await chooser.DisposeAsync().ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                string.Equals(new Uri(Page.Url).AbsolutePath, "/mfa-callback", StringComparison.Ordinal).ShouldBeFalse();
                boundary = StartNavigationBoundary(newAttempt: false);
                await RunBrowserActionAsync(() => Page.GetByText(organizationAlias, new PageGetByTextOptions { Exact = true }).ClickAsync(), cancellationToken).ConfigureAwait(false);
            }

            step = "credential";
            if (string.Equals(template, "login.ftl", StringComparison.Ordinal) && await RunBrowserActionAsync(
                () => form.EvaluateAsync<bool>("() => !window.kcContext.usernameHidden"), cancellationToken).ConfigureAwait(false))
            {
                await RunBrowserActionAsync(() => username.FillAsync(_username), cancellationToken).ConfigureAwait(false);
            }

            await RunBrowserActionAsync(() => password.FillAsync(_password), cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            boundary = StartNavigationBoundary(newAttempt: false);
            step = "submit";
            await RunBrowserActionAsync(() => submit.ClickAsync(), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (IsBrowserFailure(exception))
        {
            throw await BrowserFailureAsync($"{_signInClient}-signin-{step}", boundary, exception, cancellationToken).ConfigureAwait(false);
        }

        cancellationToken.ThrowIfCancellationRequested();
    }

    internal async Task<JsonDocument> ClaimsAsync(Dictionary<string, string> fields)
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_runnerCancellation, CallerCancellation);
        var cancellationToken = cancellation.Token;
        cancellationToken.ThrowIfCancellationRequested();
        var boundary = CurrentNavigationBoundary();
        try
        {
            var handle = await RunBrowserActionAsync(
                () => Page.WaitForFunctionAsync(
                    "redirect => location.origin + location.pathname === redirect && location.search.length > 1",
                    _redirect.AbsoluteUri,
                    new PageWaitForFunctionOptions { Timeout = 20000 }),
                cancellationToken).ConfigureAwait(false);
            await handle.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception exception) when (IsBrowserFailure(exception))
        {
            throw await BrowserFailureAsync("callback", boundary, exception, cancellationToken).ConfigureAwait(false);
        }

        cancellationToken.ThrowIfCancellationRequested();
        fields["code"] = QueryHelpers.ParseQuery(new Uri(Page.Url).Query)["code"].ToString();
        using var content = new FormUrlEncodedContent(fields);
        using var response = await _http.PostAsync(new Uri(_server, "realms/teck-local/protocol/openid-connect/token"), content, cancellationToken).ConfigureAwait(false);
        _ = response.EnsureSuccessStatusCode();
        using var tokens = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
        var token = tokens.RootElement.GetProperty("access_token").GetString()!;

        cancellationToken.ThrowIfCancellationRequested();

        // Browser assertions inspect the actual issuer response; downstream signature validation is covered by the assembled gateway/service suite.
        return JsonDocument.Parse(WebEncoders.Base64UrlDecode(token.Split('.')[1]));
    }

    internal async Task SubmitFactorAsync(string field, string value)
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_runnerCancellation, CallerCancellation);
        var cancellationToken = cancellation.Token;
        cancellationToken.ThrowIfCancellationRequested();
        var boundary = StartNavigationBoundary(newAttempt: false);
        try
        {
            await RunBrowserActionAsync(() => Page.Locator("input[name=" + field + "]").FillAsync(value), cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            await RunBrowserActionAsync(() => Page.Locator("#kc-login").ClickAsync(), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (IsBrowserFailure(exception))
        {
            throw await BrowserFailureAsync("factor", boundary, exception, cancellationToken).ConfigureAwait(false);
        }

        cancellationToken.ThrowIfCancellationRequested();
    }

    internal async Task AssertNativeErrorAsync(string pageId)
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_runnerCancellation, CallerCancellation);
        var cancellationToken = cancellation.Token;
        cancellationToken.ThrowIfCancellationRequested();
        var boundary = CurrentNavigationBoundary();
        try
        {
            var handle = await RunBrowserActionAsync(
                () => Page.WaitForFunctionAsync(
                    "expected => window.kcContext?.pageId === expected && window.kcContext?.message?.type === 'error'",
                    pageId),
                cancellationToken).ConfigureAwait(false);
            await handle.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception exception) when (IsBrowserFailure(exception))
        {
            throw await BrowserFailureAsync("native-error", boundary, exception, cancellationToken, probeReadiness: false).ConfigureAwait(false);
        }

        cancellationToken.ThrowIfCancellationRequested();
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

    private static bool SameOrigin(Uri uri, Uri origin) =>
        string.Equals(uri.Scheme, origin.Scheme, StringComparison.Ordinal) && uri.Port == origin.Port && string.Equals(uri.Host, origin.Host, StringComparison.OrdinalIgnoreCase);

    private static string FormatObservation(bool? observation) => observation switch
    {
        true => "true",
        false => "false",
        null => "unavailable",
    };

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

    private async Task RunBrowserActionAsync(Func<Task> start, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var action = start();
        try
        {
            await action.WaitAsync(cancellationToken).ConfigureAwait(false);
            return;
        }
        catch (OperationCanceledException exception) when (cancellationToken.IsCancellationRequested)
        {
            _ = exception;
        }

        await ClosePageForCancellationAsync().ConfigureAwait(false);
        try
        {
            await action.ConfigureAwait(false);
        }
        catch (Exception actionException)
        {
            _ = actionException;
        }

        throw new OperationCanceledException(cancellationToken);
    }

    private async Task<T> RunBrowserActionAsync<T>(Func<Task<T>> start, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var action = start();
        try
        {
            return await action.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException exception) when (cancellationToken.IsCancellationRequested)
        {
            _ = exception;
        }

        await ClosePageForCancellationAsync().ConfigureAwait(false);
        try
        {
            _ = await action.ConfigureAwait(false);
        }
        catch (Exception actionException)
        {
            _ = actionException;
        }

        throw new OperationCanceledException(cancellationToken);
    }

    private async Task ClosePageForCancellationAsync()
    {
        // Canceling the .NET wait leaves the Playwright action running until its page is closed.
        try
        {
            await Page.CloseAsync().ConfigureAwait(false);
        }
        catch (Exception pageCloseException)
        {
            _ = pageCloseException;
            try
            {
                await Context.CloseAsync().ConfigureAwait(false);
            }
            catch (Exception contextCloseException)
            {
                _ = contextCloseException;
            }
        }
    }

    private bool IsCallbackEndpoint(Uri uri) => SameOrigin(uri, _redirect) && string.Equals(uri.AbsolutePath, _redirect.AbsolutePath, StringComparison.Ordinal);

    private string ClassifyPath(Uri uri)
    {
        if (IsCallbackEndpoint(uri))
        {
            return "callback-path";
        }

        if (SameOrigin(uri, _server))
        {
            var path = uri.AbsolutePath;
            if (string.Equals(path, RealmPath, StringComparison.Ordinal) || path.StartsWith(RealmPath + "/", StringComparison.Ordinal))
            {
                return "keycloak-realm-path";
            }
        }

        return "other";
    }

    private string ReadFinalPath()
    {
        if (Page.IsClosed)
        {
            return "unavailable";
        }

        string url;
        try
        {
            url = Page.Url;
        }
        catch (Exception urlException)
        {
            _ = urlException;
            return "unavailable";
        }

        return Uri.TryCreate(url, UriKind.Absolute, out var uri) ? ClassifyPath(uri) : "unavailable";
    }

    private NavigationBoundary StartNavigationBoundary(bool newAttempt)
    {
        lock (_navigationLock)
        {
            _navigationBoundary = newAttempt
                ? new NavigationBoundary(new object(), Submission: 0)
                : _navigationBoundary with { Submission = _navigationBoundary.Submission + 1 };
            _hasAttributableNavigationRequest = false;
            _hasAmbiguousNavigationRequest = false;
            _callbackTargeted = false;
            ResetLatestNavigation(request: null);
            return _navigationBoundary;
        }
    }

    private NavigationBoundary CurrentNavigationBoundary()
    {
        lock (_navigationLock)
        {
            return _navigationBoundary;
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
            var boundary = _navigationBoundary;
            if (boundary.Attempt is null)
            {
                return;
            }

            var frame = NavigationFrame(request);
            if (frame is not null && !ReferenceEquals(frame, Page.MainFrame))
            {
                return;
            }

            var predecessor = request.RedirectedFrom;
            if (predecessor is not null && _navigationOwners.TryGetValue(predecessor, out var owner) && owner.Boundary != boundary)
            {
                // Keep the original ownership for late redirects from superseded attempts or submissions.
                _navigationOwners.Add(request, owner);
                return;
            }

            var attributable = frame is not null && (predecessor is null || (_navigationOwners.TryGetValue(predecessor, out var prior) && prior.Attributable));
            _navigationOwners.Add(request, new NavigationOwnership(boundary, attributable));
            ResetLatestNavigation(attributable ? request : null);
            if (attributable)
            {
                _hasAttributableNavigationRequest = true;
                _callbackTargeted = _callbackTargeted || (Uri.TryCreate(request.Url, UriKind.Absolute, out var uri) && IsCallbackEndpoint(uri));
            }
            else
            {
                _hasAmbiguousNavigationRequest = true;
            }
        }
    }

    private void ResetLatestNavigation(IRequest? request)
    {
        _latestNavigationRequest = request;
        _navigationStatus = null;
        _navigationPath = null;
        _navigationHasQuery = null;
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
                owner.Boundary == _navigationBoundary)
            {
                _navigationStatus = response.Status;
                var url = response.Url;
                if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
                {
                    _navigationPath = ClassifyPath(uri);

                    // A question mark after the fragment delimiter is not a query.
                    var delimiter = url.AsSpan().IndexOfAny('?', '#');
                    _navigationHasQuery = delimiter >= 0 && url[delimiter] == '?';
                }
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
                owner.Boundary == _navigationBoundary)
            {
                _browserError = AllowlistedBrowserError(request.Failure);
            }
        }
    }

    private async Task<Exception> BrowserFailureAsync(string stage, NavigationBoundary boundary, Exception exception, CancellationToken cancellationToken, bool probeReadiness = true)
    {
        string? browserError = null;
        int? navigationStatus = null;
        string? navigationPath = null;
        bool? navigationHasQuery = null;
        bool? callbackTargeted = null;
        lock (_navigationLock)
        {
            if (boundary == _navigationBoundary)
            {
                browserError = _browserError;
                navigationStatus = _navigationStatus;
                navigationPath = _navigationPath;
                navigationHasQuery = _navigationHasQuery;
                if (_callbackTargeted || (_hasAttributableNavigationRequest && !_hasAmbiguousNavigationRequest))
                {
                    callbackTargeted = _callbackTargeted;
                }
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        var finalPath = ReadFinalPath();
        var readiness = IdentityCallback.Readiness.Unknown;
        if (probeReadiness)
        {
            try
            {
                readiness = await _callback.ProbeReadinessAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception probeException)
            {
                _ = probeException;
                cancellationToken.ThrowIfCancellationRequested();
                readiness = IdentityCallback.Readiness.Unknown;
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        var listener = readiness switch
        {
            IdentityCallback.Readiness.Ready => "ready",
            IdentityCallback.Readiness.NotReady => "not-ready",
            IdentityCallback.Readiness.Unknown => "unknown",
            _ => "unknown",
        };
        var message = $"Keycloak browser failure: stage={stage}; browserError={browserError ?? "unavailable"}; navigationStatus={navigationStatus?.ToString(CultureInfo.InvariantCulture) ?? "unavailable"}; navigationPath={navigationPath ?? "unavailable"}; navigationHasQuery={FormatObservation(navigationHasQuery)}; callbackTargeted={FormatObservation(callbackTargeted)}; finalPath={finalPath}; callbackListener={listener}";
        return exception switch
        {
            TimeoutException => new TimeoutException(message),
            PlaywrightException => new PlaywrightException(message),
            _ => new InvalidOperationException(message),
        };
    }

    private readonly record struct NavigationBoundary(object? Attempt, int Submission);

    private sealed record NavigationOwnership(NavigationBoundary Boundary, bool Attributable);
}
