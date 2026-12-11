using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol;

namespace Catalog;

public static class CatalogMcpServerBuilderExtensions
{
    public static IMcpServerBuilder WithCatalogTools(this IMcpServerBuilder builder)
    {
        // Keep catalog payloads compact without changing MCP protocol serialization.
        var serializerOptions = new JsonSerializerOptions(McpJsonUtilities.DefaultOptions)
        {
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        };
        return builder.WithToolsFromAssembly(typeof(ProjectsTools).Assembly, serializerOptions);
    }
}
