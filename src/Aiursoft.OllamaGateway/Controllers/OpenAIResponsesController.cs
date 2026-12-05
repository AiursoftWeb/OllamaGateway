using Aiursoft.OllamaGateway.Authorization;
using Aiursoft.OllamaGateway.Gateway;
using Aiursoft.OllamaGateway.Gateway.Chat;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Aiursoft.OllamaGateway.Controllers;

[AllowAnonymous]
[RequiresUserOrApiKeyAuth]
public sealed class OpenAIResponsesController(IChatGatewayService chatGatewayService) : ControllerBase
{
    [HttpPost("/v1/responses")]
    public Task Create() =>
        chatGatewayService.ExecuteAsync(ProtocolDialect.OpenAiResponses, HttpContext);
}
