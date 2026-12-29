using System.Text.Json;
using AiDataGateway.Api.Security;
using AiDataGateway.Application.Abstractions;
using AiDataGateway.Application.Approvals;
using AiDataGateway.Application.DataSources;
using AiDataGateway.Application.Security;
using AiDataGateway.Application.Sql;
using AiDataGateway.Application.Projects;
using AiDataGateway.Application.Logs;
using AiDataGateway.Application.Monitoring;
using AiDataGateway.Application.Platform;
using AiDataGateway.Domain.Approvals;
using AiDataGateway.Domain.Platform;
using AiDataGateway.Infrastructure.Extensions;
using Microsoft.AspNetCore.Authorization;
using OpenIddict.Validation.AspNetCore;

namespace AiDataGateway.Api.Endpoints;

internal static class McpEndpoints
{
    private const string LatestProtocolVersion = "2025-06-18";
    private static readonly string[] SupportedProtocolVersions = [LatestProtocolVersion, "2025-03-26", "2024-11-05"];
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static IEndpointRouteBuilder MapMcpEndpoints(this IEndpointRouteBuilder endpoints, Uri baseAddress)
    {
        endpoints.MapGet("/.well-known/oauth-authorization-server", () => Results.Ok(new
        {
            issuer = baseAddress.ToString().TrimEnd('/'),
            token_endpoint = new Uri(baseAddress, "/connect/token").ToString(),
            grant_types_supported = new[] { "client_credentials" },
            token_endpoint_auth_methods_supported = new[] { "client_secret_post" },
            scopes_supported = GatewayScopes.Selectable
        }));

        endpoints.MapGet("/.well-known/oauth-protected-resource", () => Results.Ok(new
        {
            resource = new Uri(baseAddress, "/mcp").ToString(),
            authorization_servers = new[] { baseAddress.ToString().TrimEnd('/') },
            bearer_methods_supported = new[] { "header" },
            scopes_supported = GatewayScopes.Selectable
        }));

        endpoints.MapPost("/mcp", HandleAsync).RequireAuthorization(new AuthorizeAttribute
        {
            AuthenticationSchemes = OpenIddictValidationAspNetCoreDefaults.AuthenticationScheme
        });
        endpoints.MapGet("/mcp", () => Results.StatusCode(StatusCodes.Status405MethodNotAllowed));
        endpoints.MapDelete("/mcp", () => Results.StatusCode(StatusCodes.Status405MethodNotAllowed));
        return endpoints;
    }

