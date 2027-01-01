import { useState, useEffect, useCallback } from 'react';
import { useNavigate } from 'react-router-dom';
import BackButton from '../../components/ui/BackButton';
import ParentBottomNav from '../../components/layout/ParentBottomNav';
import UserAvatar from '../../components/ui/UserAvatar';
import { useToast } from '../../components/ui/ToastContext';
import { API } from '../../services/api';

export default function BlockedSittersScreen() {
  const navigate = useNavigate();
  const { showToast } = useToast?.() ?? { showToast: () => {} };
  const [blockedSitters, setBlockedSitters] = useState([]);
  const [loading, setLoading] = useState(true);
  const [error, setError] = useState('');
  const [unblockingId, setUnblockingId] = useState(null);

  const loadBlocked = useCallback(async () => {
    setLoading(true);
    setError('');
    try {
      const data = await API.getBlockedSitters();
      setBlockedSitters(Array.isArray(data) ? data : []);
    } catch (err) {
      setError(err?.message || 'Failed to load blocked babysitters.');
      setBlockedSitters([]);
    } finally {
      setLoading(false);
    }
  }, []);

  useEffect(() => {
    queueMicrotask(() => {
      loadBlocked();
    });
  }, [loadBlocked]);

  const handleUnblock = async (sitterId, fullName) => {
    if (!sitterId || unblockingId) return;
    setUnblockingId(sitterId);
    try {
      await API.unblockSitter(sitterId);
      setBlockedSitters((prev) =>
        prev.filter((b) => Number(b.SitterId ?? b.Sitter_ID) !== Number(sitterId))
      );
      showToast?.(`${fullName || 'Babysitter'} has been unblocked.`, { type: 'info' });
    } catch (err) {
      showToast?.(err?.message || 'Could not unblock babysitter.', { type: 'error' });
    } finally {
      setUnblockingId(null);
    }
  };

  return (
    <div style={{ minHeight: '100vh', background: 'var(--color-bg)', paddingBottom: 92 }}>
      <header
        style={{
          display: 'flex',
          alignItems: 'center',
          justifyContent: 'space-between',
          padding: '16px 20px',
          background: 'var(--color-surface)',
          borderBottom: '1px solid var(--color-border)',
        }}
      >
        <BackButton />
        <h1 style={{ margin: 0, fontSize: 18, fontWeight: 800, color: 'var(--color-text)' }}>
          Blocked Babysitters
        </h1>
        <div style={{ width: 36 }} />
      </header>

      <main style={{ maxWidth: 680, margin: '0 auto', padding: '20px 16px' }}>
        <p style={{ margin: '0 0 16px', fontSize: 13, color: 'var(--color-text-secondary)' }}>
          Blocked babysitters are excluded from your search results, invitations, and new bookings.
          Unblocking a babysitter does not automatically restore previous favorites.
        </p>

        {loading && (
          <div style={{ padding: 24, textAlign: 'center', color: 'var(--color-text-muted)' }}>
            Loading blocked babysitters...
          </div>
        )}

        {!loading && error && (
          <div
            style={{
              padding: 16,
              borderRadius: 12,
              background: '#fef2f2',
              border: '1px solid #fecaca',
              color: '#991b1b',
              marginBottom: 16,
            }}
          >
            <div style={{ fontWeight: 700, marginBottom: 8 }}>{error}</div>
            <button
              type="button"
              onClick={loadBlocked}
              style={{
                padding: '6px 14px',
                borderRadius: 8,
                border: '1px solid #fecaca',
                background: '#fff',
                color: '#991b1b',
                fontWeight: 700,
                cursor: 'pointer',
              }}
            >
              Retry
            </button>
          </div>
        )}

        {!loading && !error && blockedSitters.length === 0 && (
          <div
            style={{
              padding: 28,
              borderRadius: 16,
              background: 'var(--color-surface)',
              border: '1px solid var(--color-border)',
              textAlign: 'center',
            }}
          >
            <div style={{ fontSize: 32, marginBottom: 8 }}>🛡️</div>
            <h2 style={{ margin: '0 0 6px', fontSize: 16, fontWeight: 700, color: 'var(--color-text)' }}>
              No Blocked Babysitters
            </h2>
            <p style={{ margin: '0 0 16px', fontSize: 13, color: 'var(--color-text-secondary)' }}>
              You haven&apos;t blocked any babysitters.
            </p>
            <button
              type="button"
              onClick={() => navigate('/search-babysitter')}
              style={{
                padding: '10px 18px',
                borderRadius: 999,
                border: 'none',
                background: 'var(--color-primary)',
                color: 'var(--color-text-inverse)',
                fontWeight: 700,
                fontSize: 13,
                cursor: 'pointer',
              }}
            >
              Find a Sitter
            </button>
          </div>
        )}

        {!loading && blockedSitters.length > 0 && (
          <div style={{ display: 'flex', flexDirection: 'column', gap: 12 }}>
            {blockedSitters.map((item) => {
              const sid = item.SitterId ?? item.Sitter_ID;
              const name = item.FullName ?? 'Babysitter';
              const rawRating = Number(item.Rating) || 0;
              const ratingLabel = rawRating > 0 ? rawRating.toFixed(1) : 'New';
              const rate = Number(item.HourlyRate) || 0;
              const exp = Number(item.ExperienceYears) || 0;
              const busy = unblockingId === sid;

              return (
                <div
                  key={sid}
                  style={{
                    display: 'flex',
                    alignItems: 'center',
                    justifyContent: 'space-between',
                    gap: 12,
                    padding: 14,
                    borderRadius: 16,
                    background: 'var(--color-surface)',
                    border: '1px solid var(--color-border)',
                  }}
                >
                  <div style={{ display: 'flex', alignItems: 'center', gap: 12, minWidth: 0 }}>
                    <UserAvatar
                      src={item.PictureAddress}
                      name={name}
                      size={48}
                      shape="circle"
                      type="Sitters"
                    />
                    <div style={{ minWidth: 0 }}>
                      <div style={{ fontWeight: 700, fontSize: 15, color: 'var(--color-text)' }}>
                        {name}
                      </div>
                      <div style={{ fontSize: 12, color: 'var(--color-text-secondary)', marginTop: 2 }}>
                        ★ {ratingLabel} • {exp}+ yrs exp
                        {rate > 0 ? ` • ${rate.toLocaleString()} PKR/hr` : ''}
                      </div>
                      {item.Reason && (
                        <div style={{ fontSize: 12, color: 'var(--color-text-muted)', marginTop: 4 }}>
                          Reason: {item.Reason}
                        </div>
                      )}
                    </div>
                  </div>
                  <button
                    type="button"
                    disabled={busy}
                    onClick={() => handleUnblock(sid, name)}
                    style={{
                      padding: '8px 14px',
                      borderRadius: 999,
                      border: '1px solid var(--color-border)',
                      background: 'var(--color-bg)',
                      color: 'var(--color-text)',
                      fontWeight: 700,
                      fontSize: 12,
                      cursor: busy ? 'wait' : 'pointer',
                      flexShrink: 0,
                    }}
                  >
                    {busy ? 'Unblocking...' : 'Unblock'}
                  </button>
                </div>
              );
            })}
          </div>
        )}
      </main>

      <ParentBottomNav />
    </div>
  );
}
