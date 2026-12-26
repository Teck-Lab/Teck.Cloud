using System.Reflection;
using Wolverine.Runtime.Handlers;

namespace SharedKernel.Infrastructure.Messaging;

/// <summary>Checks the static Wolverine registry before host startup.</summary>
public static class GeneratedHandlerRegistry
{
    /// <summary>Fails a normal build before Wolverine unless the committed generated registry is loadable.</summary>
    /// <param name="assembly">The host assembly containing generated handlers.</param>
    /// <param name="diagnosticPrefix">The service diagnostic used by generation checks.</param>
    /// <exception cref="InvalidOperationException">The generated registry is missing, ambiguous or malformed.</exception>
    public static void Require(Assembly assembly, string diagnosticPrefix)
    {
        ArgumentNullException.ThrowIfNull(assembly);
        var assemblyName = assembly.GetName().Name ?? "unknown host";
        string? problem;
        try
        {
            problem = FindGeneratedRegistryProblem(assembly);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            throw new InvalidOperationException(diagnosticPrefix + " " + assemblyName, exception);
        }

        if (problem is not null)
        {
            throw new InvalidOperationException(diagnosticPrefix + " " + assemblyName + ": " + problem);
        }
    }

    private static string? FindGeneratedRegistryProblem(Assembly assembly)
    {
        var candidates = assembly.ExportedTypes
            .Where(type => type is { IsClass: true, IsAbstract: false } && typeof(HandlerRegistry).IsAssignableFrom(type))
            .ToArray();
        if (candidates.Length == 0)
        {
            return "no generated HandlerRegistry type is exported";
        }

        if (candidates.Length > 1)
        {
            return "more than one generated HandlerRegistry type is exported";
        }

        var registryType = candidates[0];
        if (!string.Equals(registryType.Name, HandlerRegistry.GeneratedTypeName, StringComparison.Ordinal))
        {
            return "the exported HandlerRegistry type is not named " + HandlerRegistry.GeneratedTypeName;
        }

        var constructor = registryType.GetConstructor(Type.EmptyTypes);
        return constructor?.Invoke(parameters: null) switch
        {
            null => "the generated HandlerRegistry type has no public parameterless constructor",
            HandlerRegistry registry when registry.HandlerTypes() is not { Length: > 0 } => "the generated HandlerRegistry declares no handler types",
            HandlerRegistry registry when registry.MessageTypes() is null => "the generated HandlerRegistry returns null message types",
            _ => null,
        };
    }
}
