using System.Text.Json;
using Aiursoft.OllamaGateway.Authorization;
using Aiursoft.OllamaGateway.Entities;
using Aiursoft.OllamaGateway.Gateway;
using Aiursoft.OllamaGateway.Gateway.Chat;
using Aiursoft.OllamaGateway.Gateway.Embeddings;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Aiursoft.OllamaGateway.Controllers;

[AllowAnonymous]
[RequiresUserOrApiKeyAuth]
public class OpenAIController(
    TemplateDbContext dbContext,
    IChatGatewayService chatGatewayService,
    IEmbeddingGatewayService embeddingGatewayService) : ControllerBase
{
    [HttpPost("/v1/chat/completions")]
    public Task Chat() =>
        chatGatewayService.ExecuteAsync(ProtocolDialect.OpenAiChatCompletions, HttpContext);

    [HttpPost("/v1/embeddings")]
    public Task Embed() =>
        embeddingGatewayService.ExecuteAsync(ProtocolDialect.OpenAiChatCompletions, HttpContext);

    [HttpGet("/v1/models")]
    public async Task<IActionResult> Models()
    {
        var virtualModels = await dbContext.VirtualModels.ToListAsync();

        var data = virtualModels.Select(vm => new
        {
            id = vm.Name,
            @object = "model",
            created = ((DateTimeOffset)vm.CreatedAt).ToUnixTimeSeconds(),
            owned_by = "library"
        }).ToList();

        var json = JsonSerializer.Serialize(new { @object = "list", data }, new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
        });
        return Content(json, "application/json");
    }

    [HttpGet("/v1/models/{id}")]
    public async Task<IActionResult> Model(string id)
    {
        var vm = await dbContext.VirtualModels.FirstOrDefaultAsync(m => m.Name == id);
        if (vm == null)
        {
            return NotFound(new
            {
                error = new
                {
                    message = $"Model '{id}' not found in gateway.",
                    type = "invalid_request_error",
                    param = "model",
                    code = "model_not_found"
                }
            });
        }

        var result = new
        {
            id = vm.Name,
            @object = "model",
            created = ((DateTimeOffset)vm.CreatedAt).ToUnixTimeSeconds(),
            owned_by = "library"
        };

        var json = JsonSerializer.Serialize(result, new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
        });
        return Content(json, "application/json");
    }
}
