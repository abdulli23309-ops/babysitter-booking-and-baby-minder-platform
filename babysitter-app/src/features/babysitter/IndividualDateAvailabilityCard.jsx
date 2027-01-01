import { useEffect, useMemo, useState } from 'react';
import { API } from '../../services/api';
import { useToast } from '../../components/ui/ToastContext';
import AvailabilitySlotGrid from './AvailabilitySlotGrid';

const WEEKDAYS = [
  { key: 'Monday', label: 'Mon' },
  { key: 'Tuesday', label: 'Tue' },
  { key: 'Wednesday', label: 'Wed' },
  { key: 'Thursday', label: 'Thu' },
  { key: 'Friday', label: 'Fri' },
  { key: 'Saturday', label: 'Sat' },
  { key: 'Sunday', label: 'Sun' },
];

const SHARED_SLOTS = [
  { id: 1, start: '08:00', end: '10:00', label: '08:00 AM – 10:00 AM' },
  { id: 2, start: '11:00', end: '13:00', label: '11:00 AM – 01:00 PM' },
  { id: 3, start: '14:00', end: '16:00', label: '02:00 PM – 04:00 PM' },
  { id: 4, start: '17:00', end: '19:00', label: '05:00 PM – 07:00 PM' },
  { id: 5, start: '20:00', end: '22:00', label: '08:00 PM – 10:00 PM' },
  { id: 8, start: '23:00', end: '23:59', label: '11:00 PM – 11:59 PM' },
];

const DAY_INDEX = { Sunday: 0, Monday: 1, Tuesday: 2, Wednesday: 3, Thursday: 4, Friday: 5, Saturday: 6 };

const resolveUpcomingLocalIso = (weekdayName) => {
  const now = new Date();
  const target = DAY_INDEX[weekdayName];
  const delta = (target - now.getDay() + 7) % 7;
  const d = new Date(now.getFullYear(), now.getMonth(), now.getDate() + delta);
  return `${d.getFullYear()}-${String(d.getMonth() + 1).padStart(2, '0')}-${String(d.getDate()).padStart(2, '0')}`;
};

const getTodayIso = () => {
  const d = new Date();
  return `${d.getFullYear()}-${String(d.getMonth() + 1).padStart(2, '0')}-${String(d.getDate()).padStart(2, '0')}`;
};

const computeWindowLabel = (items) => {
  if (!items || items.length === 0) return null;
  const starts = items.map((x) => x.StartTime ?? x.startTime ?? x.start ?? '').filter(Boolean).sort();
  const ends = items.map((x) => x.EndTime ?? x.endTime ?? x.end ?? '').filter(Boolean).sort();
  if (starts.length === 0 || ends.length === 0) return null;
  return `${starts[0]}–${ends[ends.length - 1]}`;
};

/**
 * One-Time Upcoming Day Availability panel.
 * Reuses the shared <AvailabilitySlotGrid /> component while maintaining its OWN
 * completely independent `oneTimeGrid` state — never reads or mutates weeklyGrid.
 */
