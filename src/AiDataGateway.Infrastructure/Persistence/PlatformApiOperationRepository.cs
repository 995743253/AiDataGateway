using AiDataGateway.Application.Abstractions;
using AiDataGateway.Domain.Platform;
using Microsoft.EntityFrameworkCore;

namespace AiDataGateway.Infrastructure.Persistence;

internal sealed class PlatformApiOperationRepository(GatewayDbContext dbContext) : IPlatformApiOperationRepository
{
    public async Task<IReadOnlyList<PlatformApiOperation>> ListAsync(Guid connectionId, CancellationToken cancellationToken = default) =>
        await dbContext.PlatformApiOperations
            .AsNoTracking()
            .Where(item => item.ConnectionId == connectionId)
            .OrderBy(item => item.Path)
            .ThenBy(item => item.Method)
            .ToListAsync(cancellationToken);

    public Task<PlatformApiOperation?> FindAsync(Guid connectionId, string operationId, CancellationToken cancellationToken = default) =>
        dbContext.PlatformApiOperations
            .AsNoTracking()
            .FirstOrDefaultAsync(item => item.ConnectionId == connectionId && item.OperationId == operationId, cancellationToken);

    /// <summary>Re-import replaces the whole catalog of a connection: the delete runs immediately so re-inserted keys never collide.</summary>
    public async Task ReplaceAsync(Guid connectionId, IReadOnlyList<PlatformApiOperation> operations, CancellationToken cancellationToken = default)
    {
        await dbContext.PlatformApiOperations.Where(item => item.ConnectionId == connectionId).ExecuteDeleteAsync(cancellationToken);
        if (operations.Count > 0)
        {
            dbContext.PlatformApiOperations.AddRange(operations);
        }

        await dbContext.SaveChangesAsync(cancellationToken);
    }
}
