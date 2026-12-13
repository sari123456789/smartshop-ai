using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using SmartShop.Api.Chat;
using SmartShop.Api.Hosting;

namespace SmartShop.Api.Controllers;

[ApiController]
[Route("api")]
public sealed class ChatController(ChatService chat) : ControllerBase
{
    [HttpPost("sessions")]
    [EnableRateLimiting(PublicRateLimiting.SessionPolicy)]
    public async Task<ActionResult<CreateSessionResponse>> CreateSession(CancellationToken cancellationToken) =>
        StatusCode(StatusCodes.Status201Created, await chat.CreateSessionAsync(cancellationToken));

    [HttpGet("sessions/{id:guid}")]
    [EnableRateLimiting(PublicRateLimiting.SessionPolicy)]
    public async Task<ActionResult<SessionStateResponse>> GetSession(
        Guid id,
        [FromHeader(Name = SessionTokens.HeaderName)] string? token,
        CancellationToken cancellationToken)
    {
        var session = await chat.GetSessionAsync(id, token, cancellationToken);
        return session is null ? NotFound() : Ok(session);
    }

    [HttpPost("chat")]
    [EnableRateLimiting(PublicRateLimiting.ChatPolicy)]
    public async Task<ActionResult<ChatResponse>> Chat(
        ChatRequest request,
        [FromHeader(Name = SessionTokens.HeaderName)] string? token,
        CancellationToken cancellationToken)
    {
        var result = await chat.ChatAsync(request, token, cancellationToken);
        return StatusCode(result.StatusCode, result.Response);
    }
}
