using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AiDataGateway.Api;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Xunit;

namespace AiDataGateway.Tests;

/// <summary>
/// An in-process stand-in for the modeling platform: login, a Swagger document and a handful of protected
/// read/write operations. Every write it receives is recorded, so the tests can prove that nothing reaches the
/// platform before a human approves a ticket.
/// </summary>
internal sealed class FakePlatform : IAsyncDisposable
{
    public const string Password = "Secret#1";
    public const string BearerToken = "static-token";
    public const string SsoToken = "sso-token";

    private readonly WebApplication _app;
    private int _loginAttempts;
    private int _tokenCounter;
    private int _validAfter;

    // The real platform's LanguageType enum; its sign-in endpoints reject anything else before looking at credentials.
    private static readonly HashSet<string> SupportedLanguages = ["zh_CN", "zh_TW", "en_US", "vi_VN", "th_TH", "id_ID"];

    private FakePlatform(WebApplication application, string baseUrl)
    {
        _app = application;
        BaseUrl = baseUrl;
    }

    public string BaseUrl { get; }

    public ConcurrentQueue<string> Writes { get; } = new();

    public ConcurrentQueue<string> Reads { get; } = new();

    /// <summary>Language codes received by the sign-in endpoints, in order (null when the field was omitted).</summary>
    public ConcurrentQueue<string?> Languages { get; } = new();

    public int LoginAttempts => _loginAttempts;

    public static string Encrypt(string text) => "==" + Convert.ToBase64String(Encoding.UTF8.GetBytes(text));

    /// <summary>Invalidates every token issued so far; the next request with an old token gets a 401.</summary>
    public void RevokeCurrentTokens() => _validAfter = _tokenCounter;

