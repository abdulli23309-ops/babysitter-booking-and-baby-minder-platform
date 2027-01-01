import { useState, useEffect, useRef } from 'react';
import { useNavigate } from 'react-router-dom';
import ParentBottomNav from '../../components/layout/ParentBottomNav';
import BackButton from '../../components/ui/BackButton';
import EmptyState from '../../components/ui/EmptyState';
import { useToast } from '../../components/ui/ToastContext';
import { API } from '../../services/api';
import styles from './baby-monitoring.module.css';

// ---------- SVG Icons ----------
const Icons = {
  bell: () => (
    <svg width="36" height="36" viewBox="0 0 512 512" fill="none" stroke="currentColor" strokeWidth="32" strokeLinecap="round" strokeLinejoin="round">
      <path d="M427.68 351.43C402 320 383.87 288 383.87 256c0-61.86-38.45-114.15-88.47-140.33A80.45 80.45 0 0 0 256 48a80.45 80.45 0 0 0-39.4 67.67c-50 26.18-88.47 78.47-88.47 140.33 0 32-18.13 64-43.81 95.43A16 16 0 0 0 96 368h320a16 16 0 0 0 11.68-16.57Z" />
      <path d="M192 400a64 64 0 0 0 128 0" />
    </svg>
  ),
  videocam: () => (
    <svg width="20" height="20" viewBox="0 0 512 512" fill="none" stroke="currentColor" strokeWidth="32" strokeLinecap="round" strokeLinejoin="round">
      <path d="M374.79 308.78 457.5 367a16 16 0 0 0 22.5-14.62V159.62A16 16 0 0 0 457.5 145l-82.71 58.22A16 16 0 0 0 368 216.3v79.4a16 16 0 0 0 6.79 13.08Z" />
      <rect x="44" y="144" width="308" height="224" rx="16" ry="16" />
    </svg>
  ),
  check: () => (
    <svg width="20" height="20" viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="3" strokeLinecap="round" strokeLinejoin="round">
      <polyline points="20 6 9 17 4 12" />
    </svg>
  ),
};

const LiveCameraPreview = () => (
  <div style={{ position: 'relative', width: '100%', height: '100%', background: '#dde8ea', overflow: 'hidden' }}>
    <svg width="100%" height="100%" viewBox="0 0 300 180" xmlns="http://www.w3.org/2000/svg" preserveAspectRatio="xMidYMid slice">
      <rect width="300" height="180" fill="#e8eeef" />
      <rect x="85" y="10" width="130" height="110" rx="6" fill="#b8d8e4" />
      <rect x="95" y="18" width="110" height="94" rx="4" fill="#a0cce0" />
      <ellipse cx="140" cy="72" rx="28" ry="35" fill="#4a9e6a" />
      <ellipse cx="175" cy="78" rx="22" ry="28" fill="#3a8e5a" />
      <ellipse cx="158" cy="65" rx="20" ry="24" fill="#5aae7a" />
      <rect x="55" y="128" width="190" height="42" rx="6" fill="#d4b896" />
      <rect x="58" y="118" width="7" height="52" rx="3" fill="#c4a886" />
      <rect x="235" y="118" width="7" height="52" rx="3" fill="#c4a886" />
      {[70, 88, 106, 124, 142, 160, 178, 196, 214].map((x, i) => (
        <rect key={i} x={x} y={128} width="4" height="36" rx="2" fill="#b89876" />
      ))}
      <rect x="246" y="135" width="30" height="28" rx="5" fill="#e0cbb0" />
    </svg>
    <div style={{
      position: 'absolute', top: '10px', left: '10px',
      background: 'rgb(var(--shadow-ink-rgb) / 0.55)', backdropFilter: 'blur(6px)', borderRadius: '20px',
      padding: '4px 10px', display: 'flex', alignItems: 'center', gap: '6px',
    }}>
      <span style={{ width: '8px', height: '8px', borderRadius: '50%', background: 'var(--color-danger, #ef4444)', display: 'inline-block' }} />
      <span style={{ color: 'var(--color-text-inverse, #fff)', fontSize: '11px', fontWeight: '800', letterSpacing: '0.8px' }}>LIVE</span>
    </div>
  </div>
);

