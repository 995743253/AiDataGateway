namespace AiDataGateway.Application.Security;

public static class GatewayScopes
{
    public const string DataSourceRead = "gateway.datasource.read";
    public const string QueryExecute = "gateway.query.execute";
    public const string ChangeSubmit = "gateway.change.submit";
    public const string ChangeApprove = "gateway.change.approve";
    public const string AuditRead = "gateway.audit.read";
    public const string LogRead = "gateway.logs.read";
    public const string MetricsRead = "gateway.metrics.read";
    public const string PlatformRead = "gateway.platform.read";
    public const string PlatformChangeSubmit = "gateway.platform.change.submit";
    public const string Admin = "gateway.admin";

    public static readonly string[] AiClientDefaults = [DataSourceRead, QueryExecute, ChangeSubmit, LogRead, MetricsRead];

    /// <summary>
    /// Every scope an AI client may be granted. Platform access is deliberately absent from <see cref="AiClientDefaults"/>:
    /// an administrator has to tick it on the OAuth2 client page before any AI can reach a platform.
    /// </summary>
    public static readonly string[] Selectable = [.. AiClientDefaults, PlatformRead, PlatformChangeSubmit];
}
