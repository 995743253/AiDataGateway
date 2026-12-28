using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using AiDataGateway.Application.Platform;
using AiDataGateway.Domain.Platform;

namespace AiDataGateway.Tests;

public sealed class PlatformApiTests
{
    private const string SwaggerUiPage = "http://platform.example/devp-2-1/index.html";

    [Theory]
    [InlineData("GET", "/meta/Table/{name}", "Table-GetMeta", PlatformApiKind.Read)]
    [InlineData("POST", "/meta/Table/query", "Table-QueryTableWithPage", PlatformApiKind.Read)]
    [InlineData("POST", "/meta/Modeling/query", "Modeling-Query", PlatformApiKind.Read)]
    [InlineData("POST", "/meta/Modeling/get-by-id", "Modeling-GetById", PlatformApiKind.Read)]
    [InlineData("POST", "/open-api/table/{route}/page", "TableGenericOpenApi-FindPage", PlatformApiKind.Read)]
    [InlineData("GET", "/open-api/table/{route}/{id}", "TableGenericOpenApi-GetById", PlatformApiKind.Read)]
    [InlineData("POST", "/meta/advance-ops/query4biz", "MetaAdvanceOps-QueryForBiz", PlatformApiKind.Read)]
    [InlineData("POST", "/meta/Table/design/save", "Table-SaveTable", PlatformApiKind.Write)]
    [InlineData("POST", "/meta/Table/sync/{name}", "Table-SyncSchema", PlatformApiKind.Write)]
    [InlineData("POST", "/meta/Modeling/batch-delete", "Modeling-Delete", PlatformApiKind.Write)]
    [InlineData("DELETE", "/open-api/table/{route}/{id}", "TableGenericOpenApi-Delete", PlatformApiKind.Write)]
    [InlineData("POST", "/meta/Table/assemblies/create", "Table-GenerateDynamicEntitiesAssembly", PlatformApiKind.Write)]
    [InlineData("POST", "/Ai/v1/table/create", "Ai-CreateTableForAi", PlatformApiKind.Write)]
    // Reviewed exceptions: write-looking names whose documented behaviour is a pure read.
    [InlineData("GET", "/meta/Table/system-columns", "Table-InitNewData", PlatformApiKind.Read)]
    [InlineData("POST", "/meta/Table/check", "Table-CheckTable", PlatformApiKind.Read)]
    // Reads that look harmless by verb but sit outside the modeling domain stay blocked, and so does everything
    // that hands out tokens or touches accounts.
    [InlineData("GET", "/authing/v1/token/{userId}", "Authing-GetTokenByLanguage", PlatformApiKind.Blocked)]
    [InlineData("GET", "/meta/Label/{name}", "Label-GetByName", PlatformApiKind.Blocked)]
    [InlineData("POST", "/account/v1/login", "Account-Login", PlatformApiKind.Blocked)]
    [InlineData("GET", "/meta/User", "User-GetAllUser", PlatformApiKind.Blocked)]
    [InlineData("POST", "/sso/v1/token/ai", "SsoLogin-ExchangeCodeForAiTokens", PlatformApiKind.Blocked)]
    [InlineData("POST", "/meta/advance-ops/v1/clear-caching", "MetaAdvanceOps-ClearCaching", PlatformApiKind.Blocked)]
    public void Classifier_only_opens_the_modeling_domain(string method, string path, string operationId, PlatformApiKind expected)
    {
        Assert.Equal(expected, PlatformApiOperationClassifier.Classify(method, path, operationId));
    }

    [Theory]
    [InlineData("DELETE", "TableGenericOpenApi-Delete", true)]
    [InlineData("POST", "Modeling-Delete", true)]
    [InlineData("PUT", "TableGenericOpenApi-UnApproval", true)]
    [InlineData("POST", "Modeling-BatchUnApproval", true)]
    [InlineData("POST", "Modeling-Update", false)]
    [InlineData("POST", "Table-CreateTable", false)]
    [InlineData("POST", "Modeling-UpdateApproval", false)]
    public void Classifier_flags_destructive_writes(string method, string operationId, bool expected)
    {
        Assert.Equal(expected, PlatformApiOperationClassifier.IsDestructive(method, operationId));
    }

