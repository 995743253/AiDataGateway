using System.Text.Json;

namespace AiDataGateway.Api.Contracts;

public sealed record ValidateSqlRequest(string Sql);
public sealed record ExecuteQueryRequest(Guid DataSourceId, string Sql);
public sealed record SubmitChangeRequest(Guid DataSourceId, string Sql);
public sealed record ReviewChangeRequest(bool Approved, string? Comment);
public sealed record PlatformCallRequest(
    Guid ConnectionId,
    string OperationId,
    JsonElement? PathParams,
    JsonElement? Query,
    JsonElement? Body,
    string? Select = null,
    int? From = null,
    int? Count = null);
public sealed record ReviewPlatformChangeRequest(bool Approved, string? Comment);