    private static async Task<IResult> HandleAsync(
        HttpContext context,
        DataSourceService dataSources,
        QueryService queries,
        ChangeSubmissionService submissions,
        IChangeRequestRepository changes,
        ProjectService projects,
        LogSourceService logs,
        MonitoringService monitoring,
        GatewayExtensionManager extensions,
        PlatformAccessService platform,
        CancellationToken cancellationToken)
    {
        if (context.User.Identity?.IsAuthenticated != true ||
            !context.Request.Headers.Authorization.ToString().StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            return Results.Unauthorized();
        }

        JsonDocument document;
        try
        {
            document = await JsonDocument.ParseAsync(context.Request.Body, cancellationToken: cancellationToken);
        }
        catch (JsonException exception)
        {
            return RpcError(null, -32700, "Parse error", exception.Message);
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return RpcError(null, -32600, "Invalid Request", "MCP batch requests are not supported.");
            }

            var id = root.TryGetProperty("id", out var idElement) ? idElement.Clone() : (JsonElement?)null;
            if (!root.TryGetProperty("jsonrpc", out var jsonRpc) || jsonRpc.GetString() != "2.0" ||
                !root.TryGetProperty("method", out var methodElement) || string.IsNullOrWhiteSpace(methodElement.GetString()))
            {
                return RpcError(id, -32600, "Invalid Request");
            }

            var method = methodElement.GetString()!;
            if (!HeaderMatches(context.Request, "Mcp-Method", method))
            {
                return Results.BadRequest(new { message = "Mcp-Method header does not match the JSON-RPC method." });
            }

            var protocolHeader = context.Request.Headers["MCP-Protocol-Version"].ToString();
            if (!string.IsNullOrWhiteSpace(protocolHeader) && !SupportedProtocolVersions.Contains(protocolHeader, StringComparer.Ordinal))
            {
                return Results.BadRequest(new { message = $"Unsupported MCP protocol version '{protocolHeader}'." });
            }

            if (id is null)
            {
                return Results.StatusCode(StatusCodes.Status202Accepted);
            }

            try
            {
                return method switch
                {
                    "initialize" => RpcResult(id, Initialize(root)),
                    "ping" => RpcResult(id, new { }),
                    "tools/list" => RpcResult(id, new { tools = ListTools(context, extensions) }),
                    "tools/call" => await CallToolAsync(id, root, context, dataSources, queries, submissions, changes, projects, logs, monitoring, extensions, platform, cancellationToken),
                    _ => RpcError(id, -32601, "Method not found", method)
                };
            }
            catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or KeyNotFoundException or FormatException)
            {
                return method == "tools/call"
                    ? RpcResult(id, ToolError(exception.Message))
                    : RpcError(id, -32602, "Invalid params", exception.Message);
            }
        }
    }

    private static object Initialize(JsonElement request)
    {
        var requestedVersion = request.TryGetProperty("params", out var parameters) &&
                               parameters.TryGetProperty("protocolVersion", out var version)
            ? version.GetString()
            : null;
        var negotiatedVersion = requestedVersion is not null && SupportedProtocolVersions.Contains(requestedVersion, StringComparer.Ordinal)
            ? requestedVersion
            : LatestProtocolVersion;
        return new
        {
            protocolVersion = negotiatedVersion,
            capabilities = new { tools = new { listChanged = true } },
            serverInfo = new { name = "AiDataGateway", version = typeof(McpEndpoints).Assembly.GetName().Version?.ToString() ?? "1.0.0" },
            instructions = "Use tools/list to discover built-in and installed custom_* tools. Use list_projects to resolve project codes to database, log source, and monitoring identifiers. Use query_database only for read-only SQL, query_logs for application logs, and query_server_metrics for server status. Submit all writes with submit_change; approval is completed by a human in the gateway UI. For external platforms use list_platform_connections, search_platform_apis and describe_platform_api first; call_platform_read only executes operations classified Read, and every write must go through submit_platform_change, which is forwarded to the platform only after a human approves it in the gateway UI."
        };
    }

    private static object[] ListTools(HttpContext context, GatewayExtensionManager extensions) =>
    [
        new
        {
            name = "list_data_sources",
            description = "List enabled database targets available through the local AI data gateway.",
            inputSchema = new { type = "object", properties = new { }, additionalProperties = false },
            annotations = new { readOnlyHint = true, destructiveHint = false }
        },
        new
        {
            name = "list_projects",
            description = "List enabled projects and their associated database and log source identifiers.",
            inputSchema = new { type = "object", properties = new { }, additionalProperties = false },
            annotations = new { readOnlyHint = true, destructiveHint = false }
        },
        new
        {
            name = "list_log_sources",
            description = "List enabled log sources, optionally restricted to one project code. Credentials and local paths are never returned.",
            inputSchema = new
            {
                type = "object",
                properties = new { projectCode = new { type = "string", description = "Optional project code." } },
                additionalProperties = false
            },
            annotations = new { readOnlyHint = true, destructiveHint = false }
        },
        new
        {
            name = "query_logs",
            description = "Read structured local NLog, Seq, or remote-agent events associated with a project. Prefer searchText/propertyName/propertyValue; use query only for advanced Seq filter syntax.",
            inputSchema = new
            {
                type = "object",
                properties = new
                {
                    projectCode = new { type = "string", minLength = 1, description = "Project code returned by list_projects." },
                    logSourceKey = new { type = "string", description = "Required when the project has multiple enabled log sources." },
                    query = new { type = "string", description = "Optional advanced Seq filter expression." },
                    searchText = new { type = "string", description = "Beginner-friendly case-insensitive text search." },
                    propertyName = new { type = "string", description = "Optional structured property name." },
                    propertyValue = new { type = "string", description = "Optional exact Seq property value or local contains value." },
                    level = new { type = "string", description = "Optional exact log level." },
                    fromUtc = new { type = "string", format = "date-time" },
                    toUtc = new { type = "string", format = "date-time" },
                    count = new { type = "integer", minimum = 1, maximum = 500, @default = 100 }
                },
                required = new[] { "projectCode" },
                additionalProperties = false
            },
            annotations = new { readOnlyHint = true, destructiveHint = false }
        },
        new
        {
            name = "query_server_metrics",
            description = "Read recent CPU, memory, disk, network and uptime metrics from a local or remote server linked to a project.",
            inputSchema = new
            {
                type = "object",
                properties = new
                {
                    projectCode = new { type = "string", minLength = 1, description = "Project code returned by list_projects." },
                    targetKey = new { type = "string", description = "Required when the project has multiple enabled monitoring targets." },
                    fromUtc = new { type = "string", format = "date-time" },
                    toUtc = new { type = "string", format = "date-time" },
                    count = new { type = "integer", minimum = 1, maximum = 500, @default = 100 }
                },
                required = new[] { "projectCode" },
                additionalProperties = false
            },
            annotations = new { readOnlyHint = true, destructiveHint = false }
        },
        new
        {
            name = "validate_sql",
            description = "Validate and classify SQL without connecting to a database.",
            inputSchema = new
            {
                type = "object",
                properties = new { sql = new { type = "string", minLength = 1, description = "SQL text to validate." } },
                required = new[] { "sql" },
                additionalProperties = false
            },
            annotations = new { readOnlyHint = true, destructiveHint = false }
        },
        new
        {
            name = "query_database",
            description = "Execute a policy-checked read-only SQL query. Table blacklist and row limits are enforced by the gateway.",
            inputSchema = DataSourceSqlSchema(),
            annotations = new { readOnlyHint = true, destructiveHint = false }
        },
        new
        {
            name = "submit_change",
            description = "Submit write or DDL SQL as a pending human-approval ticket. This tool never approves or directly executes the change.",
            inputSchema = DataSourceSqlSchema(),
            annotations = new { readOnlyHint = false, destructiveHint = false }
        },
        new
        {
            name = "get_change_status",
            description = "Read the current status of a previously submitted change ticket.",
            inputSchema = new
            {
                type = "object",
                properties = new { changeId = new { type = "string", format = "uuid", description = "Approval ticket ID." } },
                required = new[] { "changeId" },
                additionalProperties = false
            },
            annotations = new { readOnlyHint = true, destructiveHint = false }
        },
        new
        {
            name = "list_platform_connections",
            description = "List enabled external platform connections with their imported API counts (read/write/blocked) and whether write submissions are allowed.",
            inputSchema = new { type = "object", properties = new { }, additionalProperties = false },
            annotations = new { readOnlyHint = true, destructiveHint = false }
        },
        new
        {
            name = "search_platform_apis",
            description = "Search the imported platform API catalog. Only modeling operations are reachable: kind Read executes directly, kind Write needs approval, kind Blocked is never callable.",
            inputSchema = new
            {
                type = "object",
                properties = new
                {
                    connectionId = new { type = "string", format = "uuid", description = "ID returned by list_platform_connections." },
                    keyword = new { type = "string", description = "Optional text matched against operationId, path, summary and tag." },
                    kind = new { type = "string", @enum = new[] { "Read", "Write", "Blocked" }, description = "Optional classification filter." }
                },
                required = new[] { "connectionId" },
                additionalProperties = false
            },
            annotations = new { readOnlyHint = true, destructiveHint = false }
        },
        new
        {
            name = "describe_platform_api",
            description = "Describe one platform operation: declared parameters plus the expanded request body and response schemas needed to call it.",
            inputSchema = new
            {
                type = "object",
                properties = new
                {
                    connectionId = new { type = "string", format = "uuid", description = "ID returned by list_platform_connections." },
                    operationId = new { type = "string", minLength = 1, description = "Operation ID returned by search_platform_apis." }
                },
                required = new[] { "connectionId", "operationId" },
                additionalProperties = false
            },
            annotations = new { readOnlyHint = true, destructiveHint = false }
        },
        new
        {
            name = "call_platform_read",
            description = "Execute a platform operation classified Read. Operations classified Write or Blocked are rejected; pathParams/query must match the declared parameters. " +
                          "Answers above 256 KB come back as oversized=true with an outline (member sizes, array lengths): call again with select (dotted path) and from/count to fetch just the part you need.",
            inputSchema = PlatformReadSchema(),
            annotations = new { readOnlyHint = true, destructiveHint = false }
        },
        new
        {
            name = "submit_platform_change",
            description = "Submit a platform write operation as a pending human-approval ticket. Requires the connection's write switch to be enabled by an administrator. This tool never forwards the call itself; approval happens in the gateway UI. File uploads reference local files by path (see the body field).",
            inputSchema = PlatformCallSchema(),
            annotations = new { readOnlyHint = false, destructiveHint = false }
        },
        new
        {
            name = "get_platform_change_status",
            description = "Read the current status, and the platform response once executed, of a previously submitted platform change ticket.",
            inputSchema = new
            {
                type = "object",
                properties = new { changeId = new { type = "string", format = "uuid", description = "Approval ticket ID." } },
                required = new[] { "changeId" },
                additionalProperties = false
            },
            annotations = new { readOnlyHint = true, destructiveHint = false }
        },
        .. extensions.List().Where(module => module.Enabled && module.Loaded)
             .SelectMany(module => module.Tools.Where(tool => tool.VisibleInMcp && CustomModuleEndpoints.CanUse(context, tool.Capability)).Select(tool => (object)new
            {
                name = tool.PublicName,
                description = $"[{module.Name}] {tool.Description}",
                inputSchema = tool.InputSchema,
                annotations = new { readOnlyHint = tool.ReadOnly, destructiveHint = !tool.ReadOnly }
            }))
    ];

    private static object DataSourceSqlSchema() => new
    {
        type = "object",
        properties = new
        {
            dataSourceId = new { type = "string", format = "uuid", description = "ID returned by list_data_sources." },
            sql = new { type = "string", minLength = 1, description = "SQL text." }
        },
        required = new[] { "dataSourceId", "sql" },
        additionalProperties = false
    };

    private const string PlatformBodyDescription =
        "Optional JSON request body (object or array) when the operation declares one. " +
        "For multipart/form-data operations (file uploads) pass each file field as an absolute local path string " +
        "or { path, fileName?, contentType? }; the file must sit inside one of the connection's uploadDirectories " +
        "(see list_platform_connections) and is read by the gateway only after approval.";

    private static object PlatformCallSchema() => new
    {
        type = "object",
        properties = new
        {
            connectionId = new { type = "string", format = "uuid", description = "ID returned by list_platform_connections." },
            operationId = new { type = "string", minLength = 1, description = "Operation ID returned by search_platform_apis." },
            pathParams = new { type = "object", description = "Values for the {placeholders} in the operation path, keyed by parameter name." },
            query = new { type = "object", description = "Optional query parameters declared by the operation." },
            body = new { description = PlatformBodyDescription }
        },
        required = new[] { "connectionId", "operationId" },
        additionalProperties = false
    };

    /// <summary>Reads additionally slice large answers; submissions share the call arguments without the slicing fields.</summary>
    private static object PlatformReadSchema() => new
    {
        type = "object",
        properties = new
        {
            connectionId = new { type = "string", format = "uuid", description = "ID returned by list_platform_connections." },
            operationId = new { type = "string", minLength = 1, description = "Operation ID returned by search_platform_apis." },
            pathParams = new { type = "object", description = "Values for the {placeholders} in the operation path, keyed by parameter name." },
            query = new { type = "object", description = "Optional query parameters declared by the operation." },
            body = new { description = PlatformBodyDescription },
            select = new
            {
                type = "string",
                description = "Dotted path into the platform answer, e.g. result.records[*].name or result.components[3]. " +
                              "A previous answer with oversized=true carried an outline naming what can be selected; [*] collects every match into an array."
            },
            from = new { type = "integer", minimum = 0, description = "Index of the first element to return from the selected array (default 0)." },
            count = new { type = "integer", minimum = 1, maximum = PlatformResponseProjector.MaxPageItems, description = "Number of elements to return (default 100, at most 500)." }
        },
        required = new[] { "connectionId", "operationId" },
        additionalProperties = false
    };

    private static async Task<IResult> CallToolAsync(
        JsonElement? id,
        JsonElement request,
        HttpContext context,
        DataSourceService dataSources,
        QueryService queries,
        ChangeSubmissionService submissions,
        IChangeRequestRepository changes,
        ProjectService projects,
        LogSourceService logs,
        MonitoringService monitoring,
        GatewayExtensionManager extensions,
        PlatformAccessService platform,
        CancellationToken cancellationToken)
    {
        var parameters = RequiredObject(request, "params");
        var name = RequiredString(parameters, "name");
        if (!HeaderMatches(context.Request, "Mcp-Name", name))
        {
            return Results.BadRequest(new { message = "Mcp-Name header does not match the requested tool." });
        }
        var arguments = parameters.TryGetProperty("arguments", out var argumentElement) && argumentElement.ValueKind == JsonValueKind.Object
            ? argumentElement
            : default;
        var actor = GatewayPrincipal.Actor(context.User);

        object payload = name switch
        {
            "list_data_sources" => await ListDataSourcesAsync(context, dataSources, cancellationToken),
            "list_projects" => await ListProjectsAsync(context, projects, cancellationToken),
            "list_log_sources" => await ListLogSourcesAsync(context, projects, logs, arguments, cancellationToken),
            "query_logs" => await QueryLogsAsync(context, logs, arguments, actor, cancellationToken),
            "query_server_metrics" => await QueryServerMetricsAsync(context, monitoring, arguments, cancellationToken),
            "validate_sql" => queries.Validate(RequiredString(arguments, "sql")),
            "query_database" => await QueryAsync(context, queries, arguments, actor, cancellationToken),
            "submit_change" => await SubmitAsync(context, submissions, arguments, actor, cancellationToken),
            "get_change_status" => await GetChangeStatusAsync(context, changes, arguments, cancellationToken),
            "list_platform_connections" => await ListPlatformConnectionsAsync(context, platform, cancellationToken),
            "search_platform_apis" => await SearchPlatformApisAsync(context, platform, arguments, cancellationToken),
            "describe_platform_api" => await DescribePlatformApiAsync(context, platform, arguments, cancellationToken),
            "call_platform_read" => await CallPlatformReadAsync(context, platform, arguments, actor, cancellationToken),
            "submit_platform_change" => await SubmitPlatformChangeAsync(context, platform, arguments, actor, cancellationToken),
            "get_platform_change_status" => await GetPlatformChangeStatusAsync(context, platform, arguments, cancellationToken),
            _ when extensions.FindTool(name) is { } extensionTool && CustomModuleEndpoints.CanUse(context, extensionTool.Capability) =>
                await extensions.InvokePublicToolAsync(name, arguments, actor, cancellationToken),
            _ => throw new ArgumentException($"Unknown tool '{name}'.")
        };
        return RpcResult(id, ToolSuccess(payload));
    }

    private static async Task<object> ListProjectsAsync(HttpContext context, ProjectService service, CancellationToken cancellationToken)
    {
        Demand(context, GatewayScopes.DataSourceRead);
        var items = await service.ListAsync(cancellationToken);
        return new
        {
            items = items.Where(item => item.Enabled).Select(item => new
            {
                item.Id,
                item.Code,
                item.Name,
                dataSources = item.DataSources.Where(source => source.Enabled),
                logSources = item.LogSources.Where(source => source.Enabled),
                monitorTargets = item.MonitorTargets.Where(target => target.Enabled)
            })
        };
    }

    private static async Task<object> QueryServerMetricsAsync(
        HttpContext context,
        MonitoringService service,
        JsonElement arguments,
        CancellationToken cancellationToken)
    {
        Demand(context, GatewayScopes.MetricsRead);
        return await service.QueryByProjectAsync(
            RequiredString(arguments, "projectCode"), OptionalString(arguments, "targetKey"),
            OptionalDateTimeOffset(arguments, "fromUtc"), OptionalDateTimeOffset(arguments, "toUtc"),
            OptionalInt32(arguments, "count", 100, 1, 500), cancellationToken);
    }

    private static async Task<object> ListLogSourcesAsync(
        HttpContext context,
        ProjectService projects,
        LogSourceService logs,
        JsonElement arguments,
        CancellationToken cancellationToken)
    {
        DemandLogRead(context);
        var projectCode = OptionalString(arguments, "projectCode");
        if (!string.IsNullOrWhiteSpace(projectCode))
        {
            var project = await projects.GetByCodeAsync(projectCode, cancellationToken);
            if (!project.Enabled) throw new KeyNotFoundException("Project was not found.");
            return new { project.Code, items = project.LogSources.Where(item => item.Enabled) };
        }

        var items = await logs.ListAsync(false, cancellationToken);
        return new
        {
            items = items.Where(item => item.Enabled).Select(item => new
            {
                item.Id,
                item.Key,
                item.Name,
                type = item.Type.ToString(),
                projects = item.Projects.Where(project => project.Enabled).Select(project => new { project.Code, project.Name })
            })
        };
    }

    private static async Task<object> QueryLogsAsync(
        HttpContext context,
        LogSourceService service,
        JsonElement arguments,
        string actor,
        CancellationToken cancellationToken)
    {
        DemandLogRead(context);
        return await service.QueryByProjectAsync(new ProjectLogQueryRequest(
            RequiredString(arguments, "projectCode"),
            OptionalString(arguments, "logSourceKey"),
            OptionalString(arguments, "query"),
            OptionalString(arguments, "level"),
            OptionalDateTimeOffset(arguments, "fromUtc"),
            OptionalDateTimeOffset(arguments, "toUtc"),
            OptionalString(arguments, "searchText"),
            OptionalString(arguments, "propertyName"),
            OptionalString(arguments, "propertyValue"),
            Page: 1,
            PageSize: OptionalInt32(arguments, "count", 100, 1, 500)), actor, cancellationToken);
    }

    private static async Task<object> ListDataSourcesAsync(HttpContext context, DataSourceService service, CancellationToken cancellationToken)
    {
        Demand(context, GatewayScopes.DataSourceRead);
        var items = await service.ListAsync(cancellationToken);
        return new
        {
            items = items.Where(item => item.Enabled).Select(item => new
            {
                item.Id,
                item.Key,
                item.Name,
                provider = item.Provider.ToString(),
                accessMode = item.AccessMode.ToString(),
                item.MaxRows,
                item.BlockedTables
            })
        };
    }

    private static async Task<object> QueryAsync(HttpContext context, QueryService service, JsonElement arguments, string actor, CancellationToken cancellationToken)
    {
        Demand(context, GatewayScopes.QueryExecute);
        return await service.ExecuteReadAsync(RequiredGuid(arguments, "dataSourceId"), RequiredString(arguments, "sql"), actor, cancellationToken);
    }

    private static async Task<object> SubmitAsync(HttpContext context, ChangeSubmissionService service, JsonElement arguments, string actor, CancellationToken cancellationToken)
    {
        Demand(context, GatewayScopes.ChangeSubmit);
        return await service.SubmitAsync(RequiredGuid(arguments, "dataSourceId"), RequiredString(arguments, "sql"), actor, cancellationToken);
    }

    private static async Task<object> GetChangeStatusAsync(HttpContext context, IChangeRequestRepository changes, JsonElement arguments, CancellationToken cancellationToken)
    {
        Demand(context, GatewayScopes.ChangeSubmit);
        var change = await changes.FindAsync(RequiredGuid(arguments, "changeId"), cancellationToken)
            ?? throw new KeyNotFoundException("Change request was not found.");
        var status = change.Status == ChangeStatus.Pending && change.ExpiresAtUtc <= DateTimeOffset.UtcNow
            ? ChangeStatus.Expired
            : change.Status;
        return new
        {
            change.Id,
            status = status.ToString(),
            change.RiskLevel,
            change.CreatedAtUtc,
            change.ExpiresAtUtc,
            change.ReviewedAtUtc,
            change.ExecutedAtUtc,
            change.ExecutionError
        };
    }

    private static void Demand(HttpContext context, string scope)
    {
        if (!GatewayPrincipal.Can(context.User, scope))
        {
            throw new InvalidOperationException($"The access token does not grant '{scope}'.");
        }
    }

    private static async Task<object> ListPlatformConnectionsAsync(HttpContext context, PlatformAccessService service, CancellationToken cancellationToken)
    {
        Demand(context, GatewayScopes.PlatformRead);
        return new { items = await service.ListConnectionsAsync(cancellationToken) };
    }

    private static async Task<object> SearchPlatformApisAsync(HttpContext context, PlatformAccessService service, JsonElement arguments, CancellationToken cancellationToken)
    {
        Demand(context, GatewayScopes.PlatformRead);
        var kindText = OptionalString(arguments, "kind");
        if (kindText is not null && !Enum.TryParse<PlatformApiKind>(kindText, true, out var parsedKind))
        {
            throw new ArgumentException("'kind' must be Read, Write or Blocked.");
        }

        var items = await service.SearchApisAsync(
            RequiredGuid(arguments, "connectionId"),
            OptionalString(arguments, "keyword"),
            kindText is null ? null : Enum.Parse<PlatformApiKind>(kindText, true),
            cancellationToken);
        return new { items, count = items.Count };
    }

    private static async Task<object> DescribePlatformApiAsync(HttpContext context, PlatformAccessService service, JsonElement arguments, CancellationToken cancellationToken)
    {
        Demand(context, GatewayScopes.PlatformRead);
        return await service.DescribeApiAsync(RequiredGuid(arguments, "connectionId"), RequiredString(arguments, "operationId"), cancellationToken);
    }

    private static async Task<object> CallPlatformReadAsync(
        HttpContext context,
        PlatformAccessService service,
        JsonElement arguments,
        string actor,
        CancellationToken cancellationToken)
    {
        Demand(context, GatewayScopes.PlatformRead);
        return await service.CallReadAsync(
            RequiredGuid(arguments, "connectionId"),
            RequiredString(arguments, "operationId"),
            OptionalJson(arguments, "pathParams"),
            OptionalJson(arguments, "query"),
            OptionalJson(arguments, "body"),
            OptionalString(arguments, "select"),
            OptionalInt(arguments, "from"),
            OptionalInt(arguments, "count"),
            actor,
            cancellationToken);
    }

    private static async Task<object> SubmitPlatformChangeAsync(
        HttpContext context,
        PlatformAccessService service,
        JsonElement arguments,
        string actor,
        CancellationToken cancellationToken)
    {
        Demand(context, GatewayScopes.PlatformChangeSubmit);
        return await service.SubmitChangeAsync(
            RequiredGuid(arguments, "connectionId"),
            RequiredString(arguments, "operationId"),
            OptionalJson(arguments, "pathParams"),
            OptionalJson(arguments, "query"),
            OptionalJson(arguments, "body"),
            actor,
            cancellationToken);
    }

    private static async Task<object> GetPlatformChangeStatusAsync(HttpContext context, PlatformAccessService service, JsonElement arguments, CancellationToken cancellationToken)
    {
        Demand(context, GatewayScopes.PlatformChangeSubmit);
        return await service.GetChangeStatusAsync(RequiredGuid(arguments, "changeId"), cancellationToken);
    }

    private static JsonElement? OptionalJson(JsonElement parent, string propertyName)
    {
        if (parent.ValueKind != JsonValueKind.Object || !parent.TryGetProperty(propertyName, out var value) ||
            value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return null;
        }

        return value.Clone();
    }

    private static void DemandLogRead(HttpContext context)
    {
        if (!GatewayPrincipal.Can(context.User, GatewayScopes.LogRead) &&
            !GatewayPrincipal.Can(context.User, GatewayScopes.QueryExecute))
        {
            throw new InvalidOperationException($"The access token does not grant '{GatewayScopes.LogRead}'.");
        }
    }

    private static object ToolSuccess(object payload) => new
    {
        content = new[] { new { type = "text", text = JsonSerializer.Serialize(payload, JsonOptions) } },
        structuredContent = payload,
        isError = false
    };

    private static object ToolError(string message) => new
    {
        content = new[] { new { type = "text", text = message } },
        isError = true
    };

    private static JsonElement RequiredObject(JsonElement parent, string propertyName)
    {
        if (!parent.TryGetProperty(propertyName, out var value) || value.ValueKind != JsonValueKind.Object)
        {
            throw new ArgumentException($"'{propertyName}' must be an object.");
        }
        return value;
    }

    private static string RequiredString(JsonElement parent, string propertyName)
    {
        if (parent.ValueKind != JsonValueKind.Object || !parent.TryGetProperty(propertyName, out var value) ||
            value.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(value.GetString()))
        {
            throw new ArgumentException($"'{propertyName}' is required.");
        }
        return value.GetString()!;
    }

    private static string? OptionalString(JsonElement parent, string propertyName) =>
        parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(propertyName, out var value) && value.ValueKind == JsonValueKind.String
            ? string.IsNullOrWhiteSpace(value.GetString()) ? null : value.GetString()
            : null;

    private static int? OptionalInt(JsonElement parent, string propertyName) =>
        parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(propertyName, out var value) &&
        value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number)
            ? number
            : null;

    private static DateTimeOffset? OptionalDateTimeOffset(JsonElement parent, string propertyName)
    {
        var value = OptionalString(parent, propertyName);
        return value is null
            ? null
            : DateTimeOffset.TryParse(value, out var parsed)
                ? parsed.ToUniversalTime()
                : throw new FormatException($"'{propertyName}' must be an ISO-8601 date-time.");
    }

    private static int OptionalInt32(JsonElement parent, string propertyName, int defaultValue, int minimum, int maximum)
    {
        if (parent.ValueKind != JsonValueKind.Object || !parent.TryGetProperty(propertyName, out var value)) return defaultValue;
        if (!value.TryGetInt32(out var parsed) || parsed < minimum || parsed > maximum)
        {
            throw new ArgumentOutOfRangeException(propertyName, $"'{propertyName}' must be between {minimum} and {maximum}.");
        }
        return parsed;
    }

    private static Guid RequiredGuid(JsonElement parent, string propertyName) =>
        Guid.TryParse(RequiredString(parent, propertyName), out var value)
            ? value
            : throw new FormatException($"'{propertyName}' must be a UUID.");

    private static bool HeaderMatches(HttpRequest request, string headerName, string expected)
    {
        var actual = request.Headers[headerName].ToString();
        return string.IsNullOrWhiteSpace(actual) || string.Equals(actual, expected, StringComparison.Ordinal);
    }

    private static IResult RpcResult(JsonElement? id, object result) => Results.Json(new { jsonrpc = "2.0", id, result });

    private static IResult RpcError(JsonElement? id, int code, string message, object? data = null) =>
        Results.Json(new { jsonrpc = "2.0", id, error = new { code, message, data } });
}
