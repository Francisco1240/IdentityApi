using Application.Abstractions.Email;
using Application.Abstractions.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Persistence;
using Persistence.Email;

namespace WebApi.IntegrationTests.PostgreSql.Email;

internal static class EmailJobTestData
{
    internal static CancellationToken Token => TestContext.Current.CancellationToken;
    internal static readonly TimeSpan Lease = TimeSpan.FromSeconds(90);

    internal static Task<short> StatusAsync(ApplicationDbContext db, Guid id) =>
        db.Database.SqlQuery<short>($"""
            SELECT "Status" AS "Value" FROM "ConfirmationEmailJobs" WHERE "UserId" = {id}
            """).SingleAsync(Token);

    internal static RecordingEmailSender Sender(IServiceScope scope) =>
        Assert.IsType<RecordingEmailSender>(scope.ServiceProvider.GetRequiredService<IConfirmationEmailSender>());

    internal static async Task WithJobAsync(this PostgreSqlApiFactory api,
        Func<ApplicationDbContext, Guid, ConfirmationEmailJobProcessor, RecordingEmailSender, Task> test)
    {
        using var scope = api.Services.CreateScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<ApplicationDbContext>();
        var registration = services.GetRequiredService<IUserRegistrationService>();
        var result = await registration.RegisterAsync($"worker-{Guid.NewGuid():N}@example.test", Token);
        Assert.True(result.IsSuccess);
        await test(db, result.Value.UserId, services.GetRequiredService<ConfirmationEmailJobProcessor>(), Sender(scope));
    }
}
