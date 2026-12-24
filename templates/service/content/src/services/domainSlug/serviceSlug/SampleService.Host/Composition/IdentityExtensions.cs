using SharedKernel.Infrastructure.Auth;
using SharedKernel.Infrastructure.MultiTenancy;
using SharedKernel.Persistence.Caching;

namespace Teck.Cloud.SampleDomain.SampleService.Host.Composition;

internal static class IdentityExtensions
{
    internal static void AddSampleServiceIdentity(this IServiceCollection services, IConfiguration configuration)
    {
        string Required(string key)
        {
            return !string.IsNullOrWhiteSpace(configuration[key])
                ? configuration[key]!
                : throw new InvalidOperationException(key + " is required.");
        }

        var settings = new KeycloakServiceOptions
        {
            ServerUrl = new Uri(Required("Identity:ServerUrl")),
            Realm = Required("Identity:Realm"),
            Audience = Required("Identity:Audience"),
        };
        _ = services.AddFoundationKeycloakAuthentication(settings);
        _ = services.AddFoundationKeycloakAdmin(new Keycloak.AuthServices.Sdk.Kiota.KeycloakAdminClientOptions
        {
            AuthServerUrl = settings.ServerUrl.ToString(),
            Realm = settings.Realm,
            Resource = "tenant-reader",
            Credentials = new() { Secret = Required("Identity:TenantReaderSecret") },
        });
        _ = services.AddFoundationRedis(Required("ConnectionStrings:redis"));
        _ = services.AddKeycloakTenantStore();
    }
}