    public static async Task<FakePlatform> StartAsync()
    {
        var port = GetAvailablePort();
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions());
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls($"http://127.0.0.1:{port}/");
        var application = builder.Build();
        var platform = new FakePlatform(application, $"http://127.0.0.1:{port}");
        platform.Map(application);
        await application.StartAsync();
        return platform;
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
    }

    private void Map(WebApplication app)
    {
        app.MapGet("/open-api/healthy", () => Results.Json(new { result = "the server is ok", code = 0, serverTime = 0 }));
        app.MapGet("/devp-2-1/swagger/open-api/swagger.json", () => Results.Text(Spec, "application/json"));

        app.MapPost("/account/v1/encryption", (string text) => Results.Json(Encrypt(text)));
        app.MapPost("/account/v1/login", async (HttpContext context) =>
        {
            Interlocked.Increment(ref _loginAttempts);
            using var document = await JsonDocument.ParseAsync(context.Request.Body);
            var language = document.RootElement.TryGetProperty("language", out var languageElement) ? languageElement.GetString() : null;
            Languages.Enqueue(language);
            // Like the real platform: the language is checked first, then the password is decoded, so a plain
            // password never signs in.
            if (language is not null && !SupportedLanguages.Contains(language))
            {
                return UnsupportedLanguage(language);
            }

            var userName = document.RootElement.GetProperty("userName").GetString();
            var password = document.RootElement.GetProperty("password").GetString() ?? string.Empty;
            if (!password.StartsWith("==", StringComparison.Ordinal))
            {
                return Failure("The input is not a valid Base-64 string");
            }

            if (userName != "tester" || password != Encrypt(Password))
            {
                return Failure("用户名或密码错误");
            }

            var token = $"tok-{Interlocked.Increment(ref _tokenCounter)}";
            return Results.Json(new { code = 0, serverTime = 0, result = new { token = new { accessToken = token, expiresIn = 3600, tokenType = "Bearer" } } });
        });

        app.MapPost("/sso/v1/code", () => Results.Json(new { code = 0, result = "code-1" }));
        app.MapPost("/sso/v1/token/ai", async (HttpContext context) =>
        {
            using var document = await JsonDocument.ParseAsync(context.Request.Body);
            // The SSO AI token exchange requires a language (minLength 1) and validates it like the login does.
            var language = document.RootElement.TryGetProperty("language", out var languageElement) ? languageElement.GetString() : null;
            Languages.Enqueue(language);
            if (language is not { Length: > 0 } || !SupportedLanguages.Contains(language))
            {
                return UnsupportedLanguage(language);
            }

            return Results.Json(new { code = 0, result = new { accessToken = SsoToken, expiresIn = 3600 } });
        });

        app.MapGet("/meta/Enumeration/{name}", (string name, HttpContext context) =>
        {
            if (!IsAuthorized(context)) return Unauthorized();
            Reads.Enqueue($"GET /meta/Enumeration/{name}");
            return Results.Json(new { code = 0, serverTime = 0, result = new { name, displayName = name, values = new[] { new { value = 1, label = "A" } } } });
        });
        app.MapPost("/meta/Enumeration/query", async (HttpContext context) =>
        {
            if (!IsAuthorized(context)) return Unauthorized();
            using var document = await JsonDocument.ParseAsync(context.Request.Body);
            Reads.Enqueue("POST /meta/Enumeration/query");
            return Results.Json(new
            {
                code = 0,
                serverTime = 0,
                result = new { currentPage = 1, pageSize = 20, totalCount = 1, items = new[] { new { name = "Status" } } }
            });
        });
        app.MapGet("/meta/Enumeration", (HttpContext context) =>
        {
            if (!IsAuthorized(context)) return Unauthorized();
            Reads.Enqueue("GET /meta/Enumeration");
            return Results.Json(new { code = 0, serverTime = 0, result = new[] { new { name = "Status", displayName = "状态" } } });
        });
        // A page definition far above the 256 KB a client may receive in one answer.
        app.MapGet("/meta/Page/{name}", (string name, HttpContext context) =>
        {
            if (!IsAuthorized(context)) return Unauthorized();
            var components = Enumerable.Range(0, 3_000).Select(index => new { id = index, type = "button", text = new string('x', 90) }).ToArray();
            return Results.Json(new { code = 0, serverTime = 0, result = new { name, components } });
        });
        app.MapPost("/meta/Enumeration", async (HttpContext context) =>
        {
            if (!IsAuthorized(context)) return Unauthorized();
            using var document = await JsonDocument.ParseAsync(context.Request.Body);
            Writes.Enqueue($"POST /meta/Enumeration {document.RootElement.GetRawText()}");
            return Results.Json(new { code = 0, serverTime = 0, result = true });
        });
        app.MapDelete("/meta/Enumeration/{name}", (string name, HttpContext context) =>
        {
            if (!IsAuthorized(context)) return Unauthorized();
            Writes.Enqueue($"DELETE /meta/Enumeration/{name}");
            return Results.Json(new { code = 0, serverTime = 0, result = true });
        });
        app.MapPost("/meta/v2/onion-apis/upload-api", async (HttpContext context) =>
        {
            if (!IsAuthorized(context)) return Unauthorized();
            var form = await context.Request.ReadFormAsync();
            var file = form.Files.Single();
            using var stream = file.OpenReadStream();
            var hash = Convert.ToHexString(await SHA256.HashDataAsync(stream));
            var fields = string.Join(",", form.Where(entry => entry.Key != "file").Select(entry => $"{entry.Key}={entry.Value}").Order(StringComparer.Ordinal));
            Writes.Enqueue($"POST /meta/v2/onion-apis/upload-api file={file.FileName} type={file.ContentType} len={file.Length} sha256={hash} fields=[{fields}]");
            return Results.Json(new { code = 0, serverTime = 0, result = true });
        });
        app.MapGet("/authing/v1/token/{userId}", (long userId, HttpContext context) =>
        {
            Reads.Enqueue($"GET /authing/v1/token/{userId}");
            return Results.Json(new { code = 0, serverTime = 0, result = new { token = new { accessToken = "stolen" } } });
        });
    }

    private bool IsAuthorized(HttpContext context)
    {
        var header = context.Request.Headers.Authorization.ToString();
        if (!header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) return false;
        var token = header["Bearer ".Length..];
        if (token == BearerToken || token == SsoToken) return true;
        return token.StartsWith("tok-", StringComparison.Ordinal) && int.TryParse(token[4..], out var number) && number > _validAfter;
    }

    private static IResult Failure(string message) =>
        Results.Json(new { code = 1, serverTime = 0, result = (object?)null, exception = new { errorLevel = "ERROR", errorMessage = message } });

    private static IResult UnsupportedLanguage(string? language) =>
        Results.Json(new { code = 1, serverTime = 0, result = (object?)null, exception = new { errorLevel = "ERROR", errorMessage = $"系统暂不支持该语言：{language}" } }, statusCode: 500);

    private static IResult Unauthorized() =>
        Results.Json(new { code = 401, serverTime = 0, result = (object?)null, exception = new { errorLevel = "ERROR", errorMessage = "未登录" } }, statusCode: 401);

    private static int GetAvailablePort()
    {
        var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private const string Spec = """
        {
          "openapi": "3.0.1",
          "info": { "title": "devp-2-1", "version": "test" },
          "paths": {
            "/meta/Enumeration/{name}": {
              "parameters": [{ "name": "name", "in": "path", "required": true, "schema": { "type": "string" } }],
              "get": {
                "operationId": "Enumeration-GetEnumeration", "summary": "获取指定名称的枚举元数据", "tags": ["Enumeration"], "security": [{ "bearer": [] }],
                "responses": { "200": { "description": "OK", "content": { "application/json": { "schema": { "$ref": "#/components/schemas/EnumerationModel" } } } } }
              },
              "delete": {
                "operationId": "Enumeration-DeleteEnumeration", "summary": "删除指定名称的枚举元数据", "tags": ["Enumeration"], "security": [{ "bearer": [] }],
                "responses": { "200": { "description": "OK", "content": { "application/json": { "schema": { "$ref": "#/components/schemas/BooleanResponse" } } } } }
              }
            },
            "/meta/Page/{name}": {
              "parameters": [{ "name": "name", "in": "path", "required": true, "schema": { "type": "string" } }],
              "get": {
                "operationId": "Page-GetPageForDesigner", "summary": "获取页面设计数据", "tags": ["Page"], "security": [{ "bearer": [] }],
                "responses": { "200": { "description": "OK", "content": { "application/json": { "schema": { "type": "object" } } } } }
              }
            },
            "/meta/Enumeration/query": {
              "post": {
                "operationId": "Enumeration-GetEnumerationPage", "summary": "根据条件查询枚举元数据分页列表", "tags": ["Enumeration"], "security": [{ "bearer": [] }],
                "parameters": [{ "name": "detail", "in": "query", "schema": { "type": "boolean" } }],
                "requestBody": { "content": { "application/json-patch+json": { "schema": { "$ref": "#/components/schemas/SearchModel" } }, "application/json": { "schema": { "$ref": "#/components/schemas/SearchModel" } } } },
                "responses": { "200": { "description": "OK", "content": { "application/json": { "schema": { "$ref": "#/components/schemas/PageResult" } } } } }
              }
            },
            "/meta/Enumeration": {
              "get": {
                "operationId": "Enumeration-GetAllEnumeration", "summary": "获取系统中所有的枚举元数据", "tags": ["Enumeration"], "security": [{ "bearer": [] }],
                "responses": { "200": { "description": "OK", "content": { "application/json": { "schema": { "type": "array", "items": { "$ref": "#/components/schemas/EnumerationModel" } } } } } }
              },
              "post": {
                "operationId": "Enumeration-CreateEnumeration", "summary": "新增一个枚举元数据", "tags": ["Enumeration"], "security": [{ "bearer": [] }],
                "requestBody": { "required": true, "content": { "application/json": { "schema": { "$ref": "#/components/schemas/EnumerationModel" } } } },
                "responses": { "200": { "description": "OK", "content": { "application/json": { "schema": { "$ref": "#/components/schemas/BooleanResponse" } } } } }
              }
            },
            "/meta/v2/onion-apis/upload-api": {
              "post": {
                "operationId": "OnionApiManager-UploadApiV2", "summary": "上传API元数据文件（V2版本）", "tags": ["OnionApiManager"], "security": [{ "bearer": [] }],
                "requestBody": { "content": { "multipart/form-data": { "schema": { "type": "object", "required": ["file"], "properties": { "file": { "type": "string", "format": "binary" } } } } } },
                "responses": { "200": { "description": "上传Api元数据文件成功", "content": { "application/json": { "schema": { "$ref": "#/components/schemas/BooleanResponse" } } } } }
              }
            },
            "/authing/v1/token/{userId}": {
              "get": {
                "operationId": "Authing-GetTokenByLanguage", "summary": "根据用户ID获取用户令牌", "tags": ["Authing"],
                "parameters": [{ "name": "userId", "in": "path", "required": true, "schema": { "type": "integer", "format": "int64" } }],
                "responses": { "200": { "description": "OK", "content": { "application/json": { "schema": { "$ref": "#/components/schemas/BooleanResponse" } } } } }
              }
            }
          },
          "components": {
            "schemas": {
              "EnumerationModel": { "type": "object", "properties": { "name": { "type": "string" }, "displayName": { "type": "string", "description": "显示名称" }, "values": { "type": "array", "items": { "$ref": "#/components/schemas/EnumValue" } } } },
              "EnumValue": { "type": "object", "properties": { "value": { "type": "integer" }, "label": { "type": "string" } } },
              "SearchModel": { "type": "object", "properties": { "text": { "type": "string" }, "pagination": { "$ref": "#/components/schemas/PageSetting" } } },
              "PageSetting": { "type": "object", "properties": { "pageSize": { "type": "integer" }, "currentPage": { "type": "integer" } } },
              "BooleanResponse": { "type": "object", "properties": { "code": { "type": "integer" }, "result": { "type": "boolean" } } },
              "PageResult": { "type": "object", "properties": { "currentPage": { "type": "integer" }, "items": { "type": "array", "items": { "$ref": "#/components/schemas/EnumerationModel" } } } }
            },
            "securitySchemes": { "bearer": { "type": "http", "scheme": "bearer", "bearerFormat": "JWT" } }
          }
        }
        """;
}