export default function ChildCryAlertScreen() {
  const [latestAlert, setLatestAlert] = useState(null);
  const [escalation, setEscalation] = useState(null);
  const [acknowledging, setAcknowledging] = useState(false);
  const [autoplayBlocked, setAutoplayBlocked] = useState(false);
  const [soothingBlobState, setSoothingBlobState] = useState(null);
  const soothingVideoRef = useRef(null);
  const navigate = useNavigate();
  const { showToast } = useToast();

  useEffect(() => {
    let mounted = true;
    let scope = null;

    const check = async () => {
      try {
        if (!scope) {
          const scopes = await API.getAccessibleMonitoringScopes().catch(() => []);
          if (scopes?.length) scope = scopes[0];
        }

        if (scope) {
          const [incident, activeEsc] = await Promise.all([
            API.getCryIncident(scope.JobId, scope.ChildId).catch(() => null),
            API.getActiveCryEscalationForChild(scope.ChildId).catch(() => null),
          ]);
          if (mounted) {
            setLatestAlert(incident || null);
            setEscalation(activeEsc || null);
          }
        }
      } catch {
        // Safe fail-closed
      }
    };

    check();
    const interval = setInterval(() => {
      if (!document.hidden) check();
    }, 4000);

    return () => {
      mounted = false;
      clearInterval(interval);
    };
  }, []);

  const soothingBlobUrl =
    escalation?.IsFallbackActive &&
    escalation?.SoothingMediaUrl &&
    soothingBlobState?.childId === escalation?.Child_ID
      ? soothingBlobState.url
      : null;

  // Fetch soothing media using authenticated Bearer request -> object URL
  useEffect(() => {
    let active = true;
    let objectUrl = null;
    const childId = escalation?.Child_ID;
    if (!escalation?.IsFallbackActive || !escalation?.SoothingMediaUrl || !childId) {
      return () => {};
    }

    API.getSoothingMediaBlob(childId)
      .then((blob) => {
        if (!active || !blob) return;
        objectUrl = URL.createObjectURL(blob);
        setSoothingBlobState({ childId, url: objectUrl });
      })
      .catch(() => {
        if (active) setSoothingBlobState(null);
      });

    return () => {
      active = false;
      if (objectUrl) URL.revokeObjectURL(objectUrl);
    };
  }, [escalation?.IsFallbackActive, escalation?.SoothingMediaUrl, escalation?.Child_ID]);

  // Handle autoplay for soothing fallback video with muted-first resilience
  useEffect(() => {
    if (escalation?.IsFallbackActive && soothingBlobUrl && soothingVideoRef.current) {
      const playPromise = soothingVideoRef.current.play();
      if (playPromise !== undefined) {
        playPromise.catch(() => {
          // Unmuted autoplay prevented by browser policy: start muted immediately so visual presence comforts baby
          setAutoplayBlocked(true);
          if (soothingVideoRef.current) {
            soothingVideoRef.current.muted = true;
            soothingVideoRef.current.play().catch(() => {});
          }
        });
      }
    }
  }, [escalation?.IsFallbackActive, soothingBlobUrl]);

  const handleAcknowledge = async () => {
    if (!escalation?.AlertId) return;
    setAcknowledging(true);
    try {
      const updated = await API.acknowledgeCryEscalation(escalation.AlertId);
      setEscalation(updated);
      showToast('Cry alert acknowledged! Escalation stopped.', 'success');
    } catch (err) {
      showToast(err.message || 'Failed to acknowledge alert', 'error');
    } finally {
      setAcknowledging(false);
    }
  };

  const handleManualPlayFallback = () => {
    if (soothingVideoRef.current) {
      soothingVideoRef.current.muted = false;
      soothingVideoRef.current.play();
      setAutoplayBlocked(false);
    }
  };

  const handleJoinCall = () => {
    navigate('/baby-monitoring');
  };

  const getStageBadgeText = (stage, status) => {
    if (status === 'Acknowledged') return '✓ Alert Acknowledged';
    switch (stage) {
      case 1: return 'Stage 1: Parents Alert (Primary & Co-Parent)';
      case 2: return 'Stage 2: Alternative 1 (First Contact)';
      case 3: return 'Stage 3: Alternative 2 (Second Contact)';
      case 4: return 'Stage 4: Alternative 3 (Third Contact)';
      case 5: return 'Stage 5: Unacknowledged Fallback (Comfort Video Playing)';
      default: return 'Active Escalation';
    }
  };

  return (
    <div className={styles.screenContainer}>
      <header className={styles.topNav}>
        <BackButton />
        <h1 className={styles.pageTitle}>Cry Alert</h1>
        <div style={{ width: 42 }} />
      </header>

      {latestAlert || escalation ? (
        <div className={styles.alertCard}>
          {/* Bell Icon Circle */}
          <div className={styles.bellCircle} style={{
            background: escalation?.Status === 'Acknowledged' ? '#dcfce7' : undefined,
            color: escalation?.Status === 'Acknowledged' ? '#16a34a' : undefined
          }}>
            {escalation?.Status === 'Acknowledged' ? <Icons.check /> : <Icons.bell />}
          </div>

          {/* Stage Escalation Badge */}
          {escalation && (
            <div style={{
              display: 'inline-block',
              alignSelf: 'center',
              padding: '6px 14px',
              borderRadius: '20px',
              fontSize: '12px',
              fontWeight: '700',
              marginBottom: '10px',
              background: escalation.Status === 'Acknowledged' ? '#dcfce7'
                : escalation.IsFallbackActive ? '#fee2e2' : '#fef3c7',
              color: escalation.Status === 'Acknowledged' ? '#15803d'
                : escalation.IsFallbackActive ? '#b91c1c' : '#92400e',
            }}>
              {getStageBadgeText(escalation.CurrentStage, escalation.Status)}
            </div>
          )}

          {/* Alert messages with timestamp */}
          <h2 className={styles.alertHeadline}>
            {escalation?.Status === 'Acknowledged'
              ? `Alert Resolved (${escalation.AcknowledgedByName || 'Family Member'})`
              : 'Baby is crying loudly'}
          </h2>
          <p className={styles.alertSubtext}>
            {escalation?.IsFallbackActive
              ? "All family contacts were unavailable. Mother's personal soothing video is comforting your baby."
              : 'Urgent acoustic disturbance detected in the nursery.'}
          </p>
          <p className={styles.alertTime}>
            {latestAlert?.timestamp ? new Date(latestAlert.timestamp).toLocaleTimeString() : 'Just now'}
          </p>

          {/* STAGE 5 FALLBACK: MOTHER'S PERSONAL SOOTHING VIDEO */}
          {escalation?.IsFallbackActive && escalation.SoothingMediaUrl ? (
            <div style={{ width: '100%', marginBottom: 16 }}>
              <div style={{
                background: '#fee2e2', border: '1px solid #fca5a5', borderRadius: 12, padding: 12, marginBottom: 8,
                fontSize: 12, color: '#991b1b', display: 'flex', alignItems: 'center', justifyContent: 'space-between'
              }}>
                <span>🧸 <strong>Mother's Comfort Video Playing:</strong> calming the baby with familiar presence & voice.</span>
                {autoplayBlocked && (
                  <button
                    type="button"
                    onClick={handleManualPlayFallback}
                    style={{
                      background: '#dc2626', color: '#fff', border: 'none', borderRadius: 6,
                      padding: '4px 8px', fontSize: 11, fontWeight: 700, cursor: 'pointer'
                    }}
                  >
                    🔊 Play With Sound
                  </button>
                )}
              </div>
              <video
                ref={soothingVideoRef}
                src={soothingBlobUrl || undefined}
                controls
                playsInline
                autoPlay
                style={{ width: '100%', maxHeight: 220, borderRadius: 12, background: '#000' }}
              />
            </div>
          ) : (
            /* Live Camera Frame */
            <div className={styles.cameraFrame} style={{ width: '100%', margin: '0 0 var(--space-4, 16px)' }}>
              <LiveCameraPreview />
            </div>
          )}

          {escalation?.CallPromptStatus === 'Prompted' && (
            <div style={{
              width: '100%', padding: '10px 12px', borderRadius: 12, marginBottom: 12,
              background: 'rgba(37, 99, 235, 0.08)', border: '1px solid rgba(37, 99, 235, 0.25)',
              fontSize: 12, color: 'var(--color-text-secondary, #374151)', textAlign: 'center'
            }}>
              <strong>Video-Call Prompt Active</strong> (not yet connected) — tap &ldquo;Join Live Video Monitoring&rdquo; below to connect without interrupting the nursery camera.
            </div>
          )}

          {/* ACKNOWLEDGE ALERT BUTTON */}
          {escalation && escalation.Status !== 'Acknowledged' && (
            <button
              type="button"
              onClick={handleAcknowledge}
              disabled={acknowledging}
              style={{
                display: 'flex',
                alignItems: 'center',
                justifyContent: 'center',
                gap: '8px',
                width: '100%',
                padding: '14px 0',
                background: '#16a34a',
                border: 'none',
                borderRadius: 'var(--radius-xl, 16px)',
                fontWeight: '700',
                fontSize: '15px',
                color: '#ffffff',
                cursor: 'pointer',
                marginBottom: '12px',
                boxShadow: '0 4px 14px rgba(22, 163, 74, 0.35)',
              }}
            >
              <Icons.check />
              {acknowledging ? 'Acknowledging...' : "I'm Attending to Baby (Acknowledge Alert)"}
            </button>
          )}

          {/* Join Call Action */}
          <button
            type="button"
            onClick={handleJoinCall}
            style={{
              display: 'flex',
              alignItems: 'center',
              justifyContent: 'center',
              gap: '10px',
              width: '100%',
              padding: '16px 0',
              background: 'var(--color-primary, #0284c7)',
              border: 'none',
              borderRadius: 'var(--radius-xl, 16px)',
              fontWeight: '700',
              fontSize: '15px',
              color: '#ffffff',
              cursor: 'pointer',
              boxShadow: '0 4px 16px rgb(var(--primary-rgb) / 0.35)',
              transition: 'transform 0.15s ease',
            }}
          >
            <Icons.videocam />
            Join Live Video Monitoring
          </button>
        </div>
      ) : (
        <div style={{ padding: 'var(--space-6, 24px) var(--space-4, 16px)' }}>
          <EmptyState
            icon="🔔"
            title="No Recent Alerts"
            description="Your baby is resting peacefully. Nursery acoustic detection and family escalation are standing by."
          />
        </div>
      )}

      <ParentBottomNav />
    </div>
  );
}
