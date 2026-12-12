using Mediator;
using Microsoft.Extensions.DependencyInjection;

namespace Application.UnitTests;

public sealed class MediatorCompositionTests
{
    [Fact]
    public void Registration_ResolvesScopedSenderWithoutSampleHandlers()
    {
        var services = new ServiceCollection();
        services.AddApplication();
        using var provider = services.BuildServiceProvider(new ServiceProviderOptions
        {
            ValidateScopes = true,
            ValidateOnBuild = true
        });
        using var first = provider.CreateScope();
        using var second = provider.CreateScope();
        var sender = first.ServiceProvider.GetRequiredService<ISender>();
        Assert.Same(sender, first.ServiceProvider.GetRequiredService<ISender>());
        Assert.NotSame(sender, second.ServiceProvider.GetRequiredService<ISender>());
        Assert.Throws<InvalidOperationException>(() => provider.GetRequiredService<ISender>());
    }
}
