using System.Text.Json;
using AiDataGateway.Api.Contracts;
using AiDataGateway.Api.Security;
using AiDataGateway.Application.Platform;
using AiDataGateway.Application.Security;
using AiDataGateway.Domain.Approvals;
using AiDataGateway.Domain.Platform;
using Microsoft.AspNetCore.Authorization;

namespace AiDataGateway.Api.Endpoints;

/// <summary>
/// Platform connections: administrator management (credentials, write switch, catalog import), the AI-facing
/// read/submit surface used by the skill's REST fallback, and human review of platform write tickets.
/// </summary>
internal static class PlatformEndpoints
{
    public static IEndpointRouteBuilder MapPlatformEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var admin = endpoints.MapGroup("/api/admin/platform-connections")
            .RequireAuthorization(new AuthorizeAttribute { Roles = $"{GatewayRoles.Administrator},{GatewayRoles.Operator}" });
        admin.MapGet("/", async (PlatformConnectionService service, CancellationToken cancellationToken) =>
            Results.Ok(await service.ListAsync(cancellationToken)));
        admin.MapPost("/", async (PlatformConnectionUpsertRequest request, HttpContext context, PlatformConnectionService service, CancellationToken cancellationToken) =>
            Results.Ok(await service.CreateAsync(request, GatewayPrincipal.Actor(context.User), cancellationToken)));
        admin.MapPut("/{id:guid}", async (Guid id, PlatformConnectionUpsertRequest request, HttpContext context, PlatformConnectionService service, CancellationToken cancellationToken) =>
            Results.Ok(await service.UpdateAsync(id, request, GatewayPrincipal.Actor(context.User), cancellationToken)));
        admin.MapDelete("/{id:guid}", async (Guid id, HttpContext context, PlatformConnectionService service, CancellationToken cancellationToken) =>
        {
            await service.DeleteAsync(id, GatewayPrincipal.Actor(context.User), cancellationToken);
            return Results.NoContent();
        });
        admin.MapPost("/{id:guid}/test", async (Guid id, HttpContext context, PlatformConnectionService service, CancellationToken cancellationToken) =>
            Results.Ok(await service.TestAsync(id, GatewayPrincipal.Actor(context.User), cancellationToken)));
        admin.MapPost("/{id:guid}/import-api", async (Guid id, HttpContext context, PlatformConnectionService service, CancellationToken cancellationToken) =>
            Results.Ok(await service.ImportAsync(id, GatewayPrincipal.Actor(context.User), cancellationToken)));

        var gateway = endpoints.MapGroup("/api/platform").RequireAuthorization();
        gateway.MapGet("/connections", async (HttpContext context, PlatformAccessService service, CancellationToken cancellationToken) =>
        {
            if (!CanRead(context)) return Forbidden(GatewayScopes.PlatformRead);
            return Results.Ok(await service.ListConnectionsAsync(cancellationToken));
        });
        gateway.MapGet("/apis", async (Guid connectionId, string? keyword, string? kind, HttpContext context, PlatformAccessService service, CancellationToken cancellationToken) =>
        {
            if (!CanRead(context)) return Forbidden(GatewayScopes.PlatformRead);
            if (!TryParseKind(kind, out var parsed)) return Results.BadRequest(new { message = "kind must be Read, Write or Blocked." });
            return Results.Ok(await service.SearchApisAsync(connectionId, keyword, parsed, cancellationToken));
        });
        gateway.MapGet("/apis/describe", async (Guid connectionId, string operationId, HttpContext context, PlatformAccessService service, CancellationToken cancellationToken) =>
        {
            if (!CanRead(context)) return Forbidden(GatewayScopes.PlatformRead);
            return Results.Ok(await service.DescribeApiAsync(connectionId, operationId, cancellationToken));
        });
        gateway.MapPost("/read", async (PlatformCallRequest request, HttpContext context, PlatformAccessService service, CancellationToken cancellationToken) =>
        {
            if (!CanRead(context)) return Forbidden(GatewayScopes.PlatformRead);
            return Results.Ok(await service.CallReadAsync(request.ConnectionId, request.OperationId, request.PathParams, request.Query, request.Body,
                request.Select, request.From, request.Count, GatewayPrincipal.Actor(context.User), cancellationToken));
        });
        gateway.MapPost("/changes", async (PlatformCallRequest request, HttpContext context, PlatformAccessService service, CancellationToken cancellationToken) =>
        {
            if (!CanSubmit(context)) return Forbidden(GatewayScopes.PlatformChangeSubmit);
            var result = await service.SubmitChangeAsync(request.ConnectionId, request.OperationId, request.PathParams, request.Query, request.Body,
                GatewayPrincipal.Actor(context.User), cancellationToken);
            return Results.Accepted($"/api/platform/changes/{result.Id}", result);
        });
        gateway.MapGet("/changes/{id:guid}", async (Guid id, HttpContext context, PlatformAccessService service, CancellationToken cancellationToken) =>
        {
            if (!CanRead(context) && !CanSubmit(context)) return Forbidden(GatewayScopes.PlatformRead);
            return Results.Ok(await service.GetChangeStatusAsync(id, cancellationToken));
        });

