import { useState, useEffect, useCallback } from 'react';
import { useNavigate, useParams, useLocation, useSearchParams } from 'react-router-dom';
import BabysitterBottomNav from '../../components/layout/BabysitterBottomNav';
import BackButton from '../../components/ui/BackButton';
import { API } from '../../services/api';
import UserAvatar from '../../components/ui/UserAvatar';
import { useAuth } from '../auth/AuthContext';
import { useToast } from '../../components/ui/ToastContext';
import styles from './job-details.module.css';
import requestStyles from './job-request.module.css';
import SeriesContractOverview from '../../components/series/SeriesContractOverview';
import AssignedTasksCard from '../../components/ui/AssignedTasksCard';
import { groupJobsBySeries } from '../../utils/seriesGrouping';

const buildImageUrl = (pic) => {
  if (!pic) return null;
  if (pic.startsWith('http') || pic.startsWith('data:')) return pic;
  const parts = pic.split('/');
  if (parts.length === 2) {
    const [type, filename] = parts;
    return `/api/images/${type}/${filename}`;
  }
  return `/api/images/default/${pic}`;
};

const SLOT_TIME_MAP = {
  1: { start: '08:00', end: '10:00' },
  2: { start: '10:00', end: '12:00' },
  3: { start: '12:00', end: '14:00' },
  4: { start: '14:00', end: '16:00' },
  5: { start: '16:00', end: '18:00' },
  6: { start: '18:00', end: '20:00' },
  7: { start: '20:00', end: '22:00' },
};

/**
 * Phase 5.1 fix — the Reject / Confirm pair is ONLY meaningful while the request
 * is still awaiting this sitter's response. Every other lifecycle state
 * (Assigned, Confirmed, In Progress, Completed, Cancelled, Superseded…) must
 * render read-only.
 *
 * The status is normalised first (trim + lowercase + collapse spaces/underscores
 * /hyphens) so 'In Progress', 'InProgress' and 'in-progress' all compare equal to
 * the same bucket, and the whitelist is deliberately closed: anything unknown
 * hides the buttons instead of showing them.
 */
const AWAITING_SITTER_CONFIRMATION = new Set([
  'open',                                   // Open request awaiting a sitter
  'pending',                                // Pending sitter confirmation
  'invited',                                // Invited — awaiting this sitter's reply
  'requested',                              // Request sent to the sitter
  'awaiting confirmation',
  'awaiting sitter confirmation',
  'waiting for sitter confirmation',
  'waiting for your response',              // Copy used by the invitations screen
]);

const normalizeStatus = (status) =>
  String(status ?? '')
    .trim()
    .toLowerCase()
    .replace(/[\s_-]+/g, ' ');

const isAwaitingSitterConfirmation = (status) =>
  AWAITING_SITTER_CONFIRMATION.has(normalizeStatus(status));

const formatTime12 = (time24) => {
  if (!time24) return '';
  const [hour, minute] = time24.split(':').map(Number);
  const period = hour >= 12 ? 'PM' : 'AM';
  const hour12 = hour % 12 || 12;
  return `${hour12}:${String(minute || 0).padStart(2, '0')} ${period}`;
};

const getTimeRange = (job) => {
  if (job?.SlotTimes && job.SlotTimes.length > 0) {
    const start = job.SlotTimes[0].StartTime?.substring(0, 5);
    const end = job.SlotTimes[job.SlotTimes.length - 1].EndTime?.substring(0, 5);
    return `${formatTime12(start)} – ${formatTime12(end)}`;
  }
  if (job?.SlotIds && job.SlotIds.length > 0) {
    const times = job.SlotIds
      .map((id) => SLOT_TIME_MAP[id])
      .filter(Boolean)
      .sort((a, b) => a.start.localeCompare(b.start));
    if (times.length > 0) {
      return `${formatTime12(times[0].start)} – ${formatTime12(times[times.length - 1].end)}`;
    }
  }
  return 'Flexible / Time not specified';
};


