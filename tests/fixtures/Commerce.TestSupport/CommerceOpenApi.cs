using YamlDotNet.RepresentationModel;

namespace Commerce.TestSupport;

/// <summary>Reads operation identities from the independently published HTTP contracts.</summary>
public static class CommerceOpenApi
{
    internal static string[] OperationIds() =>
        [.. Operations("admin").Concat(Operations("customer")).Select(operation => operation.Id)];

    internal static IEnumerable<(string Id, string Path, string Method)> Operations(string audience)
    {
        using var reader = File.OpenText(Path.Combine(AppContext.BaseDirectory, "Contracts", audience + ".openapi.yaml"));
        var yaml = new YamlStream();
        yaml.Load(reader);
        var paths = (YamlMappingNode)yaml.Documents.Single().RootNode["paths"];
        foreach (var (path, item) in paths.Children)
        {
            foreach (var (method, operation) in ((YamlMappingNode)item).Children)
            {
                if (operation is YamlMappingNode mapping && mapping.Children.TryGetValue("operationId", out var id))
                {
                    yield return (id.ToString(), path.ToString(), method.ToString().ToUpperInvariant());
                }
            }
        }
    }
}
