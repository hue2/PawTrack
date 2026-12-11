using Microsoft.Extensions.Options;
using Npgsql;

namespace PawTrack.Web.Infrastructure;

public class CacheMissLimits
{
    // Max cache-miss queries allowed to hit Postgres at the same time.
    // Kept below the pool size so uncached endpoints like pending appointments always have a free connection,
    // and sized to what Postgres can actually run (~2 per DB CPU + 1) so slow queries don't starve everything else.
    public int Global { get; set; } = 5;

    // How long a cache miss waits for a free slot before we give up and return 503.
    // Kept short (1 s) because slow crawl queries hold a slot for several seconds — waiting longer just parks doomed requests.
    public TimeSpan MaxWait { get; set; } = TimeSpan.FromSeconds(1);
}

// Dedicated exception type so our middleware only turns limiter rejections into 503s and leaves real errors as 500s.
public class CacheMissRejectedException(string message) : Exception(message);

// Caps concurrent database queries triggered by cache misses so uncached traffic can't drain the connection pool.
// HybridCacheStore acquires a slot inside the cache factory, which runs once per uncached key no matter how many
// requests are waiting on it — so we limit actual database queries, not incoming requests.
public class CacheMissLimiter(IOptions<CacheMissLimits> options)
{
    // Tracks how many query slots are currently free (starts at Global, decrements on acquire, increments on release).
    private readonly SemaphoreSlim slots = new(options.Value.Global, options.Value.Global);

    // Runs at the start of every cache miss. Returns a slot to hold while the query runs, or throws if none frees up in time.
    public async ValueTask<IDisposable> AcquireAsync(CancellationToken token)
    {
        // Grab a slot if one is open, or wait asynchronously up to MaxWait; false means we timed out waiting.
        if (!await slots.WaitAsync(options.Value.MaxWait, token))
        {
            throw new CacheMissRejectedException("The server is busy. Try again shortly.");
        }
        return new Slot(slots);
    }

    // Holds a slot for the life of a caller's `using` block so it is always released, even if the query throws or times out.
    private sealed class Slot(SemaphoreSlim slots) : IDisposable
    {
        public void Dispose() => slots.Release();
    }
}

public static class CacheMissLimiterExtensions
{
    public static IServiceCollection AddCacheMissLimiter(this IServiceCollection services, IConfiguration configuration)
    {
        // Read Npgsql's configured pool size so we can enforce Global < poolSize at startup.
        var poolSize = new NpgsqlConnectionStringBuilder(configuration.GetConnectionString("PawTrack")).MaxPoolSize;

        // Bind config and fail fast on startup if someone sets the cap to zero or at/above the pool size.
        services.AddOptions<CacheMissLimits>()
            .Bind(configuration.GetSection("CacheMissLimits"))
            .Validate(l => l.Global > 0 && l.MaxWait > TimeSpan.Zero, "CacheMissLimits must be positive.")
            .Validate(l => l.Global < poolSize, $"CacheMissLimits:Global must be below the PawTrack connection pool size ({poolSize}).")
            .ValidateOnStart();

        // Singleton so every request shares the same SemaphoreSlim counter.
        services.AddSingleton<CacheMissLimiter>();
        return services;
    }

    // Converts limiter rejections into 503 Service Unavailable with Retry-After so well-behaved clients back off.
    // Register this AFTER UseExceptionHandler so rejections are caught here instead of turning into 500s.
    public static IApplicationBuilder UseCacheMissRejections(this IApplicationBuilder app) =>
        app.Use(async (context, next) =>
        {
            try
            {
                await next(context);
            }
            catch (CacheMissRejectedException e) when (!context.Response.HasStarted)
            {
                // Tell the client to pause briefly before retrying instead of hammering in a tight loop.
                context.Response.Headers.RetryAfter = "1";
                await Results.Problem(detail: e.Message, statusCode: StatusCodes.Status503ServiceUnavailable).ExecuteAsync(context);
            }
        });
}
