using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Hybrid;
using PawTrack.Web.Data;
using PawTrack.Web.Domain;
using PawTrack.Web.Infrastructure;
using PawTrack.Web.Queries;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddProblemDetails();

builder.Services.AddSingleton<LoadDiagnostics>();
builder.Services.AddHttpContextAccessor();
builder.Services.AddDbContextFactory<PawTrackDbContext>(options =>
    options.UseNpgsql(builder.Configuration.GetConnectionString("PawTrack")));
builder.Services.AddScoped<VetVisitQueries>();
builder.Services.AddScoped<AppointmentQueries>();
builder.Services.AddRedisCache(builder.Configuration);

var app = builder.Build();

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler();
}

app.MapStaticAssets();

app.MapGet("/health", () => Results.Ok(new { status = "ok" }));
app.MapLoadDiagnostics(app.Configuration);

var api = app.MapGroup("/api");

api.MapGet("/visits", (int? page, int? pageSize, string? species, string? city, IHybridCacheStore cache, VetVisitQueries queries, CancellationToken ct) =>
{
    var p = Math.Max(page ?? 1, 1);
    var size = Math.Clamp(pageSize ?? 250, 1, 1000);
    species = NullIfEmpty(species);
    city = NullIfEmpty(city);
    return cache.GetOrCreateAsync<PagedResult<VisitRow>>($"visits:{p}:{size}:{species}:{city}", TimeSpan.FromMinutes(1),
        async (ct) => await queries.GetVisitsAsync(p, size, species, city, ct));
});

api.MapGet("/owners", (int? page, int? pageSize, string? city, IHybridCacheStore cache, VetVisitQueries queries, CancellationToken ct) =>
{
    var p = Math.Max(page ?? 1, 1);
    var size = Math.Clamp(pageSize ?? 250, 1, 1000);
    city = NullIfEmpty(city);
    return cache.GetOrCreateAsync<PagedResult<OwnerSummaryRow>>($"owners:{p}:{size}:{city}", TimeSpan.FromMinutes(1),
        async (ct) => await queries.GetOwnerSummariesAsync(p, size, city, ct));
});

// Long enough for a full name or email; caps the size of the ILIKE pattern and of the cache key.
const int MaxSearchLength = 100;
const string UpcomingAppointmentsTag = "appointments:upcoming";

// Tags every cached Upcoming page and search, so a confirm can invalidate them all at once. Caching and invalidating
// share this one constant: a typo in either string would still compile and run, but invalidation would silently stop.
const string UpcomingAppointmentsTag = "appointments:upcoming";

// status=upcoming (default) lists confirmed appointments; status=pending lists requests awaiting confirmation.
// q narrows either list to the appointment with that ID, or to those whose owner, pet, vet, clinic or reason contains it.
api.MapGet("/appointments", async (string? status, int? page, int? pageSize, string? q, IHybridCacheStore cache, AppointmentQueries queries, CancellationToken ct) =>
{
    AppointmentStatus? apptStatus = NullIfEmpty(status)?.ToLowerInvariant() switch
    {
        null or "upcoming" => AppointmentStatus.Confirmed,
        "pending" => AppointmentStatus.Pending,
        _ => null,
    };
    if (apptStatus is not { } s)
    {
        return Results.BadRequest(new { error = "status must be 'upcoming' or 'pending'." });
    }

    var search = NullIfEmpty(q)?.Trim();
    if (search?.Length > MaxSearchLength)
    {
        return Results.BadRequest(new { error = $"q must be at most {MaxSearchLength} characters." });
    }

    var p = Math.Max(page ?? 1, 1);
    var size = Math.Clamp(pageSize ?? 250, 1, 1000);
    if (s == AppointmentStatus.Pending)
    {
        return Results.Ok(await queries.GetFutureAsync(s, p, size, search, ct));
    }
    // Without a search the key is unchanged; a search is appended last, so a ':' typed into it can't shift the other parts.
    var key = search is null ? $"appointments:{s}:{p}:{size}" : $"appointments:{s}:{p}:{size}:{search}";
    return Results.Ok(await cache.GetOrCreateAsync<PagedResult<AppointmentRow>>(key, TimeSpan.FromSeconds(30),
        async (ct) => await queries.GetFutureAsync(s, p, size, search, ct), HybridCacheEntryFlags.DisableLocalCache,
        tags: [UpcomingAppointmentsTag], token: ct));
});

api.MapPost("/appoinstments/{id:int}/confirm", async (int id, AppointmentQueries queries, IHybridCacheStore cache, CancellationToken ct) =>
{
    var outcome = await queries.ConfirmPendingAsync(id, ct);
    // Only a committed confirm changes Upcoming; every cached page and search drops together.
    if (outcome == ConfirmOutcome.Confirmed)
    {
        await cache.RemoveByTagAsync(UpcomingAppointmentsTag, ct);
    }
    return outcome switch
    {
        ConfirmOutcome.Confirmed => Results.Ok(new { appointmentId = id, status = AppointmentStatus.Confirmed.ToString() }),
        ConfirmOutcome.NotFound => Results.NotFound(new { error = $"Appointment {id} was not found." }),
        ConfirmOutcome.SlotTaken => Results.Conflict(new { code = "slot_taken", error = "The veterinarian already has a confirmed appointment at that time." }),
        _ => Results.Conflict(new { code = "already_confirmed", error = $"Appointment {id} was already confirmed." }),
    };
});

api.MapFallback(() => Results.NotFound());

// Any other path is a client-side route in the React app.
app.MapFallbackToFile("index.html");

app.Run();

// An empty query value (e.g. ?species=) means "no filter", not "match an empty string".
static string? NullIfEmpty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;
