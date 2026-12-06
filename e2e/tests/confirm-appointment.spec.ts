import { test, expect, type APIRequestContext } from '@playwright/test';
import { Client } from 'pg';
import { createClient } from 'redis';

// The browser test clicks through the React UI, so it needs the Vite dev server (npm run dev in ClientApp), not the
// backend's built copy in wwwroot. API-only calls keep using baseURL from playwright.config.ts.
const UI_URL = 'http://localhost:5173';

// The Docker Postgres from docker-compose.yml. The API has no way to undo a confirm, so cleanup goes to the database.
const DATABASE_URL = process.env.DATABASE_URL ?? 'postgres://pawtrack:pawtrack@localhost:5432/pawtrack';

// Puts the given appointments back to Pending, so a run leaves no confirmed or double-booked slots behind.
async function resetToPending(ids: number[]): Promise<void> {
  const db = new Client({ connectionString: DATABASE_URL });
  await db.connect();
  try {
    await db.query(`UPDATE "Appointments" SET "Status" = 'Pending' WHERE "Id" = ANY($1)`, [ids]);
  } finally {
    await db.end();
  }
}

// The Docker Redis from docker-compose.yml, which holds the 30-second Upcoming cache.
const REDIS_URL = process.env.REDIS_URL ?? 'redis://localhost:6379';

// Drops every cached Upcoming page and search. resetToPending changes the database behind the app's back, so the
// app's own invalidation never runs, and without this a run started within 30 seconds would still see the reset
// appointments as confirmed.
async function clearUpcomingCache(): Promise<void> {
  const redis = createClient({ url: REDIS_URL });
  await redis.connect();
  try {
    for await (const keys of redis.scanIterator({ MATCH: 'appointments:*', COUNT: 1000 })) {
      if (keys.length > 0) await redis.del(keys);
    }
  } finally {
    await redis.close();
  }
}

interface AppointmentRow {
  appointmentId: number;
  scheduledAt: string;
  requestedAt: string;
  ownerName: string;
  petName: string;
  vetName: string;
  clinic: string;
}

interface PagedResult<T> {
  items: T[];
  page: number;
  pageSize: number;
  totalCount: number;
  totalPages: number;
}

interface CompetingSlot {
  slotKey: string;
  vetName: string;
  clinic: string;
  scheduledAt: string;
  apptA: AppointmentRow;
  apptB: AppointmentRow;
}

async function fetchPage(
  request: APIRequestContext,
  status: 'upcoming' | 'pending',
  pageSize = 500,
  options?: { page?: number; q?: string },
): Promise<PagedResult<AppointmentRow>> {
  const params = new URLSearchParams({
    status,
    page: String(options?.page ?? 1),
    pageSize: String(pageSize),
  });
  if (options?.q) params.set('q', options.q);

  const res = await request.get(`/api/appointments?${params}`);
  expect(res.ok(), `GET /api/appointments?${params} should succeed`).toBeTruthy();
  return (await res.json()) as PagedResult<AppointmentRow>;
}

function slotKeyOf(a: Pick<AppointmentRow, 'vetName' | 'clinic' | 'scheduledAt'>): string {
  return `${a.vetName}|${a.clinic}|${a.scheduledAt}`;
}

// Finds two DIFFERENT pending appointments requesting the exact same doctor at the exact same time,
// where that doctor does not yet have a confirmed appointment in that slot.
async function findCompetingPendingSlot(
  request: APIRequestContext,
  excludeKeys: Set<string>,
): Promise<CompetingSlot> {
  const checkedVets = new Map<string, AppointmentRow[]>();

  for (let page = 1; page <= 5; page++) {
    const pending = await fetchPage(request, 'pending', 1000, { page });
    if (pending.items.length === 0) break;

    const bySlot = new Map<string, AppointmentRow[]>();
    for (const appt of pending.items) {
      const key = slotKeyOf(appt);
      if (excludeKeys.has(key)) continue;
      const list = bySlot.get(key) ?? [];
      list.push(appt);
      bySlot.set(key, list);
    }

    for (const [slotKey, group] of bySlot) {
      if (group.length < 2) continue;

      const { vetName, clinic, scheduledAt } = group[0];
      let vetConfirmed = checkedVets.get(vetName);
      if (!vetConfirmed) {
        // Use pageSize=1000 during discovery so the test's own pageSize=500 cache warm stays untouched.
        const upcoming = await fetchPage(request, 'upcoming', 1000, { q: vetName });
        vetConfirmed = upcoming.items;
        checkedVets.set(vetName, vetConfirmed);
      }

      const alreadyConfirmed = vetConfirmed.some(
        (c) => c.vetName === vetName && c.clinic === clinic && c.scheduledAt === scheduledAt,
      );
      if (!alreadyConfirmed) {
        return {
          slotKey,
          vetName,
          clinic,
          scheduledAt,
          apptA: group[0],
          apptB: group[1],
        };
      }
    }
  }

  throw new Error(
    'Could not find two competing pending appointments for a free (veterinarian, scheduledAt) slot.',
  );
}

