using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.CompilerServices;
using FluentValidation;
using SharedKernel.Core.CQRS;
using SharedKernel.Core.Events;
using Xunit;

namespace Teck.Cloud.ArchitectureRules;

/// <summary>Enforces capability-based vertical slices in a service Application project.</summary>
public static class ApplicationSliceRules
{
    private const string EventManifestTypeName = "JasperFx.Generated.DiscoveredEventModels";
    private const string EventRootsTypeName = "JasperFx.Generated.DiscoveredEventModelsRoots";

    /// <summary>
    /// Requires application types to use the Application root namespace, and requires commands,
    /// queries, validators and their static Wolverine handlers to be colocated at
    /// <c lang="csharp">&lt;Capability&gt;.Features.&lt;UseCase&gt;.V&lt;version&gt;</c>.
    /// </summary>
    /// <param name="applicationAssembly">The service Application assembly.</param>
    /// <param name="applicationNamespace">The namespace root, for example <c lang="csharp">Orders.Application</c>.</param>
    /// <param name="externalEventConsumerNamespace">Optional service-owned consumer area allowed to host validators for shared external events.</param>
    public static void TypesShouldFollowVerticalSlices(
        Assembly applicationAssembly,
        string applicationNamespace,
        string? externalEventConsumerNamespace = null)
    {
        ArgumentNullException.ThrowIfNull(applicationAssembly);
        ArgumentException.ThrowIfNullOrWhiteSpace(applicationNamespace);

        var types = GetAuthoredTopLevelTypes(applicationAssembly).ToArray();
        var violations = new List<string>();
        var outsideApplication = types
            .Where(type => !IsInNamespace(type.Namespace, applicationNamespace))
            .Select(FormatType)
            .ToArray();
        violations.AddRange(outsideApplication.Select(type => $"Outside '{applicationNamespace}': {type}"));

        var applicationTypes = types.Where(type => IsInNamespace(type.Namespace, applicationNamespace)).ToArray();
        var misplacedContracts = applicationTypes
            .Where(type => IsCommandOrQuery(type) && !IsFeatureNamespace(type.Namespace!, applicationNamespace))
            .Select(FormatType)
            .ToArray();
        violations.AddRange(misplacedContracts.Select(type => $"Command or query outside its feature slice: {type}"));

        var misplacedValidators = applicationTypes
            .Where(validator => IsValidator(validator)
                && GetValidatedTypes(validator).Any(request =>
                    !IsAllowedValidatorLocation(
                        validator,
                        request,
                        applicationNamespace,
                        externalEventConsumerNamespace)))
            .Select(FormatType)
            .ToArray();
        violations.AddRange(misplacedValidators.Select(type => $"Validator outside its request feature slice: {type}"));

        var misplacedHandlers = HandlerReflection.GetHandlerClasses(applicationAssembly)
            .Where(handler =>
                (HandlerReflection.IsCommandHandlerClass(handler) || HandlerReflection.IsQueryHandlerClass(handler))
                && (!IsFeatureNamespace(handler.Namespace ?? string.Empty, applicationNamespace)
                    || HandlerReflection.HandleParameterTypes(handler).Any(request =>
                        IsCommandOrQuery(request)
                        && !string.Equals(request.Namespace, handler.Namespace, StringComparison.Ordinal))))
            .Select(FormatType)
            .ToArray();
        violations.AddRange(misplacedHandlers.Select(type => $"Handler outside its request feature slice: {type}"));

        Assert.True(
            violations.Count == 0,
            "Application types must follow capability feature slices: " + string.Join(", ", violations));
    }

    private static IEnumerable<Type> GetAuthoredTopLevelTypes(Assembly assembly) => assembly.GetTypes()
        .Where(type => !type.IsNested
            && !string.Equals(type.Name, "<Module>", StringComparison.Ordinal)
            && !type.IsDefined(typeof(CompilerGeneratedAttribute), inherit: false)
            && !IsVerifiedJasperFxGeneratedType(type, assembly)
            && !IsServiceScanGeneratedType(type));

    /// <summary>Recognizes the internal attribute definitions emitted by the pinned ServiceScan analyzer.</summary>
    /// <param name="type">The candidate generated type.</param>
    /// <returns>Whether the type is one of the analyzer-provided registration attribute definitions.</returns>
    private static bool IsServiceScanGeneratedType(Type type) =>
        type is { IsClass: true, IsNotPublic: true }
        && typeof(Attribute).IsAssignableFrom(type)
        && (string.Equals(type.FullName, "Microsoft.CodeAnalysis.EmbeddedAttribute", StringComparison.Ordinal)
            || (string.Equals(type.Namespace, "ServiceScan.SourceGenerator", StringComparison.Ordinal)
                && (string.Equals(type.Name, "GenerateServiceRegistrationsAttribute", StringComparison.Ordinal)
                    || string.Equals(type.Name, "ScanForTypesAttribute", StringComparison.Ordinal))));

    /// <summary>Recognizes the source-generated JasperFx event model manifest and its AOT roots type.</summary>
    /// <param name="type">The candidate generated type.</param>
    /// <param name="assembly">The assembly containing the type.</param>
    /// <returns>Whether the type matches a verified JasperFx generated type.</returns>
    private static bool IsVerifiedJasperFxGeneratedType(Type type, Assembly assembly) =>
        IsJasperFxEventManifest(type) || IsJasperFxEventRoots(type, assembly);

