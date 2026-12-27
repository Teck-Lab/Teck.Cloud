using System.Net;
using System.Text.Json;

namespace Teck.Cloud.AppHost.Commerce;

internal static class Readiness
{
    internal static async Task DiscoveryAsync(HttpClient client, RunSettings run, CancellationToken token)
    {
        foreach (var realm in new[] { RunSettings.CustomerRealm, RunSettings.AdminRealm })
        {
            var issuer = run.Keycloak + "/realms/" + realm;
            using var response = await WaitAsync(client, new Uri(issuer + "/.well-known/openid-configuration"), HttpVersion.Version11, token).ConfigureAwait(false);
            var metadata = await response.Content.ReadFromJsonAsync<JsonElement>(token).ConfigureAwait(false);
            if (!string.Equals(metadata.GetProperty("issuer").GetString(), run.Issuer + "/realms/" + realm, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("Unexpected canonical issuer.");
            }

            Console.WriteLine("Commerce trusted discovery: " + realm);
        }
    }

    internal static async Task BackendAsync(HttpClient client, RunSettings run, string name, bool negative, CancellationToken token)
    {
        var orders = string.Equals(name, "orders", StringComparison.Ordinal);
        var origin = run.Origin(name, orders ? "http" : "grpc");
        var version = orders ? HttpVersion.Version11 : HttpVersion.Version20;
        var ready = new Uri(origin + "/health/ready");
        using var scope = CancellationTokenSource.CreateLinkedTokenSource(token);
        scope.CancelAfter(TimeSpan.FromSeconds(75));
        var failures = 0;
        while (true)
        {
            using var status = await WaitAsync(client, ready, version, scope.Token, acceptUnavailable: true).ConfigureAwait(false);
            if (status.StatusCode == HttpStatusCode.OK)
            {
                if (negative)
                {
                    throw new InvalidOperationException("Untrusted backend became ready.");
                }

                Console.WriteLine("Commerce ready: " + name + " HTTP/" + version + " 200");
                return;
            }

            using var report = await WaitAsync(client, new Uri(origin + "/health/dependencies"), version, scope.Token, acceptUnavailable: true).ConfigureAwait(false);
            var data = await report.Content.ReadFromJsonAsync<JsonElement>(scope.Token).ConfigureAwait(false);
            var checks = data.GetProperty("checks");
            if (failures % 10 == 0)
            {
                foreach (var entry in checks.EnumerateObject())
                {
                    var state = entry.Value.GetProperty("status").GetString();
                    if ((string.Equals(state, "Unhealthy", StringComparison.Ordinal) || string.Equals(state, "Degraded", StringComparison.Ordinal)) && entry.Name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-'))
                    {
                        Console.WriteLine("Commerce dependency: " + name + " HTTP/" + version + " 503 " + entry.Name + " " + state);
                    }
                }
            }

            failures++;
            if (negative && failures >= 5 && checks.GetProperty("keycloak").GetProperty("status").ValueEquals("Unhealthy")
                && checks.EnumerateObject().All(entry => entry.NameEquals("keycloak") || entry.Value.GetProperty("status").ValueEquals("Healthy")))
            {
                Console.WriteLine("Commerce withheld CA: Licensing HTTP/2.0 503 keycloak Unhealthy");
                return;
            }

            await Task.Delay(TimeSpan.FromSeconds(1), scope.Token).ConfigureAwait(false);
        }
    }

    internal static async Task WebAsync(HttpClient http, string origin, string path, CancellationToken token)
    {
        using var ready = await WaitAsync(http, new Uri(origin + path), HttpVersion.Version11, token).ConfigureAwait(false);
    }

    private static async Task<HttpResponseMessage> WaitAsync(HttpClient http, Uri uri, Version version, CancellationToken token, bool acceptUnavailable = false)
    {
        while (true)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri) { Version = version, VersionPolicy = HttpVersionPolicy.RequestVersionExact };
            try
            {
                var result = await http.SendAsync(request, token).ConfigureAwait(false);
                if (result.Version == version && (result.StatusCode == HttpStatusCode.OK || (acceptUnavailable && result.StatusCode == HttpStatusCode.ServiceUnavailable)))
                {
                    return result;
                }

                result.Dispose();
            }
            catch (HttpRequestException error) when (error.HttpRequestError is HttpRequestError.ConnectionError or HttpRequestError.ResponseEnded
                || (error.HttpRequestError == HttpRequestError.SecureConnectionError && error.InnerException is IOException))
            {
                // The resource has a port before its listener starts.
            }

            await Task.Delay(TimeSpan.FromMilliseconds(500), token).ConfigureAwait(false);
        }
    }
}