test.describe('Session 2: Prevent vet double-booking + invalidate Upcoming cache', () => {
  const usedSlots = new Set<string>();
  // The two competing appointments the current test picked; afterEach returns them to Pending even if the test failed,
  // and clears the cached Upcoming lists that may still show one of them as confirmed.
  let pickedIds: number[] = [];

  test.afterEach(async () => {
    if (pickedIds.length > 0) {
      await resetToPending(pickedIds);
      await clearUpcomingCache();
      pickedIds = [];
    }
  });

  test('10 concurrent confirms across two patients for the same vet & time: 1x 200, 9x 409, zero double-booking, immediate Upcoming refresh', async ({
    request,
    baseURL,
  }) => {
    const pageSize = 500;
    const apiBase = baseURL ?? 'http://localhost:5064';

    // 1. Find two DIFFERENT pending appointments requesting the same doctor at the same time (slot currently free).
    const slot = await test.step('Find two competing pending appointments for a free vet time slot', async () => {
      const found = await findCompetingPendingSlot(request, usedSlots);
      usedSlots.add(found.slotKey);
      pickedIds = [found.apptA.appointmentId, found.apptB.appointmentId];
      return found;
    });

    // 2. Warm the 30-second Redis-cached Upcoming list filtered to this veterinarian.
    await test.step(`Warm 30s Redis Upcoming cache for ${slot.vetName}`, async () => {
      const before = await fetchPage(request, 'upcoming', pageSize, { q: slot.vetName });
      const existingInSlot = before.items.filter((a) => slotKeyOf(a) === slot.slotKey);
      expect(existingInSlot.length, 'Vet slot must start with 0 confirmed appointments').toBe(0);
    });

    // 3. Fire 10 truly parallel confirms interleaved across BOTH competing patients (5 for #A, 5 for #B).
    // Native fetch avoids Playwright APIRequestContext IPC serialization so requests actually overlap in Postgres.
    const targetIds = Array.from({ length: 10 }, (_, i) =>
      i % 2 === 0 ? slot.apptA.appointmentId : slot.apptB.appointmentId,
    );

    const results = await test.step(
      `Fire 10 concurrent confirms across #${slot.apptA.appointmentId} (${slot.apptA.petName}) & #${slot.apptB.appointmentId} (${slot.apptB.petName}) for ${slot.vetName} at ${slot.scheduledAt}`,
      async () => {
        const responses = await Promise.all(
          targetIds.map((id) =>
            fetch(`${apiBase}/api/appointments/${id}/confirm`, { method: 'POST' }).then((r) => ({
              id,
              status: r.status,
            })),
          ),
        );
        return responses;
      },
    );

    const count200 = results.filter((r) => r.status === 200).length;
    const count409 = results.filter((r) => r.status === 409).length;
    const count500 = results.filter((r) => r.status >= 500).length;
    const summary = results.map((r) => `#${r.id}:${r.status}`).join(', ');

    await test.step(`Assert single winner (200=${count200}, 409=${count409}, 500=${count500})`, async () => {
      expect(count200, `Expected exactly 1 patient confirmed for the slot, got: ${summary}`).toBe(1);
      expect(count409, `Expected 9 conflicts (slot taken / already confirmed), got: ${summary}`).toBe(9);
      expect(count500, `Expected 0 server errors, got: ${summary}`).toBe(0);
    });

    // 4. Immediately query Upcoming (inside the 30s Redis TTL) and prove:
    //    - Cache was invalidated (the winner is already visible, not 0 rows)
    //    - Doctor was NOT double-booked (exactly 1 confirmed appointment in this slot, not 2)
    await test.step('Verify exactly 1 confirmed appointment on Upcoming (no double-booking, cache invalidated)', async () => {
      const after = await fetchPage(request, 'upcoming', pageSize, { q: slot.vetName });
      const confirmedInSlot = after.items.filter((a) => slotKeyOf(a) === slot.slotKey);
      expect(
        confirmedInSlot.length,
        `Expected exactly 1 confirmed appointment for ${slot.vetName} at ${slot.scheduledAt} (0 = stale 30s cache, 2+ = doctor double-booked!), got IDs: ${confirmedInSlot.map((a) => a.appointmentId).join(', ')}`,
      ).toBe(1);
      expect([slot.apptA.appointmentId, slot.apptB.appointmentId]).toContain(
        confirmedInSlot[0].appointmentId,
      );
    });
  });

  test('Two staff browsers confirm two different patients for the same vet & time simultaneously: 1 succeeds, 1 sees the 409 slot-taken error, zero double-booking on Upcoming', async ({
    browser,
    request,
  }) => {
    // 1. Find a fresh free vet time slot with two competing pending appointments (#A and #B).
    const slot = await test.step('Find two competing pending appointments for a free vet time slot', async () => {
      const found = await findCompetingPendingSlot(request, usedSlots);
      usedSlots.add(found.slotKey);
      pickedIds = [found.apptA.appointmentId, found.apptB.appointmentId];
      return found;
    });

    // Open two independent browser contexts representing two clinic staff members. They load the UI from the Vite dev
    // server so the clicks hit the current React code; Vite proxies /api to the backend the API checks use.
    const staffAContext = await browser.newContext({ baseURL: UI_URL, viewport: { width: 1280, height: 800 } });
    const staffBContext = await browser.newContext({ baseURL: UI_URL, viewport: { width: 1280, height: 800 } });
    const staffA = await staffAContext.newPage();
    const staffB = await staffBContext.newPage();
    const vetQuery = encodeURIComponent(slot.vetName);

    try {
      // 2. Staff A visits Upcoming filtered to this doctor to warm the 30-second Redis cache.
      await test.step(`Staff A warms the 30s Redis Upcoming cache for ${slot.vetName}`, async () => {
        await staffA.goto(`/appointments?q=${vetQuery}`);
        await expect(staffA.getByRole('heading', { name: 'Appointments' })).toBeVisible();
        await expect(staffA.locator(`tr[data-appointment-id="${slot.apptA.appointmentId}"]`)).toHaveCount(0);
        await expect(staffA.locator(`tr[data-appointment-id="${slot.apptB.appointmentId}"]`)).toHaveCount(0);
      });

      // 3. Both staff members open the uncached Pending queue filtered to this doctor.
      await test.step(`Both staff open Pending filtered to ${slot.vetName}`, async () => {
        await Promise.all([
          staffA.goto(`/appointments?status=pending&q=${vetQuery}`),
          staffB.goto(`/appointments?status=pending&q=${vetQuery}`),
        ]);
        await expect(staffA.locator(`tr[data-appointment-id="${slot.apptA.appointmentId}"]`)).toBeVisible();
        await expect(staffB.locator(`tr[data-appointment-id="${slot.apptB.appointmentId}"]`)).toBeVisible();
      });

      // 4. Staff A confirms patient #A while Staff B confirms patient #B for the EXACT SAME doctor & time simultaneously!
      const [statusA, statusB] = await test.step(
        `Staff A confirms #${slot.apptA.appointmentId} (${slot.apptA.petName}) while Staff B confirms #${slot.apptB.appointmentId} (${slot.apptB.petName}) for ${slot.vetName} at ${slot.scheduledAt}`,
        async () => {
          const btnA = staffA
            .locator(`tr[data-appointment-id="${slot.apptA.appointmentId}"]`)
            .getByRole('button', { name: 'Confirm' });
          const btnB = staffB
            .locator(`tr[data-appointment-id="${slot.apptB.appointmentId}"]`)
            .getByRole('button', { name: 'Confirm' });

          const [respA, respB] = await Promise.all([
            staffA.waitForResponse((r) =>
              r.url().endsWith(`/api/appointments/${slot.apptA.appointmentId}/confirm`),
            ),
            staffB.waitForResponse((r) =>
              r.url().endsWith(`/api/appointments/${slot.apptB.appointmentId}/confirm`),
            ),
            btnA.click(),
            btnB.click(),
          ]);

          return [respA.status(), respB.status()];
        },
      );

      // 5. Verify one staff member won (200, no error) and the other was rejected (409 with the slot-taken reason).
      const winnerId = statusA === 200 ? slot.apptA.appointmentId : slot.apptB.appointmentId;
      const loserId = statusA === 409 ? slot.apptA.appointmentId : slot.apptB.appointmentId;

      await test.step(
        `Verify 200 vs 409 slot-taken error (Staff A #${slot.apptA.appointmentId}=${statusA}, Staff B #${slot.apptB.appointmentId}=${statusB})`,
        async () => {
          expect([statusA, statusB].sort()).toEqual([200, 409]);

          const winner = statusA === 200 ? staffA : staffB;
          const loser = statusA === 409 ? staffA : staffB;

          // The winning appointment left the Pending queue with no error; the losing one stays Pending.
          await expect(winner.locator(`tr[data-appointment-id="${winnerId}"]`)).toHaveCount(0);
          await expect(winner.getByRole('alert')).toHaveCount(0);
          await expect(loser.getByRole('alert')).toContainText('already has a confirmed appointment at that time');
          await expect(loser.locator(`tr[data-appointment-id="${loserId}"]`)).toBeVisible();
        },
      );

      // 6. Staff A switches straight to Upcoming (preserving ?q=<vetName>, still inside 30s TTL):
      //    - Winning patient appears immediately (cache invalidated)
      //    - Losing patient is NOT on Upcoming (doctor is NOT double-booked)
      await test.step('Staff A switches to Upcoming: only the winning patient appears immediately (no double-booking)', async () => {
        await staffA.getByRole('button', { name: 'Upcoming' }).click();
        await expect(staffA.locator(`tr[data-appointment-id="${winnerId}"]`)).toBeVisible();
        await expect(staffA.locator(`tr[data-appointment-id="${loserId}"]`)).toHaveCount(0);
      });

      // Sanity check via API: exactly 1 confirmed appointment in this doctor's slot.
      const upcoming = await fetchPage(request, 'upcoming', 500, { q: slot.vetName });
      const confirmedInSlot = upcoming.items.filter((a) => slotKeyOf(a) === slot.slotKey);
      expect(confirmedInSlot.map((a) => a.appointmentId)).toEqual([winnerId]);
    } finally {
      await staffAContext.close();
      await staffBContext.close();
    }
  });
});
