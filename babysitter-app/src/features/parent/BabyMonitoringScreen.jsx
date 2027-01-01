import { useCallback, useEffect, useMemo, useState } from 'react';
import { useLocation, Link } from 'react-router-dom';
import MonitoringMediaPanel from '../../components/monitoring/MonitoringMediaPanel';
import ParentBottomNav from '../../components/layout/ParentBottomNav';
import BabysitterBottomNav from '../../components/layout/BabysitterBottomNav';
import BackButton from '../../components/ui/BackButton';
import MonitoringStatusBar from '../../components/monitoring/MonitoringStatusBar';
import Phase7FamilyPanel from './Phase7FamilyPanel';
import MonitoringSettingsModal from './MonitoringSettingsModal';
import useMonitoring from '../../hooks/useMonitoring';
import useMonitoringMedia from '../../hooks/useMonitoringMedia';
import useIndependentMonitoring from '../../hooks/useIndependentMonitoring';
import FeedingRecordingsPanel from '../../components/monitoring/FeedingRecordingsPanel';
import { useAuth } from '../auth/AuthContext';
import { API } from '../../services/api';
import { getAvatarUrl } from '../../utils/imageUtils';
import { useToast } from '../../components/ui/ToastContext';
import styles from './baby-monitoring.module.css';

const SettingsIcon = () => (
  <svg width="20" height="20" viewBox="0 0 512 512" fill="none" stroke="currentColor" strokeWidth="32" strokeLinecap="round" strokeLinejoin="round">
    <path d="M262.29 192.31a64 64 0 1 0 57.4 57.4 64.13 64.13 0 0 0-57.4-57.4ZM416.39 256a154.34 154.34 0 0 1-1.53 20.79l45.21 35.46a10.81 10.81 0 0 1 2.45 13.75l-42.77 74a10.81 10.81 0 0 1-13.14 4.59l-44.9-18.08a16.11 16.11 0 0 0-15.17 1.75A164.48 164.48 0 0 1 325 400.8a15.94 15.94 0 0 0-8.82 12.14l-6.73 47.89a11.08 11.08 0 0 1-10.68 9.17h-85.54a11.11 11.11 0 0 1-10.69-8.87l-6.72-47.82a16.07 16.07 0 0 0-9-12.22 155.3 155.3 0 0 1-21.46-12.57 16 16 0 0 0-15.11-1.71l-44.89 18.07a10.81 10.81 0 0 1-13.14-4.58l-42.77-74a10.81 10.81 0 0 1 2.45-13.75l38.21-30a16.05 16.05 0 0 0 6-14.08c-.36-4.17-.58-8.33-.58-12.5s.21-8.27.58-12.35a16 16 0 0 0-6.07-13.94l-38.19-30A10.81 10.81 0 0 1 49.48 186l42.77-74a10.81 10.81 0 0 1 13.14-4.59l44.9 18.08a16.11 16.11 0 0 0 15.17-1.75A164.48 164.48 0 0 1 187 111.2a15.94 15.94 0 0 0 8.82-12.14l6.73-47.89A11.08 11.08 0 0 1 213.23 42h85.54a11.11 11.11 0 0 1 10.69 8.87l6.72 47.82a16.07 16.07 0 0 0 9 12.22 155.3 155.3 0 0 1 21.46 12.57 16 16 0 0 0 15.11 1.71l44.89-18.07a10.81 10.81 0 0 1 13.14 4.58l42.77 74a10.81 10.81 0 0 1-2.45 13.75l-38.21 30a16.05 16.05 0 0 0-6.05 14.08c.33 4.14.55 8.3.55 12.47Z" />
  </svg>
);

