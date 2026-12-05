import { useState } from 'react';
import { useApi, type AppointmentRow, type PagedResult } from '../api';
import LoadState from '../components/LoadState';
import Pager from '../components/Pager';
import SearchInput from '../components/SearchInput';
import { PAGE_SIZE, formatDate, formatDateTime, formatNumber } from '../format';
import { usePageFilters } from '../searchParams';

const TABS = [
  { status: '', label: 'Upcoming', description: 'Confirmed appointments, soonest first.' },
  { status: 'pending', label: 'Pending', description: 'Requested appointments awaiting confirmation, soonest first.' },
];

type Notice = { kind: 'success' | 'warning' | 'danger'; text: string };

export default function AppointmentsPage() {
  const { page, filters, setPage, setFilter } = usePageFilters(['status', 'q'] as const);
  const [refreshKey, setRefreshKey] = useState(0);
  const [confirmingId, setConfirmingId] = useState<number | null>(null);
  const [notice, setNotice] = useState<Notice | null>(null);
  const isPending = filters.status === 'pending';
  const tab = TABS.find((t) => t.status === filters.status) ?? TABS[0];
  const state = useApi<PagedResult<AppointmentRow>>(
    '/api/appointments',
    { page, pageSize: PAGE_SIZE, ...filters },
    refreshKey,
  );

  async function handleConfirm(appointment: AppointmentRow) {
    setConfirmingId(appointment.appointmentId);
    setNotice(null);
    try {
      const res = await fetch(`/api/appointments/${appointment.appointmentId}/confirm`, { method: 'POST' });
      if (res.ok) {
        setNotice({ kind: 'success', text: `Confirmed appointment for ${appointment.petName} (${appointment.ownerName}).` });
        setRefreshKey((k) => k + 1);
      } else if (res.status === 409) {
        // Show the server's reason (slot taken vs. already confirmed); the appointment stays Pending to be rescheduled.
        const body = (await res.json().catch(() => null)) as { error?: string } | null;
        setNotice({ kind: 'warning', text: `${body?.error ?? 'Appointment could not be confirmed.'} Refreshing the pending list.` });
        setRefreshKey((k) => k + 1);
      } else {
        setNotice({ kind: 'danger', text: `Confirm failed with status ${res.status}` });
      }
    } finally {
      setConfirmingId(null);
    }
  }

  return (
    <>
      <h1 className="h3">Appointments</h1>

      <ul className="nav nav-tabs mb-3">
        {TABS.map((t) => (
          <li key={t.label} className="nav-item">
            <button
              type="button"
              className={`nav-link ${t === tab ? 'active' : ''}`}
              aria-current={t === tab ? 'page' : undefined}
              onClick={() => {
                setNotice(null);
                setFilter('status', t.status);
              }}
            >
              {t.label}
            </button>
          </li>
        ))}
      </ul>

      <div className="row g-2 mb-3">
        <SearchInput
          label="Search appointments"
          placeholder="Search ID, owner, pet, vet, clinic or reason"
          value={filters.q}
          onChange={(v) => setFilter('q', v)}
        />
      </div>

      {notice && (
        <div className={`alert alert-${notice.kind} alert-dismissible`} role="status">
          {notice.text}
          <button type="button" className="btn-close" aria-label="Close" onClick={() => setNotice(null)} />
        </div>
      )}

      <p className="text-muted">
        {tab.description}
        {state.status === 'success' && (
          <> {formatNumber(state.data.totalCount)} appointments &middot; page {state.data.page} of {Math.max(state.data.totalPages, 1)}</>
        )}
      </p>

      <LoadState state={state} />
      {state.status === 'success' && (
        <>
          <Pager page={state.data.page} totalPages={state.data.totalPages} onChange={setPage} />
          <div className="table-responsive">
            <table className="table table-sm table-striped align-middle">
              <thead>
                <tr>
                  <th className="text-end">ID</th><th>Date &amp; time</th><th>Owner</th><th>City</th><th>Pet</th><th>Species / breed</th>
                  <th>Vet</th><th>Clinic</th><th>Reason</th>
                  {isPending && <th>Requested</th>}
                  {isPending && <th className="text-end">Action</th>}
                </tr>
              </thead>
              <tbody>
                {state.data.items.map((a) => (
                  <tr key={a.appointmentId} data-appointment-id={a.appointmentId}>
                    <td className="text-end text-muted">{a.appointmentId}</td>
                    <td className="text-nowrap">{formatDateTime(a.scheduledAt)}</td>
                    <td>{a.ownerName}<br /><small className="text-muted">{a.ownerEmail}</small></td>
                    <td>{a.city}</td>
                    <td>{a.petName}</td>
                    <td>{a.species}<br /><small className="text-muted">{a.breed}</small></td>
                    <td>{a.vetName}</td>
                    <td>{a.clinic}</td>
                    <td>{a.reason}</td>
                    {isPending && <td>{formatDate(a.requestedAt)}</td>}
                    {isPending && (
                      <td className="text-end text-nowrap">
                        <button
                          type="button"
                          className="btn btn-sm btn-success"
                          disabled={confirmingId !== null}
                          onClick={() => handleConfirm(a)}
                        >
                          {confirmingId === a.appointmentId ? 'Confirming…' : 'Confirm'}
                        </button>
                      </td>
                    )}
                  </tr>
                ))}
              </tbody>
            </table>
          </div>
          {state.data.items.length === 0 && (
            <p className="text-muted">{filters.q ? <>No appointments match &ldquo;{filters.q}&rdquo;.</> : 'No appointments.'}</p>
          )}
          <Pager page={state.data.page} totalPages={state.data.totalPages} onChange={setPage} />
        </>
      )}
    </>
  );
}
