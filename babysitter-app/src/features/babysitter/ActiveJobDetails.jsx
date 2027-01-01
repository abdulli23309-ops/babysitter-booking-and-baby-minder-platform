import { useState, useEffect, useMemo, useRef, useCallback } from 'react';
import { useNavigate, useLocation, useParams } from 'react-router-dom';
import BabysitterBottomNav from '../../components/layout/BabysitterBottomNav';
import EmptyState from '../../components/ui/EmptyState';
import Button from '../../components/ui/Button';
import CopyButton from '../../components/ui/CopyButton';
import LoadingSpinner from '../../components/ui/LoadingSpinner';
import AssignedTasksCard from '../../components/ui/AssignedTasksCard';
import QuickReassuranceButton from './QuickReassuranceButton';
import TaskEvidencePanel from '../../components/monitoring/TaskEvidencePanel';

import UserAvatar from '../../components/ui/UserAvatar';
import SitterMonitoringPanel from '../../components/monitoring/SitterMonitoringPanel';
import MonitoringMediaPanel from '../../components/monitoring/MonitoringMediaPanel';
import LiveMediaStage from '../../components/monitoring/LiveMediaStage';
import SitterActionDashboard from '../../components/monitoring/SitterActionDashboard';
import ParentSessionControls from '../../components/monitoring/ParentSessionControls';
import useMonitoring from '../../hooks/useMonitoring';
import useMonitoringMedia from '../../hooks/useMonitoringMedia';
import { API } from '../../services/api';
import { useToast } from '../../components/ui/ToastContext';
import { useAuth } from '../auth/AuthContext';
import { formatLocalDate } from '../../utils/dateUtils';
import { getAvatarUrl } from '../../utils/imageUtils';
import styles from '../parent/live-session.module.css';

const Icons = {
  chevronBack: () => (
    <svg width="20" height="20" viewBox="0 0 24 24" fill="none" stroke="var(--color-text)" strokeWidth="2.2" strokeLinecap="round" strokeLinejoin="round">
      <path d="M19 12H5M12 5l-7 7 7 7" />
    </svg>
  ),
  locationOutline: () => (
    <svg width="20" height="20" viewBox="0 0 24 24" fill="none" stroke="var(--color-info)" strokeWidth="2">
      <path d="M21 10c0 7-9 13-9 13s-9-6-9-13a9 9 0 0118 0z" />
      <circle cx="12" cy="10" r="3" />
    </svg>
  ),
  cashOutline: () => (
    <svg width="20" height="20" viewBox="0 0 24 24" fill="none" stroke="var(--color-success)" strokeWidth="2">
      <rect x="2" y="6" width="20" height="12" rx="2" />
      <circle cx="12" cy="12" r="2" />
    </svg>
  ),
};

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

const calculateAge = (dob) => {
  if (!dob) return null;
  const birth = new Date(dob);
  const today = new Date();
  let age = today.getFullYear() - birth.getFullYear();
  const m = today.getMonth() - birth.getMonth();
  if (m < 0 || (m === 0 && today.getDate() < birth.getDate())) age--;
  return age;
};

