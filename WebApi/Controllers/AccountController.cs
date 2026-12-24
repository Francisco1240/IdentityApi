using Application.Abstractions.Identity;
using Application.Users;
using Mediator;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using WebApi.Abstractions;
using WebApi.Administration;
using static WebApi.Authentication.IdentityServer;

namespace WebApi.Controllers;

[Route("api/account"), Authorize(AuthenticationSchemes = Bearer)]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
[ServiceFilter<ActorLimit>]
public sealed class AccountController(ISender sender) : ApiController(sender)
{
    [HttpGet, Authorize(AccountRead)]
    [ProducesResponseType(typeof(AccountDetails), 200)]
    public async Task<IActionResult> Account(CancellationToken ct)
    {
        var result = await Sender.Send(new CurrentAccountQuery(), ct);
        return result.IsSuccess ? Ok(result.Value) : HandleFailure(result);
    }

    [HttpGet("sessions"), Authorize(SessionsRead)]
    [ProducesResponseType(typeof(IReadOnlyList<SessionSummary>), 200)]
    public async Task<IActionResult> Sessions(CancellationToken ct, int page = 1)
    {
        var result = await Sender.Send(new AccountSessionsQuery(page), ct);
        return result.IsSuccess ? Ok(result.Value) : HandleFailure(result);
    }

    [HttpDelete("sessions/{sessionId:guid}"), Authorize(SessionsManage)]
    [ProducesResponseType(204)]
    public Task<IActionResult> Revoke(Guid sessionId, CancellationToken ct) => EndAsync(sessionId, ct);

    [HttpDelete("sessions"), Authorize(SessionsManage)]
    [ProducesResponseType(204)]
    public Task<IActionResult> RevokeAll(CancellationToken ct) => EndAsync(null, ct);

    private async Task<IActionResult> EndAsync(Guid? sessionId, CancellationToken ct)
    {
        var result = await Sender.Send(new RevokeSessionsCommand(sessionId), ct);
        return result.IsSuccess ? NoContent() : HandleFailure(result);
    }
}
