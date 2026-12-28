namespace AiDataGateway.Domain.Platform;

/// <summary>How the gateway obtains a Bearer token for a platform connection.</summary>
public enum PlatformAuthMode
{
    /// <summary>A ready-made access token pasted by the administrator.</summary>
    Bearer = 1,

    /// <summary>Platform account login (<c>POST /account/v1/login</c>).</summary>
    Password = 2,

    /// <summary>Company-internal AI application: user number + appId/appSecret exchanged via <c>/sso/v1/token/ai</c>.</summary>
    SsoApp = 3
}
