using AiDataGateway.Domain.Platform;

namespace AiDataGateway.Application.Abstractions;

public interface IPlatformApiOperationRepository
{
    Task<IReadOnlyList<PlatformApiOperation>> ListAsync(Guid connectionId, CancellationToken cancellationToken = default);
    Task<PlatformApiOperation?> FindAsync(Guid connectionId, string operationId, CancellationToken cancellationToken = default);
    Task ReplaceAsync(Guid connectionId, IReadOnlyList<PlatformApiOperation> operations, CancellationToken cancellationToken = default);
}
