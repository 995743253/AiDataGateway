using System.Text.Json;
using AiDataGateway.Domain.Platform;

namespace AiDataGateway.Application.Platform;

public sealed record PlatformConnectionUpsertRequest(
    string Key,
    string Name,
    string BaseUrl,
    string AuthMode,
    string Account,
    string AppId,
    string? Secret,
    string Language = PlatformConnection.DefaultLanguage,
    string? SwaggerUrl = null,
    bool AllowWriteSubmissions = false,
    bool Enabled = true,
    string? UploadDirectories = null);

public sealed record PlatformConnectionCounts(int Total, int Read, int Write, int Blocked);

/// <summary>Connection as shown to administrators and AI clients; secrets and tokens are never included.</summary>
public sealed record PlatformConnectionView(
    Guid Id,
    string Key,
    string Name,
    string BaseUrl,
    string AuthMode,
    string Account,
    string AppId,
    string Language,
    string? SwaggerUrl,
    bool AllowWriteSubmissions,
    bool Enabled,
    bool HasSecret,
    bool HasToken,
    DateTimeOffset? TokenExpiresAtUtc,
    DateTimeOffset? ImportedAtUtc,
    PlatformConnectionCounts? ApiCounts,
    DateTimeOffset UpdatedAtUtc,
    string UploadDirectories);

public sealed record PlatformApiSummary(
    string OperationId,
    string Method,
    string Path,
    string Summary,
    string Tag,
    string Kind,
    bool Destructive);

public sealed record PlatformApiDetail(
    PlatformApiSummary Operation,
    bool RequiresAuth,
    JsonElement Parameters,
    JsonElement RequestBody,
    JsonElement Responses);

public sealed record PlatformCallResult(
    int HttpStatusCode,
    bool Success,
    int? PlatformCode,
    string? ErrorMessage,
    JsonElement? Body,
    string? RawBody,
    bool Truncated,
    long DurationMs);

public sealed record PlatformChangeView(
    Guid Id,
    Guid ConnectionId,
    string? ConnectionName,
    string OperationId,
    string Method,
    string Path,
    string? Query,
    string? Body,
    bool Destructive,
    string RequestedBy,
    string? ReviewedBy,
    string? ReviewComment,
    string Status,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset ExpiresAtUtc,
    DateTimeOffset? ReviewedAtUtc,
    DateTimeOffset? ExecutedAtUtc,
    int? ResponseStatusCode,
    string? ResponseBody,
    string? ExecutionError);

public sealed record PlatformChangeSubmissionResult(Guid Id, string Status, string Method, string Path, DateTimeOffset ExpiresAtUtc);

public sealed record PlatformImportResult(int Total, int Read, int Write, int Blocked);

public sealed record PlatformConnectionTestResult(bool Success, string Message, int? HttpStatusCode, long DurationMs);
