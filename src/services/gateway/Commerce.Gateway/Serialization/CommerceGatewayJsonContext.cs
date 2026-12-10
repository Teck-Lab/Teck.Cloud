using System.Text.Json;
using System.Text.Json.Serialization;
using Teck.Cloud.Commerce.Gateway.Models;

namespace Teck.Cloud.Commerce.Gateway.Serialization;

/// <summary>Generated JSON metadata for the edge problem documents.</summary>
[JsonSourceGenerationOptions(
    JsonSerializerDefaults.Web,
    GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(CommerceProblemView))]
public sealed partial class CommerceGatewayJsonContext : JsonSerializerContext;
