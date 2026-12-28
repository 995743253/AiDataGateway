using AiDataGateway.Domain.Approvals;

namespace AiDataGateway.Domain.Platform;

/// <summary>A platform write call submitted by an AI client and forwarded to the platform only after human approval.</summary>
public sealed class PlatformChangeRequest
{
    private PlatformChangeRequest()
    {
    }

    public PlatformChangeRequest(
        Guid connectionId,
        string operationId,
        string method,
        string path,
        string? query,
        string? body,
        bool destructive,
        string requestedBy,
        int expirationMinutes = 15)
    {
        if (expirationMinutes is < 1 or > 10_080)
        {
            throw new ArgumentOutOfRangeException(nameof(expirationMinutes));
        }

        Id = Guid.NewGuid();
        ConnectionId = connectionId;
        OperationId = operationId;
        Method = method;
        Path = path;
        Query = query;
        Body = body;
        Destructive = destructive;
        RequestedBy = requestedBy;
        Status = ChangeStatus.Pending;
        CreatedAtUtc = DateTimeOffset.UtcNow;
        ExpiresAtUtc = CreatedAtUtc.AddMinutes(expirationMinutes);
    }

    public Guid Id { get; private set; }
    public Guid ConnectionId { get; private set; }
    public string OperationId { get; private set; } = string.Empty;

    /// <summary>HTTP verb in upper case.</summary>
    public string Method { get; private set; } = string.Empty;

    /// <summary>Concrete path (template parameters already substituted), relative to the connection base URL.</summary>
    public string Path { get; private set; } = string.Empty;
    public string? Query { get; private set; }
    public string? Body { get; private set; }
    public bool Destructive { get; private set; }
    public string RequestedBy { get; private set; } = string.Empty;
    public string? ReviewedBy { get; private set; }
    public string? ReviewComment { get; private set; }
    public ChangeStatus Status { get; private set; }
    public DateTimeOffset CreatedAtUtc { get; private set; }
    public DateTimeOffset ExpiresAtUtc { get; private set; }
    public DateTimeOffset? ReviewedAtUtc { get; private set; }
    public DateTimeOffset? ExecutedAtUtc { get; private set; }
    public int? ResponseStatusCode { get; private set; }
    public string? ResponseBody { get; private set; }
    public string? ExecutionError { get; private set; }

    public void Approve(string reviewedBy, string? comment)
    {
        EnsurePending();
        ReviewedBy = reviewedBy;
        ReviewComment = comment;
        ReviewedAtUtc = DateTimeOffset.UtcNow;
        Status = ChangeStatus.Approved;
    }

    public void Reject(string reviewedBy, string? comment)
    {
        EnsurePending();
        ReviewedBy = reviewedBy;
        ReviewComment = comment;
        ReviewedAtUtc = DateTimeOffset.UtcNow;
        Status = ChangeStatus.Rejected;
    }

    public void MarkExecuted(bool succeeded, int? responseStatusCode, string? responseBody, string? error)
    {
        if (Status != ChangeStatus.Approved && Status != ChangeStatus.Executing)
        {
            throw new InvalidOperationException("Only an approved change can be executed.");
        }

        ExecutedAtUtc = DateTimeOffset.UtcNow;
        ResponseStatusCode = responseStatusCode;
        ResponseBody = responseBody;
        ExecutionError = error;
        Status = succeeded ? ChangeStatus.Succeeded : ChangeStatus.Failed;
    }

    private void EnsurePending()
    {
        if (Status != ChangeStatus.Pending || ExpiresAtUtc <= DateTimeOffset.UtcNow)
        {
            throw new InvalidOperationException("The change request is no longer pending.");
        }
    }
}
