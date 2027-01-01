import { useCallback, useEffect, useRef, useState } from 'react';
import { useLocation, useNavigate } from 'react-router-dom';
import { useAuth } from '../../features/auth/AuthContext';
import { API } from '../../services/api';
import { getIndependentCry } from '../../services/independentMonitoringApi';
import styles from './baby-alert-popup.module.css';

const BABY_ALERT_TYPES = new Set([
  'CryAlertParent',
  'CryAlertStage1',
  'CryAlertStage2',
  'CryAlertStage3',
  'CryAlertStage4',
  'CryAlertFallbackActivated',
  'cry_alert',
]);

const ALERT_TYPE_LABELS = {
  CryAlertParent: 'Cry Video-Call Prompt',
  CryAlertStage1: 'Cry Video-Call Prompt (Stage 1)',
  CryAlertStage2: 'Emergency Guardian Video-Call Prompt (Stage 2)',
  CryAlertStage3: 'Emergency Guardian Video-Call Prompt (Stage 3)',
  CryAlertStage4: 'Emergency Guardian Video-Call Prompt (Stage 4)',
  CryAlertFallbackActivated: 'Nursery Soothing Fallback Activated',
  cry_alert: 'Cry Video-Call Prompt',
};

const POLL_MS = 6000;

function getSeenKey(userId) {
  return `littlecare:seenBabyAlerts:${userId}`;
}

function loadSeenIds(userId) {
  if (!userId) return new Set();
  try {
    const raw = sessionStorage.getItem(getSeenKey(userId));
    const arr = JSON.parse(raw || '[]');
    return new Set(Array.isArray(arr) ? arr.map(String) : []);
  } catch {
    return new Set();
  }
}

function saveSeenIds(userId, set) {
  if (!userId) return;
  try {
    sessionStorage.setItem(getSeenKey(userId), JSON.stringify(Array.from(set).slice(-100)));
  } catch {
    /* ignore storage errors */
  }
}

function extractAlertIdFromMessage(msg) {
  const match = String(msg || '').match(/\[Alert:([a-fA-F0-9-]+)\]/i);
  return match?.[1] || null;
}

