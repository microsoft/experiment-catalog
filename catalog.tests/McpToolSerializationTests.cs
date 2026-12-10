using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Catalog;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Xunit;

namespace Catalog.Tests;

public class McpToolSerializationTests
{
    [Fact]
    public async Task ListProjects_OmitsNullPropertiesAndPreservesEmptyStrings()
    {
        var result = await InvokeToolAsync("ListProjects");
        using var payload = ReadPayload(result);
        var project = Assert.Single(payload.RootElement.EnumerateArray());

        Assert.Equal("example", project.GetProperty("name").GetString());
        Assert.Equal("", project.GetProperty("note").GetString());
        Assert.False(project.TryGetProperty("emoji", out _));
        Assert.False(project.TryGetProperty("groundTruth", out _));
    }

    [Fact]
    public async Task GetExperiment_OmitsNestedNullMetricsAndPreservesZero()
    {
        var result = await InvokeToolAsync("GetExperiment", new()
        {
            ["project"] = JsonSerializer.SerializeToElement("example"),
            ["experiment"] = JsonSerializer.SerializeToElement("experiment"),
        });
        using var payload = ReadPayload(result);
        var metric = payload.RootElement.GetProperty("results")[0].GetProperty("metrics").GetProperty("score");

        Assert.Equal(0m, metric.GetProperty("value").GetDecimal());
        Assert.Equal(0, metric.GetProperty("count").GetInt32());
        Assert.Equal(2, metric.EnumerateObject().Count());
        Assert.False(payload.RootElement.TryGetProperty("statistics", out _));
    }

    [Fact]
    public async Task GetMetricDefinitions_OmitsNullsAndPreservesFalseAndEmptyCollections()
    {
        var result = await InvokeToolAsync("GetMetricDefinitions", new()
        {
            ["project"] = JsonSerializer.SerializeToElement("example"),
        });
        using var payload = ReadPayload(result);
        var metric = Assert.Single(payload.RootElement.EnumerateArray());

        Assert.Equal(0m, metric.GetProperty("min").GetDecimal());
        Assert.False(metric.GetProperty("isImportant").GetBoolean());
        Assert.Empty(metric.GetProperty("tags").EnumerateArray());
        Assert.False(metric.TryGetProperty("description", out _));
        Assert.False(metric.TryGetProperty("order", out _));
    }

    [Fact]
    public async Task CatalogRegistration_DoesNotChangeUnrelatedStructuredToolsOrProtocolNulls()
    {
        var result = await InvokeToolAsync("OtherStructuredTool");
        Assert.True(result.StructuredContent.HasValue);
        Assert.Equal(JsonValueKind.Null, result.StructuredContent.Value.GetProperty("note").ValueKind);

        var response = JsonSerializer.SerializeToElement<JsonRpcMessage>(
            new JsonRpcResponse { Id = new RequestId(1), Result = null },
            McpJsonUtilities.DefaultOptions);
        Assert.Equal(JsonValueKind.Null, response.GetProperty("result").ValueKind);
    }

    [McpServerTool(Name = "OtherStructuredTool", UseStructuredContent = true)]
    public static RequiredNullableResult OtherStructuredTool() => new("other", null);

    public sealed record RequiredNullableResult(string Name, string? Note);

    private static JsonDocument ReadPayload(CallToolResult result)
    {
        Assert.NotEqual(true, result.IsError);
        return JsonDocument.Parse(Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text);
    }

    private static async Task<CallToolResult> InvokeToolAsync(
        string name, Dictionary<string, JsonElement>? arguments = null)
    {
        var storage = DispatchProxy.Create<IStorageService, ToolStorage>();
        var services = new ServiceCollection();
        services.AddSingleton(storage);
        services.AddSingleton(new ExperimentService(
            NullLogger<ExperimentService>.Instance, storage, null!, null!));
        services.AddMcpServer()
            .WithStreamServerTransport(Stream.Null, Stream.Null)
            .WithCatalogTools()
            .WithTools<McpToolSerializationTests>();

        await using var provider = services.BuildServiceProvider();
        var server = provider.GetRequiredService<McpServer>();
        var tool = provider.GetServices<McpServerTool>().Single(tool => tool.ProtocolTool.Name == name);
        var request = new RequestContext<CallToolRequestParams>(
            server,
            new JsonRpcRequest { Id = new RequestId(1), Method = "tools/call" },
            new CallToolRequestParams { Name = name, Arguments = arguments });

        return await tool.InvokeAsync(request, CancellationToken.None);
    }

    public class ToolStorage : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            switch (targetMethod?.Name)
            {
                case nameof(IStorageService.GetProjectsAsync):
                    return Task.FromResult<IList<Project>>([new() { Name = "example", Note = "" }]);
                case nameof(IStorageService.GetMetricsAsync):
                    return Task.FromResult<IList<MetricDefinition>>(
                        [new() { Name = "score", Min = 0m, IsImportant = false, Tags = [] }]);
                case nameof(IStorageService.GetExperimentAsync):
                    return Task.FromResult(new Experiment
                    {
                        Name = "experiment",
                        Hypothesis = "example",
                        Results = [new Result { Set = "candidate", Metrics = new() { ["score"] = new() { Value = 0m, Count = 0 } } }],
                    });
                case nameof(IStorageService.TryValidProjectName):
                case nameof(IStorageService.TryValidExperimentName):
                    args![1] = null;
                    return true;
                default:
                    throw new NotSupportedException(targetMethod?.Name);
            }
        }
    }
}
