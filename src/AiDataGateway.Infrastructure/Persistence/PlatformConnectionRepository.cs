using AiDataGateway.Application.Abstractions;
using AiDataGateway.Domain.Platform;
using Microsoft.EntityFrameworkCore;

namespace AiDataGateway.Infrastructure.Persistence;

internal sealed class PlatformConnectionRepository(GatewayDbContext dbContext) : IPlatformConnectionRepository
{
    public async Task<IReadOnlyList<PlatformConnection>> ListAsync(CancellationToken cancellationToken = default) =>
        await dbContext.PlatformConnections.OrderBy(item => item.Name).ToListAsync(cancellationToken);

    public Task<PlatformConnection?> FindAsync(Guid id, CancellationToken cancellationToken = default) =>
        dbContext.PlatformConnections.SingleOrDefaultAsync(item => item.Id == id, cancellationToken);

    public Task<PlatformConnection?> FindByKeyAsync(string key, CancellationToken cancellationToken = default) =>
        dbContext.PlatformConnections.SingleOrDefaultAsync(item => item.Key == key.ToLower(), cancellationToken);

    public Task AddAsync(PlatformConnection connection, CancellationToken cancellationToken = default) =>
        dbContext.PlatformConnections.AddAsync(connection, cancellationToken).AsTask();

    public Task DeleteAsync(PlatformConnection connection, CancellationToken cancellationToken = default)
    {
        dbContext.PlatformConnections.Remove(connection);
        return Task.CompletedTask;
    }

    public Task SaveChangesAsync(CancellationToken cancellationToken = default) => dbContext.SaveChangesAsync(cancellationToken);
}
