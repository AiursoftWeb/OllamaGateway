namespace Aiursoft.OllamaGateway.Gateway.Chat;

public interface IChatGatewayService
{
    Task ExecuteAsync(ProtocolDialect clientDialect, HttpContext httpContext);
}