export default function ActiveJobDetails() {
  const navigate = useNavigate();
  const toast = useToast();
  const location = useLocation();
  const { jobId: routeJobId } = useParams();
  const queryJobId = new URLSearchParams(location.search).get('jobId');
  const passedJob = location.state?.job;
  const numericJobId = routeJobId
    ? parseInt(routeJobId, 10)
    : (queryJobId ? parseInt(queryJobId, 10) : (passedJob?.Job_ID ?? passedJob?.jobId ?? null));

  const [job, setJob] = useState(passedJob ?? null);
  const [extResponding, setExtResponding] = useState(false);
  const [completingTaskKey, setCompletingTaskKey] = useState(null);
  // PHASE 9.9 - remembers WHICH child-photo URL failed, so a later job reload
  // carrying a different photo still gets its chance to render.
  const [childPillPicError, setChildPillPicError] = useState(null);
  const [loading, setLoading] = useState(() => !passedJob && Boolean(numericJobId));

  /* PHASE 9.1 - ROLE-AWARE SCREEN.
     One Active Session screen now serves BOTH roles. The role comes from the
     auth context (the SERVER's own login verdict), never from a route name or
     a prop, and it decides which control panel renders beneath the video.
     `role` is stored lower-case by AuthContext ('parent' | 'babysitter'), so it
     is normalised once here into the two shapes the JSX branches on. */
  const { role } = useAuth();
  const isParent = String(role || '').toLowerCase() === 'parent';

  /* PHASE 9.1 - THE MONITORED CHILD IS RESOLVED, NOT CHOSEN.
     The old screen asked "Which child is the monitoring phone watching?" in a
     <select> and kept the answer in local state. That implied an authority the
     user does not have: choosing a child grants nothing, because the SERVER
     re-runs MonitoringAccess on every single request and will refuse a scope
     the caller is not entitled to.

     So the selection is now derived from server-issued state:
       1. `?childId=` in the URL, when another screen linked here directly
          (this is a LOCATOR only - still re-authorised server-side);
       2. otherwise the first child on the booking, which is the only child in
          the single-child case that used to need the dropdown at all.
     The header states the resolved child; there is nothing to tap. */
  const childParam = Number(location.search?.includes('childId=')
    ? new URLSearchParams(location.search).get('childId')
    : null) || Number(location.state?.childId) || null;

  const [selectedChildId, setSelectedChildId] = useState(() => {
    // Explicit URL/router selection wins; otherwise the per-job remembered
    // pick is read ONCE at mount (lazy initialiser, not an effect - reading
    // and setting state in an effect would cascade a render). The value is
    // only a LOCATOR: `monitoredChild` below validates it against this
    // job's server-returned Children, so a stale stored id resolves to
    // null and the sitter is asked to select again.
    if (childParam) return childParam;
    if (numericJobId) {
      try {
        const stored = Number(window.sessionStorage.getItem(`lc:selectedChild:${numericJobId}`));
        if (Number.isFinite(stored) && stored > 0) return stored;
      } catch {
        // Storage unavailable - the sitter will simply be asked to select.
      }
    }
    return null;
  });

  const [responding, setResponding] = useState(false);
  /* PHASE 3 - THE FIVE-STATE RECORDING MACHINE (replaces Phase 14's single
   * `recordingBusy` flag). The states and their honesty rules:
   *
   *   idle       - nothing requested from this screen
   *   requesting - POST /feeding/request in the air (button cannot re-fire)
   *   requested  - server ACCEPTED; the monitor device now owns the work.
   *                This is NOT "recorded" - the video does not exist yet.
   *   completed  - the history endpoint confirmed THIS request's PublicId
   *                reached Status=Completed (real duration, real file).
   *   conflict   - 409; the server's own semantic copy, amber, never green.
   *   failed     - the request itself failed.
   *
   * `recordingDetail` carries { durationSeconds } on completion and
   * { message } on conflict/failure - always server-derived copy. */
  const [recordingState, setRecordingState] = useState('idle');
  const [recordingDetail, setRecordingDetail] = useState(null);
  const recordingPollRef = useRef(null);

  /* Parent-side action busy flags. Separate from `responding` (which is the
     sitter's cry-response flag) so the two panels can never show each other's
     spinner. */
  const [pausing, setPausing] = useState(false);
  const [pauseRequested, setPauseRequested] = useState(false);
  const [ending, setEnding] = useState(false);

  // ==================================================================
  // PHASE 8 - child monitoring for the assigned sitter
  // ------------------------------------------------------------------
  // Monitoring is scoped PER CHILD, so with several children the sitter picks
  // which one to watch. The chosen child is the only thing this screen decides;
  // whether they may monitor it at all is decided by the backend
  // (MonitoringAccess: assigned sitter + job In Progress + child in JobChildren),
  // which also auto-starts the session.
  //
  // These hooks MUST stay above every early return below, otherwise the hook
  // order changes between renders (react-hooks/rules-of-hooks).
  /* The booking's children. Memoised because it feeds the useMemo below: an
     inline `?? []` would allocate a new array every render and defeat the
     memo entirely. */
  const children = useMemo(
    () => job?.Children ?? job?.children ?? [],
    [job]
  );

  /* WHICH CHILD IS BEING MONITORED / RECORDED
     ------------------------------------------
     A single-child booking IS the explicit selection: the booking fixed the
     child, so there is nothing to choose. A multi-child job requires an
     EXPLICIT selection - from the ?childId= URL parameter or the per-job
     remembered pick, both VALIDATED against this job's real Children below.
     There is deliberately NO "first child" fallback: silently resolving
     child #1 is exactly how a feeding request ended up targeting a child
     the monitoring phone was not paired with. When nothing valid is
     selected, `monitoredChild` is null and the UI asks the sitter to pick;
     every server call still re-validates (jobId, childId) regardless. */
  const monitoredChild = useMemo(() => {
    if (children.length === 0) return null;
    if (children.length === 1) return children[0];
    const targetId = Number(selectedChildId ?? childParam);
    if (!Number.isFinite(targetId) || targetId <= 0) return null;
    return children.find((c) => Number(c.Child_ID ?? c.ChildId) === targetId) ?? null;
  }, [children, selectedChildId, childParam]);

  // REMEMBER the selection per job so normal screen transitions do not lose
  // it. sessionStorage is a LOCATOR only - it is always validated against
  // the job's server-returned Children before use, and every action
  // re-authorizes on the server, so a stale or tampered stored id can never
  // widen access or target a child outside this job.
  useEffect(() => {
    if (selectedChildId == null || !numericJobId) return;
    try {
      window.sessionStorage.setItem(`lc:selectedChild:${numericJobId}`, String(selectedChildId));
    } catch {
      // Storage unavailable (private mode/quota): selection just will not
      // survive a reload; nothing else depends on it.
    }
  }, [numericJobId, selectedChildId]);

  const [pairedChildId, setPairedChildId] = useState(null);

  useEffect(() => {
    let alive = true;
    API.getAccessibleMonitoringScopes().then((scopes) => {
      if (!alive) return;
      const list = Array.isArray(scopes) ? scopes : [];
      const paired = list.find((s) => s.HasPairedDevice && children.some((c) => Number(c.Child_ID ?? c.ChildId) === s.ChildId));
      if (paired) {
        setPairedChildId(paired.ChildId);
        // If no explicit selection exists, automatically select the authoritative paired child
        setSelectedChildId((curr) => curr ?? paired.ChildId);
      }
    }).catch(() => { /* safe ignore */ });
    return () => { alive = false; };
  }, [children]);

  const handleSelectChild = (childId) => {
    const numeric = Number(childId);
    setSelectedChildId(numeric);
    try {
      const params = new URLSearchParams(location.search);
      if (numericJobId) params.set('jobId', String(numericJobId));
      params.set('childId', String(numeric));
      navigate({ search: params.toString() }, { replace: true });
    } catch {
      // safe fallback
    }
  };

  // The children are fixed by the BOOKING (JobChildren) and are only ever
  // REPORTED by this screen. The monitoring scope is the EXPLICITLY selected
  // child (resolved above); the server re-validates it on every call.

  const monitoring = useMonitoring({
    jobId: numericJobId,
    childId: monitoredChild?.Child_ID ?? null,
    role: 'sitter',
    autoStart: Boolean(numericJobId && monitoredChild?.Child_ID),
  });

  // PHASE 8.9 - the babysitter's live view of the child, on their Active Job
  // screen. The sitter is a VIEWER, exactly like the parent: the server issues
  // the room with audio=0, video=0 and hide=1 for anyone who is not the
  // publishing parent, so the sitter's browser is never even granted the
  // camera or microphone. Nothing about that role is decided here - this hook
  // only fetches what the server authorised, and the server re-runs
  // MonitoringAccess (assigned sitter + job In Progress + child in
  // JobChildren) on every request.
  //
  // LIFECYCLE GUARD: media is only ever requested, and only ever rendered,
  // while the job is genuinely In Progress AND a child is selected. The moment
  // the job ends or the child selection changes, `enabled` goes false, the hook
  // stops fetching, and the panel below unmounts immediately - which also tears
  // down the iframe and stops the media session.
  const jobIsLive = job?.Status === 'In Progress';
  const mediaChildId = monitoredChild?.Child_ID ?? null;
  const sitterMedia = useMonitoringMedia(
    numericJobId,
    mediaChildId,
    Boolean(numericJobId && mediaChildId && jobIsLive),
    // Re-request as soon as the server-side session state changes, so the feed
    // appears the moment Child Mode actually starts rather than sticking on the
    // first "no active session" answer.
    monitoring.session?.Status ?? null
  );

  // A sitter response is a server action; the refreshed state comes back from
  // the server (the client never flips an incident status itself).
  const respond = async (label, action) => {
    setResponding(true);
    try {
      const ok = await action();
      toast.success(ok ? label : 'That action is no longer available.');
    } finally {
      setResponding(false);
    }
  };

  /* ==================================================================
     PHASE 3 - THE COMPLETION WATCHER (and its teardown)
     ------------------------------------------------------------------
     The POST returning 2xx proves only that a request was ACCEPTED.
     Actual completion is a server fact discovered by polling the
     EXISTING history endpoint for THIS request's own PublicId (rows
     only appear there at Status=Completed or Failed, so the first
     sighting is the verdict).

     The poll stops itself on: completion, failure, authorization loss
     (401/403 - e.g. the job ended) or after the 5-minute cap. On
     timeout the state stays `requested` - we never claim a success we
     have not seen. It is also torn down on unmount.
  ================================================================== */
  const stopRecordingPoll = useCallback(() => {
    if (recordingPollRef.current) {
      window.clearInterval(recordingPollRef.current);
      recordingPollRef.current = null;
    }
  }, []);

  useEffect(() => stopRecordingPoll, [stopRecordingPoll]);

  const watchForCompletion = useCallback((jobId, childId, publicId) => {
    stopRecordingPoll();
    const startedAt = Date.now();
    recordingPollRef.current = window.setInterval(async () => {
      if (Date.now() - startedAt >= 5 * 60 * 1000) {
        stopRecordingPoll(); // stays `requested`; a later refresh shows truth
        return;
      }
      try {
        const rows = await API.getFeedingHistory(jobId, childId);
        const mine = Array.isArray(rows) ? rows.find((r) => r?.Id === publicId) : null;
        if (mine?.Status === 'Completed') {
          stopRecordingPoll();
          setRecordingDetail({ durationSeconds: mine.DurationSeconds ?? null });
          setRecordingState('completed');
          toast.success(
            `Feeding video recorded successfully — ${mine.DurationSeconds ?? 30} sec · Recorded just now`,
          );
        } else if (mine?.Status === 'Failed') {
          stopRecordingPoll();
          setRecordingDetail({ message: 'The feeding recording failed on the monitor device.' });
          setRecordingState('failed');
          toast.error('The feeding recording failed on the monitor device.');
        }
      } catch (err) {
        const status = err?.status ?? err?.originalError?.response?.status ?? null;
        if (status === 401 || status === 403) stopRecordingPoll(); // access gone
        // Transient network errors: keep polling until the cap.
      }
    }, 3000);
  }, [stopRecordingPoll, toast]);

  /* ==================================================================
     PHASE 9.3 - REQUEST A FEEDING-VIDEO RECORDING

     The babysitter's unified "Log Feeding" action. This is the first and
     only place in the frontend that creates a Phase 1 FeedingRecording
     request, and it deliberately does so by CALLING the server - never by
     writing a row, a status or an id locally. The standalone "Record
     Feeding" button is gone (Phase 9.3): the care note is entered by
     SitterActionDashboard, which calls straight into here, so the
     babysitter never operates the recording subsystem itself.

     The backend owns:
       - authorization (MonitoringAccess.Check for this job+child),
   - the "is the job still in progress" gate,
     - the PublicId, and
       - duplicate protection (UX_FeedingRecording_Active).

     So the honest sequence is: POST, read the verdict, then report THAT
     verdict. There is deliberately no optimistic success path - if the
     request is refused, the sitter is told so.
  ================================================================== */
  const requestFeedingRecording = async () => {
    const jobId = Number(numericJobId);
    const childId = Number(monitoredChild?.Child_ID ?? monitoredChild?.ChildId);
    if (!jobId || !childId) {
      // An unresolved scope must NEVER become a request. Multi-child jobs
      // now require an explicit selection; a single-child job whose
      // Children have not loaded yet is reported honestly rather than
      // guessed at from list position or a display name.
      toast.error(
        children.length > 1
          ? 'Please select a child before recording.'
          : 'We could not load this booking\u2019s children yet, so the recording target is unknown. Please try again in a moment.'
      );
      return;
    }
    if (recordingState === 'requesting') return;

    stopRecordingPoll();
    setRecordingDetail(null);
    setRecordingState('requesting');
    try {
      const created = await API.requestFeedingVideo(jobId, childId);
      // ACCEPTED, NOT recorded. The monitor device owns the work now; the
      // success announcement waits for watchForCompletion to see Completion.
      setRecordingState('requested');
      toast.success('Feeding logged. Recording requested.');
      // `created.Id` is the SERVER-generated PublicId: the exact row the
      // completion watcher must look for.
      if (created?.Id) watchForCompletion(jobId, childId, created.Id);
    } catch (err) {
      const status = err?.status ?? null;
      if (status === 409) {
        // The SERVER's semantic copy (recovered in api.js), shown amber -
        // never a green success, never the generic axios string.
        const message = err?.serverMessage
          || 'A feeding video is already being recorded for this child.';
        setRecordingDetail({ message });
        setRecordingState('conflict');
        // PHASE 9.3 - the care note was already logged locally before this
        // request fired, and it is deliberately NOT rolled back. The SERVER's
        // own semantic copy stays fully visible after the honest prefix.
        toast.warning(`Feeding logged. ${message}`);
      } else if (status === 403) {
        setRecordingState('idle');
        toast.error(err?.serverMessage
          || 'You are not authorized to record a feeding video for this session.');
      } else if (status === 503) {
        const message = 'Feeding-video storage is not configured on this server yet.';
        setRecordingDetail({ message });
        setRecordingState('failed');
        // Feeding log + request verdict are reported separately (Phase 9.3);
        // the specific storage reason stays visible on the status card.
        toast.error('Feeding logged, but the recording could not be requested.');
      } else {
        // The SERVER's refusal is the authoritative explanation - e.g.
        // "No monitoring phone is currently paired to this child..." (the
        // phone is paired to a SIBLING of the selected child) or "No active
        // monitoring session was found for this child...". Show THAT
        // message in the toast: the old fixed "Feeding logged, but..."
        // prefix was both misleading (nothing was logged) and hid the one
        // line that tells the sitter how to recover.
        const message = err?.message || 'The feeding video could not be requested.';
        setRecordingDetail({ message });
        setRecordingState('failed');
        toast.error(message);
      }
    }
  };

  /* ==================================================================
     PHASE 9.1 - PARENT ACTIONS

     Each of these calls a REAL endpoint and reports whatever the server
     actually said. None of them optimistically flips local state to look
     like it worked: `pauseRequested` is only set after the server accepted
     the pause request, because requesting a pause does NOT pause anything
     on its own - a second guardian has to approve it.
     ================================================================== */
  const requestPause = async () => {
    if (!numericJobId || !mediaChildId) return;
    setPausing(true);
    try {
      await API.requestPause(numericJobId, mediaChildId);
      setPauseRequested(true);
      toast.success('Pause requested. Another guardian must approve it before alerts pause.');
    } catch (err) {
      toast.error(err?.message || 'We could not request that pause.');
    } finally {
      setPausing(false);
    }
  };

  const endSession = async () => {
    if (!numericJobId || !mediaChildId) return;
    setEnding(true);
    try {
      /* Ending the monitoring session is the honest way to stop the feed.
         The server also cancels any still-open cry incident as part of this
         call, so this is not merely a client-side teardown. */
      await API.endMonitoringSession(numericJobId, mediaChildId);
      toast.success('Monitoring session ended.');
      navigate('/babysitter-my-jobs');
    } catch (err) {
      toast.error(err?.message || 'We could not end the session. Please try again.');
    } finally {
      setEnding(false);
    }
  };


  // Hydrate from the API. A navigation-state snapshot is only a fast-paint
  // seed: it is NOT authoritative. This effect used to skip whenever
  // `passedJob` existed, so a snapshot missing `Children` (or carrying a
  // stale child list) left this screen permanently unable to resolve which
  // child to monitor or record - the "could not work out which child to
  // record" dead end. The API response now always wins, merged over the
  // seed exactly like the parent's Active Session screen does.
  useEffect(() => {
    if (!numericJobId) return undefined;
    let isMounted = true;
    (async () => {
      try {
        const data = await API.getJobDetails(numericJobId);
        if (isMounted && data) setJob((prev) => ({ ...(prev || {}), ...data }));
      } catch (err) {
        // Keep the fast-paint snapshot on a failed refresh rather than
        // wiping the screen; the background poll below keeps retrying.
        const _message = err && err.message ? err.message : 'Something went wrong. Please try again.';
        toast.error(_message);
      } finally {
        if (isMounted) setLoading(false);
      }
    })();
    return () => {
      isMounted = false;
    };
  }, [numericJobId, toast]);

  // ── Sitter review trigger ──
  // The parent ends the session from their own screen. This screen has no
  // push channel, so poll the job status; the moment it flips from
  // 'In Progress' to 'Completed' the sitter is sent to the review screen
  // (same destination the parent lands on: /job-review/:jobId).
  const lastStatusRef = useRef(passedJob?.Status ?? null);
  const isPollingRef = useRef(false);

  const pollNow = useCallback(async () => {
    if (!numericJobId || isPollingRef.current) return;
    isPollingRef.current = true;
    try {
      const data = await API.getJobDetails(numericJobId);
      if (!data) return;

      const prev = lastStatusRef.current;
      const next = data?.Status;
      if (next && next !== prev) {
        lastStatusRef.current = next;
        if (prev === 'In Progress' && next === 'Completed') {
          navigate(`/job-review/${numericJobId}`, { state: { job: data } });
          return;
        }
      }

      setJob((prevJob) => ({ ...(prevJob ?? {}), ...data }));
    } catch (err) {
      // Transient network/API error — the next tick retries.
      const _msg = (err && err.message) ? err.message : 'Something went wrong. Please try again.';
      toast.error(_msg);
    } finally {
      isPollingRef.current = false;
    }
  }, [numericJobId, navigate, toast]);

  useEffect(() => {
    if (!numericJobId || job?.Status === 'Completed' || job?.Status === 'Cancelled') {
      return undefined;
    }

    const poll = setInterval(pollNow, 1500);
    return () => {
      clearInterval(poll);
    };
  }, [numericJobId, job?.Status, pollNow]);

  useEffect(() => {
    const onVisibility = () => {
      if (document.visibilityState === 'visible' && job?.Status === 'In Progress') {
        pollNow(); // the same function the interval calls
      }
    };
    document.addEventListener('visibilitychange', onVisibility);
    window.addEventListener('focus', onVisibility);
    return () => {
      document.removeEventListener('visibilitychange', onVisibility);
      window.removeEventListener('focus', onVisibility);
    };
  }, [job?.Status, pollNow]);

  const formatTime = (sec) => {
    const h = String(Math.floor(sec / 3600)).padStart(2, '0');
    const m = String(Math.floor((sec % 3600) / 60)).padStart(2, '0');
    const s = String(sec % 60).padStart(2, '0');
    return `${h}:${m}:${s}`;
  };

  // Tick clock for the 4-state live timer.
  const [tick, setTick] = useState(() => Date.now());
  useEffect(() => {
    if (job?.Status !== 'In Progress' || !job?.SessionStartedAt) return undefined;
    const t = setInterval(() => setTick(Date.now()), 1000);
    return () => clearInterval(t);
  }, [job?.Status, job?.SessionStartedAt]);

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
    timerCaption = 'Waiting for parent to start';
    exceededBanner = null;
  } else if (remaining == null) {
    // Active but no scheduled end available.
    const elapsedSec = Math.floor((now - sessionStart) / 1000);
    timerDisplay = formatTime(elapsedSec);
    timerColor = undefined;
    dotColor = undefined;
    timerCaption = 'Waiting for parent to start';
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

  if (loading) {
    return (
      <div
        style={{
          minHeight: '100vh',
          display: 'flex',
          justifyContent: 'center',
          alignItems: 'center',
          paddingBottom: '100px',
        }}
      >
        <LoadingSpinner size="lg" label="Loading session..." />
      </div>
    );
  }

  if (!job) {
    return (
      <div style={{
        minHeight: '100vh',
        maxWidth: 'var(--shell-max-width, 480px)',
        margin: '0 auto',
        background: 'var(--color-background, var(--color-surface-muted))',
        display: 'flex',
        flexDirection: 'column',
        justifyContent: 'center',
        padding: '24px 16px 100px',
        boxSizing: 'border-box',
      }}>
        <EmptyState
          icon="📋"
          title="No Active Job Details"
          description="We couldn't retrieve the session details for this job. It may have ended or been updated."
        >
          <Button
            variant="primary"
            onClick={() => navigate('/babysitter-my-jobs')}
            style={{ marginTop: '12px' }}
          >
            Back to Assigned Jobs
          </Button>
        </EmptyState>
        <BabysitterBottomNav />
      </div>
    );
  }

  // Multi-child: the single-child chip is misleading when there are 2+
  // children (it only ever showed the first one), so with several children the
  // dedicated "Children in this session" list above is the one place that names
  // them.
  const childCount = (job.Children ?? job.children ?? []).length;
  const showPrimaryChip = childCount <= 1;
  const childAge = job.ChildAge ?? (job.Child_DOB ? calculateAge(job.Child_DOB) : '?');

  // Session date + booked window. Both come from the job the API already
  // returned (no extra request) and are the SAME two facts the parent's
  // active-session screen shows, so both roles read the session identically.
  const careSlotTimes = Array.isArray(job.SlotTimes) ? job.SlotTimes : [];
  const careTimeRange = careSlotTimes.length > 0
    ? `${String(careSlotTimes[0].StartTime || '').slice(0, 5)} - ${String(careSlotTimes[careSlotTimes.length - 1].EndTime || '').slice(0, 5)}`
    : ((job.StartTime || job.EndTime)
      ? `${String(job.StartTime || '').slice(0, 5)} - ${String(job.EndTime || '').slice(0, 5)}`
      : 'Full session');
  const sessionDateLabel = job.JobDate ? formatLocalDate(job.JobDate) : 'Date unavailable';

  // ==================================================================
  // PHASE 8 - child monitoring for the assigned sitter
  // ------------------------------------------------------------------
  // NOTE: the `children`, `monitoring` and `respond` bindings are declared
  // ABOVE the early returns in this component (see the top of the file) so the
  // hook order never changes between renders.
  return (
    <div className={styles.sessionContainer}>
      <main className={styles.sessionContent}>
        {/* Top Header */}
        <div className={styles.topActions}>
          <button
            type="button"
            onClick={() => navigate('/babysitter-my-jobs')}
            className={styles.backBtn}
            aria-label="Back"
          >
            <svg width="18" height="18" viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="2.4" strokeLinecap="round" strokeLinejoin="round">
              <path d="M15 18l-6-6 6-6" />
            </svg>
          </button>
          <h1 className={styles.screenTitle}>Active Session</h1>
          <div className={styles.headerSpacer} />
        </div>

        {/* ── Children in this session (Interactive Child Selector) ──
            In multi-child jobs, the sitter can tap any child to switch the active
            monitoring/recording scope. The selected child is clearly highlighted. */}
        {childCount > 1 ? (
          <div className={styles.sessionChildrenCard}>
            <p className={styles.sessionChildrenLabel}>
              Children in this session ({childCount}) — Tap to switch active child
            </p>
            {!monitoredChild ? (
              /* No explicit selection yet: SAY SO. The old behaviour silently
                 fell back to the first child, which is how a feeding request
                 ended up aimed at a child the monitoring phone was not
                 paired with. */
              <p className={styles.sessionChildrenPrompt} role="status">
                Please select a child to monitor and record.
              </p>
            ) : null}
            <div className={styles.sessionChildrenList} role="tablist" aria-label="Children in this session">
              {children.map((c, i) => {
                const cId = Number(c.Child_ID ?? c.ChildId ?? i);
                const isSelected = Number(monitoredChild?.Child_ID ?? monitoredChild?.ChildId) === cId;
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
                        <span className={styles.sessionChildAge}>
                          · {c.ChildAge}y
                        </span>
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
                          Active Monitoring
                        </span>
                      )}
                    </div>
                  </button>
                );
              })}
            </div>
          </div>
        ) : null}

        {/* ==================================================================
            PHASE 9.1 - THE UNIFIED MONITORING STAGE + ROLE PANELS.

            Structure of this block, top to bottom:
              1. LiveMediaStage  - the deep-navy glassmorphic video card with a
                                   STATIC "Monitoring {child}" header and the
                                   single consolidated status pill.
              2. The role panel   - ParentSessionControls for a parent,
                                   SitterActionDashboard for a sitter. Never
                                   both, and never neither.

            The old "Which child is the monitoring phone watching?" <select> is
            GONE. It implied the user could choose a monitoring scope, which
            they cannot: the child is resolved from the session, and the server
            re-runs MonitoringAccess on every request regardless. */}
        {childCount > 0 ? (
          <section className={styles.monitoringSection}>
            {jobIsLive && monitoredChild ? (
              /* REST session/cry polling state is deliberately not passed into
                 the live media stage. MonitoringMediaPanel owns its status from
                 MiroTalk bridge transport events, so an API failure cannot
                 cover or relabel an attached video stream. */
              <LiveMediaStage
                childName={monitoredChild.ChildName}
                childCount={childCount}
              >
                <MonitoringMediaPanel
                  status={sitterMedia.status}
                  media={sitterMedia.media}
                  /* PHASE 9.1 - canPublish is the SERVER's answer, not a role
                     guess. A sitter is always a viewer, and a parent on the
                     monitoring phone is only a publisher if the server issued
                     it a publishing room. */
                  canPublish={isParent && sitterMedia.canPublish}
                  reason={sitterMedia.reason}
                  childName={monitoredChild.ChildName}
                  variant="stage"
                />
              </LiveMediaStage>
            ) : null}

            {/* ---- ROLE PANEL -------------------------------------------------
                Strict role branching. The parent gets security/decision
                controls; the sitter gets the care-action dashboard and no
                media controls at all, because a sitter is a strict viewer and
                offering them a camera button would invite exactly the
                publishing path the server forbids. */}
            {isParent ? (
              <ParentSessionControls
                onPause={requestPause}
                onEndSession={endSession}
                sitterPhone={job.SitterPhone ?? null}
                pausing={pausing}
                ending={ending}
                pauseRequested={pauseRequested}
  />
            ) : (
          <SitterActionDashboard
      /* PHASE 9.3 - the unified "Log Feeding" action calls the real feeding-
          * video endpoint right after the care note is entered. It is wired
          * HERE because this is where the authenticated bearer token and
  * the resolved job/child scope both already exist. */
           disabled={!jobIsLive || !monitoredChild}
         onRequestRecording={requestFeedingRecording}
                     recordingState={recordingState}
            recordingDetail={recordingDetail}
                /* Actions only mean something while a session is genuinely
   running, and the panel says why rather than going dead
      silently. */
                /* Actions only mean something while a session is genuinely
   running, and the panel says why rather than going dead
      silently. A multi-child job with no explicit selection is a
      distinct, recoverable state and is named as such. */
                disabledReason={
                  !jobIsLive
                    ? 'Care actions become available once this session is in progress.'
                    : !monitoredChild
                      ? 'Please select a child above before recording a feeding video.'
                      : ''
                }
              />
            )}

            {/* ---- SITTER-ONLY MONITORING STATE ------------------------------
                The pause banner and the cry alert belong to the sitter only:
                the parent is not the recipient of a cry response, and a parent
                reading "I'm going to the child" options would be confusing at
                best. The parent sees the effects of those states on their own
                monitoring screen instead. */}
            {!isParent ? (
              <>
                <SitterMonitoringPanel
                  session={monitoring.session}
                  incident={monitoring.incident}
                  offline={monitoring.offline}
                  busy={responding}
                  // A paused monitoring session has had its incident cancelled by
                  // the backend, so there is normally nothing to respond to; the
                  // guard is presentation only and the server refuses regardless.
                  canRespond={!monitoring.session?.IsPaused}
                  onGoingToChild={() => respond('Marked as going to the child', monitoring.goingToChild)}
                  onViewChild={() => {
                    // PHASE 12 CORRECTION - this was a dead action.
                    // "View Child" only fired toast.info('Opening the child camera
                    // view.') and changed nothing on screen, so the sitter was told a
                    // camera view was opening when it never did. It is now a real
                    // navigation to the monitoring screen.
                    //
                    // Carry the selected job/child so a sitter with more than one
                    // active scope lands on the child whose alert they opened. Route
                    // state is only a locator: media and every monitoring action are
                    // still authorized again by MonitoringAccess on the server.
                    navigate('/baby-monitoring', {
                      state: {
                        jobId: numericJobId,
                        childId: monitoredChild?.Child_ID,
                        childName: monitoredChild?.ChildName ?? null,
                      },
                    });
                  }}
                  onWithChild={() => respond('Marked as with the child', monitoring.withChild)}
                />

                {monitoring.error ? (
                  <p role="alert" className={styles.monitorError}>
                    {monitoring.error}
                  </p>
                ) : null}
              </>
            ) : null}
          </section>
        ) : null}

        {/* ── Job Reference + Copy / Last Updated ── */}
        <div className={styles.jobReference}>
          <span style={{ fontSize: '12px', fontWeight: 600, color: 'var(--color-text-secondary)' }}>
            Job Reference: <strong style={{ color: 'var(--color-text)' }}>#{job.Job_ID ?? '—'}</strong>
          </span>
          <CopyButton value={String(job.Job_ID ?? '')} label="Copy Job Reference" />
        </div>
        <p className={styles.lastUpdated}>
          Last updated: {new Date().toLocaleDateString(undefined, { day: 'numeric', month: 'short', year: 'numeric' })}
        </p>

        {/* ── Parent Card ── */}
        <div className={styles.caregiverCard}>
          <div className={styles.avatarWrapper}>
            <UserAvatar
              src={job.ParentPic}
              name={job.ParentName || 'Parent'}
              size={60}
              type="Parents"
              alt="parent"
            />
          </div>

          <div className={styles.caregiverDetails}>
            <p className={styles.caregiverName}>
              {job.ParentName || 'Parent'}
            </p>
            <p className={styles.caregiverId}>
              ID: PK-{String(job.Job_ID).padStart(5, '0')}
            </p>
            {showPrimaryChip && (
              <div className={styles.childPill}>
                {/* PHASE 9.9 - avatar hydration: the child's DB photo
                    (job.PictureAddress from job-details) fills this circle; the
                    name initial (last resort: the old emoji) is the conditional
                    fallback for null URLs and load failures. */}
                <span className={styles.childPillAvatar}>
                  {job.PictureAddress && childPillPicError !== job.PictureAddress ? (
                    <img
                      className={styles.childPillAvatarImg}
                      src={getAvatarUrl(job.PictureAddress, 'Children')}
                      alt=""
                      onError={() => setChildPillPicError(job.PictureAddress)}
                    />
                  ) : (
                    (job.ChildName || '').trim().charAt(0).toUpperCase() || '☺'
                  )}
                </span>
                <span>
                  {job.ChildName || 'Child'} ({childAge}y)
                </span>
              </div>
            )}
            {showPrimaryChip && formatChildren(job) ? (
              <p className={styles.profileChildren}>
                {formatChildren(job)}
              </p>
            ) : null}
          </div>
        </div>

        {/* ── Live Duration Timer ── */}
        <div className={styles.durationSection}>
          <div className={styles.ringOuter} />
          <div className={styles.ringInner} />
          <div className={styles.timerDisc}>
            <span className={styles.timerLabel}>Session · Live Duration</span>
            <h1 className={styles.timerDigits} style={timerColor}>
              {timerDisplay}
            </h1>
            <div className={styles.startedStatus}>
              <span className={styles.pulsingDot} style={dotColor} />
              <span>{timerCaption}</span>
            </div>
          </div>
        </div>
        {exceededBanner}

        {/* ── Info Card ── */}
        <div className={styles.infoCard}>
          {/* Session row — the date and booked window. These are the SAME facts
              the parent's active-session screen shows, so both roles describe
              the session identically. */}
          <div className={styles.infoRow}>
            <div className={styles.iconCircleCalendar}>
              <svg width="20" height="20" viewBox="0 0 24 24" fill="none" stroke="var(--color-primary)" strokeWidth="2" strokeLinecap="round" strokeLinejoin="round">
                <rect x="3" y="4" width="18" height="18" rx="2" ry="2" />
                <line x1="16" y1="2" x2="16" y2="6" />
                <line x1="8" y1="2" x2="8" y2="6" />
                <line x1="3" y1="10" x2="21" y2="10" />
              </svg>
            </div>
            <div className={styles.infoTextCol}>
              <p className={styles.infoLabel}>
                Session
              </p>
              <p className={styles.infoValue}>
                {sessionDateLabel} · {careTimeRange}
              </p>
            </div>
          </div>

          {/* Location row */}
          <hr className={styles.cardDivider} />
          <div className={styles.infoRow}>
            <div className={styles.iconCircleLocation}>
              <Icons.locationOutline />
            </div>
            <div className={styles.infoTextCol}>
              <p className={styles.infoLabel}>
                Location
              </p>
              <p className={styles.infoValue}>
                {job.City || 'N/A'}
              </p>
            </div>
          </div>

          {/* Payment row */}
          <hr className={styles.cardDivider} />
          <div className={styles.infoRow}>
            <div className={styles.iconCirclePayment}>
              <Icons.cashOutline />
            </div>
            <div className={styles.infoTextCol}>
              <p className={styles.infoLabel}>
                SESSION TOTAL
              </p>
              <p className={styles.infoValue}>
                PKR {Number(job.Payment ?? 0).toLocaleString()}
              </p>
            </div>
          </div>
        </div>

        {job?.PendingExtension && (
          <div
            style={{
              background: 'rgba(245, 158, 11, 0.1)',
              border: '1px solid rgba(245, 158, 11, 0.4)',
              borderRadius: '14px',
              padding: '12px 14px',
              marginBottom: '12px',
            }}
          >
            <div style={{ fontWeight: 700, fontSize: '13px', marginBottom: '4px' }}>
              Time Extension Requested (+{job.PendingExtension.AdditionalMinutes} min)
            </div>
            <div style={{ fontSize: '12px', color: 'var(--color-text-secondary, #4b5563)', marginBottom: '10px' }}>
              Parent requested to extend this booking. Accepting updates the scheduled end time and pro-rated payment.
            </div>
            <div style={{ display: 'flex', gap: '8px' }}>
              <button
                type="button"
                disabled={extResponding}
                onClick={async () => {
                  if (extResponding) return;
                  setExtResponding(true);
                  try {
                    await API.acceptJobExtension(numericJobId, job.PendingExtension.ExtensionId);
                    const updated = await API.getJobDetails(numericJobId);
                    if (updated) setJob((prev) => ({ ...(prev || {}), ...updated }));
                  } catch {
                    /* handled on next poll */
                  } finally {
                    setExtResponding(false);
                  }
                }}
                style={{
                  padding: '8px 14px', borderRadius: '10px', border: 'none',
                  background: '#16a34a', color: '#fff', fontWeight: 700, fontSize: '12px', cursor: 'pointer',
                }}
              >
                Accept
              </button>
              <button
                type="button"
                disabled={extResponding}
                onClick={async () => {
                  if (extResponding) return;
                  setExtResponding(true);
                  try {
                    await API.rejectJobExtension(numericJobId, job.PendingExtension.ExtensionId);
                    const updated = await API.getJobDetails(numericJobId);
                    if (updated) setJob((prev) => ({ ...(prev || {}), ...updated }));
                  } catch {
                    /* handled on next poll */
                  } finally {
                    setExtResponding(false);
                  }
                }}
                style={{
                  padding: '8px 14px', borderRadius: '10px', border: '1px solid #d1d5db',
                  background: 'transparent', fontWeight: 600, fontSize: '12px', cursor: 'pointer',
                }}
              >
                Decline
              </button>
            </div>
          </div>
        )}

        {/* ── Phase 10.0 — ASSIGNED TASKS (read-only) ─
            The same server-authoritative allocation the parent sees: one
            Job.AssignedTasks, read by both roles. No checkboxes, no editing. */}
        <AssignedTasksCard
          taskAllocationVersion={job.TaskAllocationVersion ?? job.taskAllocationVersion}
          children={job.Children ?? job.children}
          childTasks={job.ChildTasks ?? job.childTasks}
          assignedTasks={job.AssignedTasks ?? job.assignedTasks}
          taskCompletions={job.TaskCompletions ?? job.taskCompletions ?? []}
          interactive={status === 'In Progress'}
          completingKey={completingTaskKey}
          onCompleteTask={async (childId, taskId) => {
            if (!numericJobId || completingTaskKey) return;
            const key = `${childId}|${taskId}`;
            setCompletingTaskKey(key);
            try {
              await API.completeJobTask(numericJobId, childId, taskId);
              const updated = await API.getJobDetails(numericJobId);
              if (updated) setJob((prev) => ({ ...(prev || {}), ...updated }));
            } catch {
              /* refreshed on poll or retry */
            } finally {
              setCompletingTaskKey(null);
            }
          }}
        />
        {status === 'In Progress' && numericJobId && (
          <div style={{ marginTop: '12px', display: 'flex', justifyContent: 'center' }}>
            <QuickReassuranceButton jobId={numericJobId} childId={job.Child_ID ?? null} />
          </div>
        )}
        {numericJobId && (
          <TaskEvidencePanel
            jobId={numericJobId}
            canUpload={status === 'In Progress'}
            children={job.Children ?? job.children ?? []}
            childTasks={job.ChildTasks ?? job.childTasks ?? []}
            assignedTasks={job.AssignedTasks ?? job.assignedTasks ?? []}
          />
        )}
      </main>

      <BabysitterBottomNav />
    </div>
  );
}