    [Fact]
    public void Importer_classifies_the_real_platform_catalog()
    {
        // The real catalog is customer material and stays out of the repository; runs only where the file exists.
        if (!TryLoadRealCatalog(out var catalog))
        {
            return;
        }

        var result = PlatformSwaggerImporter.Parse(catalog, Guid.NewGuid());

        Assert.Equal(716, result.Operations.Count);
        var byKind = result.Operations.GroupBy(item => item.Kind).ToDictionary(group => group.Key, group => group.Count());
        Assert.Equal(55, byKind[PlatformApiKind.Read]);
        Assert.Equal(100, byKind[PlatformApiKind.Write]);
        Assert.Equal(561, byKind[PlatformApiKind.Blocked]);

        // Nothing reachable may live outside the modeling domain, and nothing in the domain may be blocked.
        foreach (var operation in result.Operations.Where(item => item.Kind != PlatformApiKind.Blocked))
        {
            Assert.True(operation.Path.StartsWith("/meta/", StringComparison.OrdinalIgnoreCase) ||
                        operation.Path.StartsWith("/open-api/table", StringComparison.OrdinalIgnoreCase) ||
                        operation.Path.StartsWith("/oapi-doc", StringComparison.OrdinalIgnoreCase) ||
                        operation.Path.StartsWith("/ai/", StringComparison.OrdinalIgnoreCase),
                        $"{operation} should not be reachable");
        }

        Assert.All(result.Operations.Where(item => item.Kind == PlatformApiKind.Read),
            item => Assert.DoesNotContain("delete", item.OperationId, StringComparison.OrdinalIgnoreCase));
        // GETs with side effects are caught by their verb, not by the method.
        Assert.Equal(PlatformApiKind.Write, result.Operations.Single(item => item.OperationId == "Table-GenerateDynamicEntitiesAssembly").Kind);
        Assert.Equal(PlatformApiKind.Write, result.Operations.Single(item => item.OperationId == "OpenApiDoc-GetInitStats").Kind);
        Assert.Equal(PlatformApiKind.Read, result.Operations.Single(item => item.OperationId == "Table-InitNewData").Kind);

        var tokenEndpoint = Assert.Single(result.Operations, item => item.OperationId == "Authing-GetTokenByLanguage");
        Assert.Equal(PlatformApiKind.Blocked, tokenEndpoint.Kind);
        Assert.Contains(result.Operations, item => item.OperationId == "Modeling-Query" && item.Kind == PlatformApiKind.Read);
        Assert.Contains(result.Operations, item => item.OperationId == "Table-SaveTable" && item.Kind == PlatformApiKind.Write);
        Assert.StartsWith("{\"FilterModel10\"", result.SchemasJson);
    }