export default function IndividualDateAvailabilityCard({
  sitterId,
  defaultCity = '',
  defaultLat = null,
  defaultLng = null,
  defaultRadiusKm = 3,
  defaultHourlyRate = '',
}) {
  const toast = useToast();
  const [intervals, setIntervals] = useState([]);
  const [loading, setLoading] = useState(Boolean(sitterId));
  const [saving, setSaving] = useState(false);
  const [error, setError] = useState('');
  const [success, setSuccess] = useState('');

  // Independent one-time selection state (completely separate from weeklyGrid).
  const [selectedDays, setSelectedDays] = useState([]);
  const [oneTimeGrid, setOneTimeGrid] = useState({});

  const todayIso = useMemo(() => getTodayIso(), []);

  useEffect(() => {
    let cancelled = false;
    if (!sitterId) return undefined;

    async function load() {
      try {
        const res = await API.getCustomDateIntervals();
        if (!cancelled) {
          setIntervals(Array.isArray(res?.intervals) ? res.intervals : []);
        }
      } catch (err) {
        if (!cancelled) {
          setError(err?.message || 'Could not load upcoming one-time availability.');
        }
      } finally {
        if (!cancelled) setLoading(false);
      }
    }

    load();
    return () => { cancelled = true; };
  }, [sitterId]);

  const toggleDay = (dayKey) => {
    setError('');
    setSuccess('');
    setSelectedDays((prev) =>
      prev.includes(dayKey) ? prev.filter((d) => d !== dayKey) : [...prev, dayKey]
    );
  };

  const toggleOneTimeSlot = (dayKey, slotId) => {
    setError('');
    setSuccess('');
    setOneTimeGrid((prev) => {
      const current = prev[dayKey] || [];
      const next = current.includes(slotId)
        ? current.filter((id) => id !== slotId)
        : [...current, slotId].sort((a, b) => a - b);
      return { ...prev, [dayKey]: next };
    });
  };

  const visibleDays = useMemo(
    () => WEEKDAYS.filter((d) => selectedDays.includes(d.key)),
    [selectedDays]
  );

  const summary = useMemo(
    () =>
      visibleDays.map((d) => {
        const chosen = (oneTimeGrid[d.key] || [])
          .map((id) => SHARED_SLOTS.find((s) => s.id === id))
          .filter(Boolean);
        return {
          day: d.key,
          date: resolveUpcomingLocalIso(d.key),
          slots: chosen,
          window: computeWindowLabel(chosen),
        };
      }),
    [visibleDays, oneTimeGrid]
  );

  const handleSaveOneTime = async () => {
    setError('');
    setSuccess('');

    if (selectedDays.length === 0) {
      setError('Check at least one upcoming day (e.g. Saturday or Sunday).');
      return;
    }

    const toSave = [];
    for (const s of summary) {
      if (s.slots.length === 0) {
        setError(`Select at least one time slot for ${s.day} (${s.date}).`);
        return;
      }
      for (const slot of s.slots) {
        toSave.push({ weekday: s.day, date: s.date, start: slot.start, end: slot.end });
      }
    }

    const parsedRate = defaultHourlyRate !== '' && !Number.isNaN(Number(defaultHourlyRate))
      ? Number(defaultHourlyRate)
      : null;

    setSaving(true);
    let savedCount = 0;
    const failures = [];

    for (const item of toSave) {
      try {
        await API.saveUpcomingDayAvailability({
          Weekday: item.weekday,
          StartTime: item.start,
          EndTime: item.end,
          City: (defaultCity || '').trim() || null,
          Latitude: defaultLat ?? null,
          Longitude: defaultLng ?? null,
          RadiusKm: defaultRadiusKm ?? 3,
          HourlyRate: parsedRate,
        });
        savedCount += 1;
      } catch (err) {
        failures.push(`${item.weekday} (${item.start}–${item.end}): ${err?.message || 'Failed'}`);
      }
    }

    try {
      const refreshed = await API.getCustomDateIntervals();
      setIntervals(Array.isArray(refreshed?.intervals) ? refreshed.intervals : []);
    } catch {
      // keep existing list
    }

    setSaving(false);

    if (failures.length === 0) {
      setSelectedDays([]);
      setOneTimeGrid({});
      const msg = `Saved ${savedCount} one-time upcoming slot(s). Your weekly schedule was not changed.`;
      setSuccess(msg);
      toast?.success?.(msg);
    } else {
      const msg = `Saved ${savedCount}; ${failures.length} failed: ${failures.join(' | ')}`;
      setError(msg);
      toast?.warning?.(`Saved ${savedCount}; ${failures.length} failed.`);
    }
  };

  const handleDeleteInterval = async (intervalId) => {
    setError('');
    setSuccess('');
    try {
      await API.deleteCustomDateInterval(intervalId);
      setIntervals((prev) => prev.filter((item) => (item.IntervalId ?? item.intervalId) !== intervalId));
      setSuccess('One-time availability removed.');
      toast?.success?.('One-time availability removed.');
    } catch (err) {
      const msg = err?.message || 'Could not remove one-time availability.';
      setError(msg);
      toast?.error?.(msg);
    }
  };

  const { upcoming, expired } = useMemo(() => {
    const upMap = {};
    const expMap = {};
    for (const item of intervals) {
      const date = item.AvailableDate ?? item.availableDate;
      if (!date) continue;
      const target = date >= todayIso ? upMap : expMap;
      if (!target[date]) target[date] = [];
      target[date].push(item);
    }
    return {
      upcoming: Object.keys(upMap).sort().map((date) => ({ date, items: upMap[date] })),
      expired: Object.keys(expMap).sort().reverse().map((date) => ({ date, items: expMap[date] })),
    };
  }, [intervals, todayIso]);

  return (
    <section
      aria-labelledby="one-time-upcoming-heading"
      data-testid="individual-dates-section"
      style={{
        margin: '16px 0 20px',
        padding: '16px',
        borderRadius: '16px',
        background: 'var(--color-surface)',
        border: '1px solid var(--color-border-subtle)',
        boxShadow: '0 4px 16px rgb(var(--shadow-ink-rgb) / 0.05)',
      }}
    >
      <h2 id="one-time-upcoming-heading" style={{ margin: '0 0 4px', fontSize: '15px', fontWeight: 700, color: 'var(--color-text)' }}>
        One-Time Availability (Independent)
      </h2>
      <p style={{ margin: '0 0 12px', fontSize: '12px', color: 'var(--color-text-secondary)', lineHeight: 1.45 }}>
        One-time availability applies only to the next selected weekday. It expires after that date and does not change your weekly schedule.
      </p>

      {/* Weekday checkboxes with resolved upcoming calendar date */}
      <div style={{ display: 'flex', flexWrap: 'wrap', gap: '6px', marginBottom: '12px' }}>
        {WEEKDAYS.map((d) => {
          const active = selectedDays.includes(d.key);
          const resolved = resolveUpcomingLocalIso(d.key);
          return (
            <button
              key={d.key}
              type="button"
              onClick={() => toggleDay(d.key)}
              disabled={saving}
              style={{
                padding: '6px 10px',
                borderRadius: '999px',
                border: active ? '1.5px solid var(--color-primary)' : '1px solid var(--color-border-subtle)',
                background: active ? 'var(--color-primary-tint)' : 'var(--color-surface-muted)',
                color: active ? 'var(--color-primary)' : 'var(--color-text)',
                fontSize: '11px',
                fontWeight: active ? 700 : 600,
                cursor: 'pointer',
              }}
            >
              {d.key} — {resolved}
            </button>
          );
        })}
      </div>

      {/* Shared reusable grid backed by INDEPENDENT oneTimeGrid state */}
      {visibleDays.length > 0 && (
        <div style={{ marginBottom: '12px' }}>
          <AvailabilitySlotGrid
            days={visibleDays}
            slots={SHARED_SLOTS}
            grid={oneTimeGrid}
            onToggle={toggleOneTimeSlot}
            disabled={saving}
            columnSubtitle={(dayKey) => resolveUpcomingLocalIso(dayKey)}
          />

          {/* Pre-save summary showing exact dates & effective working windows */}
          <div
            style={{
              marginTop: '10px',
              padding: '10px 12px',
              borderRadius: '10px',
              background: 'var(--color-surface-muted)',
              border: '1px solid var(--color-border-subtle)',
              fontSize: '12px',
            }}
          >
            <div style={{ fontWeight: 700, marginBottom: '4px', color: 'var(--color-text)' }}>
              Pending One-Time Summary (gaps between selected slots are bookable):
            </div>
            {summary.map((s) => (
              <div key={s.day} style={{ color: 'var(--color-text-secondary)', marginTop: '2px' }}>
                <strong>{s.day} ({s.date}):</strong>{' '}
                {s.window ? `Working window ${s.window} (${s.slots.length} slot${s.slots.length === 1 ? '' : 's'})` : 'No slots selected'}
              </div>
            ))}
          </div>
        </div>
      )}

      {error && <div role="alert" style={{ fontSize: '12px', fontWeight: 600, color: '#b91c1c', marginBottom: '8px' }}>{error}</div>}
      {success && <div role="status" style={{ fontSize: '12px', fontWeight: 600, color: '#15803d', marginBottom: '8px' }}>{success}</div>}

      <button
        type="button"
        onClick={handleSaveOneTime}
        disabled={saving || !sitterId || selectedDays.length === 0}
        data-testid="save-custom-date-btn"
        style={{
          width: '100%',
          padding: '11px 16px',
          borderRadius: '999px',
          border: '1px solid var(--color-primary)',
          background: 'var(--color-surface)',
          color: 'var(--color-primary)',
          fontSize: '14px',
          fontWeight: 700,
          cursor: saving || selectedDays.length === 0 ? 'not-allowed' : 'pointer',
          opacity: saving || selectedDays.length === 0 ? 0.65 : 1,
        }}
      >
        {saving ? 'Saving One-Time Availability...' : 'Save One-Time Availability'}
      </button>

      {/* Upcoming list */}
      <div style={{ marginTop: '14px' }}>
        <div style={{ fontSize: '12px', fontWeight: 700, color: 'var(--color-text-secondary)', marginBottom: '6px' }}>
          Saved Upcoming One-Time Availability
        </div>
        {loading ? (
          <div style={{ fontSize: '12px', color: 'var(--color-text-secondary)' }}>Loading...</div>
        ) : upcoming.length === 0 ? (
          <div style={{ fontSize: '12px', color: 'var(--color-text-secondary)' }}>No upcoming one-time days configured.</div>
        ) : (
          <div style={{ display: 'flex', flexDirection: 'column', gap: '8px' }}>
            {upcoming.map(({ date, items }) => (
              <div key={date} style={{ padding: '10px', borderRadius: '12px', background: 'var(--color-surface-muted)', border: '1px solid var(--color-border-subtle)' }}>
                <div style={{ fontSize: '12px', fontWeight: 700, color: 'var(--color-text)', marginBottom: '4px' }}>
                  {date} · Working window: {computeWindowLabel(items)}
                </div>
                {items.map((item) => {
                  const id = item.IntervalId ?? item.intervalId;
                  return (
                    <div key={id} style={{ display: 'flex', justifyContent: 'space-between', alignItems: 'center', fontSize: '12px', marginTop: '4px' }}>
                      <span>{item.StartTime ?? item.startTime}–{item.EndTime ?? item.endTime}</span>
                      <button
                        type="button"
                        onClick={() => handleDeleteInterval(id)}
                        style={{ padding: '3px 10px', borderRadius: '8px', border: '1px solid #fecaca', background: '#fef2f2', color: '#b91c1c', fontSize: '11px', fontWeight: 700, cursor: 'pointer' }}
                      >
                        Remove
                      </button>
                    </div>
                  );
                })}
              </div>
            ))}
          </div>
        )}
      </div>

      {/* Expired history (read-only) */}
      {expired.length > 0 && (
        <div style={{ marginTop: '12px', opacity: 0.7 }}>
          <div style={{ fontSize: '11px', fontWeight: 700, color: 'var(--color-text-secondary)', marginBottom: '4px' }}>
            Expired One-Time History
          </div>
          {expired.map(({ date, items }) => (
            <div key={date} style={{ fontSize: '11px', color: 'var(--color-text-secondary)' }}>
              {date} · {computeWindowLabel(items)} (expired)
            </div>
          ))}
        </div>
      )}
    </section>
  );
}