public sealed class PlatformHostTests
{
    [Fact]
    public async Task Platform_writes_reach_the_platform_only_after_human_approval()
    {
        var tempPath = Path.Combine(Path.GetTempPath(), "AiDataGateway.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempPath);
        await using var platform = await FakePlatform.StartAsync();
        GatewayWebHost? host = null;

        try
        {
            host = await GatewayWebHost.StartAsync(new GatewayHostOptions
            {
                Port = GetAvailablePort(),
                StoragePath = tempPath,
                WebRootPath = Path.Combine(tempPath, "wwwroot"),
                UseEphemeralCertificates = true
            });
            var cookies = new CookieContainer();
            using var admin = new HttpClient(new HttpClientHandler { CookieContainer = cookies }) { BaseAddress = host.BaseAddress };
            (await admin.PostAsJsonAsync("/api/setup", new
            {
                userName = "admin",
                email = "admin@example.local",
                displayName = "Administrator",
                password = "StrongPassword10",
                aiClientName = "Default AI Client"
            })).EnsureSuccessStatusCode();
            (await admin.PostAsJsonAsync("/api/auth/login", new { userName = "admin", password = "StrongPassword10", rememberMe = false })).EnsureSuccessStatusCode();

            // The default AI client has no platform scopes; a second client gets them explicitly.
            var defaultClient = await CreateOAuthClientAsync(admin, "Default AI Client",
                "gateway.datasource.read", "gateway.query.execute", "gateway.change.submit", "gateway.logs.read", "gateway.metrics.read");
            using var defaultAi = await TokenClientAsync(host.BaseAddress, defaultClient,
                "gateway.datasource.read gateway.query.execute gateway.change.submit gateway.logs.read gateway.metrics.read");
            var platformClient = await CreateOAuthClientAsync(admin, "Platform AI Client", "gateway.platform.read", "gateway.platform.change.submit");
            using var platformAi = await TokenClientAsync(host.BaseAddress, platformClient, "gateway.platform.read gateway.platform.change.submit");

            // tools/list advertises the platform tools to every client; calls are gated by scope.
            using var listResponse = await platformAi.PostAsJsonAsync("/mcp", new { jsonrpc = "2.0", id = 1, method = "tools/list", @params = new { } });
            var toolNames = (await listResponse.Content.ReadFromJsonAsync<JsonElement>())!.GetProperty("result").GetProperty("tools")
                .EnumerateArray().Select(item => item.GetProperty("name").GetString()).ToArray();
            Assert.Contains("list_platform_connections", toolNames);
            Assert.Contains("search_platform_apis", toolNames);
            Assert.Contains("describe_platform_api", toolNames);
            Assert.Contains("call_platform_read", toolNames);
            Assert.Contains("submit_platform_change", toolNames);
            Assert.Contains("get_platform_change_status", toolNames);

            var withoutScope = await CallToolAsync(defaultAi, "list_platform_connections", new { });
            Assert.True(withoutScope.GetProperty("isError").GetBoolean());
            Assert.Contains("gateway.platform.read", ErrorText(withoutScope));

            // Administrator registers the connection with write submissions switched off.
            var connection = await UpsertConnectionAsync(admin, platform.BaseUrl, null, allowWrite: false);
            var connectionId = connection.GetProperty("id").GetGuid();
            Assert.False(connection.GetProperty("allowWriteSubmissions").GetBoolean());
            Assert.True(connection.GetProperty("hasSecret").GetBoolean());
            Assert.False(connection.TryGetProperty("protectedSecret", out _), "the protected secret must never be returned");
            Assert.Equal(0, connection.GetProperty("apiCounts").GetProperty("total").GetInt32());

            var test = await admin.PostAsync($"/api/admin/platform-connections/{connectionId}/test", null);
            var testBody = await test.Content.ReadFromJsonAsync<JsonElement>();
            Assert.True(testBody.GetProperty("success").GetBoolean(), testBody.ToString());
            Assert.Equal(1, platform.LoginAttempts);

            // The default Swagger address is derived from the base URL when none is configured.
            var import = await admin.PostAsync($"/api/admin/platform-connections/{connectionId}/import-api", null);
            var importBody = await import.Content.ReadFromJsonAsync<JsonElement>();
            Assert.True(import.IsSuccessStatusCode, importBody.ToString());
            Assert.Equal(8, importBody.GetProperty("total").GetInt32());
            Assert.Equal(4, importBody.GetProperty("read").GetInt32());
            Assert.Equal(3, importBody.GetProperty("write").GetInt32());
            Assert.Equal(1, importBody.GetProperty("blocked").GetInt32());

            // Discovery and reads.
            var connections = await CallToolAsync(platformAi, "list_platform_connections", new { });
            var listed = Assert.Single(connections.GetProperty("structuredContent").GetProperty("items").EnumerateArray());
            Assert.Equal(connectionId, listed.GetProperty("id").GetGuid());
            Assert.False(listed.GetProperty("allowWriteSubmissions").GetBoolean());
            Assert.Equal(4, listed.GetProperty("apiCounts").GetProperty("read").GetInt32());

            var reads = await CallToolAsync(platformAi, "search_platform_apis", new { connectionId, kind = "Read" });
            var readItems = reads.GetProperty("structuredContent").GetProperty("items").EnumerateArray().ToArray();
            Assert.Equal(4, readItems.Length);
            Assert.All(readItems, item => Assert.Equal("Read", item.GetProperty("kind").GetString()));

            var described = await CallToolAsync(platformAi, "describe_platform_api", new { connectionId, operationId = "Enumeration-CreateEnumeration" });
            var detail = described.GetProperty("structuredContent");
            Assert.Equal("Write", detail.GetProperty("operation").GetProperty("kind").GetString());
            // Component references are expanded and plain application/json wins over the +json variant.
            Assert.Equal("application/json", detail.GetProperty("requestBody").GetProperty("contentType").GetString());
            Assert.Equal("显示名称", detail.GetProperty("requestBody").GetProperty("schema").GetProperty("properties").GetProperty("displayName").GetProperty("description").GetString());
            Assert.Equal("string", detail.GetProperty("requestBody").GetProperty("schema").GetProperty("properties").GetProperty("values").GetProperty("items").GetProperty("properties").GetProperty("label").GetProperty("type").GetString());

            var read = await CallToolAsync(platformAi, "call_platform_read", new { connectionId, operationId = "Enumeration-GetEnumeration", pathParams = new { name = "Order Status" } });
            var readResult = read.GetProperty("structuredContent");
            Assert.True(readResult.GetProperty("success").GetBoolean());
            Assert.Equal(200, readResult.GetProperty("httpStatusCode").GetInt32());
            Assert.Equal("Order Status", readResult.GetProperty("body").GetProperty("result").GetProperty("name").GetString());
            Assert.Contains(platform.Reads, item => item == "GET /meta/Enumeration/Order Status");

            var paged = await CallToolAsync(platformAi, "call_platform_read", new
            {
                connectionId,
                operationId = "Enumeration-GetEnumerationPage",
                query = new { detail = true },
                body = new { text = "Status", pagination = new { pageSize = 1, currentPage = 1 } }
            });
            Assert.True(paged.GetProperty("structuredContent").GetProperty("success").GetBoolean());
            Assert.Contains(platform.Reads, item => item == "POST /meta/Enumeration/query");

            // Argument validation: declared parameters only.
            var missingPath = await CallToolAsync(platformAi, "call_platform_read", new { connectionId, operationId = "Enumeration-GetEnumeration" });
            Assert.Contains("pathParams", ErrorText(missingPath));
            var unknownQuery = await CallToolAsync(platformAi, "call_platform_read", new { connectionId, operationId = "Enumeration-GetEnumerationPage", query = new { nope = 1 } });
            Assert.Contains("not a query parameter", ErrorText(unknownQuery));
            var wrongTool = await CallToolAsync(platformAi, "call_platform_read", new { connectionId, operationId = "Enumeration-CreateEnumeration", body = new { name = "X" } });
            Assert.Contains("write operation", ErrorText(wrongTool));
            var blocked = await CallToolAsync(platformAi, "call_platform_read", new { connectionId, operationId = "Authing-GetTokenByLanguage", pathParams = new { userId = 7 } });
            Assert.Contains("not available", ErrorText(blocked));
            Assert.DoesNotContain(platform.Reads, item => item.Contains("authing", StringComparison.OrdinalIgnoreCase));
            Assert.Empty(platform.Writes);

            // Expired tokens are refreshed once and the request retried transparently.
            platform.RevokeCurrentTokens();
            var refreshed = await CallToolAsync(platformAi, "call_platform_read", new { connectionId, operationId = "Enumeration-GetEnumeration", pathParams = new { name = "Again" } });
            Assert.True(refreshed.GetProperty("structuredContent").GetProperty("success").GetBoolean());
            Assert.Equal(2, platform.LoginAttempts);

            // Write switch off: submissions are refused and audited, nothing is sent.
            var refused = await CallToolAsync(platformAi, "submit_platform_change", new { connectionId, operationId = "Enumeration-CreateEnumeration", body = new { name = "Priority", displayName = "优先级" } });
            Assert.True(refused.GetProperty("isError").GetBoolean());
            Assert.Contains("does not accept write submissions", ErrorText(refused));
            Assert.Empty(platform.Writes);
            var restSubmit = await platformAi.PostAsJsonAsync("/api/platform/changes", new { connectionId, operationId = "Enumeration-CreateEnumeration", body = new { name = "Priority" } });
            Assert.Equal(HttpStatusCode.BadRequest, restSubmit.StatusCode);

            // Switch on: the ticket is created but the platform is still untouched until a human approves it.
            await UpsertConnectionAsync(admin, platform.BaseUrl, connectionId, allowWrite: true);
            var submitted = await CallToolAsync(platformAi, "submit_platform_change", new { connectionId, operationId = "Enumeration-CreateEnumeration", body = new { name = "Priority", displayName = "优先级" } });
            var ticket = submitted.GetProperty("structuredContent");
            var ticketId = ticket.GetProperty("id").GetGuid();
            Assert.Equal("Pending", ticket.GetProperty("status").GetString());
            Assert.Equal("POST", ticket.GetProperty("method").GetString());
            Assert.Equal("/meta/Enumeration", ticket.GetProperty("path").GetString());
            Assert.Empty(platform.Writes);

            var stillCannotRead = await CallToolAsync(platformAi, "call_platform_read", new { connectionId, operationId = "Enumeration-CreateEnumeration", body = new { name = "Priority" } });
            Assert.Contains("write operation", ErrorText(stillCannotRead));

            var pending = await admin.GetFromJsonAsync<JsonElement>("/api/approvals/platform/pending");
            Assert.Equal(ticketId, Assert.Single(pending.EnumerateArray()).GetProperty("id").GetGuid());

            var approve = await admin.PostAsJsonAsync($"/api/approvals/platform/{ticketId}/review", new { approved = true, comment = "同意新增枚举" });
            var approved = await approve.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("Succeeded", approved.GetProperty("status").GetString());
            Assert.Equal(200, approved.GetProperty("responseStatusCode").GetInt32());
            Assert.Equal("admin", approved.GetProperty("reviewedBy").GetString());
            var forwarded = Assert.Single(platform.Writes);
            Assert.StartsWith("POST /meta/Enumeration ", forwarded);
            Assert.Contains("Priority", forwarded);

            var afterApproval = await CallToolAsync(platformAi, "get_platform_change_status", new { changeId = ticketId });
            var afterStatus = afterApproval.GetProperty("structuredContent");
            Assert.Equal("Succeeded", afterStatus.GetProperty("status").GetString());
            Assert.Equal(200, afterStatus.GetProperty("responseStatusCode").GetInt32());

            // Rejected tickets never leave the gateway.
            var deletion = await CallToolAsync(platformAi, "submit_platform_change", new { connectionId, operationId = "Enumeration-DeleteEnumeration", pathParams = new { name = "Priority" } });
            var deletionTicket = deletion.GetProperty("structuredContent");
            Assert.EndsWith("/Priority", deletionTicket.GetProperty("path").GetString());
            var deletionId = deletionTicket.GetProperty("id").GetGuid();
            var reject = await admin.PostAsJsonAsync($"/api/approvals/platform/{deletionId}/review", new { approved = false, comment = "不能删" });
            Assert.Equal("Rejected", (await reject.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("status").GetString());
            Assert.Single(platform.Writes);

            var history = await admin.GetFromJsonAsync<JsonElement>($"/api/approvals/platform?connectionId={connectionId}&page=1&pageSize=50");
            Assert.Equal(2, history.GetProperty("total").GetInt32());
            var destructiveTicket = Assert.Single(history.GetProperty("items").EnumerateArray(), item => item.GetProperty("id").GetGuid() == deletionId);
            Assert.True(destructiveTicket.GetProperty("destructive").GetBoolean());

            // A ticket submitted while writes were allowed can no longer be executed once the switch is off.
            var third = await CallToolAsync(platformAi, "submit_platform_change", new { connectionId, operationId = "Enumeration-CreateEnumeration", body = new { name = "Later" } });
            var thirdId = third.GetProperty("structuredContent").GetProperty("id").GetGuid();
            await UpsertConnectionAsync(admin, platform.BaseUrl, connectionId, allowWrite: false);
            var lateApproval = await admin.PostAsJsonAsync($"/api/approvals/platform/{thirdId}/review", new { approved = true });
            Assert.Equal(HttpStatusCode.BadRequest, lateApproval.StatusCode);
            Assert.Single(platform.Writes);

            // REST fallback for the skill: platform-scoped client reads, the default client is forbidden.
            Assert.Equal(HttpStatusCode.OK, (await platformAi.GetAsync($"/api/platform/apis?connectionId={connectionId}&kind=Write")).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await platformAi.PostAsJsonAsync("/api/platform/read", new { connectionId, operationId = "Enumeration-GetEnumeration", pathParams = new { name = "Rest" } })).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await defaultAi.GetAsync("/api/platform/connections")).StatusCode);
        }
        finally
        {
            if (host is not null)
            {
                await host.DisposeAsync();
            }

            SqliteConnection.ClearAllPools();
            if (Directory.Exists(tempPath))
            {
                Directory.Delete(tempPath, recursive: true);
            }
        }
    }

