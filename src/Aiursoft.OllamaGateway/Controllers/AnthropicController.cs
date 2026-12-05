using Aiursoft.OllamaGateway.Authorization;
using Aiursoft.OllamaGateway.Gateway;
using Aiursoft.OllamaGateway.Gateway.Chat;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Aiursoft.OllamaGateway.Controllers;

[AllowAnonymous]
[RequiresUserOrApiKeyAuth]
public sealed class AnthropicController(IChatGatewayService chatGatewayService) : ControllerBase
{
    [HttpPost("/v1/messages")]
    public Task Messages() =>
        chatGatewayService.ExecuteAsync(ProtocolDialect.AnthropicMessages, HttpContext);
}