    [Fact]
    public void Importer_extracts_parameters_request_body_and_responses()
    {
        // The real catalog is customer material and stays out of the repository; runs only where the file exists.
        if (!TryLoadRealCatalog(out var catalog))
        {
            return;
        }

        var result = PlatformSwaggerImporter.Parse(catalog, Guid.NewGuid());

        var getMeta = Assert.Single(result.Operations, item => item.OperationId == "Table-GetMeta");
        Assert.Equal("GET", getMeta.Method);
        Assert.Equal("/meta/Table/{name}", getMeta.Path);
        Assert.Equal("Table", getMeta.Tag);
        Assert.True(getMeta.RequiresAuth);
        var parameter = Assert.Single(JsonSerializer.Deserialize<List<JsonElement>>(getMeta.ParametersJson, new JsonSerializerOptions(JsonSerializerDefaults.Web))!);
        Assert.Equal("name", parameter.GetProperty("name").GetString());
        Assert.Equal("path", parameter.GetProperty("in").GetString());
        Assert.True(parameter.GetProperty("required").GetBoolean());
        Assert.Equal("{}", getMeta.RequestBodyJson);

        var query = Assert.Single(result.Operations, item => item.OperationId == "Modeling-Query");
        using var body = JsonDocument.Parse(query.RequestBodyJson);
        Assert.Equal("application/json", body.RootElement.GetProperty("contentType").GetString());
        Assert.Equal("#/components/schemas/ModelingQueryModel10", body.RootElement.GetProperty("schema").GetProperty("$ref").GetString());
        using var responses = JsonDocument.Parse(query.ResponsesJson);
        Assert.Equal("#/components/schemas/ModelingQueryResultDigiHua.sMOMDev.Provider.Definition.Models.Response.GenericResponse10",
            responses.RootElement.GetProperty("200").GetProperty("schema").GetProperty("$ref").GetString());

        var parameterized = Assert.Single(result.Operations, item => item.OperationId == "TableGenericOpenApi-GetById");
        var pathParameters = JsonSerializer.Deserialize<List<JsonElement>>(parameterized.ParametersJson, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Assert.Equal(["route", "id"], pathParameters.Select(item => item.GetProperty("name").GetString()));
        Assert.Equal("integer(int64)", pathParameters[1].GetProperty("type").GetString());
    }

    [Fact]
    public void Importer_resolves_local_references_and_merges_path_level_parameters()
    {
        const string document = """
            {
              "openapi": "3.0.1",
              "paths": {
                "/meta/Table/{name}": {
                  "parameters": [{ "$ref": "#/components/parameters/Name" }],
                  "get": {
                    "operationId": "Table-GetMeta",
                    "parameters": [{ "name": "detail", "in": "query", "schema": { "type": "boolean" } }],
                    "responses": { "200": { "content": { "application/json": { "schema": { "$ref": "#/components/schemas/Meta" } } } } }
                  },
                  "post": { "operationId": "Table-UpdateMeta", "requestBody": { "$ref": "#/components/requestBodies/MetaBody" } }
                }
              },
              "components": {
                "parameters": { "Name": { "name": "name", "in": "path", "required": true, "schema": { "type": "string" } } },
                "requestBodies": { "MetaBody": { "required": true, "content": { "application/json-patch+json": { "schema": { "$ref": "#/components/schemas/Meta" } } } } },
                "schemas": { "Meta": { "type": "object" } }
              }
            }
            """;

        var result = PlatformSwaggerImporter.Parse(document, Guid.NewGuid());

        var get = Assert.Single(result.Operations, item => item.OperationId == "Table-GetMeta");
        var parameters = JsonSerializer.Deserialize<List<JsonElement>>(get.ParametersJson, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Assert.Equal(["name", "detail"], parameters.Select(item => item.GetProperty("name").GetString()));
        Assert.False(get.RequiresAuth);
        Assert.Contains("\"200\"", get.ResponsesJson);

        var post = Assert.Single(result.Operations, item => item.OperationId == "Table-UpdateMeta");
        using var body = JsonDocument.Parse(post.RequestBodyJson);
        Assert.True(body.RootElement.GetProperty("required").GetBoolean());
        Assert.Equal("application/json-patch+json", body.RootElement.GetProperty("contentType").GetString());
        Assert.Equal(PlatformApiKind.Write, post.Kind);
    }

    [Fact]
    public void Importer_discovers_spec_addresses_from_a_swagger_ui_page()
    {
        const string page = """
            window.onload = function () {
                var configObject = JSON.parse('{"urls":[{"url":"swagger/open-api/swagger.json","name":"devp-2-1接口文档"},{"url":"/swagger/v1/swagger.json","name":"root"},{"url":"https://other.example/doc/swagger.json","name":"other"}],"deepLinking":true}');
            };
            """;

        var addresses = PlatformSwaggerImporter.DiscoverSpecUrls(page, new Uri(SwaggerUiPage));

        Assert.Equal(
        [
            "http://platform.example/devp-2-1/swagger/open-api/swagger.json",
            "http://platform.example/swagger/v1/swagger.json",
            "https://other.example/doc/swagger.json"
        ],
        addresses);
        Assert.Empty(PlatformSwaggerImporter.DiscoverSpecUrls("<html>not swagger</html>", new Uri(SwaggerUiPage)));
    }

    [Fact]
    public void Importer_rejects_documents_without_paths()
    {
        Assert.Throws<InvalidOperationException>(() => PlatformSwaggerImporter.Parse("""{"openapi":"3.0.1"}""", Guid.NewGuid()));
    }

    [Theory]
    [InlineData("zh-CN", "zh_CN")]
    [InlineData(" en-US ", "en_US")]
    [InlineData("zh_CN", "zh_CN")]
    [InlineData("", "zh_CN")]
    [InlineData(null, "zh_CN")]
    public void Connection_language_follows_the_platform_locale_format(string? language, string expected)
    {
        Assert.Equal(expected, PlatformConnection.NormalizeLanguage(language));
    }

    private static bool TryLoadRealCatalog([NotNullWhen(true)] out string? catalog)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "platform-open-api.swagger.json");
        catalog = File.Exists(path) ? File.ReadAllText(path) : null;
        return catalog is not null;
    }
}
