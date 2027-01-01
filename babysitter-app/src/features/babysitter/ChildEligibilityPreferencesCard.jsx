import { useEffect, useState } from 'react';
import { API } from '../../services/api';
import { useToast } from '../../components/ui/ToastContext';

/**
 * Phase 5A — Child eligibility preferences relocated from babysitter registration
 * to Set Availability. Reuses the existing GET /api/matching/babysitter/{sitterId}
 * and PUT /api/babysitter/update/{sitterId} endpoints (no new backend schema/API).
 */
export default function ChildEligibilityPreferencesCard({ sitterId }) {
  const toast = useToast();
  const [loading, setLoading] = useState(Boolean(sitterId));
  const [saving, setSaving] = useState(false);
  const [error, setError] = useState('');
  const [success, setSuccess] = useState('');

  const [minAge, setMinAge] = useState('');
  const [maxAge, setMaxAge] = useState('');
  const [gender, setGender] = useState('Any');
  const [acceptsMultipleChildren, setAcceptsMultipleChildren] = useState(false);
  const [maxChildren, setMaxChildren] = useState('2');

  useEffect(() => {
    let cancelled = false;
    if (!sitterId) {
      return undefined;
    }

    async function load() {
      try {
        const data = await API.getSitterProfile(sitterId);
        if (cancelled || !data) return;
        setMinAge(data.PreferredChildMinAgeYears != null ? String(data.PreferredChildMinAgeYears) : '');
        setMaxAge(data.PreferredChildMaxAgeYears != null ? String(data.PreferredChildMaxAgeYears) : '');
        setGender(data.PreferredChildGender || 'Any');
        const accepts = Boolean(data.AcceptsMultipleChildren);
        setAcceptsMultipleChildren(accepts);
        setMaxChildren(accepts && data.MaxChildrenPerBooking != null ? String(data.MaxChildrenPerBooking) : '2');
      } catch (err) {
        if (!cancelled) {
          setError(err?.message || 'Could not load saved child preferences.');
        }
      } finally {
        if (!cancelled) setLoading(false);
      }
    }

    load();
    return () => { cancelled = true; };
  }, [sitterId]);

  const handleSave = async () => {
    setError('');
    setSuccess('');

    const parsedMin = minAge.trim() !== '' ? Number(minAge) : null;
    const parsedMax = maxAge.trim() !== '' ? Number(maxAge) : null;

    if (parsedMin !== null && (!Number.isInteger(parsedMin) || parsedMin < 0 || parsedMin > 18)) {
      setError('Minimum child age must be a whole number between 0 and 18.');
      return;
    }
    if (parsedMax !== null && (!Number.isInteger(parsedMax) || parsedMax < 0 || parsedMax > 18)) {
      setError('Maximum child age must be a whole number between 0 and 18.');
      return;
    }
    if (parsedMin !== null && parsedMax !== null && parsedMax < parsedMin) {
      setError('Maximum child age cannot be lower than minimum child age.');
      return;
    }

    let parsedMaxChildren = null;
    if (acceptsMultipleChildren) {
      parsedMaxChildren = maxChildren.trim() !== '' ? Number(maxChildren) : NaN;
      if (!Number.isInteger(parsedMaxChildren) || parsedMaxChildren < 2 || parsedMaxChildren > 20) {
        setError('Maximum child capacity must be a whole number between 2 and 20.');
        return;
      }
    }

    setSaving(true);
    try {
      const payload = {
        PreferredChildMinAgeYears: parsedMin,
        PreferredChildMaxAgeYears: parsedMax,
        ClearChildMinAge: parsedMin === null,
        ClearChildMaxAge: parsedMax === null,
        PreferredChildGender: gender || 'Any',
        AcceptsMultipleChildren: acceptsMultipleChildren,
        MaxChildrenPerBooking: acceptsMultipleChildren ? parsedMaxChildren : null,
      };
      if (payload.PreferredChildMinAgeYears === null) delete payload.PreferredChildMinAgeYears;
      if (payload.PreferredChildMaxAgeYears === null) delete payload.PreferredChildMaxAgeYears;

      await API.updateSitterProfile(sitterId, payload);

      // Refresh UI from the saved server response to confirm persistence.
      const refreshed = await API.getSitterProfile(sitterId);
      if (refreshed) {
        setMinAge(refreshed.PreferredChildMinAgeYears != null ? String(refreshed.PreferredChildMinAgeYears) : '');
        setMaxAge(refreshed.PreferredChildMaxAgeYears != null ? String(refreshed.PreferredChildMaxAgeYears) : '');
        setGender(refreshed.PreferredChildGender || 'Any');
        const accepts = Boolean(refreshed.AcceptsMultipleChildren);
        setAcceptsMultipleChildren(accepts);
        setMaxChildren(accepts && refreshed.MaxChildrenPerBooking != null ? String(refreshed.MaxChildrenPerBooking) : '2');
      }

      setSuccess('Child preferences saved.');
      toast?.success?.('Child preferences saved.');
    } catch (err) {
      const msg = err?.message || 'Could not save child preferences.';
      setError(msg);
      toast?.error?.(msg);
    } finally {
      setSaving(false);
    }
  };

  return (
    <section
      aria-labelledby="child-preferences-heading"
      data-testid="child-preferences-section"
      style={{
        margin: '16px 0 20px',
        padding: '16px',
        borderRadius: '16px',
        background: 'var(--color-surface)',
        border: '1px solid var(--color-border-subtle)',
        boxShadow: '0 4px 16px rgb(var(--shadow-ink-rgb) / 0.05)',
      }}
    >
      <h2
        id="child-preferences-heading"
        style={{
          margin: '0 0 4px',
          fontSize: '15px',
          fontWeight: 700,
          color: 'var(--color-text)',
        }}
      >
        Children I Am Willing to Care For
      </h2>
      <p
        style={{
          margin: '0 0 14px',
          fontSize: '12px',
          color: 'var(--color-text-secondary)',
          lineHeight: 1.45,
        }}
      >
        Leave fields blank (or choose Any) if you have no preference. These preferences are saved independently from your schedule.
      </p>

      {loading ? (
        <div style={{ fontSize: '13px', color: 'var(--color-text-secondary)' }}>
          Loading saved preferences...
        </div>
      ) : (
        <div style={{ display: 'flex', flexDirection: 'column', gap: '12px' }}>
          <div style={{ display: 'grid', gridTemplateColumns: 'repeat(auto-fit, minmax(140px, 1fr))', gap: '10px' }}>
            <div style={{ display: 'flex', flexDirection: 'column', gap: '6px' }}>
              <label
                htmlFor="pref-min-child-age"
                style={{ fontSize: '12px', fontWeight: 600, color: 'var(--color-text)' }}
              >
                Minimum Child Age (Years)
              </label>
              <input
                id="pref-min-child-age"
                type="number"
                min="0"
                max="18"
                step="1"
                placeholder="e.g. 0"
                value={minAge}
                onChange={(e) => { setMinAge(e.target.value); setError(''); setSuccess(''); }}
                disabled={saving}
                style={{
                  width: '100%',
                  boxSizing: 'border-box',
                  padding: '10px 12px',
                  borderRadius: '10px',
                  border: '1px solid var(--color-border-strong)',
                  background: 'var(--color-surface)',
                  color: 'var(--color-text)',
                  fontSize: '14px',
                }}
              />
            </div>

            <div style={{ display: 'flex', flexDirection: 'column', gap: '6px' }}>
              <label
                htmlFor="pref-max-child-age"
                style={{ fontSize: '12px', fontWeight: 600, color: 'var(--color-text)' }}
              >
                Maximum Child Age (Years)
              </label>
              <input
                id="pref-max-child-age"
                type="number"
                min="0"
                max="18"
                step="1"
                placeholder="e.g. 12"
                value={maxAge}
                onChange={(e) => { setMaxAge(e.target.value); setError(''); setSuccess(''); }}
                disabled={saving}
                style={{
                  width: '100%',
                  boxSizing: 'border-box',
                  padding: '10px 12px',
                  borderRadius: '10px',
                  border: '1px solid var(--color-border-strong)',
                  background: 'var(--color-surface)',
                  color: 'var(--color-text)',
                  fontSize: '14px',
                }}
              />
            </div>
          </div>

          <div style={{ display: 'flex', flexDirection: 'column', gap: '6px' }}>
            <label
              htmlFor="pref-child-gender"
              style={{ fontSize: '12px', fontWeight: 600, color: 'var(--color-text)' }}
            >
              Preferred Child Gender
            </label>
            <select
              id="pref-child-gender"
              value={gender}
              onChange={(e) => { setGender(e.target.value); setError(''); setSuccess(''); }}
              disabled={saving}
              style={{
                width: '100%',
                boxSizing: 'border-box',
                padding: '10px 12px',
                borderRadius: '10px',
                border: '1px solid var(--color-border-strong)',
                background: 'var(--color-surface)',
                color: 'var(--color-text)',
                fontSize: '14px',
              }}
            >
              <option value="Any">Any (No preference)</option>
              <option value="Male">Male</option>
              <option value="Female">Female</option>
            </select>
          </div>

          <div
            style={{
              display: 'flex',
              flexDirection: 'column',
              gap: '8px',
              paddingTop: '10px',
              borderTop: '1px solid var(--color-border-subtle)',
            }}
          >
            <span style={{ fontSize: '12px', fontWeight: 600, color: 'var(--color-text)' }}>
              Can you accommodate more than one child in the same booking?
            </span>
            <div role="radiogroup" aria-label="Accept multiple children" style={{ display: 'flex', gap: '8px' }}>
              <button
                type="button"
                role="radio"
                aria-checked={acceptsMultipleChildren}
                disabled={saving}
                data-testid="multi-child-yes"
                onClick={() => { setAcceptsMultipleChildren(true); setError(''); setSuccess(''); }}
                style={{
                  flex: 1,
                  padding: '9px 12px',
                  borderRadius: '10px',
                  border: acceptsMultipleChildren ? '1.5px solid var(--color-primary)' : '1px solid var(--color-border-strong)',
                  background: acceptsMultipleChildren ? 'var(--color-primary-soft)' : 'var(--color-surface)',
                  color: acceptsMultipleChildren ? 'var(--color-primary)' : 'var(--color-text)',
                  fontSize: '13px',
                  fontWeight: 700,
                  cursor: saving ? 'not-allowed' : 'pointer',
                }}
              >
                Yes
              </button>
              <button
                type="button"
                role="radio"
                aria-checked={!acceptsMultipleChildren}
                disabled={saving}
                data-testid="multi-child-no"
                onClick={() => { setAcceptsMultipleChildren(false); setError(''); setSuccess(''); }}
                style={{
                  flex: 1,
                  padding: '9px 12px',
                  borderRadius: '10px',
                  border: !acceptsMultipleChildren ? '1.5px solid var(--color-primary)' : '1px solid var(--color-border-strong)',
                  background: !acceptsMultipleChildren ? 'var(--color-primary-soft)' : 'var(--color-surface)',
                  color: !acceptsMultipleChildren ? 'var(--color-primary)' : 'var(--color-text)',
                  fontSize: '13px',
                  fontWeight: 700,
                  cursor: saving ? 'not-allowed' : 'pointer',
                }}
              >
                No
              </button>
            </div>

            {acceptsMultipleChildren && (
              <div style={{ display: 'flex', flexDirection: 'column', gap: '6px' }}>
                <label
                  htmlFor="pref-max-children"
                  style={{ fontSize: '12px', fontWeight: 600, color: 'var(--color-text)' }}
                >
                  Maximum Children per Booking (min 2)
                </label>
                <input
                  id="pref-max-children"
                  type="number"
                  min="2"
                  max="20"
                  step="1"
                  required
                  placeholder="e.g. 3"
                  value={maxChildren}
                  onChange={(e) => { setMaxChildren(e.target.value); setError(''); setSuccess(''); }}
                  disabled={saving}
                  style={{
                    width: '100%',
                    boxSizing: 'border-box',
                    padding: '10px 12px',
                    borderRadius: '10px',
                    border: '1px solid var(--color-border-strong)',
                    background: 'var(--color-surface)',
                    color: 'var(--color-text)',
                    fontSize: '14px',
                  }}
                />
              </div>
            )}
          </div>

          {error && (
            <div role="alert" style={{ fontSize: '12px', fontWeight: 600, color: '#b91c1c' }}>
              {error}
            </div>
          )}
          {success && (
            <div role="status" style={{ fontSize: '12px', fontWeight: 600, color: '#15803d' }}>
              {success}
            </div>
          )}

          <button
            type="button"
            onClick={handleSave}
            disabled={saving || !sitterId}
            data-testid="save-child-preferences-btn"
            style={{
              width: '100%',
              padding: '11px 16px',
              borderRadius: '999px',
              border: 'none',
              background: 'var(--color-primary)',
              color: 'var(--color-text-inverse)',
              fontSize: '14px',
              fontWeight: 700,
              cursor: saving ? 'not-allowed' : 'pointer',
              opacity: saving ? 0.7 : 1,
            }}
          >
            {saving ? 'Saving Preferences...' : 'Save Child Preferences'}
          </button>
        </div>
      )}
    </section>
  );
}
