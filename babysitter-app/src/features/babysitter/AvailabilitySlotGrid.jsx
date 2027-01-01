/**
 * Single reusable time-slot × weekday matrix shared by both Weekly Recurring
 * availability and One-Time Upcoming-Day availability.
 *
 * The caller owns the selection state (`grid`) and change handler (`onToggle`),
 * guaranteeing complete state independence between weekly and one-time scopes.
 */
export default function AvailabilitySlotGrid({
  days,
  slots,
  grid,
  onToggle,
  lockedKeys = null,
  disabled = false,
  columnSubtitle = null,
}) {
  return (
    <div style={{ overflowX: 'auto', WebkitOverflowScrolling: 'touch' }}>
      <table
        style={{
          width: '100%',
          borderCollapse: 'separate',
          borderSpacing: '4px',
          minWidth: Math.max(280, 120 + days.length * 64),
        }}
      >
        <thead>
          <tr>
            <th
              style={{
                textAlign: 'left',
                fontSize: '11px',
                fontWeight: 700,
                color: 'var(--color-text-secondary)',
                padding: '6px 8px',
                position: 'sticky',
                left: 0,
                background: 'var(--color-surface)',
                zIndex: 1,
              }}
            >
              Time Slot
            </th>
            {days.map((day) => (
              <th
                key={day.key}
                style={{
                  textAlign: 'center',
                  fontSize: '11px',
                  fontWeight: 700,
                  color: 'var(--color-text)',
                  padding: '6px 4px',
                  whiteSpace: 'nowrap',
                }}
              >
                <div>{day.label}</div>
                {columnSubtitle && (
                  <div style={{ fontSize: '9px', fontWeight: 600, color: 'var(--color-text-secondary)' }}>
                    {columnSubtitle(day.key)}
                  </div>
                )}
              </th>
            ))}
          </tr>
        </thead>
        <tbody>
          {slots.map((slot) => (
            <tr key={slot.id}>
              <td
                style={{
                  fontSize: '11px',
                  fontWeight: 600,
                  color: 'var(--color-text)',
                  padding: '6px 8px',
                  whiteSpace: 'nowrap',
                  position: 'sticky',
                  left: 0,
                  background: 'var(--color-surface)',
                  zIndex: 1,
                }}
              >
                {slot.label}
              </td>
              {days.map((day) => {
                const selected = (grid[day.key] || []).includes(slot.id);
                const locked = Boolean(lockedKeys && lockedKeys.has(`${day.key}|${slot.id}`));
                return (
                  <td key={`${day.key}-${slot.id}`} style={{ textAlign: 'center', padding: 0 }}>
                    <button
                      type="button"
                      disabled={disabled || locked}
                      aria-pressed={selected}
                      aria-label={`${day.key} ${slot.label}${locked ? ' (booked)' : ''}`}
                      onClick={() => onToggle(day.key, slot.id)}
                      style={{
                        width: '100%',
                        height: '38px',
                        borderRadius: '8px',
                        border: selected
                          ? '1.5px solid var(--color-primary)'
                          : '1px solid var(--color-border-subtle)',
                        background: locked
                          ? 'var(--color-surface-sunken)'
                          : selected
                            ? 'var(--color-primary-tint)'
                            : 'var(--color-surface-muted)',
                        color: selected ? 'var(--color-primary)' : 'var(--color-text-secondary)',
                        fontWeight: 700,
                        fontSize: '13px',
                        cursor: disabled || locked ? 'not-allowed' : 'pointer',
                      }}
                    >
                      {locked ? '🔒' : selected ? '✓' : ''}
                    </button>
                  </td>
                );
              })}
            </tr>
          ))}
        </tbody>
      </table>
    </div>
  );
}
