using WebApi.IntegrationTests.Observability;
using System.Data.Common;
using Application.Abstractions.Email;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Persistence;
using Persistence.Email;
using static WebApi.IntegrationTests.PostgreSql.Email.EmailJobTestData;

namespace WebApi.IntegrationTests.PostgreSql;

[Collection("PostgreSql"), Trait("Category", "PostgreSql")]
public sealed class ConfirmationEmailPreparationTests(PostgreSqlFixture fixture) : PostgreSqlTest(fixture)
{
    public enum PreparationCase { Recover, Exhaust, Stop, Deadline, ExpiredLease, Permanent }

    [Theory]
    [InlineData(PreparationCase.Recover, 2, 2)]
    [InlineData(PreparationCase.Exhaust, 2, 3)]
    [InlineData(PreparationCase.Stop, 1, 0)]
    [InlineData(PreparationCase.Deadline, 1, 3)]
    [InlineData(PreparationCase.ExpiredLease, 2, 1)]
    [InlineData(PreparationCase.Permanent, 1, 3)]
    public async Task PreparationFailure_OnlyRetriesRecoverableReadsWithinOriginalBudget(
        PreparationCase scenario, int reads, short status)
    {
        await Api.WithJobAsync(async (store, id, _, _) =>
        {
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
            var clock = new DeliveryClock();
            await using var blocker = await store.Database.BeginTransactionAsync(Token);
            // The claim only touches jobs. PostgreSQL will reject the eligibility read with 55P03.
            await store.Database.ExecuteSqlRawAsync("LOCK TABLE \"AspNetUsers\" IN ACCESS EXCLUSIVE MODE", Token);
            var probe = new PreparationProbe(scenario, async () =>
            {
                if (scenario == PreparationCase.Stop)
                    stop.Cancel();
                if (scenario == PreparationCase.Deadline)
                    clock.Expire();
                if (scenario == PreparationCase.ExpiredLease)
                    await store.Database.ExecuteSqlInterpolatedAsync($"""
                        UPDATE "ConfirmationEmailJobs" SET "LockedUntilUtc" = now() WHERE "UserId" = {id}
                        """, Token);
                if (scenario != PreparationCase.Exhaust)
                    await blocker.CommitAsync(Token);
            });
            await using var host = Api.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            {
                services.AddSingleton<TimeProvider>(clock);
                services.ConfigureDbContext<ApplicationDbContext>(options => options.AddInterceptors(probe));
            }));
            using var worker = host.Services.CreateScope();
            var db = worker.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            await db.Database.OpenConnectionAsync(Token);
            await db.Database.ExecuteSqlRawAsync("SET lock_timeout = '250ms'", Token);
            using var measurements = new ActivationMeasurements();
            var processor = worker.ServiceProvider.GetRequiredService<ConfirmationEmailJobProcessor>();
            Assert.True(await processor.ProcessNextAsync(Lease, stop.Token));
            if (scenario == PreparationCase.Exhaust)
                await blocker.RollbackAsync(Token);

            var failures = scenario switch { PreparationCase.Stop => 0, PreparationCase.Exhaust => 2, _ => 1 };
            var category = scenario switch
            {
                PreparationCase.Deadline => "timeout",
                PreparationCase.Permanent => "permanent",
                _ => "transient"
            };
            Assert.Equal(failures, measurements.Sum("preparation.failures"));
            Assert.Equal(failures, measurements.Sum("preparation.failures", "category=" + category));
            Assert.Equal(reads, probe.Reads);
            Assert.Equal(1, clock.Budgets);
            Assert.Equal(scenario == PreparationCase.Permanent ? "22012" : "55P03", probe.FirstError);
            var expectedFailure = scenario == PreparationCase.Permanent ? "PermanentFailure" : "TransientFailure";
            var sends = scenario == PreparationCase.Recover ? 1 : 0;
            Assert.Equal(sends, Sender(worker).Messages.Count);
            Assert.Empty(db.ChangeTracker.Entries());
            Assert.True(await store.Database.SqlQuery<bool>($"""
                SELECT ("Status" = {status} AND "AttemptCount" = {sends}
                    AND ("CompletedAtUtc" IS NOT NULL) = ({status} IN (2, 3))
                    AND ("LockId" IS NOT NULL) = ({status} = 1)
                    AND ({status} <> 3 OR "FailureCode" = {expectedFailure})
                    AND (SELECT count(*) FROM "ConfirmationEmailAttempts" a WHERE a."JobId" = j."Id") = {sends})
                    AS "Value" FROM "ConfirmationEmailJobs" j WHERE "UserId" = {id}
                """).SingleAsync(Token));

            if (scenario == PreparationCase.Exhaust)
            {
                var email = await store.Users.Where(u => u.Id == id).Select(u => u.Email!).SingleAsync(Token);
                var scheduler = worker.ServiceProvider.GetRequiredService<IConfirmationEmailScheduler>();
                Assert.True((await scheduler.ScheduleResendAsync(email, Token)).IsSuccess);
                Assert.True(await processor.ProcessNextAsync(Lease, Token));
                Assert.Equal(id, Assert.Single(Sender(worker).Messages).UserId);
            }
        });
    }

    private sealed class PreparationProbe(PreparationCase scenario, Func<Task> afterFailure) : DbCommandInterceptor
    {
        public int Reads { get; private set; }
        public string? FirstError { get; private set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            // Eligibility is the worker's untransactional LINQ read. Ignore reservation and completion.
            if (command.Transaction is null && eventData.CommandSource == CommandSource.LinqQuery)
            {
                Reads++;
                if (scenario == PreparationCase.Permanent)
                    command.CommandText = "SELECT 1 / 0";
            }
            return ValueTask.FromResult(result);
        }

        public override Task CommandFailedAsync(DbCommand command, CommandErrorEventData eventData,
            CancellationToken cancellationToken = default)
        {
            if (Reads != 1 || eventData.Exception is not Npgsql.PostgresException error)
                return Task.CompletedTask;
            FirstError = error.SqlState;
            return afterFailure();
        }
    }

    private sealed class DeliveryClock : TimeProvider
    {
        private Action? expire;
        public int Budgets { get; private set; }
        public void Expire() => expire!();

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (dueTime == TimeSpan.FromSeconds(30))
            {
                Budgets++;
                expire = () => callback(state);
            }
            return base.CreateTimer(callback, state, dueTime, period);
        }
    }
}
