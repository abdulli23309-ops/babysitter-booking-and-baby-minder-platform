import { useState, useEffect, useMemo, useRef } from 'react';
import { useNavigate, useLocation, useParams } from 'react-router-dom';
import Modal from '../../components/ui/Modal';
import Button from '../../components/ui/Button';
import LoadingSpinner from '../../components/ui/LoadingSpinner';
import { useToast } from '../../components/ui/ToastContext';
import { getAvatarUrl } from '../../utils/imageUtils';
import { API } from '../../services/api';
import useMonitoring from '../../hooks/useMonitoring';
import MonitoringStatusBar from '../../components/monitoring/MonitoringStatusBar';
import FeedingRecordingsPanel from '../../components/monitoring/FeedingRecordingsPanel';
import { formatLocalDate } from '../../utils/dateUtils';
import { AVAILABLE_TASKS, resolveTaskLabel } from '../../utils/assignedTasks';
import ParentBottomNav from '../../components/layout/ParentBottomNav';
import AssignedTasksCard from '../../components/ui/AssignedTasksCard';
import ParentInstructionsPanel from './ParentInstructionsPanel';
import TaskEvidencePanel from '../../components/monitoring/TaskEvidencePanel';
import styles from './live-session.module.css';
const formatChildren = (job) => {
  const list = job?.Children ?? job?.children ?? [];
  if (list.length === 0) {
    return job?.ChildName ? `👶 Caring for: ${job.ChildName}` : '';
  }
  if (list.length === 1) {
    return `👶 Caring for: ${list[0].ChildName}`;
  }
  return `👶 Caring for ${list.length} children: ${list.map(c => c.ChildName).join(', ')}`;
};