export default function BabyMonitoringScreen() {
  const location = useLocation();
  const { userId, role } = useAuth();
  const isParent = String(role || '').toLowerCase() === 'parent';
  const toast = useToast();

  const stateJobId = location.state?.jobId ?? location.state?.Job_ID ?? null;
  const stateChildId = location.state?.childId ?? location.state?.Child_ID ?? null;

  const [allScopes, setAllScopes] = useState([]);
  const [selectedChildId, setSelectedChildId] = useState(() =>
    stateChildId ? String(stateChildId) : '',
  );
  const [scopeLoading, setScopeLoading] = useState(true);

  useEffect(() => {
    let cancelled = false;
    Promise.resolve().then(async () => {
      setScopeLoading(true);
      try {
        const scopes = await API.getAccessibleMonitoringScopes();
        if (cancelled) return;
        const list = Array.isArray(scopes) ? scopes : [];
        setAllScopes(list);

        const preferred = stateJobId && stateChildId
          ? list.find((s) => Number(s.JobId) === Number(stateJobId) && Number(s.ChildId) === Number(stateChildId))
            ?? list.find((s) => Number(s.ChildId) === Number(stateChildId))
          : stateChildId
            ? list.find((s) => Number(s.ChildId) === Number(stateChildId))
            : list.find((s) => Number(s.JobId) > 0 && s.HasActiveSession)
              ?? list.find((s) => Number(s.JobId) > 0)
              ?? list.find((s) => s.HasActiveSession)
              ?? list[0];

        if (preferred?.ChildId) {
          setSelectedChildId((prev) => prev || String(preferred.ChildId));
        }
      } catch {
        if (!cancelled) setAllScopes([]);
      } finally {
        if (!cancelled) setScopeLoading(false);
      }
    });
    return () => {
      cancelled = true;
    };
  }, [stateJobId, stateChildId, userId]);

  // Capability 2: Independent Nursery Phone monitoring (parent-only)
  const independent = useIndependentMonitoring({
    userId,
    enabled: isParent,
  });

  // Build unified, deduplicated child list from ChildGuardian scopes + parent's own children
  const childOptions = useMemo(() => {
    const map = new Map();
    for (const s of allScopes) {
      const id = Number(s.ChildId);
      if (!id) continue;
      const existing = map.get(id) || {
        childId: id,
        childName: s.ChildName || 'Child',
        activeJobId: null,
      };
      if (Number(s.JobId) > 0) {
        existing.activeJobId = Number(s.JobId);
      }
      map.set(id, existing);
    }
    // safely iterate independent children (guard against null/undefined/non-array)
    const indieChildren = independent.children || [];
    for (const c of indieChildren) {
      const id = Number(c.Child_ID || c.ChildId);
      if (!id) continue;
      if (!map.has(id)) {
        map.set(id, {
          childId: id,
          childName: c.ChildName || c.Name || 'Child',
          activeJobId: null,
        });
      }
    }
    return Array.from(map.values());
  }, [allScopes, independent.children]);

  const independentSessionChildId = independent.session?.ChildId;
  const effectiveChildId = useMemo(() => {
    if (selectedChildId && childOptions.some((c) => String(c.childId) === String(selectedChildId))) {
      return Number(selectedChildId);
    }
    if (independentSessionChildId) return Number(independentSessionChildId);
    return childOptions[0]?.childId ?? null;
  }, [selectedChildId, childOptions, independentSessionChildId]);

  // Keep independent hook's selectedChildId aligned with unified child selector
  useEffect(() => {
    if (effectiveChildId && String(independent.selectedChildId) !== String(effectiveChildId)) {
      independent.setSelectedChildId(String(effectiveChildId));
    }
  }, [effectiveChildId, independent]);



  const selectedChild = useMemo(
    () => childOptions.find((c) => c.childId === effectiveChildId) || null,
    [childOptions, effectiveChildId],
  );

  // Active booking scope for the selected child (or preferred booking scope)
  const scope = useMemo(() => {
    const bookingMatch = allScopes.find(
      (s) => Number(s.JobId) > 0 && Number(s.ChildId) === Number(effectiveChildId),
    );
    if (bookingMatch) {
      return {
        jobId: Number(bookingMatch.JobId),
        childId: Number(bookingMatch.ChildId),
        childName: bookingMatch.ChildName ?? selectedChild?.childName ?? null,
      };
    }
    return {
      jobId: null,
      childId: effectiveChildId,
      childName: selectedChild?.childName ?? null,
    };
  }, [allScopes, effectiveChildId, selectedChild?.childName]);

  const [childPicture, setChildPicture] = useState(null);
  const [childPictureError, setChildPictureError] = useState(null);

  useEffect(() => {
    let cancelled = false;
    if (scope.jobId && scope.childId) {
      (async () => {
        try {
          const job = await API.getJobDetails(scope.jobId);
          if (cancelled) return;
          const kids = Array.isArray(job?.Children) ? job.Children : [];
          const match = kids.find(
            (k) => Number(k?.Child_ID ?? k?.ChildId) === Number(scope.childId),
          );
          const scopeName = (scope.childName ?? '').trim().toLowerCase();
          const jobName = (job?.ChildName ?? '').trim().toLowerCase();
          const topLevelVerified =
            Boolean(job?.PictureAddress) && scopeName !== '' && scopeName === jobName;
          setChildPicture({
            jobId: scope.jobId,
            childId: scope.childId,
            url: match?.PictureAddress ?? (topLevelVerified ? job.PictureAddress : null),
          });
        } catch {
          if (!cancelled) setChildPicture(null);
        }
      })();
    }
    return () => {
      cancelled = true;
    };
  }, [scope.jobId, scope.childId, scope.childName]);

  const childPictureUrl =
    childPicture &&
    childPicture.jobId === scope.jobId &&
    childPicture.childId === scope.childId &&
    childPicture.url
      ? childPicture.url
      : null;

  // Capability 1: Booking Session Monitoring
  const monitoring = useMonitoring({
    jobId: scope.jobId,
    childId: scope.childId,
    role,
  });
  const { session, incident, offline, error, start, starting, end, apiReachable } = monitoring || {};
  const bookingSessionActive = session?.Status === 'Active';

  const [, setTransport] = useState(null);
  const [pause, setPause] = useState(null);
  const [pauseUpdatedAt, setPauseUpdatedAt] = useState(0);
  const [dndStates, setDndStates] = useState([]);
  const [settingsOpen, setSettingsOpen] = useState(false);
  const [endConfirm, setEndConfirm] = useState(null);
  const [endingBooking, setEndingBooking] = useState(false);
  const [endingIndependent, setEndingIndependent] = useState(false);
  const [wasDeviceConnected, setWasDeviceConnected] = useState(false);
  const [preferredFeed, setPreferredFeed] = useState('auto');
  const [copiedCode, setCopiedCode] = useState(false);

  // Track whether the nursery phone has ever been connected, so we can
  // distinguish "Disconnected" (was connected, now isn't) from
  // "Waiting for phone" (never connected yet) in the UI.
  // Deferred out of the effect body to avoid cascading renders (same pattern
  // used by useMonitoring and PhonePairingConcept).
  useEffect(() => {
    let cancelled = false;
    Promise.resolve().then(() => {
      if (!cancelled && independent.session?.DeviceConnected) {
        setWasDeviceConnected(true);
      }
    });
    return () => { cancelled = true; };
  }, [independent.session?.DeviceConnected]);

  const refreshPauseAndDnd = useCallback(async (signal) => {
    if (signal?.aborted) return;
    if (!scope.jobId || !scope.childId || session?.Status !== 'Active' || offline) {
      setPause(null);
      setPauseUpdatedAt(0);
      setDndStates([]);
      return;
    }
    try {
      const [p, d] = await Promise.all([
        API.getPause(scope.jobId, scope.childId, { signal }),
        API.getDndStates(scope.jobId, scope.childId, { signal }),
      ]);
      if (signal?.aborted) return;
      setPause(p ?? null);
      setPauseUpdatedAt(Date.now());
      setDndStates(Array.isArray(d) ? d : []);
    } catch {
      // Preserve last known state
    }
  }, [scope.jobId, scope.childId, session?.Status, offline]);

  useEffect(() => {
    const controller = new AbortController();
    Promise.resolve().then(() => refreshPauseAndDnd(controller.signal));
    return () => controller.abort();
  }, [refreshPauseAndDnd, session?.IsPaused, pause?.Status]);

  const media = useMonitoringMedia(
    scope.jobId,
    scope.childId,
    !scopeLoading && Boolean(scope.jobId),
    session?.Status ?? 'none',
  );

  // Guard: useMonitoring returns undefined when scopeOk is false (missing job/child).
  // Placed AFTER all hooks so React hook order is invariant across renders.
  if (!monitoring) {
    return null;
  }

  // ---- Booking Session Monitoring: end with confirmation -------------------

  const handleEndBooking = async () => {
    if (!isParent || !bookingSessionActive) return;
    setEndConfirm('booking');
  };

  const confirmEndBooking = async () => {
    setEndingBooking(true);
    setEndConfirm(null);
    try {
      const ok = await end();
      if (ok) {
        toast.success('Booking monitoring ended.');
      }
    } catch {
      toast.error('Could not end booking monitoring. Please try again.');
    } finally {
      setEndingBooking(false);
    }
  };

  // ---- Independent Nursery Phone Monitoring: end with confirmation ---------

  const handleEndIndependent = async () => {
    if (!isParent || !independent.isActive) return;
    setEndConfirm('independent');
  };

  const confirmEndIndependent = async () => {
    setEndingIndependent(true);
    setEndConfirm(null);
    try {
      const ok = await independent.stopSession();
      if (ok) {
        toast.success('Nursery Phone monitoring ended.');
      }
    } catch {
      toast.error('Could not end Nursery Phone monitoring. Please try again.');
    } finally {
      setEndingIndependent(false);
    }
  };

  const cancelEndConfirm = () => setEndConfirm(null);

  const handleCopyCode = async () => {
    if (!independent.pairingCode) return;
    try {
      await navigator.clipboard?.writeText(independent.pairingCode);
      setCopiedCode(true);
      setTimeout(() => setCopiedCode(false), 2000);
    } catch {
      /* clipboard optional */
    }
  };

  // Feed source selection
  const hasBookingFeed = Boolean(scope.jobId && bookingSessionActive);
  const hasIndependentFeed = Boolean(independent.isActive);
  const bothActive = hasBookingFeed && hasIndependentFeed;

  const activeFeedSource =
    preferredFeed === 'independent' && hasIndependentFeed
      ? 'independent'
      : preferredFeed === 'booking' && hasBookingFeed
        ? 'booking'
        : hasIndependentFeed && !hasBookingFeed
          ? 'independent'
          : hasBookingFeed
            ? 'booking'
            : hasIndependentFeed
              ? 'independent'
              : 'none';

  const stageProps =
    activeFeedSource === 'independent'
      ? {
          status: independent.mediaStatus,
          media: independent.media?.Configured ? independent.media : null,
          canPublish: Boolean(independent.media?.CanPublish),
          reason: independent.media?.Reason,
          childName: independent.session?.ChildName || scope.childName,
        }
      : activeFeedSource === 'booking'
        ? {
            status: media.status,
            media: media.media,
            canPublish: media.canPublish,
            reason: media.reason,
            childName: scope.childName,
          }
        : {
            status: 'no-session',
            media: null,
            canPublish: false,
            reason: isParent
              ? 'Start booking monitoring or pair a Nursery Phone below to view live video.'
              : 'Live video appears once the booking monitoring session is active.',
            childName: scope.childName,
          };

  const overallState = session?.IsPaused
    ? 'paused'
    : bookingSessionActive || independent.isActive
      ? 'active'
      : starting || independent.pairingCode
        ? 'configuring'
        : 'inactive';

  const overallLabel =
    overallState === 'paused'
      ? 'Paused'
      : overallState === 'active'
        ? 'Active'
        : overallState === 'configuring'
          ? 'Setting Up'
          : 'Inactive';

  const nurseryStatusLabel = independent.isActive
    ? independent.session?.DeviceConnected
      ? 'Connected'
      : wasDeviceConnected
        ? 'Disconnected'
        : 'Waiting for phone'
    : independent.pairingCode
      ? 'PIN Ready'
      : 'Not paired';

  return (
    <div className={styles.screenContainer}>
      <header className={styles.topNav}>
        <BackButton />
        <h1 className={styles.pageTitle}>Baby Monitoring</h1>
        <button
          type="button"
          className={styles.iconBtn}
          aria-label="Monitoring settings"
          aria-haspopup="dialog"
          aria-expanded={settingsOpen}
          onClick={() => setSettingsOpen(true)}
        >
          <SettingsIcon />
        </button>
      </header>

      {/* A. Monitoring Overview */}
      <section className={styles.card} aria-label="Monitoring overview">
        <div className={styles.cardHeader}>
          <div>
            <p className={styles.cardEyebrow}>Overview</p>
            <h2 className={styles.cardTitle}>
              {scope.childName ? `Monitoring ${scope.childName}` : 'Baby Monitoring'}
            </h2>
          </div>
          <span className={styles.statusBadge} data-state={overallState}>
            <span className={styles.statusDot} aria-hidden="true" />
            {overallLabel}
          </span>
        </div>

        <div className={styles.overviewGrid}>
          <div className={styles.overviewItem}>
            <span className={styles.overviewItemLabel}>Booking Session</span>
            <span className={styles.overviewItemValue}>
              {bookingSessionActive
                ? session?.IsPaused
                  ? 'Paused'
                  : `Active (#${scope.jobId})`
                : scope.jobId
                  ? `Ready (#${scope.jobId})`
                  : 'No active booking'}
            </span>
          </div>
          {isParent ? (
            <div className={styles.overviewItem}>
              <span className={styles.overviewItemLabel}>Nursery Phone</span>
              <span className={styles.overviewItemValue}>{nurseryStatusLabel}</span>
            </div>
          ) : (
            <div className={styles.overviewItem}>
              <span className={styles.overviewItemLabel}>Role</span>
              <span className={styles.overviewItemValue}>Caregiver (View Only)</span>
            </div>
          )}
        </div>
      </section>

      {/* B. Child Selection */}
      <section className={styles.card} aria-label="Child selection">
        <div className={styles.cardHeader}>
          <div>
            <p className={styles.cardEyebrow}>Selected Child</p>
            <h2 className={styles.cardTitle}>Who are you monitoring?</h2>
          </div>
        </div>

        <div className={styles.childRow}>
          <span className={styles.childAvatar} aria-hidden="true">
            {childPictureUrl && childPictureError !== childPictureUrl ? (
              <img
                className={styles.childAvatarImg}
                src={getAvatarUrl(childPictureUrl, 'Children')}
                alt=""
                onError={() => setChildPictureError(childPictureUrl)}
              />
            ) : (
              (scope.childName || 'C').trim().charAt(0).toUpperCase()
            )}
          </span>
          <div className={styles.childMeta}>
            <p className={styles.childName}>{scope.childName || 'No child selected'}</p>
            <p className={styles.childSub}>
              {scope.jobId
                ? `Active booking #${scope.jobId}`
                : isParent
                  ? 'Standalone monitoring available anytime'
                  : 'Waiting for an active booking'}
            </p>
          </div>
        </div>

        {isParent && childOptions.length > 1 ? (
          <div className={styles.childPills} role="group" aria-label="Choose child">
            {childOptions.map((child) => (
              <button
                key={child.childId}
                type="button"
                className={styles.childChip}
                data-selected={String(child.childId) === String(effectiveChildId) ? 'true' : 'false'}
                onClick={() => setSelectedChildId(String(child.childId))}
              >
                {child.childName}
                {child.activeJobId ? ' • Booking' : ''}
              </button>
            ))}
          </div>
        ) : null}
      </section>

      {/* C. Video & Audio Stage */}
      <section className={styles.stageWrapper} aria-label="Live video stage">
        {bothActive ? (
          <div className={styles.sourceSwitcher} role="group" aria-label="Live feed source">
            <button
              type="button"
              className={styles.sourceBtn}
              data-active={activeFeedSource === 'booking' ? 'true' : 'false'}
              onClick={() => setPreferredFeed('booking')}
            >
              Booking Feed
            </button>
            <button
              type="button"
              className={styles.sourceBtn}
              data-active={activeFeedSource === 'independent' ? 'true' : 'false'}
              onClick={() => setPreferredFeed('independent')}
            >
              Nursery Phone Feed
            </button>
          </div>
        ) : null}

        <div
          className={styles.stageFrame}
          data-live={stageProps.status === 'ready' ? 'true' : 'false'}
        >
          <MonitoringMediaPanel
            status={stageProps.status}
            media={stageProps.media}
            canPublish={stageProps.canPublish}
            reason={stageProps.reason}
            childName={stageProps.childName}
            variant="card"
            onTransportChange={setTransport}
          />
        </div>
        {scope.childId && (
          <div style={{ display: 'flex', justifyContent: 'flex-end', marginTop: '10px' }}>
            <button
              type="button"
              onClick={async () => {
                try {
                  await API.triggerManualSoothingPlayback(scope.childId);
                  toast?.showToast?.('Soothing media playback triggered on the nursery device.', 'success');
                } catch (err) {
                  toast?.showToast?.(err?.message || 'Could not trigger soothing media playback.', 'error');
                }
              }}
              style={{
                padding: '8px 14px',
                borderRadius: '10px',
                border: '1px solid var(--color-border, #d1d5db)',
                background: 'var(--color-surface)',
                color: 'var(--color-text)',
                fontSize: '12px',
                fontWeight: 700,
                cursor: 'pointer',
              }}
            >
              Play Soothing Media on Nursery Device
            </button>
          </div>
        )}
      </section>

      {/* D. Booking Session Monitoring */}
      <section className={styles.card} aria-label="Booking session monitoring">
        <div className={styles.cardHeader}>
          <div>
            <p className={styles.cardEyebrow}>Active Booking</p>
            <h2 className={styles.cardTitle}>Booking Session Monitoring</h2>
          </div>
          <span
            className={styles.statusBadge}
            data-state={bookingSessionActive ? (session?.IsPaused ? 'paused' : 'active') : 'inactive'}
          >
            {bookingSessionActive ? (session?.IsPaused ? 'Paused' : 'Active') : 'Inactive'}
          </span>
        </div>

        {scopeLoading ? (
          <p className={styles.noteBanner} role="status">
            Checking active booking sessions...
          </p>
        ) : !scope.jobId ? (
          <p className={styles.noteBanner} role="status">
            {isParent
              ? 'No active babysitting booking for this child right now. You can still use Nursery Phone monitoring below.'
              : 'No active babysitting session is in progress right now.'}
          </p>
        ) : (
          <>
            <div className={styles.infoList}>
              <div className={styles.infoRow}>
                <span className={styles.infoLabel}>Booking ID</span>
                <span className={styles.infoValue}>#{scope.jobId}</span>
              </div>
              <div className={styles.infoRow}>
                <span className={styles.infoLabel}>Child</span>
                <span className={styles.infoValue}>{scope.childName || 'Child'}</span>
              </div>
              <div className={styles.infoRow}>
                <span className={styles.infoLabel}>Audio &amp; Video</span>
                <span className={styles.infoValue}>
                  {stageProps.canPublish ? 'Two-way enabled' : 'Viewer mode'}
                </span>
              </div>
            </div>

            {error ? (
              <p role="alert" className={styles.errorBanner}>
                {error}
              </p>
            ) : null}

            {(incident || session?.IsPaused || pause?.Status === 'Requested') ? (
              <MonitoringStatusBar
                session={session}
                incident={incident}
                pause={pause}
                dndStates={dndStates}
                offline={false}
                currentUserId={userId}
                showPauseAndDnd={false}
                compact
              />
            ) : null}

            {!bookingSessionActive ? (
              <button
                type="button"
                className={styles.primaryBtn}
                disabled={starting}
                onClick={start}
              >
                {starting ? 'Starting session...' : 'Start booking monitoring'}
              </button>
            ) : null}

            {isParent && bookingSessionActive ? (
              <>
                <button
                  type="button"
                  className={styles.secondaryBtn}
                  onClick={() => setSettingsOpen(true)}
                >
                  {session?.IsPaused ? 'Resume or manage pause & guardians' : 'Pause, DND & guardian settings'}
                </button>
                <button
                  type="button"
                  className={styles.dangerBtn}
                  onClick={handleEndBooking}
                  disabled={endingBooking}
                >
                  {endingBooking ? 'Ending session...' : 'End Monitoring'}
                </button>
              </>
            ) : null}
          </>
        )}
      </section>

      {/* E. Standalone Nursery Phone Monitoring (Parent-only) */}
      {isParent ? (
        <section className={styles.card} aria-label="Nursery phone monitoring">
          <div className={styles.cardHeader}>
            <div>
              <p className={styles.cardEyebrow}>Standalone • No Booking Needed</p>
              <h2 className={styles.cardTitle}>Nursery Phone</h2>
            </div>
            <span
              className={styles.statusBadge}
              data-state={
                independent.isActive
                  ? independent.session?.DeviceConnected
                    ? 'active'
                    : wasDeviceConnected
                      ? 'disconnected'
                      : 'waiting'
                  : independent.pairingCode
                    ? 'configuring'
                    : 'inactive'
              }
            >
              {nurseryStatusLabel}
            </span>
          </div>

          {independent.error ? (
            <p role="alert" className={styles.errorBanner}>
              {independent.error}
            </p>
          ) : null}

          {independent.isActive ? (
            <>
              <div className={styles.infoList}>
                <div className={styles.infoRow}>
                  <span className={styles.infoLabel}>Child</span>
                  <span className={styles.infoValue}>
                    {independent.session?.ChildName || scope.childName || 'Child'}
                  </span>
                </div>
                <div className={styles.infoRow}>
                  <span className={styles.infoLabel}>Device Status</span>
                  <span className={styles.infoValue}>
                    {independent.session?.DeviceConnected
                      ? 'Connected & streaming'
                      : wasDeviceConnected
                        ? 'Disconnected'
                        : 'Waiting for nursery phone'}
                  </span>
                </div>
              </div>

              <p className={styles.cardBody}>
                Nursery Phone monitoring stays active until you stop it (pause is available only for booking sessions).
              </p>

              {independent.incident ? (
                <div className={styles.incidentCard} role="alert">
                  <p className={styles.incidentText}>
                    Baby cry detected · {new Date(independent.incident.DetectedAtUtc).toLocaleTimeString()}
                  </p>
                  <button
                    type="button"
                    className={styles.resolveBtn}
                    onClick={independent.resolveIncident}
                  >
                    Mark resolved
                  </button>
                </div>
              ) : null}

              <button
                type="button"
                className={styles.dangerBtn}
                onClick={handleEndIndependent}
                disabled={endingIndependent || independent.busy}
              >
                {endingIndependent ? 'Ending...' : 'End Monitoring'}
              </button>
            </>
          ) : (
            <>
              <p className={styles.cardBody}>
                Place a spare phone in the nursery, open{' '}
                <Link className={styles.inlineLink} to="/monitor-device">
                  /monitor-device
                </Link>
                , and enter the one-time PIN below. Camera and microphone permissions are requested on that phone after pairing.
              </p>

              {independent.pairingCode ? (
                <div className={styles.pairingBox}>
                  <p className={styles.pairingLabel}>One-Time Pairing PIN (5 min expiry)</p>
                  <output className={styles.pairingCode} aria-label="Pairing code">
                    {independent.pairingCode}
                  </output>
                  <p className={styles.pairingHint}>
                    Enter this PIN on the nursery phone at <strong>/monitor-device</strong> for{' '}
                    <strong>{scope.childName || 'your child'}</strong>.
                  </p>
                  <button
                    type="button"
                    className={styles.secondaryBtn}
                    onClick={handleCopyCode}
                  >
                    {copiedCode ? 'PIN copied' : 'Copy pairing PIN'}
                  </button>
                </div>
              ) : null}

              <button
                type="button"
                className={styles.primaryBtn}
                onClick={() => independent.generateCode(effectiveChildId)}
                disabled={independent.busy || !effectiveChildId}
              >
                {independent.busy
                  ? 'Generating PIN...'
                  : independent.pairingCode
                    ? 'Generate new pairing PIN'
                    : `Generate pairing PIN${scope.childName ? ` for ${scope.childName}` : ''}`}
              </button>
            </>
          )}
        </section>
      ) : null}

      {/* F. Feeding Recordings */}
      {scope.jobId && scope.childId ? (
        <section className={styles.recordedSection} aria-label="Feeding recordings">
          <p className={styles.recordedSectionEyebrow}>What has been recorded</p>
          <FeedingRecordingsPanel jobId={scope.jobId} childId={scope.childId} />
        </section>
      ) : null}

      <MonitoringSettingsModal
        open={settingsOpen}
        onClose={() => setSettingsOpen(false)}
        role={role}
      >
        {isParent && scope.jobId && scope.childId ? (
          <Phase7FamilyPanel
            jobId={scope.jobId}
            childId={scope.childId}
            sessionActive={bookingSessionActive && apiReachable}
            pause={pause}
            pauseUpdatedAt={pauseUpdatedAt}
            dndStates={dndStates}
            refreshMonitoring={refreshPauseAndDnd}
          />
        ) : null}
      </MonitoringSettingsModal>

      {/* End Monitoring confirmation dialog */}
      {endConfirm === 'booking' ? (
        <section className={styles.confirmOverlay} role="dialog" aria-modal="true" aria-labelledby="confirm-end-booking-title">
          <div className={styles.confirmCard}>
            <h3 id="confirm-end-booking-title" className={styles.confirmTitle}>End Monitoring?</h3>
            <p className={styles.confirmBody}>
              End the booking monitoring session for <strong>{scope.childName || 'this child'}</strong>. The nursery camera will stop and the session will be marked Ended.
            </p>
            <div className={styles.confirmActions}>
              <button type="button" className={styles.confirmCancelBtn} onClick={cancelEndConfirm} disabled={endingBooking}>
                Cancel
              </button>
              <button type="button" className={styles.dangerBtn} onClick={confirmEndBooking} disabled={endingBooking}>
                {endingBooking ? 'Ending...' : 'End Monitoring'}
              </button>
            </div>
          </div>
        </section>
      ) : endConfirm === 'independent' ? (
        <section className={styles.confirmOverlay} role="dialog" aria-modal="true" aria-labelledby="confirm-end-independent-title">
          <div className={styles.confirmCard}>
            <h3 id="confirm-end-independent-title" className={styles.confirmTitle}>End Monitoring?</h3>
            <p className={styles.confirmBody}>
              End the Nursery Phone monitoring session for <strong>{independent.session?.ChildName || scope.childName || 'this child'}</strong>. The pairing will be revoked and the device will be disconnected.
            </p>
            <div className={styles.confirmActions}>
              <button type="button" className={styles.confirmCancelBtn} onClick={cancelEndConfirm} disabled={endingIndependent}>
                Cancel
              </button>
              <button type="button" className={styles.dangerBtn} onClick={confirmEndIndependent} disabled={endingIndependent}>
                {endingIndependent ? 'Ending...' : 'End Monitoring'}
              </button>
            </div>
          </div>
        </section>
      ) : null}

      {isParent ? <ParentBottomNav /> : <BabysitterBottomNav />}
    </div>
  );
}
