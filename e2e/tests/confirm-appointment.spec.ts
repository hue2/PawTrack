import { test, expect, type APIRequestContext } from '@playwright/test';

interface AppointmentRow {
  appointmentId: number;
  scheduledAt: string;
  requestedAt: string;
  ownerName: string;
  petName: string;
}

interface PagedResult<T> {
  items: T[];
  page: number;
  pageSize: number;
  totalCount: number;
  totalPages: number;
}

const uiURL = 'http://localhost:5173';

async function fetchPage(
  request: APIRequestContext,
  status: 'upcoming' | 'pending',
  pageSize = 500,
): Promise<PagedResult<AppointmentRow>> {
  const res = await request.get(`/api/appointments?status=${status}&page=1&pageSize=${pageSize}`);
  expect(res.ok(), `GET /api/appointments?status=${status} should succeed`).toBeTruthy();
  return (await res.json()) as PagedResult<AppointmentRow>;
}

test.describe('Session 2: Confirm pending appointments safely + cache invalidation', () => {
  test('10 concurrent confirms: 1x 200, 9x 409, 0x 500, and immediate Upcoming visibility', async ({
    request,
    baseURL,
  }) => {
    const pageSize = 500;
    const apiBase = baseURL ?? 'http://localhost:5064';

    // 1. Warm the 30-second Redis-cached Upcoming list (page 1).
    const beforeUpcoming = await test.step('Warm 30s Redis Upcoming cache', async () => {
      const data = await fetchPage(request, 'upcoming', pageSize);
      expect(data.items.length).toBeGreaterThan(0);
      return data;
    });

    // 2. Pick a pending appointment whose scheduledAt fits on page 1 of Upcoming.
    const target = await test.step('Pick soonest pending appointment', async () => {
      const pending = await fetchPage(request, 'pending', 100);
      expect(pending.items.length).toBeGreaterThan(0);
      const lastUpcomingAt = beforeUpcoming.items[beforeUpcoming.items.length - 1].scheduledAt;
      const candidate =
        pending.items.find((a) => a.scheduledAt <= lastUpcomingAt) ?? pending.items[0];
      expect(
        beforeUpcoming.items.some((a) => a.appointmentId === candidate.appointmentId),
        'Pending appointment must not be in Upcoming yet',
      ).toBe(false);
      return candidate;
    });

    // 3. Fire 10 truly parallel confirm requests (native fetch avoids Playwright APIRequestContext IPC serialization).
    const statuses = await test.step(`Fire 10 concurrent confirms for #${target.appointmentId}`, async () => {
      const responses = await Promise.all(
        Array.from({ length: 10 }, () =>
          fetch(`${apiBase}/api/appointments/${target.appointmentId}/confirm`, { method: 'POST' }),
        ),
      );
      return responses.map((r) => r.status);
    });

    const count200 = statuses.filter((s) => s === 200).length;
    const count409 = statuses.filter((s) => s === 409).length;
    const count500 = statuses.filter((s) => s >= 500).length;

    await test.step(`Assert concurrency bar (200=${count200}, 409=${count409}, 500=${count500})`, async () => {
      expect(count200, `Expected exactly 1 winner, got statuses: ${statuses.join(', ')}`).toBe(1);
      expect(count409, `Expected 9 conflicts, got statuses: ${statuses.join(', ')}`).toBe(9);
      expect(count500, `Expected 0 server errors, got statuses: ${statuses.join(', ')}`).toBe(0);
    });

    // 4. Immediately query Upcoming (well inside the 30s TTL) and confirm cache invalidation worked.
    await test.step('Verify appointment appears immediately on Upcoming (cache invalidated)', async () => {
      const afterUpcoming = await fetchPage(request, 'upcoming', pageSize);
      const found = afterUpcoming.items.some((a) => a.appointmentId === target.appointmentId);
      expect(
        found,
        `Appointment #${target.appointmentId} should appear immediately on Upcoming without waiting 30s`,
      ).toBe(true);
    });
  });

  test('Two staff browsers click Confirm simultaneously: 1 succeeds, 1 sees 409 notice, Upcoming updates immediately', async ({
    browser,
    request,
  }) => {
    // Open two independent browser contexts representing two clinic staff members.
    const staffAContext = await browser.newContext({ baseURL: uiURL, viewport: { width: 1280, height: 800 } });
    const staffBContext = await browser.newContext({ baseURL: uiURL, viewport: { width: 1280, height: 800 } });
    const staffA = await staffAContext.newPage();
    const staffB = await staffBContext.newPage();

    try {
      // 1. Staff A visits Upcoming first to warm the 30-second Redis cache (appointments:Confirmed:1:500).
      await test.step('Staff A warms the 30s Redis Upcoming cache in browser', async () => {
        await staffA.goto('/appointments');
        await expect(staffA.locator('tbody tr').first()).toBeVisible();
      });

      // 2. Both staff members open the uncached Pending queue.
      await test.step('Both staff open the Pending queue', async () => {
        await Promise.all([
          staffA.goto('/appointments?status=pending'),
          staffB.goto('/appointments?status=pending'),
        ]);
        await expect(staffA.locator('tbody tr').first()).toBeVisible();
        await expect(staffB.locator('tbody tr').first()).toBeVisible();
      });

      // 3. Identify the same first pending appointment row in both browsers.
      const targetId = await test.step('Locate the same pending appointment in both tabs', async () => {
        const idAttr = await staffA.locator('tbody tr').first().getAttribute('data-appointment-id');
        expect(idAttr).toBeTruthy();
        const id = Number(idAttr);
        await expect(staffB.locator(`tr[data-appointment-id="${id}"]`)).toBeVisible();
        return id;
      });

      // 4. Both staff click Confirm on the same row simultaneously.
      const [statusA, statusB] = await test.step(
        `Staff A and Staff B click Confirm simultaneously on #${targetId}`,
        async () => {
          const btnA = staffA
            .locator(`tr[data-appointment-id="${targetId}"]`)
            .getByRole('button', { name: 'Confirm' });
          const btnB = staffB
            .locator(`tr[data-appointment-id="${targetId}"]`)
            .getByRole('button', { name: 'Confirm' });

          const [respA, respB] = await Promise.all([
            staffA.waitForResponse((r) => r.url().endsWith(`/api/appointments/${targetId}/confirm`)),
            staffB.waitForResponse((r) => r.url().endsWith(`/api/appointments/${targetId}/confirm`)),
            btnA.click(),
            btnB.click(),
          ]);

          return [respA.status(), respB.status()];
        },
      );

      // 5. Verify one got 200 (green success notice) and the other got 409 (amber conflict notice).
      await test.step(`Verify 200 vs 409 banners (Staff A=${statusA}, Staff B=${statusB})`, async () => {
        expect([statusA, statusB].sort()).toEqual([200, 409]);

        const winner = statusA === 200 ? staffA : staffB;
        const loser = statusA === 409 ? staffA : staffB;

        await expect(winner.locator('.alert-success')).toContainText('Confirmed appointment');
        await expect(loser.locator('.alert-warning')).toContainText(
          'already confirmed by someone else',
        );

        // Both pages auto-refreshed and no longer show the confirmed row in Pending.
        await expect(staffA.locator(`tr[data-appointment-id="${targetId}"]`)).toHaveCount(0);
        await expect(staffB.locator(`tr[data-appointment-id="${targetId}"]`)).toHaveCount(0);
      });

      // 6. Staff A switches straight to Upcoming (still inside the 30s TTL) and sees the appointment immediately.
      await test.step('Staff A switches to Upcoming and sees the confirmed appointment immediately', async () => {
        await staffA.getByRole('button', { name: 'Upcoming' }).click();
        await expect(staffA.locator(`tr[data-appointment-id="${targetId}"]`)).toBeVisible();
      });

      // Sanity check via API as well.
      const upcoming = await fetchPage(request, 'upcoming', 500);
      expect(upcoming.items.some((a) => a.appointmentId === targetId)).toBe(true);
    } finally {
      await staffAContext.close();
      await staffBContext.close();
    }
  });
});