export default function ParentActiveJobScreen() {
  const navigate = useNavigate();
  const location = useLocation();
  const { jobId: routeJobId } = useParams();
  const toast = useToast();

  const passedJob = location.state?.job;
  const numericJobId = routeJobId
    ? parseInt(routeJobId, 10)
    : passedJob?.Job_ID ?? passedJob?.jobId ?? null;

  const [job, setJob] = useState(passedJob ?? null);
  const [loading, setLoading] = useState(() => !passedJob && Boolean(numericJobId));

  const [showEndConfirm, setShowEndConfirm] = useState(false);
  const [ending, setEnding] = useState(false);
  const [endError, setEndError] = useState(null);
  const [imgError, setImgError] = useState(false);

  // ── Active-job task management (Phase 2B) ──
  const [taskManagingChildId, setTaskManagingChildId] = useState(null);
  const [taskLoading, setTaskLoading] = useState(false);
  const [taskError, setTaskError] = useState(null);
  const [taskSuccess, setTaskSuccess] = useState(null);
  const [paymentStatus, setPaymentStatus] = useState(null);
  const [paymentLoading, setPaymentLoading] = useState(false);
  const [paymentMethod, setPaymentMethod] = useState('SimulatedCard');
  const [paying, setPaying] = useState(false);
  const [paymentError, setPaymentError] = useState(null);
  const [extBusy, setExtBusy] = useState(false);
  const [reassurances, setReassurances] = useState([]);
  const lastReassuranceIdRef = useRef(null);

  const refreshJob = async () => {
    if (!numericJobId) return;
    try {
      const data = await API.getJobDetails(numericJobId);
      if (data) setJob((prev) => ({ ...(prev || {}), ...data }));
    } catch {
      /* refresh best-effort; the last known state remains on screen */
    }
  };

  const handleAddTask = async (childId, taskId) => {
    if (!numericJobId) return;
    setTaskLoading(true);
    setTaskError(null);
    setTaskSuccess(null);
    try {
      // Read current tasks for the child, append the new task, write back.
      const current = job?.ChildTasks ?? job?.childTasks ?? [];
      const entry = Array.isArray(current)
        ? current.find((e) => Number(e.ChildId ?? e.childId) === Number(childId))
        : null;
      const currentTasks = entry ? (entry.Tasks ?? entry.tasks ?? []) : [];
      if (currentTasks.includes(taskId)) {
        setTaskSuccess(`Task already assigned for ${childId}.`);
        await refreshJob();
        return;
      }
      const nextTasks = [...currentTasks, taskId];
      await API.updateJobTasks(numericJobId, childId, nextTasks);
      setTaskSuccess(`Task added for ${childId}.`);
      await refreshJob();
    } catch (err) {
      const msg = err?.response?.data?.message || err?.message || 'Failed to add task.';
      setTaskError(msg);
    } finally {
      setTaskLoading(false);
    }
  };

  const handleRemoveTask = async (childId, taskId) => {
    if (!numericJobId) return;
    setTaskLoading(true);
    setTaskError(null);
    setTaskSuccess(null);
    try {
      // Read current tasks for the child, remove the target, write back.
      const current = job?.ChildTasks ?? job?.childTasks ?? [];
      const entry = Array.isArray(current)
        ? current.find((e) => Number(e.ChildId ?? e.childId) === Number(childId))
        : null;
      const currentTasks = entry ? (entry.Tasks ?? entry.tasks ?? []) : [];
      const nextTasks = currentTasks.filter((t) => t !== taskId);
      await API.updateJobTasks(numericJobId, childId, nextTasks);
      setTaskSuccess(`Task removed for ${childId}.`);
      await refreshJob();
    } catch (err) {
      const msg = err?.response?.data?.message || err?.message || 'Failed to remove task.';
      setTaskError(msg);
    } finally {
      setTaskLoading(false);
    }
  };

  const clearTaskFeedback = () => {
    setTaskError(null);
    setTaskSuccess(null);
  };

  // Poll sitter reassurance messages for this active booking (MON-005).
  useEffect(() => {
    const activeJobId = job?.Job_ID ?? numericJobId;
    if (!activeJobId) return undefined;
    let cancelled = false;
    const loadReassurances = () => {
      API.getQuickReassurance(activeJobId)
        .then((res) => {
          if (cancelled || !Array.isArray(res?.messages)) return;
          setReassurances(res.messages);
          const newest = res.messages[0];
          const newestId = newest?.reassuranceId ?? null;
          if (newestId != null) {
            if (lastReassuranceIdRef.current != null && newestId !== lastReassuranceIdRef.current) {
              toast?.success?.(`${newest.sitterName || 'Babysitter'}: ${newest.messageText}`);
            }
            lastReassuranceIdRef.current = newestId;
          }
        })
        .catch(() => { /* keep previous messages */ });
    };
    loadReassurances();
    const timer = setInterval(loadReassurances, 5000);
    return () => {
      cancelled = true;
      clearInterval(timer);
    };
  }, [job?.Job_ID, numericJobId, toast]);

  // Hydrate from the API: location.state.job is only a fast-paint
  // snapshot (it can be stale, e.g. missing SessionStartedAt), so
  // always refresh from the API when the URL has a job id.
  useEffect(() => {
    if (!numericJobId) return undefined;
    let isMounted = true;
    (async () => {
      try {
        const data = await API.getJobDetails(numericJobId);
        if (isMounted) {
          setJob((prev) => ({ ...(prev || {}), ...(data || {}) }));
        }
      } catch {
        if (isMounted) setJob(null);
      } finally {
        if (isMounted) setLoading(false);
      }
    })();
    return () => {
      isMounted = false;
    };
  }, [numericJobId]);

  // Phase 5C: Refresh job details periodically during In Progress so CryCount updates live
  useEffect(() => {
    if (!numericJobId || job?.Status !== 'In Progress') return undefined;
    let isMounted = true;
    const timer = setInterval(async () => {
      try {
        const data = await API.getJobDetails(numericJobId);
        if (isMounted && data) {
          setJob((prev) => ({ ...(prev || {}), ...data }));
        }
      } catch {
        // non-blocking
      }
    }, 15000);
    return () => {
      isMounted = false;
      clearInterval(timer);
    };
  }, [numericJobId, job?.Status]);

  // Phase 4C: Load simulated payment status & receipt for this booking
  useEffect(() => {
    if (!numericJobId) return undefined;
    let isMounted = true;
    queueMicrotask(() => {
      if (isMounted) setPaymentLoading(true);
    });
    (async () => {
      try {
        const res = await API.getJobPaymentStatus(numericJobId);
        if (isMounted) {
          setPaymentStatus(res || null);
          setPaymentError(null);
        }
      } catch {
        if (isMounted) setPaymentStatus(null);
      } finally {
        if (isMounted) setPaymentLoading(false);
      }
    })();
    return () => {
      isMounted = false;
    };
  }, [numericJobId, job?.ExtendedMinutes, job?.Payment]);

  const handleSimulatePayment = async () => {
    if (!numericJobId || paying) return;
    setPaying(true);
    setPaymentError(null);
    try {
      const tx = await API.simulateJobPayment(numericJobId, { PaymentMethod: paymentMethod });
      setPaymentStatus((prev) => ({
        ...(prev || {}),
        JobId: numericJobId,
        IsPaid: true,
        IsSimulated: true,
        Transaction: tx,
      }));
      toast?.success?.(`Simulated payment recorded (${tx?.ReferenceCode || 'OK'})`);
    } catch (err) {
      const msg = err?.message || 'Simulated payment failed.';
      setPaymentError(msg);
      toast?.error?.(msg);
    } finally {
      setPaying(false);
    }
  };

  const formatTime = (totalSeconds) => {
    const h = String(Math.floor(totalSeconds / 3600)).padStart(2, '0');
    const m = String(Math.floor((totalSeconds % 3600) / 60)).padStart(2, '0');
    const s = String(totalSeconds % 60).padStart(2, '0');
    return `${h}:${m}:${s}`;
  };

  // Tick clock for the 4-state live timer.
  const [tick, setTick] = useState(() => Date.now());
  useEffect(() => {
    if (job?.Status !== 'In Progress' || !job?.SessionStartedAt) return undefined;
    const t = setInterval(() => setTick(Date.now()), 1000);
    return () => clearInterval(t);
  }, [job?.Status, job?.SessionStartedAt]);

  // ==================================================================
  // Children are fixed by the BOOKING (JobChildren)
  // ------------------------------------------------------------------
  // In multi-child jobs, the parent can select which child to view
  // monitoring status and feeding recordings for.
  // Memoised: this array is a dependency of the paired-device effect below,
  // so an inline `?? []` would re-create it every render and re-fire the
  // effect each time.
  const sessionChildren = useMemo(
    () => job?.Children ?? job?.children ?? [],
    [job]
  );
  const childParam = Number(new URLSearchParams(location.search).get('childId'))
    || Number(location.state?.childId)
    || null;
  const [selectedChildId, setSelectedChildId] = useState(() => childParam);
  const [pairedChildId, setPairedChildId] = useState(null);

  useEffect(() => {
    let alive = true;
    API.getAccessibleMonitoringScopes().then((scopes) => {
      if (!alive) return;
      const list = Array.isArray(scopes) ? scopes : [];
      const paired = list.find((s) => s.HasPairedDevice && sessionChildren.some((c) => Number(c.Child_ID ?? c.ChildId) === s.ChildId));
      if (paired) {
        setPairedChildId(paired.ChildId);
        setSelectedChildId((curr) => curr ?? paired.ChildId);
      }
    }).catch(() => { /* safe ignore */ });
    return () => { alive = false; };
  }, [sessionChildren]);

  const handleSelectChild = (cId) => {
    setSelectedChildId(cId);
    try {
      const params = new URLSearchParams(location.search);
      params.set('childId', String(cId));
      navigate({ search: params.toString() }, { replace: true });
    } catch {
      // safe fallback
    }
  };

  // EXPLICIT selection. A single-child booking IS the selection; a
  // multi-child job requires the parent to tap a child above (or auto-selects
  // the authoritative paired child from the backend). There is no
  // silent "first child" fallback: attributing monitoring status and
  // feeding recordings to child #1 by default is how the wrong child's
  // data gets presented as if it were the selected one.
  const activeSelectedChild = sessionChildren.length === 1
    ? sessionChildren[0]
    : sessionChildren.find(
        (c) => Number(c.Child_ID ?? c.ChildId) === Number(selectedChildId)
      ) || null;

  const monitorChildId = activeSelectedChild?.Child_ID ?? null;
  const monitorChildName = activeSelectedChild?.ChildName ?? job?.ChildName ?? null;

  // CHILD MONITORING is a SEPARATE fact from the babysitting session: the
  // session stays In Progress while the monitoring connection can be Lost,
  // paused, or not started at all. This shared hook reads it from the server, so
  // the two states can be shown apart instead of the parent having to leave the
  // session screen to find out. autoStart is deliberately OFF: this screen never
  // creates a monitoring session, it only reports the one the monitoring flow
  // owns.
  const monitoring = useMonitoring({
    jobId: numericJobId,
    childId: monitorChildId,
    role: 'parent',
  });

  const handleEndSession = async (jobId) => {
    setEnding(true);
    setEndError(null);
    try {
      await API.updateJobStatus(jobId, 'Completed');
      toast.success('Babysitting session completed!');
      navigate(`/job-review/${jobId}`);
    } catch (err) {
      const status = err?.response?.status;
      if (status === 400 || status === 500 || status === 504) {
        setEndError('Could not end session. Please try again.');
      } else {
        setEndError('Something went wrong. Please try again.');
      }
    } finally {
      setEnding(false);
    }
  };

  // ── 4-state live timer: READ block + state computation ──
  const status = job?.Status || '';
  const sessionStart = job?.SessionStartedAt ? new Date(job.SessionStartedAt).getTime() : null;
  const now = tick;
  const lastSlotEnd = job?.SlotTimes?.length ? job.SlotTimes[job.SlotTimes.length - 1].EndTime : null;
  const effectiveEnd = job?.EffectiveEndTime || lastSlotEnd;
  const scheduledEnd = (job?.JobDate && effectiveEnd)
    ? new Date(`${job.JobDate.split('T')[0]}T${effectiveEnd}`).getTime() : null;

  const FIFTEEN_MIN_MS = 15 * 60 * 1000;
  const remaining = scheduledEnd != null ? scheduledEnd - now : null;

  let timerDisplay;
  let timerColor;
  let dotColor;
  let timerCaption;
  let exceededBanner;

  if (status !== 'In Progress' || !sessionStart) {
    // State 1 — session not started.
    timerDisplay = 'Session not started';
    timerColor = { color: 'var(--color-text-faint)' };
    dotColor = { background: 'var(--color-text-faint)' };
    timerCaption = '';
    exceededBanner = null;
  } else if (remaining == null) {
    // Active but no scheduled end available — show elapsed, no end-time caption.
    const elapsedSec = Math.floor((now - sessionStart) / 1000);
    timerDisplay = formatTime(elapsedSec);
    timerColor = undefined;
    dotColor = undefined;
    timerCaption = 'Ends at —';
    exceededBanner = null;
  } else if (remaining > FIFTEEN_MIN_MS) {
    // State 2 — active, more than 15 min remaining.
    const elapsedSec = Math.floor((now - sessionStart) / 1000);
    timerDisplay = formatTime(elapsedSec);
    timerColor = undefined;
    dotColor = undefined;
    timerCaption = `Ends at ${new Date(scheduledEnd).toLocaleTimeString('en-US', { hour: 'numeric', minute: '2-digit' })}`;
    exceededBanner = null;
  } else if (remaining >= 0) {
    // State 3 — active, 0–15 min remaining (wrap up soon).
    const elapsedSec = Math.floor((now - sessionStart) / 1000);
    timerDisplay = formatTime(elapsedSec);
    timerColor = undefined;
    dotColor = { background: '#F59E0B' };
    timerCaption = `Ends in ${formatTime(Math.ceil(remaining / 1000))} — wrap up soon`;
    exceededBanner = null;
  } else {
    // State 4 — exceeded scheduled time.
    const overtimeSec = Math.floor((now - scheduledEnd) / 1000);
    timerDisplay = `+${formatTime(overtimeSec)}`;
    timerColor = { color: '#DC2626' };
    dotColor = { background: '#DC2626' };
    timerCaption = 'Session exceeded scheduled time';
    exceededBanner = (
      <div className={styles.exceededBanner}>
        ⚠ This session is running past its scheduled time. Please end the session as soon as possible.
      </div>
    );
  }

  // Guard: no job to display yet (fetch failed, no id in URL,
  // or navigation lost state). Never crash the whole screen.
  if (!job) {
    return (
      <div style={{
        minHeight: '100vh',
        display: 'flex',
        alignItems: 'center',
        justifyContent: 'center',
        flexDirection: 'column',
        gap: 12,
        padding: 24,
        textAlign: 'center',
      }}>
        <div style={{ fontSize: 42 }}>🔍</div>
        <h2 style={{ margin: 0, fontSize: 18, fontWeight: 700 }}>
          No active session found
        </h2>
        <p style={{ margin: 0, fontSize: 14, color: 'var(--color-text-muted)' }}>
          This job may have ended or the link is stale.
        </p>
        <button
          type="button"
          onClick={() => navigate('/my-jobs')}
          style={{
            marginTop: 8,
            padding: '10px 18px',
            borderRadius: 12,
            border: 'none',
            background: 'var(--color-primary)',
            color: 'var(--color-text-inverse)',
            fontSize: 14,
            fontWeight: 600,
            cursor: 'pointer',
          }}
        >
          Back to My Jobs
        </button>
      </div>
    );
  }

  const sitterName = job.SitterName || 'Caregiver';
  const childName = job.ChildName || 'Child';
  const childAge = job.ChildAge;
  // Multi-child: with 2+ children a single-child chip would only ever name the
  // first one, so the dedicated "Children in this session" list below is the one
  // place that names them all.
  const childCount = sessionChildren.length;
  const showPrimaryChip = childCount <= 1;
  const locationName = job.City || 'Location unavailable';
  const sitterIdText = job.SitterCode || `ID: PK-${String(job.Job_ID ?? 0).padStart(5, '0')}`;

  // Session date + booked window: the same two facts the sitter's
  // active-session screen shows, taken from the job the API already returned.
  const careSlotTimes = Array.isArray(job.SlotTimes) ? job.SlotTimes : [];
  const careTimeRange = careSlotTimes.length > 0
    ? `${String(careSlotTimes[0].StartTime || '').slice(0, 5)} - ${String(careSlotTimes[careSlotTimes.length - 1].EndTime || '').slice(0, 5)}`
    : ((job.StartTime || job.EndTime)
      ? `${String(job.StartTime || '').slice(0, 5)} - ${String(job.EndTime || '').slice(0, 5)}`
      : 'Full session');
  const sessionDateLabel = job.JobDate ? formatLocalDate(job.JobDate) : 'Date unavailable';

  const resolvedAvatar = getAvatarUrl(job.SitterPicture, 'Sitters');

  // Phase 8: the monitoring entry point needs the real Child_ID. It comes from
  // the job's own child list (resolved above, before the early returns) - never
  // from a URL or a guess. With several children the first is offered; the
  // monitoring flow itself owns any per-child choice.
  const openMonitoring = () => {
    if (!monitorChildId) return;
    navigate('/baby-monitoring', {
      state: {
        jobId: job.Job_ID ?? job.jobId,
        childId: monitorChildId,
        childName: monitorChildName ?? childName,
      },
    });
  };

  if (loading) {
    return (
      <div
        style={{
          minHeight: '100vh',
          display: 'flex',
          justifyContent: 'center',
          alignItems: 'center',
        }}
      >
        <LoadingSpinner size="lg" label="Loading session..." />
      </div>
    );
  }

  if (!job) {
    return (
      <div
        style={{
          minHeight: '100vh',
          display: 'flex',
          flexDirection: 'column',
          justifyContent: 'center',
          padding: '24px 16px',
        }}
      >
        <p style={{ textAlign: 'center', color: 'var(--color-text-secondary)' }}>
          No active session found. Go back to your jobs and open an active booking.
        </p>
        <Button variant="primary" onClick={() => navigate('/my-jobs')}>
          Back to My Jobs
        </Button>
      </div>
    );
  }

  return (
    <div className={styles.sessionContainer}>
      {/* ── Header Actions (Back & End Session option) ── */}
      <div className={styles.topActions}>
        <button
          type="button"
          onClick={() => navigate('/my-jobs')}
          className={styles.backBtn}
          aria-label="Back"
        >
          <svg width="18" height="18" viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="2.4" strokeLinecap="round" strokeLinejoin="round">
            <path d="M15 18l-6-6 6-6" />
          </svg>
        </button>
        <h1 className={styles.screenTitle}>Active Session</h1>
        <button
          type="button"
          onClick={() => setShowEndConfirm(true)}
          className={styles.endSessionPill}
        >
          End Session
        </button>
      </div>

      {/* ── Caregiver Banner Card ── */}
      {reassurances.length > 0 && (
        <section
          data-testid="parent-reassurance-banner"
          role="status"
          style={{
            margin: '0 0 12px',
            padding: '12px 14px',
            borderRadius: '14px',
            background: '#fff7ed',
            border: '1px solid #fdba74',
            color: '#9a3412',
          }}
        >
          <div style={{ fontSize: '12px', fontWeight: 800, marginBottom: '4px' }}>
            Reassurance from {reassurances[0].sitterName || 'Babysitter'}
          </div>
          <div style={{ fontSize: '13px', fontWeight: 600, color: '#7c2d12' }}>
            “{reassurances[0].messageText}”
          </div>
          {reassurances[0].createdAtUtc && (
            <div style={{ fontSize: '11px', color: '#9a3412', marginTop: '4px', opacity: 0.85 }}>
              {(() => {
                const raw = String(reassurances[0].createdAtUtc);
                const iso = raw.endsWith('Z') || raw.includes('+') ? raw : `${raw}Z`;
                return new Date(iso).toLocaleTimeString([], { hour: '2-digit', minute: '2-digit' });
              })()}
            </div>
          )}
        </section>
      )}

      <div className={styles.caregiverCard}>
        <div className={styles.avatarWrapper}>
          {/* PHASE 9.4 - a NULL picture used to render <img src={null}>,
              whose load-error event never fires reliably in browsers, so a
              missing photo showed a broken image instead of the initial.
              The initial fallback now applies whenever there is no usable
              URL (and still after a real 404). */}
          {resolvedAvatar && !imgError ? (
            <img
              src={resolvedAvatar}
              alt={sitterName}
              className={styles.avatarImg}
              onError={() => setImgError(true)}
            />
          ) : (
            <div className={styles.avatarFallback}>
              {sitterName.charAt(0).toUpperCase()}
            </div>
          )}
        </div>

        <div className={styles.caregiverDetails}>
          <h2 className={styles.caregiverName}>{sitterName}</h2>
          <span className={styles.caregiverId}>{sitterIdText}</span>
          {showPrimaryChip && (
            <div className={styles.childPill}>
              <span>👶</span>
              <span>{childName}{childAge != null ? ` (${childAge}y)` : ''}</span>
            </div>
          )}
          {/* Single-child line only: with 2+ children the dedicated
              "Children in this session" list below is the one place that names
              them, so the same list is never stated twice. */}
          {showPrimaryChip && formatChildren(job) ? (
            <p style={{
              marginTop: 6,
              fontSize: 13,
              fontWeight: 400,
              color: 'var(--color-text-muted)',
              background: 'transparent',
              padding: 0,
              borderRadius: 0,
              display: 'inline-block',
            }}>
              {formatChildren(job)}
            </p>
          ) : null}
          {(() => {
            const cryCount = Number(job?.CryCount ?? job?.cryCount ?? 0);
            const childCries = Array.isArray(job?.ChildCryCounts) ? job.ChildCryCounts : [];
            return (
              <div
                data-testid="active-job-cry-count"
                style={{
                  marginTop: 8,
                  padding: '6px 10px',
                  borderRadius: 10,
                  background: cryCount > 0 ? '#fef2f2' : '#f8fafc',
                  border: cryCount > 0 ? '1px solid #fecaca' : '1px solid var(--color-border)',
                  color: cryCount > 0 ? '#991b1b' : 'var(--color-text-secondary)',
                  fontSize: 12,
                  fontWeight: 700,
                }}
              >
                {cryCount > 0
                  ? `🔔 ${cryCount} cry alert${cryCount === 1 ? '' : 's'} recorded`
                  : 'Cry alerts: 0 (no cry incidents)'}
                {childCries.length > 1 && (
                  <span style={{ display: 'block', fontWeight: 500, fontSize: 11, marginTop: 2 }}>
                    {childCries.map((c) => `${c.ChildName}: ${c.CryCount}`).join(' · ')}
                  </span>
                )}
              </div>
            );
          })()}
        </div>
      </div>

      {/* ── Children in this session (Interactive Child Selector) ──
          In multi-child jobs, the parent can select which child to view
          monitoring status and feeding recordings for. */}
      {sessionChildren.length > 1 ? (
        <div className={styles.sessionChildrenCard}>
          <p className={styles.sessionChildrenLabel}>
            Children in this session ({sessionChildren.length}) — Tap to view child
          </p>
          {!monitorChildId ? (
            /* No explicit selection yet: say so rather than silently
               presenting the first child's monitoring state and feeding
               recordings as if they belonged to everyone. */
            <p className={styles.sessionChildrenPrompt} role="status">
              Please select a child to view their monitoring status and recordings.
            </p>
          ) : null}
          <div className={styles.sessionChildrenList} role="tablist" aria-label="Children in this session">
            {sessionChildren.map((c, i) => {
              const cId = Number(c.Child_ID ?? c.ChildId ?? i);
              const isSelected = Number(monitorChildId) === cId;
              const isPaired = Number(pairedChildId) === cId;
              return (
                <button
                  key={cId}
                  type="button"
                  role="tab"
                  aria-selected={isSelected}
                  className={`${styles.sessionChildBtn} ${isSelected ? styles.sessionChildBtnActive : ''}`}
                  onClick={() => handleSelectChild(cId)}
                >
                  <div style={{ display: 'flex', alignItems: 'center', gap: '8px' }}>
                    <span aria-hidden="true">👶</span>
                    <span style={{ fontWeight: 600 }}>{c.ChildName ?? `Child ${cId}`}</span>
                    {c.ChildAge != null ? (
                      <span className={styles.sessionChildAge}>· {c.ChildAge}y</span>
                    ) : null}
                  </div>
                  <div style={{ display: 'flex', alignItems: 'center', gap: '6px' }}>
                    {isPaired && (
                      <span className={styles.sessionChildPairedBadge} title="Phone 2 is paired with this child">
                        📱 Phone 2 Paired
                      </span>
                    )}
                    {isSelected && (
                      <span className={styles.sessionChildSelectedBadge}>
                        Selected
                      </span>
                    )}
                  </div>
                </button>
              );
            })}
          </div>
        </div>
      ) : null}

      {/* ── 4-State Live Duration Widget ── */}
      <div className={styles.durationSection}>
        <div className={styles.ringOuter} />
        <div className={styles.ringInner} />
        <div className={styles.timerDisc}>
          <span className={styles.timerLabel}>Session · Live Duration</span>
          <h1 className={styles.timerDigits} style={timerColor}>
            {timerDisplay}
          </h1>
          <div className={styles.startedStatus}>
            <span
              className={styles.pulsingDot}
              style={dotColor}
            />
            <span>{timerCaption}</span>
          </div>
        </div>
      </div>
      {exceededBanner}

      {/* ── CHILD MONITORING — a SEPARATE fact from the session above ──
          The clock above describes the BABYSITTING session. This block describes
          the monitoring session and its connection, which the server reports
          independently: a lost monitoring connection is never the end of the
          babysitting session, and nothing here can change the job status. */}
      {monitorChildId ? (
        monitoring.error ? (
          <p
            role="alert"
            className={`${styles.monitoringSummary} ${styles.monitorError}`}
          >
            {monitoring.error}
          </p>
        ) : (
          <MonitoringStatusBar
            className={styles.monitoringSummary}
            session={monitoring.session}
            incident={monitoring.incident}
            offline={monitoring.offline}
            // This screen reads ONLY the monitoring session, never the Phase 7
            // pause/DND surface, so it must not claim "Not paused".
            showPauseAndDnd={false}
          />
        )
      ) : null}

      {/* ── Location & Payment Info Card ── */}
      <div className={styles.infoCard}>
        {/* Session Row — the date and booked window. The same two facts the
            sitter's active-session screen shows, so both roles read the session
            identically. */}
        <div className={styles.infoRow}>
          <div className={styles.iconCircleCalendar}>
            <svg width="22" height="22" viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="2.2" strokeLinecap="round" strokeLinejoin="round">
              <rect x="3" y="4" width="18" height="18" rx="2" ry="2" />
              <line x1="16" y1="2" x2="16" y2="6" />
              <line x1="8" y1="2" x2="8" y2="6" />
              <line x1="3" y1="10" x2="21" y2="10" />
            </svg>
          </div>
          <div className={styles.infoTextCol}>
            <span className={styles.infoLabel}>SESSION</span>
            <span className={styles.infoValue}>{sessionDateLabel} · {careTimeRange}</span>
          </div>
        </div>

        <hr className={styles.cardDivider} />

        {/* Location Row */}
        <div className={styles.infoRow}>
          <div className={styles.iconCircleLocation}>
            <svg width="22" height="22" viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="2.2" strokeLinecap="round" strokeLinejoin="round">
              <path d="M21 10c0 7-9 13-9 13s-9-6-9-13a9 9 0 0 1 18 0z" />
              <circle cx="12" cy="10" r="3" />
            </svg>
          </div>
          <div className={styles.infoTextCol}>
            <span className={styles.infoLabel}>Location</span>
            <span className={styles.infoValue}>{locationName}</span>
          </div>
        </div>

        <hr className={styles.cardDivider} />

        {/* Payment Row */}
        <div className={styles.infoRow}>
          <div className={styles.iconCirclePayment}>
            <svg width="22" height="22" viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="2.2" strokeLinecap="round" strokeLinejoin="round">
              <rect x="2" y="6" width="20" height="12" rx="2" />
              <circle cx="12" cy="12" r="3" />
              <path d="M6 12h.01M18 12h.01" />
            </svg>
          </div>
          <div className={styles.infoTextCol}>
            <span className={styles.infoLabel}>SESSION TOTAL</span>
            <span className={styles.infoValue}>PKR {Number(job.Payment ?? 0).toLocaleString()}</span>
          </div>
        </div>

        {/* ==================================================================
            PHASE 8 - E1 entry point into child monitoring.
            This is the link that makes monitoring reachable through the normal
            parent journey (active booking -> monitoring) instead of only from a
            dashboard tile. The (job, child) scope travels as route STATE rather
            than URL query parameters, because the monitoring endpoints are
            already authenticated and the server resolves everything else itself.
            No token, room id or other sensitive value is ever put in the URL. */}
        <div className={styles.infoRow}>
          <div className={styles.infoTextCol}>
            <button
              type="button"
              onClick={openMonitoring}
              disabled={!monitorChildId}
              style={{
                width: '100%',
                minHeight: 48,
                marginTop: 4,
                borderRadius: 12,
                border: '1px solid var(--color-primary)',
                background: 'var(--color-primary)',
                color: 'var(--color-text-inverse)',
                fontSize: 15,
                fontWeight: 700,
                cursor: monitorChildId ? 'pointer' : 'not-allowed',
                opacity: monitorChildId ? 1 : 0.6,
              }}
            >
              Open child monitoring
            </button>
            <span className={styles.infoLabel} style={{ marginTop: 8 }}>
              {monitorChildId
                ? `Live status, cry alerts, pause and do-not-disturb for ${monitorChildName ?? childName}.`
                : sessionChildren.length > 1
                  ? 'Select a child above to open their live monitoring.'
                  : 'Monitoring becomes available once this booking has a child attached.'}
            </span>
          </div>
        </div>
      </div>

      {/* ── Workstream C — Booking Time Extension Request ── */}
      {['Assigned', 'Confirmed', 'Sitter Arrived', 'In Progress'].includes(status) && (
        <div className={styles.taskManageCard} style={{ marginBottom: 12 }}>
          <div className={styles.taskManageHeader}>
            <span className={styles.taskManageLabel}>Extend Booking Time</span>
            <span className={styles.taskManageHint}>
              {job?.ExtendedMinutes > 0 ? `+${job.ExtendedMinutes} min accepted • ` : ''}
              Requires babysitter acceptance (adds pro-rated hourly rate on acceptance)
            </span>
          </div>
          {job?.PendingExtension ? (
            <p className={styles.taskManageSuccess} role="status">
              Pending +{job.PendingExtension.AdditionalMinutes} min request — waiting for babysitter response.
            </p>
          ) : (
            <div style={{ display: 'flex', gap: 8, flexWrap: 'wrap', marginTop: 8 }}>
              {[30, 60, 120].map((mins) => (
                <button
                  key={mins}
                  type="button"
                  disabled={extBusy}
                  onClick={async () => {
                    if (!numericJobId || extBusy) return;
                    setExtBusy(true);
                    try {
                      await API.requestJobExtension(numericJobId, mins);
                      toast?.showToast?.(`Requested +${mins} min extension.`, 'success');
                      await refreshJob();
                    } catch (err) {
                      toast?.showToast?.(err?.message || 'Could not request extension.', 'error');
                    } finally {
                      setExtBusy(false);
                    }
                  }}
                  style={{
                    padding: '7px 12px',
                    borderRadius: '10px',
                    border: '1px solid var(--color-border, #d1d5db)',
                    background: 'var(--color-surface)',
                    color: 'var(--color-text)',
                    fontWeight: 600,
                    fontSize: '12px',
                    cursor: extBusy ? 'not-allowed' : 'pointer',
                  }}
                >
                  +{mins} min
                </button>
              ))}
            </div>
          )}
        </div>
      )}

      {/* ── Phase 10.0 — ASSIGNED TASKS (read-only display) ─
          The exact allocation the parent selected at booking time, returned
          server-side by the job-details endpoint. Sits directly below the
          session/monitoring card and above the bottom navigation. Missing or
          NULL task data resolves to the calm empty state. */}
      <AssignedTasksCard
        taskAllocationVersion={job.TaskAllocationVersion ?? job.taskAllocationVersion}
        children={job.Children ?? job.children}
        childTasks={job.ChildTasks ?? job.childTasks}
        assignedTasks={job.AssignedTasks ?? job.assignedTasks}
        taskCompletions={job.TaskCompletions ?? job.taskCompletions ?? []}
      />

      {/* ── Phase 2B — Parent task management (add/remove during active job) ── */}
      {sessionChildren.length > 0 && (
        <div className={styles.taskManageCard}>
          <div className={styles.taskManageHeader}>
            <span className={styles.taskManageLabel}>Manage Tasks</span>
            <span className={styles.taskManageHint}>Add or remove tasks for a child during this session</span>
          </div>

          {taskError && (
            <p className={styles.taskManageError} role="alert">{taskError}</p>
          )}
          {taskSuccess && (
            <p className={styles.taskManageSuccess} role="status">{taskSuccess}</p>
          )}

          <div className={styles.taskChildGroups}>
            {sessionChildren.map((child) => {
              const cId = Number(child.Child_ID ?? child.ChildId ?? child.id);
              const isEditing = taskManagingChildId === cId;
              const childEntry = Array.isArray(job?.ChildTasks ?? job?.childTasks)
                ? (job.ChildTasks ?? job.childTasks).find(
                    (e) => Number(e.ChildId ?? e.childId) === cId
                  )
                : null;
              const currentTasks = childEntry
                ? (childEntry.Tasks ?? childEntry.tasks ?? []).map((t) =>
                    typeof t === 'string' ? { id: t, label: resolveTaskLabel(t) ?? t } : t
                  )
                : [];
              const assignedIds = new Set(currentTasks.map((t) => t.id));
              const availableTasks = AVAILABLE_TASKS.filter((t) => !assignedIds.has(t.id));

              return (
                <div key={cId} className={styles.taskChildGroup}>
                  <div className={styles.taskChildHeader}>
                    <span className={styles.taskChildEmoji} aria-hidden="true">🧸</span>
                    <span className={styles.taskChildName}>{child.ChildName ?? `Child #${cId}`}</span>
                    {child.ChildAge != null && (
                      <span className={styles.taskChildAge}>({child.ChildAge} yrs)</span>
                    )}
                  </div>

                  <ul className={styles.taskList}>
                    {currentTasks.length === 0 ? (
                      <li className={styles.taskQuiet}>No tasks assigned.</li>
                    ) : (
                      currentTasks.map((task) => (
                        <li key={task.id} className={styles.taskRow}>
                          <span className={styles.taskLabel}>{task.label}</span>
                          <button
                            type="button"
                            className={styles.taskRemoveBtn}
                            aria-label={`Remove ${task.label} for ${child.ChildName}`}
                            onClick={() => {
                              setTaskManagingChildId(null);
                              handleRemoveTask(cId, task.id);
                            }}
                          >
                            ✕
                          </button>
                        </li>
                      ))
                    )}
                  </ul>

                  <div className={styles.taskAddRow}>
                    {isEditing ? (
                      <div className={styles.taskAddControls}>
                        <select
                          className={styles.taskSelect}
                          value=""
                          onChange={(e) => {
                            const val = e.target.value;
                            if (!val) return;
                            setTaskManagingChildId(null);
                            handleAddTask(cId, val);
                          }}
                        >
                          <option value="">+ Add task</option>
                          {availableTasks.map((t) => (
                            <option key={t.id} value={t.id}>{t.label}</option>
                          ))}
                        </select>
                        <button
                          type="button"
                          className={styles.taskCancelBtn}
                          onClick={() => setTaskManagingChildId(null)}
                        >
                          Cancel
                        </button>
                      </div>
                    ) : (
                      <button
                        type="button"
                        className={styles.taskAddBtn}
                        disabled={taskLoading}
                        onClick={() => {
                          setTaskManagingChildId(cId);
                          clearTaskFeedback();
                        }}
                      >
                        {availableTasks.length === 0
                          ? 'All tasks assigned'
                          : `Add task for ${child.ChildName ?? 'this child'}`}
                      </button>
                    )}
                  </div>
                </div>
              );
            })}
          </div>

          {taskLoading && (
            <p className={styles.taskManageQuiet}>Saving…</p>
          )}
        </div>
      )}

      {/* ── PHASE 3: FEEDING RECORDINGS (cinematic history, mandate C) ──
          A distinct section below the session cards, consuming the EXISTING
          /feeding/history + /feeding/video endpoints. No new backend, no
          invented rows: every card is a real FeedingRecording. Playback runs
          through the panel's authenticated blob fetch (the endpoint demands a
          bearer header a <video src> cannot send). Rendered only when the
          booking actually resolved a child - an absent scope must not produce
          a request that would only 400/403. */}
      {monitorChildId ? (
        <FeedingRecordingsPanel
          jobId={job.Job_ID ?? job.jobId}
          childId={monitorChildId}
          className={styles.feedingRecordingsSection}
        />
      ) : null}

      {/* ── PHASE 4C: SIMULATED PAYMENT & RECEIPT ── */}
      {numericJobId && (
        <section
          aria-label="Simulated Payment"
          style={{
            margin: '16px 16px 88px',
            padding: 16,
            borderRadius: 16,
            background: 'var(--color-surface)',
            border: '1px solid var(--color-border)',
          }}
        >
          <div style={{ display: 'flex', justifyContent: 'space-between', alignItems: 'center', marginBottom: 8 }}>
            <h3 style={{ margin: 0, fontSize: 15, fontWeight: 800, color: 'var(--color-text)' }}>
              Simulated Payment &amp; Receipt
            </h3>
            <span
              style={{
                fontSize: 11,
                fontWeight: 700,
                padding: '2px 8px',
                borderRadius: 999,
                background: 'rgb(var(--primary-rgb) / 0.1)',
                color: 'var(--color-primary)',
              }}
            >
              SIMULATED
            </span>
          </div>
          <p style={{ margin: '0 0 12px', fontSize: 12, color: 'var(--color-text-secondary)' }}>
            Records a simulated booking payment in the ledger. No real financial transaction is processed.
          </p>

          {paymentLoading ? (
            <p style={{ margin: 0, fontSize: 13, color: 'var(--color-text-muted)' }}>Loading payment status...</p>
          ) : paymentStatus?.IsPaid && paymentStatus?.Transaction ? (
            <div style={{ padding: 12, borderRadius: 12, background: '#f0fdf4', border: '1px solid #bbf7d0', color: '#166534', fontSize: 13 }}>
              <div style={{ fontWeight: 700, marginBottom: 4 }}>
                ✓ Simulated Payment Completed — PKR {Number(paymentStatus.Transaction.Amount ?? 0).toLocaleString()}
              </div>
              <div>Reference: <strong>{paymentStatus.Transaction.ReferenceCode}</strong></div>
              <div>Method: {paymentStatus.Transaction.PaymentMethod}</div>
            </div>
          ) : (
            <div style={{ display: 'flex', flexDirection: 'column', gap: 10 }}>
              <div style={{ fontSize: 14, fontWeight: 700, color: 'var(--color-text)' }}>
                Amount Due: PKR {Number(paymentStatus?.AmountDue ?? job?.Payment ?? 0).toLocaleString()}
              </div>
              {paymentError && (
                <div role="alert" style={{ fontSize: 12, color: '#dc2626', fontWeight: 600 }}>
                  {paymentError}
                </div>
              )}
              <div style={{ display: 'flex', gap: 8, flexWrap: 'wrap' }}>
                <select
                  aria-label="Simulated payment method"
                  value={paymentMethod}
                  onChange={(e) => setPaymentMethod(e.target.value)}
                  disabled={paying}
                  style={{
                    padding: '8px 12px',
                    borderRadius: 10,
                    border: '1px solid var(--color-border)',
                    background: 'var(--color-bg)',
                    color: 'var(--color-text)',
                    fontSize: 13,
                  }}
                >
                  <option value="SimulatedCard">Simulated Card</option>
                  <option value="SimulatedWallet">Simulated Wallet</option>
                  <option value="SimulatedCash">Simulated Cash</option>
                </select>
                <button
                  type="button"
                  disabled={paying || !(Number(paymentStatus?.AmountDue ?? job?.Payment ?? 0) > 0)}
                  onClick={handleSimulatePayment}
                  style={{
                    padding: '8px 16px',
                    borderRadius: 10,
                    border: 'none',
                    background: 'var(--color-primary)',
                    color: 'var(--color-text-inverse)',
                    fontSize: 13,
                    fontWeight: 700,
                    cursor: paying ? 'wait' : 'pointer',
                    opacity: paying ? 0.7 : 1,
                  }}
                >
                  {paying ? 'Recording...' : 'Simulate Payment'}
                </button>
              </div>
            </div>
          )}
        </section>
      )}

      {job?.Job_ID && (
        <section style={{ margin: '12px 16px', padding: '12px', borderRadius: '14px', background: 'var(--color-surface)', border: '1px solid var(--color-border-subtle)' }}>
          <div style={{ fontSize: '13px', fontWeight: 700, color: 'var(--color-text)', marginBottom: '8px' }}>
            Send Instructions to Babysitter
          </div>
          <ParentInstructionsPanel jobId={job.Job_ID} childId={job.Child_ID ?? null} />
          <TaskEvidencePanel
            jobId={job.Job_ID}
            canUpload={false}
            children={job.Children ?? job.children ?? []}
            childTasks={job.ChildTasks ?? job.childTasks ?? []}
            assignedTasks={job.AssignedTasks ?? job.assignedTasks ?? []}
          />
        </section>
      )}

      {/* ── Shared Parent Bottom Navigation ── */}
      <ParentBottomNav />

      {/* ── End Confirmation Modal ── */}
      <Modal
        open={showEndConfirm}
        variant="compact"
        onClose={() => { setShowEndConfirm(false); setEndError(null); }}
      >
        <h3>End Session?</h3>
        <p>
          End this session with {sitterName}? You&apos;ll be prompted to leave a review.
        </p>
        {endError && (
          <p style={{ margin: '0 0 12px', fontSize: '13px', color: '#dc2626', lineHeight: '1.4', fontWeight: 500 }}>
            {endError}
          </p>
        )}
        <div style={{ display: 'flex', gap: '12px' }}>
          <Button variant="secondary" fullWidth onClick={() => setShowEndConfirm(false)}>
            Stay
          </Button>
          <Button
            variant="danger"
            fullWidth
            loading={ending}
            onClick={() => { if (job?.Job_ID) handleEndSession(job.Job_ID); }}
          >
            End &amp; Review
          </Button>
        </div>
      </Modal>
    </div>
  );
}
