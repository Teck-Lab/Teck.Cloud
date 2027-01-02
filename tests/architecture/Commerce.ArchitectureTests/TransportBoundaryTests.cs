using System.Reflection;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using FastEndpoints;
using Grpc.Core;
using Xunit;

namespace Commerce.ArchitectureTests;

/// <summary>Checks transport ownership against the compiled services and their generated metadata.</summary>
public sealed class TransportBoundaryTests
{
    /// <summary>Business endpoints use standard FastEndpoints classes and keep HTTP models in their own slice or Common.</summary>
    [Fact]
    public void HttpEndpointsOwnValidatedAndSerializableContracts()
    {
        foreach (var (layers, host) in new[]
        {
            (CommerceAssemblies.OrdersLayers, CommerceAssemblies.OrdersHost),
            (CommerceAssemblies.LicensingLayers, CommerceAssemblies.LicensingHost),
        })
        {
            var types = host.GetTypes();
            var generatedModels = types.Where(type => type.IsSubclassOf(typeof(JsonSerializerContext)))
                .SelectMany(type => type.GetProperties())
                .Select(property => property.PropertyType)
                .ToHashSet();

            var endpoints = layers.SelectMany(layer => layer.GetTypes())
                .Where(type => type.IsSubclassOf(typeof(BaseEndpoint)) && !type.IsAbstract);
            foreach (var endpoint in endpoints)
            {
                Assert.Same(host, endpoint.Assembly);
                var parent = endpoint.BaseType!;
                Assert.True(parent.Assembly == typeof(BaseEndpoint).Assembly, $"{endpoint.FullName} must use a standard FastEndpoints base");
                var slice = endpoint.Namespace!;
                Assert.Contains(".Host.Http.", slice, StringComparison.Ordinal);
                Assert.Equal(slice.Split('.')[^1] + "Endpoint", endpoint.Name);

                // The built-in mapper variants also derive from Endpoint<TRequest, TResponse>.
                while (!parent.IsGenericType || parent.GetGenericTypeDefinition() != typeof(Endpoint<,>))
                {
                    Assert.NotNull(parent.BaseType);
                    parent = parent.BaseType;
                }

                var models = parent.GenericTypeArguments;
                var request = models[0];
                if (request != typeof(EmptyRequest))
                {
                    var validator = typeof(Validator<>).MakeGenericType(request);
                    var implementations = types.Where(type => !type.IsAbstract && type.IsSubclassOf(validator)).ToArray();
                    Assert.All(implementations, implementation => Assert.Equal(request.Namespace, implementation.Namespace));
                }

                foreach (var model in models)
                {
                    if (model == typeof(EmptyRequest) || model == typeof(EmptyResponse) || model == typeof(object))
                    {
                        continue;
                    }

                    Assert.Contains(typeof(JsonTypeInfo<>).MakeGenericType(model), generatedModels);
                    AssertModelLocation(model, host, slice);
                }
            }
        }
    }

    /// <summary>A model from another endpoint cannot be hidden behind a generic wrapper.</summary>
    [Fact]
    public void CrossSliceModelIsRejected()
    {
        var checkout = typeof(Teck.Cloud.Commerce.Orders.Host.Http.CreateCommerceOrder.CheckoutResponse);
        var failure = Assert.ThrowsAny<Exception>(() => AssertModelLocation(
            typeof(List<>).MakeGenericType(checkout), CommerceAssemblies.OrdersHost, CommerceAssemblies.OrdersNamespace + ".Host.Http.GetCommerceOrder"));
        Assert.Contains(checkout.Name, failure.Message, StringComparison.Ordinal);
    }

    /// <summary>Private RPC adapters live in Host and injected generated clients stay in Infrastructure.</summary>
    [Fact]
    public void GrpcAdaptersBelongToTheirTransportLayer()
    {
        foreach (var (layers, host, infrastructure) in new[]
        {
            (CommerceAssemblies.OrdersLayers, CommerceAssemblies.OrdersHost, CommerceAssemblies.OrdersInfrastructure),
            (CommerceAssemblies.LicensingLayers, CommerceAssemblies.LicensingHost, CommerceAssemblies.LicensingInfrastructure),
        })
        {
            var types = layers.SelectMany(layer => layer.GetTypes()).Where(type => type.IsClass && !type.IsAbstract).ToArray();
            var servers = types.Where(type => type.BaseType?.IsDefined(typeof(BindServiceMethodAttribute), inherit: true) == true);
            var callers = types.Where(type => type.GetConstructors().SelectMany(ctor => ctor.GetParameters())
                .Any(parameter => parameter.ParameterType.IsSubclassOf(typeof(ClientBase))));

            Assert.NotEmpty(servers);
            Assert.All(servers, server =>
            {
                Assert.Same(host, server.Assembly);
                Assert.EndsWith(".Host.Grpc", server.Namespace, StringComparison.Ordinal);
            });
            Assert.NotEmpty(callers);
            Assert.All(callers, caller =>
            {
                Assert.Same(infrastructure, caller.Assembly);
                Assert.Contains(".Infrastructure.Clients.", caller.Namespace, StringComparison.Ordinal);
            });
        }
    }

    private static void AssertModelLocation(Type model, Assembly host, string slice)
    {
        if (model.Assembly == host)
        {
            var common = slice[..slice.LastIndexOf('.', StringComparison.Ordinal)] + ".Common";
            Assert.True(
                string.Equals(model.Namespace, slice, StringComparison.Ordinal) || string.Equals(model.Namespace, common, StringComparison.Ordinal),
                $"{model.FullName} belongs in {slice} or {common}");
        }

        foreach (var argument in model.GenericTypeArguments)
        {
            AssertModelLocation(argument, host, slice);
        }
    }
}
