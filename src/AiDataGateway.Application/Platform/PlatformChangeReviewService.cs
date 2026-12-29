using System.Text.Json;
using AiDataGateway.Application.Abstractions;
using AiDataGateway.Domain.Approvals;
using AiDataGateway.Domain.Platform;

namespace AiDataGateway.Application.Platform;

/// <summary>Human review of platform write tickets: a ticket reaches the platform only when an approver accepts it.</summary>
public sealed class PlatformChangeReviewService(
    IPlatformChangeRequestRepository changes,
    IPlatformConnectionRepository connections,
    IPlatformApiOperationRepository operations,
    PlatformAccessService access,
    IAuditWriter auditWriter)
{
    public async Task<PagedResult<PlatformChangeView>> SearchAsync(
        ChangeStatus? status,
        string? keyword,
        Guid? connectionId,
        int page,
        int pageSize,
        CancellationToken cancellationToken = default)
    {
        var result = await changes.SearchAsync(status, keyword, connectionId, page, pageSize, cancellationToken);
        var names = await ConnectionNamesAsync(cancellationToken);
        return new PagedResult<PlatformChangeView>(
            result.Items.Select(item => PlatformViews.ToView(item, names.GetValueOrDefault(item.ConnectionId))).ToArray(),
            result.Total, result.Page, result.PageSize);
    }

    public async Task<IReadOnlyList<PlatformChangeView>> ListPendingAsync(CancellationToken cancellationToken = default)
    {
        var items = await changes.ListPendingAsync(cancellationToken);
        var names = await ConnectionNamesAsync(cancellationToken);
        return items.Select(item => PlatformViews.ToView(item, names.GetValueOrDefault(item.ConnectionId))).ToArray();
    }

    public async Task<PlatformChangeView> FindAsync(Guid id, CancellationToken cancellationToken = default)
    {
        var change = await changes.FindAsync(id, cancellationToken) ?? throw new KeyNotFoundException("Platform change request was not found.");
        var connection = await connections.FindAsync(change.ConnectionId, cancellationToken);
        return PlatformViews.ToView(change, connection?.Name);
    }

    public async Task<PlatformChangeView> ReviewAsync(Guid id, bool approved, string? comment, string actor, CancellationToken cancellationToken = default)
    {
        var change = await changes.FindAsync(id, cancellationToken) ?? throw new KeyNotFoundException("Platform change request was not found.");

        if (!approved)
        {
            change.Reject(actor, comment);
            await changes.SaveChangesAsync(cancellationToken);
            await auditWriter.WriteAsync(actor, "platform.change.review", "rejected", null,
                JsonSerializer.Serialize(new { changeId = change.Id, change.OperationId, change.Method, change.Path, comment }), cancellationToken);
            return PlatformViews.ToView(change, (await connections.FindAsync(change.ConnectionId, cancellationToken))?.Name);
        }

        // Re-validate at execution time: the connection or the catalog may have changed since the ticket was submitted.
        var connection = await connections.FindAsync(change.ConnectionId, cancellationToken);
        if (connection is null || !connection.Enabled)
        {
            throw new InvalidOperationException("The platform connection is unavailable.");
        }

        if (!connection.AllowWriteSubmissions)
        {
            throw new InvalidOperationException("The platform connection no longer accepts write submissions.");
        }

        var operation = await operations.FindAsync(change.ConnectionId, change.OperationId, cancellationToken);
        if (operation is null || operation.Kind != PlatformApiKind.Write)
        {
            throw new InvalidOperationException($"'{change.OperationId}' is no longer classified as a writable operation.");
        }

        change.Approve(actor, comment);
        await changes.SaveChangesAsync(cancellationToken);
        try
        {
            var response = await access.ExecuteChangeAsync(connection, operation, change, cancellationToken);
            change.MarkExecuted(response.Success, response.HttpStatusCode, Truncate(response), response.Success ? null : response.ErrorMessage);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            change.MarkExecuted(false, null, null, exception.Message);
        }

        await changes.SaveChangesAsync(cancellationToken);
        await auditWriter.WriteAsync(actor, "platform.change.execute", change.Status == ChangeStatus.Succeeded ? "success" : "failure", null,
            JsonSerializer.Serialize(new
            {
                changeId = change.Id,
                connectionId = change.ConnectionId,
                change.OperationId,
                change.Method,
                change.Path,
                change.ResponseStatusCode,
                error = change.ExecutionError
            }), cancellationToken);
        return PlatformViews.ToView(change, connection.Name);
    }

    private async Task<Dictionary<Guid, string>> ConnectionNamesAsync(CancellationToken cancellationToken) =>
        (await connections.ListAsync(cancellationToken)).ToDictionary(item => item.Id, item => item.Name);

    /// <summary>Ticket rows and the approval page show a bounded copy of the platform answer; 16 MB responses stay out of the database.</summary>
    private static string? Truncate(PlatformCallResult response)
    {
        var text = response.Body is { } body ? body.GetRawText() : response.RawBody;
        return text is { Length: > PlatformResponseProjector.MaxClientCharacters }
            ? text[..PlatformResponseProjector.MaxClientCharacters] + "… (truncated)"
            : text;
    }
}
