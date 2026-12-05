using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using PawTrack.Web.Data;
using PawTrack.Web.Domain;

namespace PawTrack.Web.Queries;

public enum ConfirmOutcome
{
    Confirmed,
    NotFound,
    AlreadyHandled,
    SlotTaken,
}

// Creates its own DbContext per query, like VetVisitQueries, because the upcoming list runs inside a HybridCache factory.
public class AppointmentQueries(IDbContextFactory<PawTrackDbContext> dbFactory)
{
    public async Task<ConfirmOutcome> ConfirmPendingAsync(int id, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);

        try
        {
            // One atomic UPDATE: only a Pending row can flip, so concurrent confirms of the same ID can't both win.
            var updated = await db.Appointments
                .Where(a => a.Id == id && a.Status == AppointmentStatus.Pending)
                .ExecuteUpdateAsync(s => s.SetProperty(a => a.Status, AppointmentStatus.Confirmed), ct);
            if (updated == 1)
            {
                return ConfirmOutcome.Confirmed;
            }
        }
        catch (Exception e) when (e.GetBaseException() is PostgresException
        {
            SqlState: PostgresErrorCodes.UniqueViolation,
            ConstraintName: "IX_Appointments_VeterinarianId_ScheduledAt_Confirmed",
        })
        {
            // The partial unique index already holds a confirmed appointment for this vet and time.
            return ConfirmOutcome.SlotTaken;
        }

        // 0 rows updated: the appointment doesn't exist, or it isn't Pending any more.
        return await db.Appointments.AnyAsync(a => a.Id == id, ct)
            ? ConfirmOutcome.AlreadyHandled
            : ConfirmOutcome.NotFound;
    }
    // Appointments with the given status that haven't happened yet, soonest first. A non-null search matches the
    // appointment ID, or case-insensitively anywhere in the owner's name or email, the pet's name, the vet, the clinic
    // or the reason.
    public async Task<PagedResult<AppointmentRow>> GetFutureAsync(
        AppointmentStatus status, int page, int pageSize, string? search = null, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var now = DateTime.UtcNow;

        var query =
            from appt in db.Appointments
            join pet in db.Pets on appt.PetId equals pet.Id
            join owner in db.Users on pet.UserId equals owner.Id
            join vet in db.Veterinarians on appt.VeterinarianId equals vet.Id
            where appt.Status == status && appt.ScheduledAt >= now
            select new { appt, pet, owner, vet };

        if (search is not null)
        {
            var pattern = $"%{EscapeLike(search)}%";
            // A number (optionally written "#123") also matches that appointment's ID exactly.
            int? id = int.TryParse(search.TrimStart('#'), NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : null;
            query = query.Where(x =>
                x.appt.Id == id
                || EF.Functions.ILike(x.owner.FirstName + " " + x.owner.LastName, pattern, LikeEscape)
                || EF.Functions.ILike(x.owner.Email, pattern, LikeEscape)
                || EF.Functions.ILike(x.pet.Name, pattern, LikeEscape)
                || EF.Functions.ILike(x.vet.Name, pattern, LikeEscape)
                || EF.Functions.ILike(x.vet.Clinic, pattern, LikeEscape)
                || EF.Functions.ILike(x.appt.Reason, pattern, LikeEscape));
        }

        var total = await query.CountAsync(ct);

        var items = await query
            .OrderBy(x => x.appt.ScheduledAt)
            .ThenBy(x => x.appt.Id)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .Select(x => new AppointmentRow(
                x.appt.Id,
                x.appt.ScheduledAt,
                x.appt.RequestedAt,
                x.owner.FirstName + " " + x.owner.LastName,
                x.owner.Email,
                x.owner.City,
                x.pet.Name,
                x.pet.Species,
                x.pet.Breed,
                x.vet.Name,
                x.vet.Clinic,
                x.appt.Reason))
            .AsNoTracking()
            .ToListAsync(ct);

        return new PagedResult<AppointmentRow>(items, page, pageSize, total);
    }

    private const string LikeEscape = @"\";

    // Searching for "50%" or "a_b" should match that text, not treat % and _ as wildcards.
    private static string EscapeLike(string value) =>
        value.Replace(@"\", @"\\").Replace("%", @"\%").Replace("_", @"\_");
}