function extractChildNameFromMessage(msg) {
  const text = String(msg || '');
  const stageMatch = text.match(/:\s*([^!]+?)\s+is crying/i);
  if (stageMatch?.[1]) return stageMatch[1].trim();
  const fallbackMatch = text.match(/responded to\s+([^']+?)'s cry alert/i);
  if (fallbackMatch?.[1]) return fallbackMatch[1].trim();
  return '';
}

export default function BabyAlertPopup() {
  const location = useLocation();
  const navigate = useNavigate();
  const { userId, role, isAuthenticated } = useAuth();
  const [activeAlert, setActiveAlert] = useState(null);
  const [dismissing, setDismissing] = useState(false);
  const [dismissError, setDismissError] = useState('');
  const seenIdsRef = useRef(new Set());
  const inFlightRef = useRef(false);
  const dismissInFlightRef = useRef(false);

  const isMonitorDeviceRoute = location.pathname.startsWith('/monitor-device');
  const isParentAccount = Boolean(!isMonitorDeviceRoute && isAuthenticated && userId && String(role || '').toLowerCase() === 'parent');

  useEffect(() => {
    if (!isParentAccount) return;
    seenIdsRef.current = loadSeenIds(userId);
  }, [isParentAccount, userId]);

  const markAlertSeenLocally = useCallback((id) => {
    if (!id || !userId) return;
    seenIdsRef.current.add(String(id));
    saveSeenIds(userId, seenIdsRef.current);
  }, [userId]);

  useEffect(() => {
    if (!isParentAccount) return undefined;
    let mounted = true;

    const checkAlerts = async () => {
      if (!mounted || inFlightRef.current || dismissInFlightRef.current) return;
      inFlightRef.current = true;
      try {
        const list = await API.getNotifications(userId, 'Parent');
        if (!mounted || !Array.isArray(list)) return;

        const eligible = list.filter((n) => {
          const type = String(n?.Type ?? n?.type ?? '').trim();
          const id = String(n?.NotificationId ?? n?.Notification_ID ?? n?.id ?? '');
          const isRead = Boolean(n?.IsRead ?? n?.isRead);
          return id && !isRead && BABY_ALERT_TYPES.has(type) && !seenIdsRef.current.has(id);
        });

        if (eligible.length === 0) return;

        // Show only the newest unseen baby alert — never stack modals.
        const newest = eligible[0];
        const id = String(newest.NotificationId ?? newest.Notification_ID ?? newest.id);
        const type = String(newest.Type ?? newest.type ?? '').trim();
        const rawWithTag = String(newest.Message ?? newest.message ?? '');
        const alertId = extractAlertIdFromMessage(rawWithTag);
        const rawMessage = rawWithTag.replace(/\s*\[Alert:[a-fA-F0-9-]+\]/gi, '').trim();
        let childName = extractChildNameFromMessage(rawMessage);
        let childId = null;

        if (!childName) {
          const inc = await getIndependentCry().catch(() => null);
          if (inc?.ChildName) childName = inc.ChildName;
          if (inc?.ChildId) childId = inc.ChildId;
        }

        if (!mounted) return;
        setActiveAlert((prev) => {
          if (prev && prev.id === id) return prev;
          setDismissError('');
          return {
            id,
            alertId,
            type,
            alertLabel: ALERT_TYPE_LABELS[type] || 'Baby Alert',
            childName: childName || 'Your Child',
            childId,
            message: rawMessage || 'Please check the baby monitoring feed.',
            createdAt: newest.CreatedAt ?? newest.createdAt ?? null,
          };
        });
      } catch {
        /* best-effort poll */
      } finally {
        inFlightRef.current = false;
      }
    };

    Promise.resolve().then(checkAlerts);
    const interval = window.setInterval(() => {
      if (document.hidden) return;
      checkAlerts();
    }, POLL_MS);

    return () => {
      mounted = false;
      window.clearInterval(interval);
    };
  }, [isParentAccount, userId]);

  if (!isParentAccount || !activeAlert) return null;

  const formattedTime = activeAlert.createdAt
    ? new Date(activeAlert.createdAt).toLocaleTimeString([], { hour: '2-digit', minute: '2-digit', second: '2-digit' })
    : 'Just now';

  const handleDismiss = async () => {
    if (!userId || dismissInFlightRef.current) return;
    dismissInFlightRef.current = true;
    setDismissing(true);
    setDismissError('');
    try {
      // Acknowledge the underlying cry escalation FIRST so emergency escalation stops.
      if (activeAlert.alertId) {
        await API.acknowledgeCryEscalation(activeAlert.alertId);
      }
      // Mark this notification read so it does not re-open on the next poll.
      await API.markNotificationRead(activeAlert.id);
      markAlertSeenLocally(activeAlert.id);
      setActiveAlert(null);
    } catch (err) {
      // Never hide the alert or claim dismissal succeeded if acknowledgement failed.
      setDismissError(
        err?.message || 'Could not acknowledge the cry alert. Please retry.'
      );
    } finally {
      dismissInFlightRef.current = false;
      setDismissing(false);
    }
  };

  const handleGoToMonitoring = () => {
    const targetChildId = activeAlert.childId;
    markAlertSeenLocally(activeAlert.id);
    setActiveAlert(null);
    navigate('/baby-monitoring', targetChildId ? { state: { childId: targetChildId } } : undefined);
  };

  return (
    <div className={styles.backdrop} role="dialog" aria-modal="true" aria-labelledby="baby-alert-popup-title">
      <div className={styles.modal}>
        <div className={styles.header}>
          <div className={styles.iconWrap} aria-hidden="true">
            <svg width="24" height="24" viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="2.2" strokeLinecap="round" strokeLinejoin="round">
              <path d="M10.29 3.86L1.82 18a2 2 0 0 0 1.71 3h16.94a2 2 0 0 0 1.71-3L13.71 3.86a2 2 0 0 0-3.42 0z" />
              <line x1="12" y1="9" x2="12" y2="13" />
              <line x1="12" y1="17" x2="12.01" y2="17" />
            </svg>
          </div>
          <div className={styles.titleGroup}>
            <span className={styles.badge}>Baby Safety Alert</span>
            <h2 id="baby-alert-popup-title" className={styles.title}>{activeAlert.alertLabel}</h2>
          </div>
          <button
            type="button"
            className={styles.closeBtn}
            onClick={handleDismiss}
            aria-label="Dismiss warning"
            disabled={dismissing}
          >
            ×
          </button>
        </div>

        <div className={styles.metaCard}>
          <div className={styles.metaRow}>
            <span className={styles.metaLabel}>Child</span>
            <span className={styles.metaValue}>{activeAlert.childName}</span>
          </div>
          <div className={styles.metaRow}>
            <span className={styles.metaLabel}>Alert Time</span>
            <span className={styles.metaValue}>{formattedTime}</span>
          </div>
        </div>

        <p className={styles.message}>{activeAlert.message}</p>
        {dismissError && (
          <p role="alert" style={{ margin: 0, padding: '8px 10px', borderRadius: '10px', background: '#fef2f2', border: '1px solid #fecaca', color: '#b91c1c', fontSize: '12px', fontWeight: 600 }}>
            {dismissError}
          </p>
        )}
        <p className={styles.message} style={{ fontSize: '12px', opacity: 0.8, marginTop: '-4px' }}>
          Video call is prompted (not yet connected). Joining opens live nursery monitoring without interrupting the camera stream.
        </p>

        <div className={styles.actions}>
          <button type="button" className={styles.primaryBtn} onClick={handleGoToMonitoring}>
            Answer &amp; Join Live Video
          </button>
          <button type="button" className={styles.dismissBtn} onClick={handleDismiss} disabled={dismissing}>
            {dismissing ? 'Dismissing...' : 'Dismiss'}
          </button>
        </div>
      </div>
    </div>
  );
}
