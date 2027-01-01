import { useState } from 'react';
import LocationPointPicker from './LocationPointPicker';
import Button from './Button';

const DEFAULT_CENTER = { lat: 33.6844, lng: 73.0479 };

function HomeLocationModalBody({ initialLocation, onConfirm, onClose, saving }) {
  const [draftPoint, setDraftPoint] = useState(
    initialLocation?.lat != null && initialLocation?.lng != null
      ? { lat: initialLocation.lat, lng: initialLocation.lng }
      : null
  );
  const [draftLabel, setDraftLabel] = useState(initialLocation?.label || '');
  const [validationMsg, setValidationMsg] = useState('');

  const handleConfirm = () => {
    if (!draftPoint || typeof draftPoint.lat !== 'number' || typeof draftPoint.lng !== 'number') {
      setValidationMsg('Please click the map, drag the pin, or search an area to select your home location.');
      return;
    }
    setValidationMsg('');
    onConfirm({
      lat: draftPoint.lat,
      lng: draftPoint.lng,
      label: draftLabel || null,
    });
  };

  return (
    <div
      role="dialog"
      aria-modal="true"
      aria-labelledby="home-location-modal-title"
      data-testid="home-location-modal"
      style={{
        position: 'fixed',
        inset: 0,
        zIndex: 10000,
        background: 'rgba(15, 23, 42, 0.55)',
        backdropFilter: 'blur(4px)',
        display: 'flex',
        alignItems: 'center',
        justifyContent: 'center',
        padding: '16px',
      }}
    >
      <div
        style={{
          width: '100%',
          maxWidth: '540px',
          maxHeight: '92vh',
          overflowY: 'auto',
          background: 'var(--color-surface, #ffffff)',
          borderRadius: '18px',
          padding: '18px',
          boxShadow: '0 20px 50px rgba(15, 23, 42, 0.25)',
        }}
      >
        <div style={{ display: 'flex', justifyContent: 'space-between', alignItems: 'center', marginBottom: '6px' }}>
          <h3 id="home-location-modal-title" style={{ margin: 0, fontSize: '17px', fontWeight: 700, color: 'var(--color-text, #111827)' }}>
            Set Home Location
          </h3>
          <button
            type="button"
            onClick={onClose}
            aria-label="Close home location modal"
            disabled={saving}
            style={{
              border: 'none',
              background: 'transparent',
              fontSize: '20px',
              lineHeight: 1,
              cursor: 'pointer',
              color: 'var(--color-text-secondary, #6b7280)',
            }}
          >
            ×
          </button>
        </div>

        <p style={{ margin: '0 0 10px', fontSize: '12px', color: 'var(--color-text-secondary, #4b5563)' }}>
          Click on the map or drag the pin to mark your exact home location. Your coordinates will be saved for quick Home search.
        </p>

        <LocationPointPicker
          showSearch
          showMap
          center={draftPoint || DEFAULT_CENTER}
          value={draftPoint || undefined}
          onChange={(pos) => {
            setDraftPoint({ lat: pos.lat, lng: pos.lng });
            setValidationMsg('');
          }}
          onResolved={(r) => {
            if (r?.address || r?.city) {
              setDraftLabel(r.address || r.city || '');
            }
          }}
        />

        {draftPoint && (
          <div
            data-testid="home-location-draft-coords"
            style={{
              marginTop: '8px',
              padding: '8px 10px',
              borderRadius: '10px',
              background: '#f0fdf4',
              border: '1px solid #bbf7d0',
              color: '#166534',
              fontSize: '12px',
              fontWeight: 600,
            }}
          >
            Selected: {draftPoint.lat.toFixed(5)}, {draftPoint.lng.toFixed(5)}
            {draftLabel ? ` — ${draftLabel}` : ''}
          </div>
        )}

        {validationMsg && (
          <div role="alert" style={{ marginTop: '8px', fontSize: '12px', color: '#b91c1c', fontWeight: 600 }}>
            {validationMsg}
          </div>
        )}

        <div style={{ display: 'flex', gap: '10px', marginTop: '14px' }}>
          <Button variant="secondary" fullWidth onClick={onClose} disabled={saving}>
            Cancel
          </Button>
          <Button
            variant="primary"
            fullWidth
            onClick={handleConfirm}
            disabled={saving}
            data-testid="confirm-home-location-btn"
          >
            {saving ? 'Saving...' : 'Confirm Home Location'}
          </Button>
        </div>
      </div>
    </div>
  );
}

/**
 * Compact responsive modal for selecting & confirming an OpenStreetMap home location.
 * Coordinates are authoritative; optional label is populated via reverse geocoding.
 */
export default function HomeLocationModal({
  isOpen,
  initialLocation = null,
  onConfirm,
  onClose,
  saving = false,
}) {
  if (!isOpen) return null;
  return (
    <HomeLocationModalBody
      initialLocation={initialLocation}
      onConfirm={onConfirm}
      onClose={onClose}
      saving={saving}
    />
  );
}
