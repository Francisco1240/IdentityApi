using Application.Shared;
using Application.Administration;
using Domain.Shared;
using Mediator;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using WebApi.Abstractions;
using WebApi.Administration;
using static Application.Administration.AdministrationScopes;
using static WebApi.Authentication.IdentityServer;

namespace WebApi.Controllers;

[Route("api/admin")]
[Authorize(AuthenticationSchemes = Bearer)]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
[ServiceFilter<ActorLimit>]
public sealed class AdministrationController(ISender sender) : ApiController(sender)
{
    [HttpGet("users"), Authorize(ReadUsers)]
    [ProducesResponseType(typeof(PagedResult<UserSummary>), 200)]
    public async Task<IActionResult> Users(CancellationToken ct, int page = 1, int pageSize = 20) =>
        Read(await Sender.Send(new GetUsersQuery(page, pageSize), ct));

    [HttpGet("users/{userId:guid}"), Authorize(ReadUsers), Authorize(ReadRoles)]
    [ProducesResponseType(typeof(UserDetails), 200)]
    public async Task<IActionResult> UserById(Guid userId, CancellationToken ct) =>
        Read(await Sender.Send(new GetUserByIdQuery(userId), ct));

    [HttpGet("roles"), Authorize(ReadRoles)]
    [ProducesResponseType(typeof(PagedResult<RoleDto>), 200)]
    public async Task<IActionResult> Roles(CancellationToken ct, int page = 1, int pageSize = 20) =>
        Read(await Sender.Send(new GetRolesQuery(page, pageSize), ct));

    [HttpGet("roles/{roleId:guid}"), Authorize(ReadRoles)]
    [ProducesResponseType(typeof(RoleDto), 200)]
    public async Task<IActionResult> RoleById(Guid roleId, CancellationToken ct)
    {
        var result = await Sender.Send(new GetRoleByIdQuery(roleId), ct);
        if (result.IsSuccess) Response.Headers.ETag = result.Value.ETag;
        return Read(result);
    }

    [HttpGet("roles/{roleId:guid}/users"), Authorize(ReadUsers), Authorize(ReadRoles)]
    [ProducesResponseType(typeof(PagedResult<UserSummary>), 200)]
    public async Task<IActionResult> Members(Guid roleId, CancellationToken ct, int page = 1, int pageSize = 20) =>
        Read(await Sender.Send(new GetUsersByRoleQuery(roleId, page, pageSize), ct));

    public sealed record RoleInput(string? Name);

    [HttpPost("roles"), Authorize(ManageRoles)]
    [ProducesResponseType(typeof(RoleDto), 201)]
    public async Task<IActionResult> Create(RoleInput input, CancellationToken ct)
    {
        var result = await Sender.Send(new CreateRoleCommand(input.Name), ct);
        return result.IsSuccess
            ? CreatedAtAction(nameof(RoleById), new { roleId = result.Value.Id }, result.Value)
            : Failure(result);
    }

    [HttpPut("roles/{roleId:guid}"), Authorize(ManageRoles)]
    [ProducesResponseType(204)]
    public async Task<IActionResult> Rename(Guid roleId, RoleInput input, CancellationToken ct) =>
        Write(await Sender.Send(new RenameRoleCommand(roleId, input.Name), ct));

    [HttpDelete("roles/{roleId:guid}"), Authorize(ManageRoles)]
    [ProducesResponseType(204)]
    public async Task<IActionResult> Delete(Guid roleId, CancellationToken ct) =>
        Write(await Sender.Send(new DeleteRoleCommand(roleId), ct));

    [HttpPut("users/{userId:guid}/roles/{roleId:guid}"), Authorize(ManageMembers)]
    [ProducesResponseType(204)]
    public async Task<IActionResult> Assign(Guid userId, Guid roleId, CancellationToken ct) =>
        Write(await Sender.Send(new AssignRoleCommand(userId, roleId), ct));

    [HttpDelete("users/{userId:guid}/roles/{roleId:guid}"), Authorize(ManageMembers)]
    [ProducesResponseType(204)]
    public async Task<IActionResult> Revoke(Guid userId, Guid roleId, CancellationToken ct) =>
        Write(await Sender.Send(new RevokeRoleCommand(userId, roleId), ct));

    [HttpPut("users/{userId:guid}/suspension"), Authorize(Suspend)]
    [ProducesResponseType(204)]
    public async Task<IActionResult> SuspendUser(Guid userId, CancellationToken ct) =>
        Write(await Sender.Send(new ManageAccountCommand(userId, AccountOperation.Suspend), ct));

    [HttpDelete("users/{userId:guid}/suspension"), Authorize(Suspend)]
    [ProducesResponseType(204)]
    public async Task<IActionResult> ReactivateUser(Guid userId, CancellationToken ct) =>
        Write(await Sender.Send(new ManageAccountCommand(userId, AccountOperation.Reactivate), ct));

    [HttpPost("users/{userId:guid}/unlock"), Authorize(Unlock)]
    [ProducesResponseType(204)]
    public async Task<IActionResult> UnlockUser(Guid userId, CancellationToken ct) =>
        Write(await Sender.Send(new ManageAccountCommand(userId, AccountOperation.Unlock), ct));

    [HttpDelete("users/{userId:guid}/sessions"), Authorize(RevokeSessions)]
    [ProducesResponseType(204)]
    public async Task<IActionResult> EndSessions(Guid userId, CancellationToken ct) =>
        Write(await Sender.Send(new ManageAccountCommand(userId, AccountOperation.RevokeSessions), ct));

    private IActionResult Read<T>(Result<T> result) => result.IsSuccess ? Ok(result.Value) : Failure(result);
    private IActionResult Write(Result result) => result.IsSuccess ? NoContent() : Failure(result);
    private IActionResult Failure(Result result)
    {
        if (result.Error == AdministrationErrors.Stale) return Problem(statusCode: 412);
        if (result.Error == AdministrationErrors.PreconditionRequired) return Problem(statusCode: 428);
        if (result.Error == AdministrationErrors.Unavailable) return Problem(statusCode: 503);
        return HandleFailure(result);
    }
}
