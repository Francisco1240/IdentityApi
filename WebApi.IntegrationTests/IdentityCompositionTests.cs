using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Persistence;
using Persistence.Identity;

namespace WebApi.IntegrationTests;

public sealed class IdentityCompositionTests
{
    private static ServiceProvider CreateProvider()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?>
            {
                ["DbProvider"] = "postgresql",
                ["ConnectionStrings:Database"] = "Host=127.0.0.1;Port=1;Database=unused;Username=unused"
            }).Build();
        return new ServiceCollection().AddLogging().AddPersistence(configuration)
            .BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
    }

    [Fact]
    public void Registration_ResolvesScopedManagersAndStoresWithoutConnecting()
    {
        using var provider = CreateProvider();
        using var first = provider.CreateScope();
        using var second = provider.CreateScope();
        var users = first.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        Assert.True(users.SupportsUserPassword);
        Assert.True(users.SupportsUserRole);
        Assert.Same(users, first.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>());
        Assert.NotSame(users, second.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>());
        Assert.NotNull(first.ServiceProvider.GetRequiredService<RoleManager<ApplicationRole>>());
        Assert.NotNull(first.ServiceProvider.GetRequiredService<IUserStore<ApplicationUser>>());
        Assert.NotNull(first.ServiceProvider.GetRequiredService<IRoleStore<ApplicationRole>>());
        Assert.NotSame(first.ServiceProvider.GetRequiredService<ApplicationDbContext>(),
            second.ServiceProvider.GetRequiredService<ApplicationDbContext>());
    }

    [Fact]
    public void Model_UsesGuidKeysAndMatchesMigrationSnapshot()
    {
        using var provider = CreateProvider();
        using var scope = provider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        foreach (var type in new[] { typeof(ApplicationUser), typeof(ApplicationRole) })
        {
            var entity = db.Model.FindEntityType(type)!;
            var key = Assert.Single(entity.FindPrimaryKey()!.Properties);
            Assert.Equal(typeof(Guid), key.ClrType);
            Assert.Equal("uuid", key.GetColumnType());
        }
        Assert.NotEqual(Guid.Empty, new ApplicationUser().Id);
        Assert.NotEqual(Guid.Empty, new ApplicationRole().Id);
        Assert.False(db.Database.HasPendingModelChanges());
    }
}
