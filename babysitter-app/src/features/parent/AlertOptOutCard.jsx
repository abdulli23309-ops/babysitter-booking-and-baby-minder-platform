import { useEffect, useState } from 'react';
import { API } from '../../services/api';
import { useToast } from '../../components/ui/ToastContext';

/**
 * ALT-002: Explicit parent alert opt-out & emergency-only preferences.
 */
export default function AlertOptOutCard() {
  const toast = useToast();
  const [receivePrimary, setReceivePrimary] = useState(true);
  const [emergencyOnly, setEmergencyOnly] = useState(false);
  const [saving, setSaving] = useState(false);

  useEffect(() => {
    let cancelled = false;
    API.getAlertPreferences()
      .then((res) => {
        if (!cancelled && res) {
          setReceivePrimary(Boolean(res.receivePrimaryAlerts ?? true));
          setEmergencyOnly(Boolean(res.emergencyOnlyMode ?? false));
        }
      })
      .catch(() => {});
    return () => { cancelled = true; };
  }, []);

  const handleSave = async () => {
    setSaving(true);
    try {
      await API.saveAlertPreferences({
        ReceivePrimaryAlerts: receivePrimary,
        EmergencyOnlyMode: emergencyOnly,
      });
      toast?.success?.('Alert preferences saved.');
    } catch (err) {
      toast?.error?.(err?.message || 'Could not save alert preferences.');
    } finally {
      setSaving(false);
    }
  };

  return (
    <section
      style={{
        padding: '14px',
        borderRadius: '14px',
        background: 'var(--color-surface)',
        border: '1px solid var(--color-border-subtle)',
        display: 'flex',
        flexDirection: 'column',
        gap: '10px',
      }}
    >
      <div style={{ fontSize: '14px', fontWeight: 700, color: 'var(--color-text)' }}>
        Alert Delivery Preferences
      </div>
      <label style={{ display: 'flex', alignItems: 'center', gap: '8px', fontSize: '13px', color: 'var(--color-text)' }}>
        <input type="checkbox" checked={receivePrimary} onChange={(e) => setReceivePrimary(e.target.checked)} />
        Receive primary cry alerts on this account
      </label>
      <label style={{ display: 'flex', alignItems: 'center', gap: '8px', fontSize: '13px', color: 'var(--color-text)' }}>
        <input type="checkbox" checked={emergencyOnly} onChange={(e) => setEmergencyOnly(e.target.checked)} />
        Emergency-only mode (still alerts if no other guardian responds)
      </label>
      <button
        type="button"
        onClick={handleSave}
        disabled={saving}
        style={{
          padding: '9px 14px',
          borderRadius: '999px',
          border: 'none',
          background: 'var(--color-primary)',
          color: 'var(--color-text-inverse)',
          fontSize: '13px',
          fontWeight: 700,
          cursor: saving ? 'not-allowed' : 'pointer',
        }}
      >
        {saving ? 'Saving...' : 'Save Alert Preferences'}
      </button>
    </section>
  );
}
