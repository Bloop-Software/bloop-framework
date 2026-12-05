using Bloop.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Bloop.EntityFramework;

// Building a context's model is the slowest part of its first use and needs no
// connection, so it is worth doing before a snapshot.
public sealed class ModelWarmUp<TContext>(TContext context) : ISnapshotWarmUp where TContext : DbContext
{
    public ValueTask WarmUpAsync(CancellationToken cancellationToken)
    {
        _ = context.Model;
        return ValueTask.CompletedTask;
    }
}

public static class ModelWarmUpExtensions
{
    extension(IServiceCollection services)
    {
        public IServiceCollection AddModelWarmUp<TContext>() where TContext : DbContext =>
            services.AddScoped<ISnapshotWarmUp, ModelWarmUp<TContext>>();
    }
}
