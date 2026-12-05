using System.Security.Claims;
using Aiursoft.OllamaGateway.Models;

namespace Aiursoft.OllamaGateway.Gateway.Execution;

internal static class GatewayHttpHeaders
{
    private static readonly HashSet<string> HopByHopAndEntityBlacklist = new(StringComparer.OrdinalIgnoreCase)
    {
        "Transfer-Encoding",
        "Content-Length",
        "Connection",
        "Keep-Alive",
        "Upgrade",
        "Host",
        "Accept-Ranges"
    };

    public static void SetRequestLogIdentity(RequestLogContext logContext, ClaimsPrincipal user)
    {
        logContext.Log.UserId = user.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? "Anonymous";
        logContext.Log.ApiKeyName = user.FindFirst("ApiKeyName")?.Value ??
                                    (user.Identity?.IsAuthenticated == true ? "Web Session" : "Anonymous");
    }

    public static void CopySafeHeaders(HttpResponseMessage source, HttpResponse target)
    {
        foreach (var header in source.Headers)
        {
            if (!HopByHopAndEntityBlacklist.Contains(header.Key))
                target.Headers[header.Key] = header.Value.ToArray();
        }

        foreach (var header in source.Content.Headers)
        {
            if (!HopByHopAndEntityBlacklist.Contains(header.Key))
                target.Headers[header.Key] = header.Value.ToArray();
        }
    }
}
