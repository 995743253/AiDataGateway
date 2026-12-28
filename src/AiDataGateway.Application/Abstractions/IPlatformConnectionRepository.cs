using AiDataGateway.Domain.Platform;

namespace AiDataGateway.Application.Abstractions;

public interface IPlatformConnectionRepository
{
    Task<IReadOnlyList<PlatformConnection>> ListAsync(CancellationToken cancellationToken = default);
    Task<PlatformConnection?> FindAsync(Guid id, CancellationToken cancellationToken = default);
    Task<PlatformConnection?> FindByKeyAsync(string key, CancellationToken cancellationToken = default);
    Task AddAsync(PlatformConnection connection, CancellationToken cancellationToken = default);
    Task DeleteAsync(PlatformConnection connection, CancellationToken cancellationToken = default);
    Task SaveChangesAsync(CancellationToken cancellationToken = default);
}
