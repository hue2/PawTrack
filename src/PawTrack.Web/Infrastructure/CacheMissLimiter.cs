using Microsoft.Extensions.Options;
using Npgsql;

namespace PawTrack.Web.Infrastructure;

public class CacheMissLimits
{
    public int Global { get; set; } = 5;
    public TimeSpan MaxWait { get; set; } = TimeSpan.FromSeconds(1);
}

public class CacheMissRejectedException(string message) : Exception(message);

public class CacheMissLimiter(IOptions<CacheMissLimits> options)
{
    private readonly SemaphoreSlim slots = new(options.Value.Global, options.Value.Global);

    private sealed class Slot(SemaphoreSlim slots) : IDisposable
    {
        public void Dispose() => slots.Release();
    }

    public async ValueTask<IDisposable> AcquireAsync(CancellationToken token)
    {
        if (!await slots.WaitAsync(options.Value.MaxWait, token))
        {
            throw new CacheMissRejectedException("The server is busy. Try again shortly");
        }

        return new Slot(slots);
    }
}

public static class CacheMissLimiterExtensions
{
    public static IServiceCollection AddCacheMissLimiter(this IServiceCollection services, IConfiguration configuration)
    {
        var poolSize = new NpgsqlConnectionStringBuilder(configuration.GetConnectionString("PawTrack")).MaxPoolSize;
        services.AddOptions<CacheMissLimits>().Bind(configuration.GetSection("CacheMissLimit"))
            .Validate(l => l.Global > 0 && l.MaxWait > TimeSpan.Zero, "CacheMissLimits must be positive")
            .Validate(l => l.Global < poolSize,
                $"CacheMissLimits:Global must be below the PawTrack connection pool size")
            .ValidateOnStart();

        services.AddSingleton<CacheMissLimiter>();
        return services;
    }

    public static IApplicationBuilder UseCacheMissRejections(this IApplicationBuilder app) =>
        app.Use(async (context, next) =>
        {
            try
            {
                await next(context);
            }
            catch (CacheMissRejectedException e) when (!context.Response.HasStarted)
            {
                context.Response.Headers.RetryAfter = "1";
                await Results.Problem(detail: e.Message, statusCode: StatusCodes.Status503ServiceUnavailable)
                    .ExecuteAsync(context);
            }
        });
    
}