using AiDataGateway.Domain.Approvals;
using AiDataGateway.Domain.Platform;

namespace AiDataGateway.Application.Abstractions;

public interface IPlatformChangeRequestRepository
{
    Task<IReadOnlyList<PlatformChangeRequest>> ListPendingAsync(CancellationToken cancellationToken = default);
    Task<PagedResult<PlatformChangeRequest>> SearchAsync(ChangeStatus? status, string? keyword, Guid? connectionId, int page, int pageSize, CancellationToken cancellationToken = default);
    Task<PlatformChangeRequest?> FindAsync(Guid id, CancellationToken cancellationToken = default);
    Task AddAsync(PlatformChangeRequest request, CancellationToken cancellationToken = default);
    Task SaveChangesAsync(CancellationToken cancellationToken = default);
}