const JobDetails = () => {
  const navigate = useNavigate();
  const { jobId } = useParams();
  const location = useLocation();
  const { user, userId } = useAuth();
  const toast = useToast();

  const passedJob = location.state?.job;
  const numericJobId = jobId ? parseInt(jobId, 10) : location.state?.jobId || passedJob?.Job_ID;
  const isInvalidId = !numericJobId || Number.isNaN(numericJobId) || numericJobId <= 0;
  const [searchParams] = useSearchParams();
  const seriesIdParam = searchParams.get('seriesId') ? parseInt(searchParams.get('seriesId'), 10) : location.state?.seriesId || null;

  const [job, setJob] = useState(() => passedJob || null);
  const [seriesInvitations, setSeriesInvitations] = useState([]);
  const [selectedInvIds, setSelectedInvIds] = useState({});
  const [loading, setLoading] = useState(() => !passedJob && !isInvalidId);
  const [actionBusy, setActionBusy] = useState(false);
  const [error, setError] = useState(() => (isInvalidId ? 'Invalid invitation ID.' : null));
  const wantsHistory = searchParams.get('series') === 'history';
  const isCompleted = (job?.Status || '').toLowerCase() === 'completed';

  const loadSeriesInvitations = useCallback(async (targetSeriesId) => {
    if (!targetSeriesId) return;
    try {
      const all = await API.getSitterInvitations();
      const matching = (Array.isArray(all) ? all : []).filter(
        (inv) => Number(inv.JobSeries_ID) === Number(targetSeriesId)
      );
      const grouped = groupJobsBySeries(matching);
      const group = grouped.find((g) => g.type === 'series' && Number(g.seriesId) === Number(targetSeriesId));
      const sortedJobs = group ? group.jobs : matching;
      setSeriesInvitations(sortedJobs);
      setSelectedInvIds((prev) => {
        const next = {};
        sortedJobs.forEach((inv) => {
          if (String(inv.Status || '').toLowerCase() === 'invited') {
            next[inv.JobInvitation_ID] = prev[inv.JobInvitation_ID] !== undefined ? prev[inv.JobInvitation_ID] : true;
          }
        });
        return next;
      });
    } catch {
      /* keep existing invitations if refresh fails */
    }
  }, []);

  useEffect(() => {
    if (wantsHistory && isCompleted && job?.Job_ID) {
      navigate(
        `/completed-job-details/${job.Job_ID}?series=history`,
        { replace: true }
      );
    }
  }, [wantsHistory, isCompleted, job?.Job_ID, navigate]);

  useEffect(() => {
    if (isInvalidId) return;

    let isMounted = true;
    (async () => {
      try {
        const data = await API.getJobDetails(numericJobId);
        if (isMounted && data) {
          setJob(data);
          setError(null);
          const resolvedSeriesId = seriesIdParam || data.JobSeries_ID;
          if (resolvedSeriesId) {
            await loadSeriesInvitations(resolvedSeriesId);
          }
        } else if (isMounted && !data) {
          setError('Invitation not found or no longer available.');
        }
      } catch (err) {
        console.error('Failed to load job details from API:', err);
        if (isMounted) {
          setError(err?.message || 'Could not load job details.');
        }
      } finally {
        if (isMounted) setLoading(false);
      }
    })();

    return () => {
      isMounted = false;
    };
  }, [numericJobId, seriesIdParam, loadSeriesInvitations]);

  const handleConfirm = async () => {
    const effectiveSitterId = userId ?? user?.userId ?? user?.Sitter_ID ?? Number(localStorage.getItem('userId'));
    const effectiveJobId = job?.Job_ID || numericJobId;
    if (!effectiveJobId) {
      navigate('/job-request');
      return;
    }
    if (actionBusy) return;
    setActionBusy(true);
    try {
      await API.confirmJob(effectiveJobId, effectiveSitterId);
      toast?.success?.('Booking confirmed successfully!');
      navigate('/job-accepted-success');
    } catch (e) {
      const msg = e?.response?.data?.message || e?.message || 'Failed to confirm job.';
      setError(msg);
      toast?.error?.(msg);
    } finally {
      setActionBusy(false);
    }
  };

  const handleReject = async () => {
    const effectiveJobId = job?.Job_ID || numericJobId;
    if (!effectiveJobId) {
      navigate('/job-request');
      return;
    }
    if (actionBusy) return;
    setActionBusy(true);
    try {
      if (API.declineInvitationByJob) {
        await API.declineInvitationByJob(effectiveJobId);
      }
      toast?.info?.('Job request declined.');
      navigate('/job-request');
    } catch (e) {
      const msg = e?.response?.data?.message || e?.message || 'Failed to decline job.';
      setError(msg);
      toast?.error?.(msg);
    } finally {
      setActionBusy(false);
    }
  };

  if (loading) {
    return (
      <div className={styles.container}>
        <div className={styles.topBar}>
          <BackButton />
          <h1 className={styles.pageTitle}>Job Details</h1>
        </div>
        <div style={{ textAlign: 'center', padding: '60px 0', color: 'var(--color-text-tertiary)' }}>
          Loading job details...
        </div>
        <BabysitterBottomNav />
      </div>
    );
  }

  if (error && !job) {
    return (
      <div className={styles.container}>
        <div className={styles.topBar}>
          <BackButton />
          <h1 className={styles.pageTitle}>Job Details</h1>
        </div>
        <div style={{ textAlign: 'center', padding: '60px 16px', color: 'var(--color-text-secondary)' }}>
          <p style={{ fontWeight: 600, fontSize: '15px', color: 'var(--color-error)' }}>{error}</p>
          <button
            type="button"
            className={styles.confirmBtn}
            style={{ marginTop: '16px', width: 'auto', padding: '10px 24px', display: 'inline-block' }}
            onClick={() => navigate('/job-request')}
          >
            Back to Invitations
          </button>
        </div>
        <BabysitterBottomNav />
      </div>
    );
  }

  const parentName = job?.ParentName || 'Parent';
  const rating = Number(job?.ParentRating ?? job?.Rating ?? 0).toFixed(1);
  const locationText = job?.City || job?.ParentAddress || 'Location not specified';
  const rawChildren = Array.isArray(job?.children) && job.children.length > 0
    ? job.children
    : Array.isArray(job?.Children) && job.Children.length > 0
    ? job.Children
    : job?.ChildName
    ? [{ name: job.ChildName, age: job.ChildAge, gender: job.Gender, picture: job.PictureAddress }]
    : [];
  const childrenList = rawChildren;
  const formattedDate = job?.JobDate
    ? new Date(job.JobDate).toLocaleDateString('en-GB', { day: 'numeric', month: 'short', year: 'numeric' })
    : 'No date set';
  const timeRange = getTimeRange(job);
  const paymentRate = job?.Payment ?? 0;

  // Phase 5.2 (F3): the sitter's own view — the title reflects the lifecycle stage.
  const normalizedJobStatus = normalizeStatus(job?.Status);
  const pageTitle =
    normalizedJobStatus === 'invited' || normalizedJobStatus === 'accepted'
      ? 'Job Preview'
      : normalizedJobStatus === 'assigned' || normalizedJobStatus === 'in progress'
      ? 'Session Brief'
      : 'Job Details';

  const effectiveSeriesId = seriesIdParam || job?.JobSeries_ID || null;
  const hasSeriesOccurrences = effectiveSeriesId != null && seriesInvitations.length > 0;
  const invitedOccurrences = seriesInvitations.filter(
    (inv) => String(inv.Status || '').toLowerCase() === 'invited'
  );
  const activeSelectedIds = invitedOccurrences
    .map((inv) => inv.JobInvitation_ID)
    .filter((id) => selectedInvIds[id]);
  const seriesAnchor = seriesInvitations[0] || null;
  const seriesDates = seriesInvitations
    .map((j) => (j.JobDate ? new Date(j.JobDate).getTime() : null))
    .filter((t) => t != null);
  const seriesStartStr = seriesDates.length
    ? new Date(Math.min(...seriesDates)).toLocaleDateString('en-US', { month: 'short', day: 'numeric' })
    : 'Flexible';
  const seriesEndStr = seriesDates.length
    ? new Date(Math.max(...seriesDates)).toLocaleDateString('en-US', { month: 'short', day: 'numeric' })
    : '';
  const seriesDateRange = seriesEndStr && seriesEndStr !== seriesStartStr ? `${seriesStartStr} - ${seriesEndStr}` : seriesStartStr;

  const handleAcceptSelectedSeries = async () => {
    if (actionBusy || activeSelectedIds.length === 0) return;
    setActionBusy(true);
    try {
      const res = await API.acceptSelectedInvitations(activeSelectedIds);
      const rejected = res?.rejectedCompetingCount ?? 0;
      toast?.success?.(
        rejected > 0
          ? `Accepted ${activeSelectedIds.length} occurrence(s). ${rejected} conflicting request(s) from other parents were resolved.`
          : `Accepted ${activeSelectedIds.length} occurrence(s)!`
      );
      await loadSeriesInvitations(effectiveSeriesId);
      const updatedJob = await API.getJobDetails(numericJobId).catch(() => null);
      if (updatedJob) setJob(updatedJob);
    } catch (err) {
      toast?.error?.(err?.message || 'Failed to accept selected occurrences.');
      await loadSeriesInvitations(effectiveSeriesId);
    } finally {
      setActionBusy(false);
    }
  };

  const handleDeclineSeries = async () => {
    if (actionBusy || !seriesAnchor?.JobInvitation_ID) return;
    const confirmed = window.confirm(
      `Decline this entire series? This declines all ${seriesInvitations.length} day(s) and cannot be undone.`
    );
    if (!confirmed) return;
    setActionBusy(true);
    try {
      await API.declineInvitation(seriesAnchor.JobInvitation_ID);
      toast?.info?.('Invitation declined.');
      navigate('/job-request');
    } catch (err) {
      toast?.error?.(err?.message || 'Failed to decline invitation.');
      setActionBusy(false);
    }
  };

  // Phase 5.1 fix: Reject / Confirm are rendered only while the request is still
  // awaiting this sitter's confirmation. Active (Assigned / Confirmed /
  // In Progress), Cancelled and Completed jobs are strictly read-only.
  const showSitterActions = !hasSeriesOccurrences && isAwaitingSitterConfirmation(job?.Status);

  return (
    <div className={styles.container}>
      {/* Universal Top Header */}
      <div className={styles.topBar}>
        <BackButton />
        <h1 className={styles.pageTitle}>{pageTitle}</h1>
      </div>

      {/* Parent Information Card */}
      <div className={styles.parentCard}>
        <UserAvatar
          src={job?.ParentPic}
          name={parentName}
          size={52}
          type="Parents"
          alt={parentName}
        />
        <div className={styles.parentInfo}>
          <div className={styles.parentNameRow}>
            <h2 className={styles.parentName}>{parentName}</h2>
            <div className={styles.ratingBadge}>
              <svg width="14" height="14" viewBox="0 0 24 24" fill="var(--color-warning)">
                <polygon points="12 2 15.09 8.26 22 9.27 17 14.14 18.18 21.02 12 17.77 5.82 21.02 7 14.14 2 9.27 8.91 8.26 12 2" />
              </svg>
              <span>{rating} Rating</span>
            </div>
          </div>
          <span className={styles.parentSubtitle}>Member since 2022</span>
          <span className={styles.parentLocation}>📍 {locationText}</span>
        </div>
      </div>

      {/* Child Information Section */}
      <h3 className={styles.sectionTitle}>Child Information</h3>
      {childrenList.length === 0 ? (
        <div className={styles.childCard} style={{ justifyContent: 'center', color: 'var(--color-text-tertiary)' }}>
          <span>No specific child profile attached to this request.</span>
        </div>
      ) : (
        <div className={styles.childList}>
          {childrenList.map((child, idx) => {
            const childName = child?.name || child?.ChildName || 'Child';
            const childAge = child?.age ?? child?.ChildAge ?? '?';
            const childGender = child?.gender || child?.Gender || 'N/A';
            const childPic = child?.picture || child?.PictureAddress;
            return (
              <div key={idx} className={styles.childCard}>
                {childPic ? (
                  <img
                    src={buildImageUrl(childPic)}
                    alt={childName}
                    className={styles.childAvatar}
                    style={{ objectFit: 'cover' }}
                    onError={(e) => {
                      e.currentTarget.onerror = null;
                      e.currentTarget.style.display = 'none';
                    }}
                  />
                ) : (
                  <div className={styles.childAvatar}>
                    {childGender === 'Girl' || childGender === 'Female' ? '👧' : '👦'}
                  </div>
                )}
                <div className={styles.childInfo}>
                  <h4 className={styles.childName}>{childName}</h4>
                  <span className={styles.childMetaText}>Age: {childAge}{Number.isNaN(Number(childAge)) ? '' : ' Years Old'}</span>
                  <span className={styles.childMetaText}>Gender: {childGender}</span>
                  {child.SpecialRequirements && (
                    <div className="childSpecialNote" style={{
                      marginTop: 8,
                      padding: '8px 10px',
                      background: 'rgba(232, 98, 42, 0.08)',
                      borderLeft: '3px solid var(--color-primary, #E8622A)',
                      borderRadius: 6,
                      fontSize: 13,
                      color: 'var(--color-text, #1A1D2E)',
                    }}>
                      <strong style={{ fontSize: 11, textTransform: 'uppercase',
                                      letterSpacing: 0.5 }}>⚠️ Special attention</strong>
                      <p style={{ margin: '4px 0 0', fontSize: 13 }}>
                        {child.SpecialRequirements}
                      </p>
                    </div>
                  )}
                </div>
              </div>
            );
          })}
        </div>
      )}

      <AssignedTasksCard
        taskAllocationVersion={job?.TaskAllocationVersion ?? job?.taskAllocationVersion}
        children={childrenList}
        childTasks={job?.ChildTasks ?? job?.childTasks}
        assignedTasks={job?.AssignedTasks ?? job?.assignedTasks}
      />

      {/* Job Specifics 4-Bento Grid */}
      <h3 className={styles.sectionTitle}>Job Specifics</h3>
      <div className={styles.bentoGrid}>
        {/* Date Bento */}
        <div className={styles.bentoCard}>
          <div className={styles.bentoHeader}>
            <svg width="14" height="14" viewBox="0 0 24 24" fill="none" stroke="var(--color-primary)" strokeWidth="2" strokeLinecap="round" strokeLinejoin="round">
              <rect x="3" y="4" width="18" height="18" rx="2" ry="2" />
              <line x1="16" y1="2" x2="16" y2="6" />
              <line x1="8" y1="2" x2="8" y2="6" />
              <line x1="3" y1="10" x2="21" y2="10" />
            </svg>
            <span>DATE</span>
          </div>
          <span className={styles.bentoValue}>{formattedDate}</span>
        </div>

        {/* Time Bento */}
        <div className={styles.bentoCard}>
          <div className={styles.bentoHeader}>
            <svg width="14" height="14" viewBox="0 0 24 24" fill="none" stroke="var(--color-primary)" strokeWidth="2" strokeLinecap="round" strokeLinejoin="round">
              <circle cx="12" cy="12" r="10" />
              <polyline points="12 6 12 12 16 14" />
            </svg>
            <span>TIME</span>
          </div>
          <span className={styles.bentoValue}>{timeRange}</span>
        </div>

        {/* Location Bento */}
        <div className={styles.bentoCard}>
          <div className={styles.bentoHeader}>
            <svg width="14" height="14" viewBox="0 0 24 24" fill="none" stroke="var(--color-primary)" strokeWidth="2" strokeLinecap="round" strokeLinejoin="round">
              <path d="M21 10c0 7-9 13-9 13s-9-6-9-13a9 9 0 0 1 18 0z" />
              <circle cx="12" cy="10" r="3" />
            </svg>
            <span>LOCATION</span>
          </div>
          <span className={styles.bentoValue}>{locationText}</span>
        </div>

        {/* Payment Bento */}
        <div className={styles.bentoCard}>
          <div className={styles.bentoHeader}>
            <svg width="14" height="14" viewBox="0 0 24 24" fill="none" stroke="var(--color-primary)" strokeWidth="2" strokeLinecap="round" strokeLinejoin="round">
              <rect x="2" y="6" width="20" height="12" rx="2" />
              <circle cx="12" cy="12" r="2" />
              <path d="M6 12h.01M18 12h.01" />
            </svg>
            <span>PAYMENT</span>
          </div>
          <span className={styles.bentoValue}>PKR {Number(paymentRate).toLocaleString()}</span>
          {(job?.JobSeries_ID != null || job?.SeriesTotalCount > 1) && job?.SeriesTotalPayment != null && (
            <span style={{ display: 'block', marginTop: 4, color: 'var(--color-text-muted)', fontSize: 12 }}>
              per day · PKR {Number(job.SeriesTotalPayment).toLocaleString()} total
            </span>
          )}
        </div>
      </div>

      <SeriesContractOverview job={job} />

      {hasSeriesOccurrences && (
        <section style={{ marginTop: 16 }}>
          <h3 className={styles.sectionTitle}>
            Series Occurrences ({seriesInvitations.length} days · {seriesDateRange})
          </h3>
          <div className={requestStyles.occurrenceList} role="list" aria-label={`Occurrences of the series ${seriesDateRange}`}>
            {seriesInvitations.map((inv) => {
              const isInvited = String(inv.Status || '').toLowerCase() === 'invited';
              const isChecked = isInvited && !!selectedInvIds[inv.JobInvitation_ID];
              return (
                <div
                  key={inv.JobInvitation_ID}
                  role="listitem"
                  className={requestStyles.occurrenceRow}
                  aria-label={`Day ${inv.SeriesOccurrenceIndex ?? ''} ${inv.JobDate ? new Date(inv.JobDate).toDateString() : 'flexible'}, ${inv.Status}`}
                >
                  <div className={requestStyles.occurrenceInfo} style={{ display: 'flex', alignItems: 'center', gap: 8 }}>
                    {isInvited && (
                      <input
                        type="checkbox"
                        checked={isChecked}
                        onChange={() =>
                          setSelectedInvIds((prev) => ({
                            ...prev,
                            [inv.JobInvitation_ID]: !isChecked,
                          }))
                        }
                        aria-label={`Select ${inv.JobDate ? new Date(inv.JobDate).toDateString() : 'occurrence'}`}
                      />
                    )}
                    <div>
                      <span className={requestStyles.occurrenceDate}>
                        Day {inv.SeriesOccurrenceIndex} · {inv.JobDate
                          ? new Date(inv.JobDate).toLocaleDateString('en-US', { weekday: 'short', month: 'short', day: 'numeric' })
                          : 'Flexible'}
                        {inv.TimeSummary ? ` · ${inv.TimeSummary}` : ''}
                      </span>
                      <span className={requestStyles.occurrenceStatus} data-status={String(inv.Status || '').toLowerCase()} style={{ marginLeft: 8 }}>
                        {inv.Status === 'Accepted' ? 'Accepted' : inv.Status === 'Invited' ? 'Awaiting response' : inv.Status}
                      </span>
                    </div>
                  </div>
                  <span className={requestStyles.occurrencePay}>PKR {Number(inv.JobPayment || 0).toLocaleString()}</span>
                </div>
              );
            })}
            <p className={requestStyles.occurrenceHint}>
              {invitedOccurrences.length > 0
                ? `${activeSelectedIds.length} of ${invitedOccurrences.length} pending occurrence(s) selected. Accepting resolves only conflicting requests for those exact dates/times.`
                : 'All occurrences in this series have been responded to.'}
            </p>
          </div>

          {invitedOccurrences.length > 0 ? (
            <div className={requestStyles.requestActions} style={{ marginTop: 12 }}>
              <button
                type="button"
                disabled={actionBusy || activeSelectedIds.length === 0}
                className={requestStyles.btnPrimary}
                aria-label={`Accept selected occurrences: ${activeSelectedIds.length} days`}
                onClick={handleAcceptSelectedSeries}
              >
                {actionBusy
                  ? 'Accepting…'
                  : activeSelectedIds.length === invitedOccurrences.length
                  ? `Accept all (${activeSelectedIds.length})`
                  : `Accept selected (${activeSelectedIds.length})`}
              </button>
              <button
                type="button"
                disabled={actionBusy}
                className={requestStyles.btnOutlineRed}
                aria-label={`Decline series: ${seriesDateRange}, ${seriesInvitations.length} days`}
                onClick={handleDeclineSeries}
              >
                Decline series
              </button>
            </div>
          ) : (
            <p className={requestStyles.acceptedNote} role="status" style={{ marginTop: 12 }}>
              ✅ Accepted — waiting for the parent to hire you. These days appear under My Jobs once hired.
            </p>
          )}
        </section>
      )}

      {effectiveSeriesId != null && !hasSeriesOccurrences && job && (
        <p className={requestStyles.acceptedNote} role="status" style={{ marginTop: 12 }}>
          This series invitation has no remaining pending/accepted occurrences (current status: {job.Status}).
        </p>
      )}

      {/* Bottom Action Buttons (Reject & Confirm) — only while the sitter's
          response is still pending (Phase 5.1: hidden for active / cancelled /
          completed jobs). */}
      {showSitterActions && (
        <div className={styles.actionRow}>
          <button type="button" onClick={handleReject} disabled={actionBusy} className={styles.rejectBtn}>
            {actionBusy ? 'Please wait...' : 'Reject'}
          </button>
          <button type="button" onClick={handleConfirm} disabled={actionBusy} className={styles.confirmBtn}>
            {actionBusy ? 'Confirming...' : 'Confirm'}
          </button>
        </div>
      )}

      <BabysitterBottomNav />
    </div>
  );
};

export default JobDetails;