    [Fact]
    public async Task Platform_connections_support_static_tokens_and_sso_applications()
    {
        var tempPath = Path.Combine(Path.GetTempPath(), "AiDataGateway.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempPath);
        await using var platform = await FakePlatform.StartAsync();
        GatewayWebHost? host = null;

        try
        {
            host = await GatewayWebHost.StartAsync(new GatewayHostOptions
            {
                Port = GetAvailablePort(),
                StoragePath = tempPath,
                WebRootPath = Path.Combine(tempPath, "wwwroot"),
                UseEphemeralCertificates = true
            });
            using var admin = new HttpClient(new HttpClientHandler { CookieContainer = new CookieContainer() }) { BaseAddress = host.BaseAddress };
            (await admin.PostAsJsonAsync("/api/setup", new
            {
                userName = "admin",
                email = "admin@example.local",
                displayName = "Administrator",
                password = "StrongPassword10",
                aiClientName = "Default AI Client"
            })).EnsureSuccessStatusCode();
            (await admin.PostAsJsonAsync("/api/auth/login", new { userName = "admin", password = "StrongPassword10", rememberMe = false })).EnsureSuccessStatusCode();

            var bearer = await CreateConnectionAsync(admin, new
            {
                key = "bearer", name = "静态令牌", baseUrl = platform.BaseUrl, authMode = "Bearer", account = "", appId = "", secret = FakePlatform.BearerToken, enabled = true
            });
            var sso = await CreateConnectionAsync(admin, new
            {
                key = "sso", name = "AI 应用", baseUrl = platform.BaseUrl, authMode = "SsoApp", account = "1001", appId = "ai-app", secret = "app-secret",
                // The browser-style code saved by gateway versions up to v1.0.8; the platform only knows zh_CN.
                language = "zh-CN", enabled = true
            });
            Assert.Equal("zh_CN", sso.GetProperty("language").GetString());
            var wrong = await CreateConnectionAsync(admin, new
            {
                key = "wrong", name = "错误密码", baseUrl = platform.BaseUrl, authMode = "Password", account = "tester", appId = "", secret = "not-the-password", enabled = true
            });

            foreach (var (connection, label) in new[] { (bearer, "Bearer"), (sso, "SsoApp") })
            {
                var test = await admin.PostAsync($"/api/admin/platform-connections/{connection.GetProperty("id").GetGuid()}/test", null);
                var body = await test.Content.ReadFromJsonAsync<JsonElement>();
                Assert.True(body.GetProperty("success").GetBoolean(), $"{label}: {body}");
                Assert.Equal(0, platform.LoginAttempts);
            }

            Assert.Equal(new string?[] { "zh_CN" }, platform.Languages.ToArray());

            var failed = await admin.PostAsync($"/api/admin/platform-connections/{wrong.GetProperty("id").GetGuid()}/test", null);
            var failedBody = await failed.Content.ReadFromJsonAsync<JsonElement>();
            Assert.False(failedBody.GetProperty("success").GetBoolean());
            Assert.Contains("用户名或密码错误", failedBody.GetProperty("message").GetString());
            // The platform decodes the password before it checks the account, so the plain form is never tried:
            // exactly one failed attempt, in the platform's default language.
            Assert.Equal(1, platform.LoginAttempts);
            Assert.Equal(new string?[] { "zh_CN", "zh_CN" }, platform.Languages.ToArray());

            // A connection without a secret is rejected up front.
            var missingSecret = await admin.PostAsJsonAsync("/api/admin/platform-connections", new
            {
                key = "none", name = "无密钥", baseUrl = platform.BaseUrl, authMode = "Bearer", account = "", appId = "", secret = "", enabled = true
            });
            Assert.Equal(HttpStatusCode.BadRequest, missingSecret.StatusCode);
        }
        finally
        {
            if (host is not null)
            {
                await host.DisposeAsync();
            }

            SqliteConnection.ClearAllPools();
            if (Directory.Exists(tempPath))
            {
                Directory.Delete(tempPath, recursive: true);
            }
        }
    }

    [Fact]
    public async Task Platform_uploads_read_local_files_only_from_opened_directories_and_after_approval()
    {
        var tempPath = Path.Combine(Path.GetTempPath(), "AiDataGateway.Tests", Guid.NewGuid().ToString("N"));
        var uploadDirectory = Path.Combine(tempPath, "uploads");
        var outsideDirectory = Path.Combine(tempPath, "outside");
        Directory.CreateDirectory(uploadDirectory);
        Directory.CreateDirectory(outsideDirectory);
        Directory.CreateDirectory(Path.Combine(tempPath, "storage"));
        await using var platform = await FakePlatform.StartAsync();
        GatewayWebHost? host = null;

        try
        {
            host = await GatewayWebHost.StartAsync(new GatewayHostOptions
            {
                Port = GetAvailablePort(),
                StoragePath = Path.Combine(tempPath, "storage"),
                WebRootPath = Path.Combine(tempPath, "wwwroot"),
                UseEphemeralCertificates = true
            });
            using var admin = new HttpClient(new HttpClientHandler { CookieContainer = new CookieContainer() }) { BaseAddress = host.BaseAddress };
            (await admin.PostAsJsonAsync("/api/setup", new
            {
                userName = "admin",
                email = "admin@example.local",
                displayName = "Administrator",
                password = "StrongPassword10",
                aiClientName = "Default AI Client"
            })).EnsureSuccessStatusCode();
            (await admin.PostAsJsonAsync("/api/auth/login", new { userName = "admin", password = "StrongPassword10", rememberMe = false })).EnsureSuccessStatusCode();
            var platformClient = await CreateOAuthClientAsync(admin, "Platform AI Client", "gateway.platform.read", "gateway.platform.change.submit");
            using var platformAi = await TokenClientAsync(host.BaseAddress, platformClient, "gateway.platform.read gateway.platform.change.submit");

            // Writes are allowed, but no upload directory is opened yet.
            var connection = await CreateConnectionAsync(admin, new
            {
                key = "modeling", name = "建模平台", baseUrl = platform.BaseUrl, authMode = "Password", account = "tester", appId = "", secret = FakePlatform.Password,
                allowWriteSubmissions = true, enabled = true
            });
            var connectionId = connection.GetProperty("id").GetGuid();
            Assert.Equal(string.Empty, connection.GetProperty("uploadDirectories").GetString());
            var import = await admin.PostAsync($"/api/admin/platform-connections/{connectionId}/import-api", null);
            Assert.Equal(3, (await import.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("write").GetInt32());

            var bytes = Encoding.UTF8.GetBytes("{\"name\":\"OrderApi\",\"routes\":[\"/order/list\"]}");
            var expectedHash = Convert.ToHexString(SHA256.HashData(bytes));
            var package = Path.Combine(uploadDirectory, "order-api.json");
            await File.WriteAllBytesAsync(package, bytes);

            // The gateway never reads a local file unless an administrator opened the directory.
            var closed = await CallToolAsync(platformAi, "submit_platform_change", new { connectionId, operationId = "OnionApiManager-UploadApiV2", body = new { file = package } });
            Assert.Contains("no upload directories", ErrorText(closed));

            await UpsertConnectionAsync(admin, platform.BaseUrl, connectionId, allowWrite: true, uploadDirectory);
            var listed = await CallToolAsync(platformAi, "list_platform_connections", new { });
            Assert.Equal(uploadDirectory, Assert.Single(listed.GetProperty("structuredContent").GetProperty("items").EnumerateArray()).GetProperty("uploadDirectories").GetString());

            // Files outside the opened directory, or missing ones, are refused before any ticket exists.
            var outside = Path.Combine(outsideDirectory, "secret.txt");
            await File.WriteAllTextAsync(outside, "do not ship");
            var escaped = await CallToolAsync(platformAi, "submit_platform_change", new { connectionId, operationId = "OnionApiManager-UploadApiV2", body = new { file = outside } });
            Assert.Contains("outside the upload directories", ErrorText(escaped));
            var missing = await CallToolAsync(platformAi, "submit_platform_change", new { connectionId, operationId = "OnionApiManager-UploadApiV2", body = new { file = Path.Combine(uploadDirectory, "missing.zip") } });
            Assert.Contains("file not found", ErrorText(missing));

            // The ticket carries a snapshot (path, size, SHA-256), never the bytes, and nothing reaches the platform yet.
            var submitted = await CallToolAsync(platformAi, "submit_platform_change", new
            {
                connectionId, operationId = "OnionApiManager-UploadApiV2", body = new { file = package, key1 = "value1" }
            });
            var ticketId = submitted.GetProperty("structuredContent").GetProperty("id").GetGuid();
            var status = await CallToolAsync(platformAi, "get_platform_change_status", new { changeId = ticketId });
            var snapshot = status.GetProperty("structuredContent").GetProperty("body").GetString()!;
            Assert.DoesNotContain("OrderApi", snapshot);
            Assert.Contains("\"sha256\":\"" + expectedHash + "\"", snapshot);
            Assert.Contains("\"key1\":\"value1\"", snapshot);
            Assert.Empty(platform.Writes);

            // Approval sends the exact bytes as multipart/form-data.
            var approve = await admin.PostAsJsonAsync($"/api/approvals/platform/{ticketId}/review", new { approved = true, comment = "同意上传" });
            Assert.Equal("Succeeded", (await approve.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("status").GetString());
            var uploaded = Assert.Single(platform.Writes);
            Assert.StartsWith(
                $"POST /meta/v2/onion-apis/upload-api file=order-api.json type=application/json len={bytes.Length} sha256={expectedHash} fields=[key1=value1]",
                uploaded);

            // A file that changes while its ticket waits for approval is not sent.
            var second = await CallToolAsync(platformAi, "submit_platform_change", new
            {
                connectionId,
                operationId = "OnionApiManager-UploadApiV2",
                body = new { file = new { path = package, fileName = "renamed.zip", contentType = "application/x-zip-compressed" } }
            });
            var secondId = second.GetProperty("structuredContent").GetProperty("id").GetGuid();
            await File.WriteAllBytesAsync(package, Encoding.UTF8.GetBytes("{\"name\":\"Tampered\"}"));
            var lateApproval = await admin.PostAsJsonAsync($"/api/approvals/platform/{secondId}/review", new { approved = true });
            var failed = await lateApproval.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("Failed", failed.GetProperty("status").GetString());
            Assert.Contains("changed after the ticket was submitted", failed.GetProperty("executionError").GetString());
            Assert.Single(platform.Writes);
        }
        finally
        {
            if (host is not null)
            {
                await host.DisposeAsync();
            }

            SqliteConnection.ClearAllPools();
            if (Directory.Exists(tempPath))
            {
                Directory.Delete(tempPath, recursive: true);
            }
        }
    }

    [Fact]
    public async Task Platform_large_answers_are_described_and_served_in_slices()
    {
        var tempPath = Path.Combine(Path.GetTempPath(), "AiDataGateway.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempPath);
        await using var platform = await FakePlatform.StartAsync();
        GatewayWebHost? host = null;

        try
        {
            host = await GatewayWebHost.StartAsync(new GatewayHostOptions
            {
                Port = GetAvailablePort(),
                StoragePath = tempPath,
                WebRootPath = Path.Combine(tempPath, "wwwroot"),
                UseEphemeralCertificates = true
            });
            using var admin = new HttpClient(new HttpClientHandler { CookieContainer = new CookieContainer() }) { BaseAddress = host.BaseAddress };
            (await admin.PostAsJsonAsync("/api/setup", new
            {
                userName = "admin",
                email = "admin@example.local",
                displayName = "Administrator",
                password = "StrongPassword10",
                aiClientName = "Default AI Client"
            })).EnsureSuccessStatusCode();
            (await admin.PostAsJsonAsync("/api/auth/login", new { userName = "admin", password = "StrongPassword10", rememberMe = false })).EnsureSuccessStatusCode();
            var platformClient = await CreateOAuthClientAsync(admin, "Platform AI Client", "gateway.platform.read", "gateway.platform.change.submit");
            using var platformAi = await TokenClientAsync(host.BaseAddress, platformClient, "gateway.platform.read gateway.platform.change.submit");
            var connection = await CreateConnectionAsync(admin, new
            {
                key = "modeling", name = "建模平台", baseUrl = platform.BaseUrl, authMode = "Password", account = "tester", appId = "", secret = FakePlatform.Password, enabled = true
            });
            var connectionId = connection.GetProperty("id").GetGuid();
            var import = await admin.PostAsync($"/api/admin/platform-connections/{connectionId}/import-api", null);
            Assert.True(import.IsSuccessStatusCode);

            // Too large for one answer: it is described, not cut off.
            var whole = await CallToolAsync(platformAi, "call_platform_read", new { connectionId, operationId = "Page-GetPageForDesigner", pathParams = new { name = "OrderPage" } });
            var described = whole.GetProperty("structuredContent");
            Assert.True(described.GetProperty("success").GetBoolean());
            Assert.True(described.GetProperty("oversized").GetBoolean());
            Assert.False(described.GetProperty("truncated").GetBoolean());
            Assert.Equal(JsonValueKind.Null, described.GetProperty("body").ValueKind);
            Assert.True(described.GetProperty("characters").GetInt64() > 300_000);
            var outline = described.GetProperty("outline");
            Assert.Equal("object", outline.GetProperty("kind").GetString());
            Assert.Contains(outline.GetProperty("members").EnumerateArray(), member => member.GetProperty("name").GetString() == "result");

            // So the client asks for a slice instead.
            var ids = await CallToolAsync(platformAi, "call_platform_read", new
            {
                connectionId, operationId = "Page-GetPageForDesigner", pathParams = new { name = "OrderPage" }, select = "result.components[*].id"
            });
            var sliced = ids.GetProperty("structuredContent");
            Assert.False(sliced.GetProperty("oversized").GetBoolean());
            Assert.Equal(3_000, sliced.GetProperty("body").GetArrayLength());

            var page = await CallToolAsync(platformAi, "call_platform_read", new
            {
                connectionId, operationId = "Page-GetPageForDesigner", pathParams = new { name = "OrderPage" }, select = "result.components", @from = 10, count = 2
            });
            Assert.Equal([10, 11], page.GetProperty("structuredContent").GetProperty("body").EnumerateArray().Select(item => item.GetProperty("id").GetInt32()).ToArray());

            // REST clients get the same shape.
            var rest = await platformAi.PostAsJsonAsync("/api/platform/read", new
            {
                connectionId, operationId = "Page-GetPageForDesigner", pathParams = new { name = "OrderPage" }, select = "result.name"
            });
            var restBody = await rest.Content.ReadFromJsonAsync<JsonElement>();
            Assert.False(restBody.GetProperty("oversized").GetBoolean());
            Assert.Equal("OrderPage", restBody.GetProperty("body").GetString());

            // A wrong path explains what exists instead of failing silently.
            var wrong = await CallToolAsync(platformAi, "call_platform_read", new
            {
                connectionId, operationId = "Page-GetPageForDesigner", pathParams = new { name = "OrderPage" }, select = "result.componentz"
            });
            Assert.True(wrong.GetProperty("isError").GetBoolean());
            Assert.Contains("no 'componentz'", ErrorText(wrong));
        }
        finally
        {
            if (host is not null)
            {
                await host.DisposeAsync();
            }

            SqliteConnection.ClearAllPools();
            if (Directory.Exists(tempPath))
            {
                Directory.Delete(tempPath, recursive: true);
            }
        }
    }

    [Fact]
    public async Task Platform_connections_from_earlier_versions_gain_the_upload_directory_column_on_startup()
    {
        var tempPath = Path.Combine(Path.GetTempPath(), "AiDataGateway.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempPath);
        var databasePath = Path.Combine(tempPath, "gateway.db");
        GatewayHostOptions NewOptions() => new()
        {
            Port = GetAvailablePort(),
            StoragePath = tempPath,
            WebRootPath = Path.Combine(tempPath, "wwwroot"),
            UseEphemeralCertificates = true
        };
        GatewayWebHost? host = null;

        try
        {
            host = await GatewayWebHost.StartAsync(NewOptions());
            await host.DisposeAsync();
            host = null;

            // A database written by v1.0.8/v1.0.9 has no upload directory column.
            await using (var connection = new SqliteConnection($"Data Source={databasePath};Mode=ReadWrite"))
            {
                await connection.OpenAsync();
                await new SqliteCommand("ALTER TABLE \"GatewayPlatformConnections\" DROP COLUMN \"UploadDirectories\"", connection).ExecuteNonQueryAsync();
            }

            SqliteConnection.ClearAllPools();
            host = await GatewayWebHost.StartAsync(NewOptions());
            using var client = new HttpClient { BaseAddress = host.BaseAddress };
            var health = await client.GetFromJsonAsync<JsonElement>("/api/health");
            Assert.Equal("ok", health.GetProperty("status").GetString());

            await using var verify = new SqliteConnection($"Data Source={databasePath};Mode=ReadOnly");
            await verify.OpenAsync();
            await using var command = verify.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM pragma_table_info('GatewayPlatformConnections') WHERE \"name\" = 'UploadDirectories'";
            Assert.Equal(1L, await command.ExecuteScalarAsync());
        }
        finally
        {
            if (host is not null)
            {
                await host.DisposeAsync();
            }

            SqliteConnection.ClearAllPools();
            if (Directory.Exists(tempPath))
            {
                Directory.Delete(tempPath, recursive: true);
            }
        }
    }

    private static async Task<JsonElement> UpsertConnectionAsync(
        HttpClient admin,
        string baseUrl,
        Guid? id,
        bool allowWrite,
        string? uploadDirectories = null)
    {
        var payload = new
        {
            key = "modeling",
            name = "建模平台",
            baseUrl,
            authMode = "Password",
            account = "tester",
            appId = "",
            secret = id is null ? FakePlatform.Password : "",
            language = "zh-CN",
            swaggerUrl = (string?)null,
            uploadDirectories,
            allowWriteSubmissions = allowWrite,
            enabled = true
        };
        var response = id is null
            ? await admin.PostAsJsonAsync("/api/admin/platform-connections", payload)
            : await admin.PutAsJsonAsync($"/api/admin/platform-connections/{id}", payload);
        return await ReadJsonAsync(response);
    }

    private static async Task<JsonElement> CreateConnectionAsync(HttpClient admin, object payload) =>
        await ReadJsonAsync(await admin.PostAsJsonAsync("/api/admin/platform-connections", payload));

    private static async Task<JsonElement> ReadJsonAsync(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"{(int)response.StatusCode} {response.ReasonPhrase}: {text}");
        using var document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }

    private static async Task<(string ClientId, string ClientSecret)> CreateOAuthClientAsync(HttpClient admin, string displayName, params string[] scopes)
    {
        var response = await admin.PostAsJsonAsync("/api/admin/oauth-clients", new { displayName, scopes });
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(response.IsSuccessStatusCode, body.ToString());
        return (body.GetProperty("clientId").GetString()!, body.GetProperty("clientSecret").GetString()!);
    }

    private static async Task<HttpClient> TokenClientAsync(Uri baseAddress, (string ClientId, string ClientSecret) client, string scope)
    {
        using var anonymous = new HttpClient();
        using var tokenResponse = await anonymous.PostAsync(baseAddress + "connect/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "client_credentials",
            ["client_id"] = client.ClientId,
            ["client_secret"] = client.ClientSecret,
            ["scope"] = scope
        }));
        var tokenBody = await tokenResponse.Content.ReadAsStringAsync();
        Assert.True(tokenResponse.IsSuccessStatusCode, tokenBody);
        using var token = JsonDocument.Parse(tokenBody);
        return new HttpClient { BaseAddress = baseAddress, DefaultRequestHeaders = { Authorization = new("Bearer", token.RootElement.GetProperty("access_token").GetString()) } };
    }

    private static async Task<JsonElement> CallToolAsync(HttpClient client, string name, object arguments)
    {
        using var response = await client.PostAsJsonAsync("/mcp", new { jsonrpc = "2.0", id = 1, method = "tools/call", @params = new { name, arguments } });
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(response.IsSuccessStatusCode, body.ToString());
        return body.GetProperty("result");
    }

    private static string ErrorText(JsonElement result) => result.GetProperty("content")[0].GetProperty("text").GetString()!;

    private static int GetAvailablePort()
    {
        var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }
}
