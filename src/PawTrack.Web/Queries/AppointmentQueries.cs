using Microsoft.EntityFrameworkCore;
using PawTrack.Web.Data;
using PawTrack.Web.Domain;

namespace PawTrack.Web.Queries;

public enum ConfirmOutcome
{
    Confirmed,
    NotFound,
    AlreadyHandled,
}

// Creates its own DbContext per query, like VetVisitQueries, because the upcoming list runs inside a HybridCache factory.
public class AppointmentQueries(IDbContextFactory<PawTrackDbContext> dbFactory)
{
    public async Task<ConfirmOutcome> ConfirmPendingAsync(int id, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);

        var appointment = await db.Appointments.FirstOrDefaultAsync(a => a.Id == id, ct);
        if (appointment is null)
        {
            return ConfirmOutcome.NotFound;
        }

        if (appointment.Status != AppointmentStatus.Pending)
        {
            return ConfirmOutcome.AlreadyHandled;
        }

        appointment.Status = AppointmentStatus.Confirmed;
        await db.SaveChangesAsync(ct);
        return ConfirmOutcome.Confirmed;
    }
    // Appointments with the given status that haven't happened yet, soonest first.
    public async Task<PagedResult<AppointmentRow>> GetFutureAsync(
        AppointmentStatus status, int page, int pageSize, CancellationToken ct = default)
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
}
