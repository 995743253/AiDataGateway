namespace AiDataGateway.Domain.Platform;

/// <summary>
/// What the gateway lets an AI client do with a platform operation.
/// Reads execute directly; writes must be submitted as approval tickets; blocked operations are never callable.
/// </summary>
public enum PlatformApiKind
{
    Read = 1,
    Write = 2,
    Blocked = 3
}
