using SharedKernel.Persistence.Database;
using Xunit;
using Assembly = System.Reflection.Assembly;

namespace Teck.Cloud.ArchitectureRules;

/// <summary>Conventions for EF models and their configuration boundaries.</summary>
public static class ReadModelRules
{
    /// <summary>Requires mapped read-side types to end in ReadModel.</summary>
    /// <param name="infrastructureAssembly">The service Infrastructure assembly containing EF model mappings.</param>
    public static void ReadModelsShouldHaveExplicitNames(Assembly infrastructureAssembly)
    {
        ArgumentNullException.ThrowIfNull(infrastructureAssembly);

        var names = string.Join(", ", infrastructureAssembly.GetTypes()
            .SelectMany(configuration => configuration.GetInterfaces())
            .Where(contract => contract.IsGenericType && contract.GetGenericTypeDefinition() == typeof(IReadModelConfiguration<>))
            .Select(contract => contract.GenericTypeArguments[0])
            .Where(model => !model.Name.EndsWith("ReadModel", StringComparison.Ordinal))
            .Select(model => model.FullName));
        Assert.True(string.IsNullOrEmpty(names), "Read EF models must end in ReadModel: " + names);
    }

    /// <summary>Keeps context-specific mappings in the matching configuration namespace.</summary>
    /// <param name="infrastructureAssembly">The service Infrastructure assembly.</param>
    public static void ConfigurationsShouldMatchTheirContext(Assembly infrastructureAssembly)
    {
        ArgumentNullException.ThrowIfNull(infrastructureAssembly);
        foreach (var type in infrastructureAssembly.GetTypes().Where(type => type.IsClass && !type.IsAbstract))
        {
            foreach (var contract in type.GetInterfaces().Where(contract => contract.IsGenericType))
            {
                var marker = contract.GetGenericTypeDefinition();
                if (marker == typeof(IReadModelConfiguration<>))
                {
                    Assert.True(type.Namespace?.EndsWith(".Database.Configurations.Read", StringComparison.Ordinal) == true, $"{type.FullName} belongs in Database.Configurations.Read");
                }
                else if (marker == typeof(IWriteModelConfiguration<>))
                {
                    Assert.True(type.Namespace?.EndsWith(".Database.Configurations.Write", StringComparison.Ordinal) == true, $"{type.FullName} belongs in Database.Configurations.Write");
                }
            }
        }
    }
}