    /// <summary>Recognizes the internal static manifest emitted without CompilerGeneratedAttribute.</summary>
    /// <param name="type">The candidate generated type.</param>
    /// <returns>Whether the type matches the JasperFx event manifest.</returns>
    private static bool IsJasperFxEventManifest(Type type) =>
        type is { IsClass: true, IsNotPublic: true, IsAbstract: true, IsSealed: true }
        && string.Equals(type.FullName, EventManifestTypeName, StringComparison.Ordinal);

    /// <summary>Recognizes the generated module initializer that roots the event manifest for AOT.</summary>
    /// <param name="type">The candidate generated type.</param>
    /// <param name="assembly">The assembly containing the type.</param>
    /// <returns>Whether the type matches the JasperFx event model roots emitted by the source generator.</returns>
    private static bool IsJasperFxEventRoots(Type type, Assembly assembly)
    {
        if (type is not { IsClass: true, IsNotPublic: true, IsAbstract: true, IsSealed: true }
            || !string.Equals(type.FullName, EventRootsTypeName, StringComparison.Ordinal))
        {
            return false;
        }

        var manifest = assembly.GetType(EventManifestTypeName, throwOnError: false);
        return manifest is not null
            && IsJasperFxEventManifest(manifest)
            && type.GetMethods(BindingFlags.Static | BindingFlags.NonPublic)
                .Any(method => IsJasperFxEventRootsMethod(method, assembly));
    }

    private static bool IsJasperFxEventRootsMethod(MethodInfo method, Assembly assembly)
    {
        var dependency = method.GetCustomAttribute<DynamicDependencyAttribute>(inherit: false);
        return string.Equals(method.Name, "Root", StringComparison.Ordinal)
            && method.IsStatic
            && !method.IsPublic
            && method.ReturnType == typeof(void)
            && method.GetParameters().Length == 0
            && method.IsDefined(typeof(ModuleInitializerAttribute), inherit: false)
            && dependency is not null
            && dependency.MemberTypes == DynamicallyAccessedMemberTypes.All
            && string.Equals(dependency.TypeName, EventManifestTypeName, StringComparison.Ordinal)
            && string.Equals(dependency.AssemblyName, assembly.GetName().Name, StringComparison.Ordinal);
    }

    private static IEnumerable<Type> GetValidatedTypes(Type validator) => validator.GetInterfaces()
        .Where(contract => contract.IsGenericType && contract.GetGenericTypeDefinition() == typeof(IValidator<>))
        .Select(contract => contract.GenericTypeArguments[0]);

    private static bool IsValidator(Type type) => GetValidatedTypes(type).Any();

    private static bool IsCommandOrQuery(Type type) => type.GetInterfaces().Any(contract =>
        contract.IsGenericType
        && (contract.GetGenericTypeDefinition() == typeof(ICommand<>) || contract.GetGenericTypeDefinition() == typeof(IQuery<>)));

    private static bool IsAllowedValidatorLocation(
        Type validator,
        Type request,
        string applicationNamespace,
        string? externalEventConsumerNamespace) =>
        IsInNamespace(validator.Namespace, applicationNamespace)
        && (IsCommandOrQuery(request)
            ? string.Equals(request.Namespace, validator.Namespace, StringComparison.Ordinal)
                && IsFeatureNamespace(validator.Namespace!, applicationNamespace)
            : IsExternalEventValidatorLocation(validator, request, applicationNamespace, externalEventConsumerNamespace));

    private static bool IsExternalEventValidatorLocation(
        Type validator,
        Type request,
        string applicationNamespace,
        string? externalEventConsumerNamespace) =>
        string.Equals(request.Assembly.FullName, validator.Assembly.FullName, StringComparison.Ordinal)
            ? string.Equals(request.Namespace, validator.Namespace, StringComparison.Ordinal)
                && IsFeatureNamespace(validator.Namespace!, applicationNamespace)
            : externalEventConsumerNamespace is not null
                && typeof(IIntegrationEvent).IsAssignableFrom(request)
                && IsInNamespace(validator.Namespace, externalEventConsumerNamespace);

    private static bool IsInNamespace(string? typeNamespace, string namespaceRoot) =>
        typeNamespace is not null && (string.Equals(typeNamespace, namespaceRoot, StringComparison.Ordinal)
            || typeNamespace.StartsWith(namespaceRoot + ".", StringComparison.Ordinal));

    private static bool IsFeatureNamespace(string typeNamespace, string applicationNamespace)
    {
        if (!typeNamespace.StartsWith(applicationNamespace + ".", StringComparison.Ordinal))
        {
            return false;
        }

        var segments = typeNamespace[(applicationNamespace.Length + 1)..].Split('.');
        if (segments.Length < 4 || !string.Equals(segments[^3], "Features", StringComparison.Ordinal))
        {
            return false;
        }

        var capabilitySegments = segments[..^3];
        var useCase = segments[^2];
        var version = segments[^1];
        return capabilitySegments.Length > 0
            && capabilitySegments.All(IsIdentifier)
            && IsIdentifier(useCase)
            && version.Length > 1
            && version[0] == 'V'
            && version[1] is >= '1' and <= '9'
            && version[2..].All(char.IsAsciiDigit);
    }

    private static bool IsIdentifier(string value) => value.Length > 0
        && (char.IsAsciiLetter(value[0]) || value[0] == '_')
        && value.Skip(1).All(character => char.IsAsciiLetterOrDigit(character) || character == '_');

    private static string FormatType(Type type) => type.FullName ?? type.Name;
}
