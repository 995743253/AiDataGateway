using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;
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
    // Reviewed uploads: the API metadata file upload is open for approval; batch and plugin (DLL) uploads stay blocked.
    [InlineData("POST", "/meta/v2/onion-apis/upload-api", "OnionApiManager-UploadApiV2", PlatformApiKind.Write)]
    [InlineData("POST", "/meta/v2/onion-apis/upload-api/batch", "OnionApiManager-UploadApiBatchV2", PlatformApiKind.Blocked)]
    [InlineData("POST", "/meta/v2/onion-apis/upload-layered-api", "OnionApiManager-UploadLayeredApi", PlatformApiKind.Blocked)]
    // Business-flow metadata belongs to the modeling domain; running or evaluating flows, and cache maintenance, do not.
    [InlineData("GET", "/meta/BpFlow/design/{name}", "BpFlow-GetByNameForDesigner", PlatformApiKind.Read)]
    [InlineData("GET", "/meta/BpFlow/design/level/{name}/{id}", "BpFlow-GetBpByIdForDesign", PlatformApiKind.Read)]
    [InlineData("GET", "/meta/BpFlow/{name}", "BpFlow-GetByName", PlatformApiKind.Read)]
    [InlineData("POST", "/meta/BpFlow/query", "BpFlow-QueryForBasis", PlatformApiKind.Read)]
    [InlineData("PUT", "/meta/BpFlow/design/save", "BpFlow-SaveByDesigner", PlatformApiKind.Write)]
    [InlineData("POST", "/meta/BpFlow/debug", "BpFlow-Execute", PlatformApiKind.Blocked)]
    [InlineData("POST", "/meta/BpFlow/exec/{name}", "BpFlow-Execute", PlatformApiKind.Blocked)]
    [InlineData("POST", "/meta/BpFlow/formula/evaluate", "BpFlow-FormulaEvaluate", PlatformApiKind.Blocked)]
    [InlineData("DELETE", "/meta/BpFlow/clear-formula-cache", "BpFlow-ClearFormulaCache", PlatformApiKind.Blocked)]
    public void Classifier_only_opens_the_modeling_domain(string method, string path, string operationId, PlatformApiKind expected)
    {
        Assert.Equal(expected, PlatformApiOperationClassifier.Classify(method, path, operationId));
    }

    [Theory]
    [InlineData("DELETE", "TableGenericOpenApi-Delete", true)]
    [InlineData("POST", "Modeling-Delete", true)]
    [InlineData("PUT", "TableGenericOpenApi-UnApproval", true)]
    [InlineData("POST", "Modeling-BatchUnApproval", true)]
    [InlineData("POST", "BpFlow-BatchDelete", true)]
    [InlineData("PUT", "BpFlow-SaveByDesigner", false)]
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
        Assert.Equal(66, byKind[PlatformApiKind.Read]);
        Assert.Equal(110, byKind[PlatformApiKind.Write]);
        Assert.Equal(540, byKind[PlatformApiKind.Blocked]);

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

    [Fact]
    public void Connection_upload_directories_form_an_allowlist()
    {
        var connection = new PlatformConnection("modeling", "建模平台", "http://platform.example", PlatformAuthMode.Password);
        var root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "AiDataGateway.Tests", "upload-root"));
        Assert.False(connection.AllowsUploadFrom(Path.Combine(root, "a.zip")), "nothing is readable until a directory is opened");

        // Mixed separators, a trailing slash, a duplicate in another case and blank lines all collapse to one entry.
        connection.SetUploadDirectories($" {root.Replace('\\', '/')}\\ \r\n\n{root.ToUpperInvariant()} \n");
        var directory = Assert.Single(connection.UploadDirectoryList);
        Assert.Equal(root, directory);
        Assert.True(connection.AllowsUploadFrom(Path.Combine(root, "sub", "a.zip")));
        Assert.False(connection.AllowsUploadFrom(root + "-other" + Path.DirectorySeparatorChar + "a.zip"), "a sibling with the same prefix is outside");
        Assert.False(connection.AllowsUploadFrom(Path.GetFullPath(Path.Combine(root, "..", "elsewhere", "a.zip"))), "traversal resolves outside");
        Assert.Throws<ArgumentException>(() => connection.SetUploadDirectories("relative\\dir"));
    }

    [Fact]
    public async Task Upload_body_snapshots_files_from_opened_directories_and_sends_them_as_multipart()
    {
        var directory = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "AiDataGateway.Tests", Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            var bytes = Encoding.UTF8.GetBytes("{\"name\":\"OrderApi\",\"routes\":[\"/order/list\"]}");
            var path = Path.Combine(directory, "order-api.json");
            await File.WriteAllBytesAsync(path, bytes);
            var connection = new PlatformConnection("modeling", "建模平台", "http://platform.example", PlatformAuthMode.Password);
            connection.SetUploadDirectories(directory);

            var request = PlatformRequestBuilder.Build(UploadOperation(), connection, null, null,
                JsonSerializer.SerializeToElement(new { file = path, key1 = "value1" }));

            // The ticket records what will be sent, not the content itself.
            Assert.Equal(PlatformRequestBuilder.MultipartContentType, request.BodyContentType);
            using var snapshot = JsonDocument.Parse(request.JsonBody!);
            var file = snapshot.RootElement.GetProperty("file");
            Assert.Equal(path, file.GetProperty("path").GetString());
            Assert.Equal("order-api.json", file.GetProperty("fileName").GetString());
            Assert.Equal("application/json", file.GetProperty("contentType").GetString());
            Assert.Equal(bytes.Length, file.GetProperty("size").GetInt64());
            Assert.Equal(Convert.ToHexString(SHA256.HashData(bytes)), file.GetProperty("sha256").GetString());
            Assert.Equal("value1", snapshot.RootElement.GetProperty("key1").GetString());

            // Sending rebuilds the form with the exact bytes; plain JSON bodies are untouched.
            using var content = PlatformRequestBuilder.BuildContent(request.JsonBody, request.BodyContentType, UploadOperation().RequestBodyJson);
            var parts = await ReadMultipartAsync(content!);
            Assert.Equal(bytes, parts["file"].Bytes);
            Assert.Equal("order-api.json", parts["file"].FileName);
            Assert.Equal("value1", Encoding.UTF8.GetString(parts["key1"].Bytes));
            using var json = PlatformRequestBuilder.BuildContent("""{"name":"Priority"}""", null, "{}");
            Assert.Equal("application/json", json!.Headers.ContentType!.MediaType);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Upload_body_refuses_files_the_administrator_has_not_opened()
    {
        var directory = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "AiDataGateway.Tests", Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            var opened = Directory.CreateDirectory(Path.Combine(directory, "opened")).FullName;
            var package = Path.Combine(opened, "order-api.json");
            await File.WriteAllBytesAsync(package, Encoding.UTF8.GetBytes("{\"name\":\"A\"}"));
            var closed = new PlatformConnection("modeling", "建模平台", "http://platform.example", PlatformAuthMode.Password);
            var openedConnection = new PlatformConnection("modeling", "建模平台", "http://platform.example", PlatformAuthMode.Password);
            openedConnection.SetUploadDirectories(opened);

            JsonElement Body(string value) => JsonSerializer.SerializeToElement(new { file = value });

            var nowhere = Assert.Throws<ArgumentException>(() => PlatformRequestBuilder.Build(UploadOperation(), closed, null, null, Body(package)));
            Assert.Contains("no upload directories", nowhere.Message);

            var outside = Path.GetFullPath(Path.Combine(opened, "..", "secret.txt"));
            await File.WriteAllTextAsync(outside, "do not ship");
            var escaped = Assert.Throws<ArgumentException>(() => PlatformRequestBuilder.Build(UploadOperation(), openedConnection, null, null, Body(outside)));
            Assert.Contains("outside the upload directories", escaped.Message);

            var missing = Assert.Throws<ArgumentException>(() => PlatformRequestBuilder.Build(UploadOperation(), openedConnection, null, null, Body(Path.Combine(opened, "missing.zip"))));
            Assert.Contains("file not found", missing.Message);

            var relative = Assert.Throws<ArgumentException>(() => PlatformRequestBuilder.Build(UploadOperation(), openedConnection, null, null, Body("order-api.json")));
            Assert.Contains("not an absolute local path", relative.Message);

            var tooLarge = Assert.Throws<ArgumentException>(() => PlatformRequestBuilder.Build(UploadOperation(), openedConnection, null, null, Body(package), maxUploadBytes: 8));
            Assert.Contains("exceed the upload limit", tooLarge.Message);

            Assert.Throws<ArgumentException>(() => PlatformRequestBuilder.Build(UploadOperation(), openedConnection, null, null, null));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Upload_content_is_refused_when_the_file_changed_after_submission()
    {
        var directory = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "AiDataGateway.Tests", Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            var path = Path.Combine(directory, "order-api.json");
            await File.WriteAllBytesAsync(path, Encoding.UTF8.GetBytes("{\"name\":\"Original\"}"));
            var connection = new PlatformConnection("modeling", "建模平台", "http://platform.example", PlatformAuthMode.Password);
            connection.SetUploadDirectories(directory);
            var request = PlatformRequestBuilder.Build(UploadOperation(), connection, null, null,
                JsonSerializer.SerializeToElement(new { file = new { path, fileName = "renamed.zip", contentType = "application/x-zip-compressed" } }));

            await File.WriteAllBytesAsync(path, Encoding.UTF8.GetBytes("{\"name\":\"Tampered\"}"));
            var changed = Assert.Throws<InvalidOperationException>(
                () => PlatformRequestBuilder.BuildContent(request.JsonBody, request.BodyContentType, UploadOperation().RequestBodyJson));
            Assert.Contains("changed after the ticket was submitted", changed.Message);

            File.Delete(path);
            var gone = Assert.Throws<InvalidOperationException>(
                () => PlatformRequestBuilder.BuildContent(request.JsonBody, request.BodyContentType, UploadOperation().RequestBodyJson));
            Assert.Contains("can no longer be read", gone.Message);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void Importer_blocks_operations_whose_operationId_is_shared_by_several_paths()
    {
        const string document = """
            {
              "openapi": "3.0.1",
              "paths": {
                "/meta/Table/delete/detail": { "post": { "operationId": "Table-DeleteTableIndexes" } },
                "/meta/Table/delete/index/batch": { "post": { "operationId": "Table-DeleteTableIndexes" } },
                "/meta/Table/{name}": {
                  "get": { "operationId": "Table-GetMeta" },
                  "delete": { "operationId": "Table-GetMeta" }
                },
                "/meta/Label/{name}": { "get": { "operationId": "View-GetByName" } },
                "/meta/View/{name}": { "get": { "operationId": "View-GetByName" } }
              }
            }
            """;

        var result = PlatformSwaggerImporter.Parse(document, Guid.NewGuid());

        // Two reachable operations under one id cannot be addressed unambiguously: neither stays available.
        Assert.All(result.Operations.Where(item => item.OperationId == "Table-DeleteTableIndexes"), item => Assert.Equal(PlatformApiKind.Blocked, item.Kind));
        Assert.All(result.Operations.Where(item => item.OperationId == "Table-GetMeta"), item => Assert.Equal(PlatformApiKind.Blocked, item.Kind));
        // A copy that is blocked on its own does not make the reachable twin ambiguous.
        var view = Assert.Single(result.Operations.Where(item => item.OperationId == "View-GetByName" && item.Kind == PlatformApiKind.Read));
        Assert.Equal("/meta/View/{name}", view.Path);
    }

    [Fact]
    public async Task Response_reader_stops_at_the_limit_without_reading_the_rest()
    {
        Assert.Equal(("abcdef", false), await PlatformResponseReader.ReadAsync(new StringContent("abcdef"), 10, CancellationToken.None));
        Assert.Equal(("abcd", true), await PlatformResponseReader.ReadAsync(new StringContent("abcdef"), 4, CancellationToken.None));
        // Characters, not bytes: one CJK character is three bytes on the wire.
        Assert.Equal(("中", true), await PlatformResponseReader.ReadAsync(new StringContent("中文"), 1, CancellationToken.None));
        Assert.Equal(("", false), await PlatformResponseReader.ReadAsync(new StringContent(""), 4, CancellationToken.None));
    }

    [Fact]
    public void Projection_returns_small_answers_whole_and_applies_select_and_paging()
    {
        var body = JsonSerializer.SerializeToElement(new
        {
            code = 0,
            result = new { name = "OrderPage", items = new[] { new { id = 1, name = "a" }, new { id = 2, name = "b" }, new { id = 3, name = "c" } } }
        });
        var result = new PlatformCallResult(200, true, 0, null, body, null, false, body.GetRawText().Length, 1);

        var whole = PlatformResponseProjector.Project(result, null, null, null);
        Assert.False(whole.Oversized);
        Assert.Equal(body.GetRawText(), whole.Body!.Value.GetRawText());
        Assert.Equal(body.GetRawText().Length, whole.Characters);

        Assert.Equal("""["a","b","c"]""", PlatformResponseProjector.Project(result, "result.items[*].name", null, null).Body!.Value.GetRawText());
        Assert.Equal("\"b\"", PlatformResponseProjector.Project(result, "$.result.items[1].name", null, null).Body!.Value.GetRawText());
        Assert.Equal("""[{"id":2,"name":"b"},{"id":3,"name":"c"}]""", PlatformResponseProjector.Project(result, "result.items", 1, 2).Body!.Value.GetRawText());
        Assert.Equal("[]", PlatformResponseProjector.Project(result, "result.items", 9, 2).Body!.Value.GetRawText());
        Assert.Throws<ArgumentException>(() => PlatformResponseProjector.Select(body, "result.items[*].missing"));

        var missing = Assert.Throws<ArgumentException>(() => PlatformResponseProjector.Select(body, "result.itemz"));
        Assert.Contains("no 'itemz'", missing.Message);
        Assert.Contains("name, items", missing.Message);
        Assert.Contains("out of range", Assert.Throws<ArgumentException>(() => PlatformResponseProjector.Select(body, "result.items[7]")).Message);
        Assert.Contains("needs an array", Assert.Throws<ArgumentException>(() => PlatformResponseProjector.Select(body, "result.name[*]")).Message);
        Assert.Contains("between 1 and 500", Assert.Throws<ArgumentException>(() => PlatformResponseProjector.Page(body.GetProperty("result").GetProperty("items"), 0, 501)).Message);
        Assert.Contains("need an array", Assert.Throws<ArgumentException>(() => PlatformResponseProjector.Page(body, 0, 10)).Message);
    }

    [Fact]
    public void Projection_describes_oversized_answers_and_hands_out_the_selected_slice()
    {
        var items = Enumerable.Range(0, 3_000).Select(index => new { id = index, type = "button", text = new string('x', 90) }).ToArray();
        var body = JsonSerializer.SerializeToElement(new { code = 0, result = new { name = "OrderPage", items } });
        var result = new PlatformCallResult(200, true, 0, null, body, null, false, body.GetRawText().Length, 1);
        Assert.True(body.GetRawText().Length > PlatformResponseProjector.MaxClientCharacters);

        var oversized = PlatformResponseProjector.Project(result, null, null, null);
        Assert.True(oversized.Oversized);
        Assert.False(oversized.Truncated);
        Assert.Null(oversized.Body);
        Assert.Equal(body.GetRawText().Length, oversized.Characters);
        var outline = oversized.Outline!.Value;
        var members = outline.GetProperty("members").EnumerateArray().ToDictionary(member => member.GetProperty("name").GetString()!, member => member);
        Assert.Equal("object", members["result"].GetProperty("kind").GetString());
        var resultShape = members["result"].GetProperty("shape");
        var resultMembers = resultShape.GetProperty("members").EnumerateArray().ToDictionary(member => member.GetProperty("name").GetString()!, member => member);
        Assert.Equal(3_000, resultMembers["items"].GetProperty("count").GetInt32());
        Assert.True(resultMembers["items"].GetProperty("characters").GetInt64() > 200_000);
        Assert.True(oversized.Outline.Value.GetRawText().Length <= PlatformResponseProjector.MaxOutlineCharacters * 2);

        var names = PlatformResponseProjector.Project(result, "result.items[*].id", null, null);
        Assert.False(names.Oversized);
        Assert.Equal(3_000, names.Body!.Value.GetArrayLength());
        Assert.Equal(names.Body.Value.GetRawText().Length, names.ReturnedCharacters);

        var page = PlatformResponseProjector.Project(result, "result.items", 10, 2);
        Assert.False(page.Oversized);
        Assert.Equal([10, 11], page.Body!.Value.EnumerateArray().Select(item => item.GetProperty("id").GetInt32()).ToArray());

        // A slice that is still too large is described again instead of being cut.
        var stillBig = PlatformResponseProjector.Project(result, "result.items", null, null);
        Assert.True(stillBig.Oversized);
        Assert.Equal("array", stillBig.Outline!.Value.GetProperty("kind").GetString());
    }

    [Fact]
    public void Projection_keeps_failure_answers_whole_and_bounds_non_json_bodies()
    {
        var envelope = JsonSerializer.SerializeToElement(new { code = 500, result = (object?)null, exception = new { errorMessage = "boom" } });
        var failed = new PlatformCallResult(500, false, 500, "boom", envelope, null, false, envelope.GetRawText().Length, 1);
        var view = PlatformResponseProjector.Project(failed, "result.anything.else", 5, 5);
        Assert.False(view.Success);
        Assert.Equal("boom", view.ErrorMessage);
        Assert.Equal(envelope.GetRawText(), view.Body!.Value.GetRawText());

        var raw = new PlatformCallResult(502, false, null, "Bad Gateway", null, "<html>" + new string(' ', 300_000) + "</html>", false, 300_013, 1);
        var bounded = PlatformResponseProjector.Project(raw, null, null, null);
        Assert.True(bounded.Oversized);
        Assert.Null(bounded.Body);
        Assert.Null(bounded.Outline);
    }

    private static PlatformApiOperation UploadOperation() => new(
        Guid.NewGuid(),
        "POST",
        "/meta/v2/onion-apis/upload-api",
        "OnionApiManager-UploadApiV2",
        "上传API元数据文件",
        "OnionApiManager",
        PlatformApiKind.Write,
        true,
        "[]",
        """{"contentType":"multipart/form-data","required":false,"schema":{"type":"object","required":["file"],"properties":{"file":{"type":"string","format":"binary"}}}}""",
        "{}");

    private static async Task<Dictionary<string, (string? FileName, byte[] Bytes)>> ReadMultipartAsync(HttpContent content)
    {
        var parts = new Dictionary<string, (string?, byte[])>();
        foreach (var part in (MultipartFormDataContent)content)
        {
            var disposition = part.Headers.ContentDisposition!;
            parts[disposition.Name!.Trim('"')] = (disposition.FileName?.Trim('"'), await part.ReadAsByteArrayAsync());
        }

        return parts;
    }

    private static bool TryLoadRealCatalog([NotNullWhen(true)] out string? catalog)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "platform-open-api.swagger.json");
        catalog = File.Exists(path) ? File.ReadAllText(path) : null;
        return catalog is not null;
    }
}