        var approvals = endpoints.MapGroup("/api/approvals/platform")
            .RequireAuthorization(new AuthorizeAttribute { Roles = $"{GatewayRoles.Administrator},{GatewayRoles.Approver}" });
        approvals.MapGet("/", async (string? status, string? keyword, Guid? connectionId, int? page, int? pageSize, PlatformChangeReviewService service, CancellationToken cancellationToken) =>
        {
            if (!string.IsNullOrWhiteSpace(status) && !status.Equals("all", StringComparison.OrdinalIgnoreCase) &&
                !Enum.TryParse<ChangeStatus>(status, true, out _))
            {
                return Results.BadRequest(new { message = $"Unknown approval status '{status}'." });
            }

            ChangeStatus? statusFilter = string.IsNullOrWhiteSpace(status) || status.Equals("all", StringComparison.OrdinalIgnoreCase)
                ? null
                : Enum.Parse<ChangeStatus>(status, true);
            var result = await service.SearchAsync(statusFilter, keyword, connectionId, page ?? 1, pageSize ?? 20, cancellationToken);
            return Results.Ok(new { items = result.Items, result.Total, result.Page, result.PageSize });
        });
        approvals.MapGet("/pending", async (PlatformChangeReviewService service, CancellationToken cancellationToken) =>
            Results.Ok(await service.ListPendingAsync(cancellationToken)));
        approvals.MapGet("/{id:guid}", async (Guid id, PlatformChangeReviewService service, CancellationToken cancellationToken) =>
            Results.Ok(await service.FindAsync(id, cancellationToken)));
        approvals.MapPost("/{id:guid}/review", async (Guid id, ReviewPlatformChangeRequest review, HttpContext context, PlatformChangeReviewService service, CancellationToken cancellationToken) =>
            Results.Ok(await service.ReviewAsync(id, review.Approved, review.Comment, GatewayPrincipal.Actor(context.User), cancellationToken)));

        return endpoints;
    }

    private static bool CanRead(HttpContext context) =>
        GatewayPrincipal.Can(context.User, GatewayScopes.PlatformRead, GatewayRoles.Developer, GatewayRoles.Viewer, GatewayRoles.Operator);

    private static bool CanSubmit(HttpContext context) =>
        GatewayPrincipal.Can(context.User, GatewayScopes.PlatformChangeSubmit, GatewayRoles.Developer, GatewayRoles.Operator);

    /// <summary>
    /// A real 403 for API and MCP clients. <c>Results.Forbid()</c> would be forwarded to the cookie scheme here and
    /// turn into a 302 to the HTML access-denied page, which bearer clients cannot interpret.
    /// </summary>
    private static IResult Forbidden(string scope) =>
        Results.Json(new { message = $"The access token does not grant '{scope}'." }, statusCode: StatusCodes.Status403Forbidden);

    private static bool TryParseKind(string? kind, out PlatformApiKind? parsed)
    {
        parsed = null;
        if (string.IsNullOrWhiteSpace(kind)) return true;
        if (Enum.TryParse<PlatformApiKind>(kind, true, out var value))
        {
            parsed = value;
            return true;
        }

        return false;
    }
}
