using Application.Administration;
using Domain.Shared;
using Mediator;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace WebApi.IntegrationTests;

public sealed class AdministrationValidationTests
{
    [Fact]
    public async Task InvalidRequests_StopBeforeOpeningDatabase_AndNoAdministrativeActionsArePublished()
    {
        await using var factory = new ApiFactory();
        using var scope = factory.Services.CreateScope();
        var actions = scope.ServiceProvider.GetRequiredService<IActionDescriptorCollectionProvider>();
        Assert.DoesNotContain(actions.ActionDescriptors.Items,
            a => a.AttributeRouteInfo?.Template is string route &&
                (route.StartsWith("api/admin", StringComparison.OrdinalIgnoreCase) ||
                 route.StartsWith("connect/", StringComparison.OrdinalIgnoreCase)));

        var sender = scope.ServiceProvider.GetRequiredService<ISender>();
        var token = TestContext.Current.CancellationToken;
        using var client = factory.CreateClient();
        foreach (var path in new[] { "/api/admin/roles", "/account/login", "/connect/authorize",
                     "/api/account", "/api/account/sessions", "/account/mfa/recover", "/account/forgot-password",
                     "/.well-known/openid-configuration" })
        {
            using var response = await client.GetAsync(path, token);
            Assert.Equal(System.Net.HttpStatusCode.NotFound, response.StatusCode);
        }
        using var exchange = await client.PostAsync("/connect/token", null, token);
        Assert.Equal(System.Net.HttpStatusCode.NotFound, exchange.StatusCode);
        Assert.Equal(Error.Forbidden, (await sender.Send(new GetUsersQuery(), token)).Error);
        Assert.Equal(Error.Forbidden, (await sender.Send(new CreateRoleCommand("reader"), token)).Error);
        var id = Guid.NewGuid();
        foreach (var name in new[] { null, " ", "a\0b", "a\nb", new string('x', 257) })
        {
            Invalid(await sender.Send(new CreateRoleCommand(name), token), AdministrationErrors.InvalidName);
            Invalid(await sender.Send(new RenameRoleCommand(id, name), token), AdministrationErrors.InvalidName);
        }

        Invalid(await sender.Send(new GetRolesQuery(0), token), AdministrationErrors.InvalidPage);
        Invalid(await sender.Send(new GetUsersByRoleQuery(id, 1, 101), token), AdministrationErrors.InvalidPage);
        Invalid(await sender.Send(new GetUsersQuery(int.MaxValue, 100), token), AdministrationErrors.InvalidPage);
        Invalid(await sender.Send(new GetUsersQuery(1, 0), token), AdministrationErrors.InvalidPage);
        Invalid(await sender.Send(new GetUserByIdQuery(Guid.Empty), token), AdministrationErrors.InvalidId);
        Invalid(await sender.Send(new GetRoleByIdQuery(Guid.Empty), token), AdministrationErrors.InvalidId);
        Invalid(await sender.Send(new DeleteRoleCommand(Guid.Empty), token), AdministrationErrors.InvalidId);
        Invalid(await sender.Send(new AssignRoleCommand(id, Guid.Empty), token), AdministrationErrors.InvalidId);
        Invalid(await sender.Send(new RevokeRoleCommand(Guid.Empty, id), token), AdministrationErrors.InvalidId);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await sender.Send(new GetRolesQuery(), new CancellationToken(true)));
    }

    private static void Invalid(Result result, Error expected) =>
        Assert.Equal(expected, Assert.Single(Assert.IsAssignableFrom<IValidationResult>(result).Errors));
}
