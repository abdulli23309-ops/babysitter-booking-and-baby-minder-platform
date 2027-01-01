import { useState, useEffect, useRef } from 'react';
import { useNavigate, useLocation } from 'react-router-dom';
import ParentBottomNav from '../../components/layout/ParentBottomNav';
import BackButton from '../../components/ui/BackButton';
import EmptyState from '../../components/ui/EmptyState';
import Modal from '../../components/ui/Modal';
import UserAvatar from '../../components/ui/UserAvatar';
import { useAuth } from '../auth/AuthContext';
import { useToast } from '../../components/ui/ToastContext';
import { API } from '../../services/api';
import AssignedTaskSelector from '../../components/ui/AssignedTaskSelector';
import {
  normalizeTaskIds,
  resolveAssignedTasks,
} from '../../utils/assignedTasks';
import {
  todayISO,
  toDayKey,
  countSelectedWeekdays,
  validateSeriesRange,
  formatLocalDate,
} from '../../utils/dateUtils';
import styles from './sitter-details.module.css';

function toTime24(input) {
  if (!input) return null;
  const s = String(input).trim();
  if (/^\d{2}:\d{2}:\d{2}$/.test(s)) return s;
  const m = s.match(/^(\d{1,2}):(\d{2})\s*(AM|PM)?$/i);
  if (!m) return null;
  let h = parseInt(m[1], 10);
  const min = m[2];
  const ap = (m[3] || '').toUpperCase();
  if (ap === 'PM' && h < 12) h += 12;
  if (ap === 'AM' && h === 12) h = 0;
  return String(h).padStart(2, '0') + ':' + min + ':00';
}

export default function BabySitterDetails() {
  const navigate = useNavigate();
  const location = useLocation();
  const { user, userId } = useAuth();
  const { showToast } = useToast?.() ?? { showToast: () => {} };

  // Phase 1A (idempotency): one ClientRequestId per logical booking-modal
  // submission. Reused across retries (double-tap / timeout-then-retry) so the
  // server replays the original series instead of creating a duplicate; reset
  // after a successful booking so the next booking is a new logical request.
  const clientRequestIdRef = useRef(null);
  // Snapshot of the exact payload most recently handed to createJob, kept so
  // the "Book single day instead" recovery button (rendered outside the
  // handler) can rebuild the same booking with single-day overrides while
  // preserving child/time/location and the idempotency key.
  const lastPayloadRef = useRef(null);

  const sitter = location.state?.sitter;
  const selectedOccurrences = Array.isArray(location.state?.selectedOccurrences)
    ? location.state.selectedOccurrences
    : null;

  // Read locked search from localStorage (saved by SearchBabySitter after a successful search)
  const savedSearch = (() => {
    try { return JSON.parse(localStorage.getItem('lastBookingSearch') || 'null'); }
    catch { return null; }
  })();

  const lockedSearch = savedSearch;

  // Phase 8K: if the parent arrived here from "Find Replacement" / "Find a
  // Sitter for This Day" on a series day, the BookingStatus CTA wrote
  // lastBookingSearch with autoSearch + targetJobId. In that case:
  //   - the schedule is derived from the target job, not editable
  //   - submitting INVITES the picked sitter to the existing job
  //   - no new Job row is created
  // autoSearch is required as well as targetJobId: SearchBabySitter strips the
  // flag the moment it auto-fires, so by the time the parent reaches this modal
  // only targetJobId survives — that is the intended signal.
  //
  // Remediation — replacement context is now STATE, validated against the
  // authoritative job record on arrival. SearchBabySitter intentionally carries
  // targetJobId across every later search (to protect the live replacement
  // flow), which meant an ABANDONED replacement could leave the flag behind
  // forever and make a fresh normal booking behave as a replacement — hiding
  // the "Today's Required Tasks" selector. The rules now are:
  // Phase 8K / Phase 10.0: replacement context is determined strictly from
  // explicit navigation state. Normal searches and direct visits must NEVER
  // accidentally enter replacement mode due to stale localStorage.
  const [replacementFlow, setReplacementFlow] = useState(() => {
    if (location.state?.isReplacement === false) return null;
    if (location.state?.targetJobId) {
      return { targetJobId: location.state.targetJobId };
    }
    if (location.state?.isReplacement === true) {
      try {
        const raw = JSON.parse(localStorage.getItem('lastBookingSearch') || 'null');
        return raw?.targetJobId ? raw : null;
      } catch { return null; }
    }
    return null;
  });

  const isReplacement = Boolean(replacementFlow);

  // Strip ONLY the replacement marker; the rest of lastBookingSearch is the
  // locked search (Step 2 schedule) and must survive for the normal booking.
  const clearReplacementContext = () => {
    setReplacementFlow(null);
    try {
      const raw = JSON.parse(localStorage.getItem('lastBookingSearch') || 'null');
      if (raw && typeof raw === 'object' && raw.targetJobId) {
        delete raw.targetJobId;
        localStorage.setItem('lastBookingSearch', JSON.stringify(raw));
      }
    } catch { /* storage unavailable */ }
  };

  useEffect(() => {
    const targetJobId = replacementFlow?.targetJobId;
    if (!targetJobId) return undefined;
    let cancelled = false;
    (async () => {
      try {
        const job = await API.getJobDetails(targetJobId);
        const status = String(job?.Status ?? job?.status ?? '').trim().toLowerCase();
        // BookingStatus only offers the replacement CTA while its job is
        // Open/Pending (isOpenSeriesDay) — mirror exactly that rule here.
        const stillValid = status === 'open' || status === 'pending';
        if (!cancelled && !stillValid) clearReplacementContext();
      } catch (err) {
        // An explicit 4xx (404 deleted / 403 another parent's / 400 bad id)
        // proves the target no longer applies — clear it. Network errors,
        // 5xx and 401 leave the target unverified: keep replacement semantics.
        const httpStatus = err?.status ?? null;
        const gone = typeof httpStatus === 'number'
          && httpStatus >= 400 && httpStatus < 500 && httpStatus !== 401;
        if (!cancelled && gone) clearReplacementContext();
      }
    })();
    return () => { cancelled = true; };
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, []);


  // Booking Modal States
  const [showChildModal, setShowChildModal] = useState(false);
  const [children, setChildren] = useState([]);
  const [selectedChildIds, setSelectedChildIds] = useState([]);
  const [allChildrenSelected, setAllChildrenSelected] = useState(false);
  // Phase 2A — Per-child task allocation: map of { [childId]: string[] }.
  // Preserved across child selection toggles so switching/re-selecting children
  // never loses task selections.
  const [childTasksMap, setChildTasksMap] = useState({});
  const [activeChildTaskId, setActiveChildTaskId] = useState(null);
  const [requesting, setRequesting] = useState(false);

  // Safe defaults when parent opens details without searching
  const today = new Date().toISOString().split('T')[0];
  const ls = lockedSearch || {};

  // Phase 8L: these four hold the schedule that is now DISPLAY-ONLY in Step 2.
  // The read-only summary renders the `final*` values derived from
  // lockedSearch, so nothing mutates them any more — the setters are removed.
  const sitterId = sitter?.Sitter_ID ?? sitter?.BabySitter_ID ?? sitter?.id ?? null;

  // The state itself is kept because the submit handler and the validation
  // block still read availabilityType / startDate / endDate / selectedDays.
  const [availabilityType] = useState(
    ls?.AvailabilityType === 'Repeat Days' ? 'Repeat Days' : 'Single Day'
  );
  const [startDate] = useState(() => ls?.StartDate || todayISO());
  const [endDate] = useState(() => ls?.EndDate || ls?.StartDate || '');
  const [selectedDays] = useState(() => {
    const raw = ls?.SelectedDays ?? [];
    const arr = Array.isArray(raw)
      ? raw
      : typeof raw === 'object' && raw !== null
      ? Object.keys(raw).filter(k => Boolean(raw[k]))
      : [];
    return arr.map(d => toDayKey(d)).filter(Boolean);
  });
  const [scheduleError, setScheduleError] = useState('');
  const [seriesUnavailable, setSeriesUnavailable] = useState(false);
  const [isFavorite, setIsFavorite] = useState(false);
  const [favoriteBusy, setFavoriteBusy] = useState(false);
  const [isBlocked, setIsBlocked] = useState(Boolean(sitter?.IsBlockedByParent));
  const [blockBusy, setBlockBusy] = useState(false);
  const [childEligibilityMap, setChildEligibilityMap] = useState({});
  const [eligibilityLoading, setEligibilityLoading] = useState(false);

  const finalStart = ls.StartDate || today;
  const finalEnd = ls.EndDate || finalStart;
  const finalStartTime = ls.StartTime || '09:00 AM';
  const finalEndTime = ls.EndTime || '05:00 PM';
  const finalDays = Array.isArray(ls?.SelectedDays)
    ? ls.SelectedDays
    : typeof ls?.SelectedDays === 'object' && ls?.SelectedDays !== null
    ? Object.keys(ls.SelectedDays).filter(k => Boolean(ls.SelectedDays[k]))
    : [];
  const finalAvailType = ls.AvailabilityType || 'One Day';
  const finalAddress = ls.Address || ls.City || 'Not set';
  const finalLat = ls.Latitude || null;
  const finalLng = ls.Longitude || null;
  const finalCity = ls.City || '';

  useEffect(() => {
    let ignore = false;
    async function fetchChildren() {
      if (!userId) return;
      try {
        const data = await API.getChildren(userId);
        if (!ignore && Array.isArray(data)) {
          setChildren(data);
          if (data.length > 0) {
            // Do NOT auto-select first child - selectedChildIds stays for
            // explicit invitation selection and multi-child pairing only.
            // Parents should explicitly select children for booking.
          }
        }
      } catch {
        // silent catch
      }
    }
    fetchChildren();
    return () => {
      ignore = true;
    };
  }, [userId]);

  // Phase 4A: Load persistent favorite & blocked state for this sitter
  useEffect(() => {
    if (!sitterId) return undefined;
    let ignore = false;
    (async () => {
      try {
        const [favList, blockedList] = await Promise.all([
          API.getFavorites().catch(() => []),
          API.getBlockedSitters().catch(() => []),
        ]);
        if (ignore) return;
        if (Array.isArray(favList)) {
          setIsFavorite(favList.some((f) => Number(f.SitterId ?? f.Sitter_ID) === Number(sitterId)));
        }
        if (Array.isArray(blockedList)) {
          const blocked = blockedList.some((b) => Number(b.SitterId ?? b.Sitter_ID) === Number(sitterId));
          setIsBlocked(blocked || Boolean(sitter?.IsBlockedByParent));
        }
      } catch {
        // Non-blocking
      }
    })();
    return () => {
      ignore = true;
    };
  }, [sitterId, sitter?.IsBlockedByParent]);

  // Phase 5A: Evaluate each child's eligibility for this sitter as of the requested service date
  useEffect(() => {
    if (!sitterId || !userId) return undefined;
    let ignore = false;
    queueMicrotask(() => {
      if (!ignore) setEligibilityLoading(true);
    });
    (async () => {
      try {
        const list = await API.getChildEligibility(sitterId, finalStart);
        if (!ignore && Array.isArray(list)) {
          const map = {};
          list.forEach((item) => {
            if (item?.ChildId != null) map[item.ChildId] = item;
          });
          setChildEligibilityMap(map);
          setSelectedChildIds((prev) => prev.filter((id) => map[id]?.IsEligible !== false));
          if (list.some((item) => item?.IsEligible === false)) {
            setAllChildrenSelected(false);
          }
        }
      } catch {
        // Non-blocking: backend CreateJobForSitter still enforces eligibility
      } finally {
        if (!ignore) setEligibilityLoading(false);
      }
    })();
    return () => {
      ignore = true;
    };
  }, [sitterId, userId, finalStart]);

  if (!sitter) {
    return (
      <div className={styles.detailsContainer}>
        <div className={styles.topBar}>
          <BackButton />
          <h1 className={styles.topTitle}>Caregiver Details</h1>
          <div className={styles.headerSpacer} />
        </div>
        <EmptyState
          title="Caregiver Not Found"
          description="Could not locate the requested babysitter profile."
          actionLabel="Find Babysitters"
          onAction={() => navigate('/search-babysitter')}
        />
        <ParentBottomNav />
      </div>
    );
  }

  const name = sitter.FullName ?? sitter.name ?? 'Verified Caregiver';
  const city = sitter.City ?? sitter.city ?? 'Islamabad';
  const rating = Number(sitter.Rating) || 0;
  const rate = sitter.HourlyRate ?? 1200;
  const exp = sitter.ExperienceYears ?? 2;
  const pic = sitter.PictureAddress ?? sitter.profilePicture;
  const bio = sitter.Bio ||
    `${name} is a dedicated and certified childcare specialist with over ${exp} years of hands-on experience in infant care, toddler nutrition, and developmental activities. Trained in pediatric first-aid and CPR.`;
  const phone = sitter.Phone || sitter.PhoneNumber;

  // Phase 2A — derived active booking children & union summary tasks
  const activeBookingChildren = allChildrenSelected
    ? children
    : children.filter((c) => selectedChildIds.includes(c.Child_ID ?? c.id));
  const currentActiveCid =
    activeChildTaskId && activeBookingChildren.some((c) => (c.Child_ID ?? c.id) === activeChildTaskId)
      ? activeChildTaskId
      : (activeBookingChildren[0]?.Child_ID ?? activeBookingChildren[0]?.id ?? null);
  const summaryTasks = resolveAssignedTasks(
    activeBookingChildren.flatMap((c) => childTasksMap[c.Child_ID ?? c.id] || [])
  );

  const handleHireClick = () => {
    if (isBlocked) {
      showToast?.('You have blocked this babysitter. Unblock them to request a booking.', { type: 'warning' });
      return;
    }
    if (children.length === 0) {
      showToast?.('Please register your child profile before booking.', { type: 'warning' });
      navigate('/set-child-profile');
      return;
    }
    setShowChildModal(true);
  };

  const handleToggleFavorite = async () => {
    if (!sitterId || favoriteBusy || isBlocked) return;
    const prev = isFavorite;
    setFavoriteBusy(true);
    setIsFavorite(!prev);
    try {
      if (prev) {
        await API.removeFavorite(sitterId);
        showToast?.('Removed from favorites', { type: 'info' });
      } else {
        await API.addFavorite(sitterId);
        showToast?.('Added to favorites', { type: 'success' });
      }
    } catch (err) {
      setIsFavorite(prev);
      showToast?.(err?.message || 'Could not update favorite.', { type: 'error' });
    } finally {
      setFavoriteBusy(false);
    }
  };

  const handleToggleBlock = async () => {
    if (!sitterId || blockBusy) return;
    setBlockBusy(true);
    try {
      if (isBlocked) {
        await API.unblockSitter(sitterId);
        setIsBlocked(false);
        showToast?.('Babysitter unblocked. They can appear in your searches again.', { type: 'info' });
      } else {
        await API.blockSitter(sitterId);
        setIsBlocked(true);
        setIsFavorite(false);
        showToast?.('Babysitter blocked and removed from favorites.', { type: 'success' });
      }
    } catch (err) {
      showToast?.(err?.message || 'Could not update block status.', { type: 'error' });
    } finally {
      setBlockBusy(false);
    }
  };

  const toggleChildSelection = (cid) => {
    const elig = childEligibilityMap[cid];
    if (elig && elig.IsEligible === false) {
      showToast?.(elig.Reason || 'This child is not eligible for this babysitter.', { type: 'warning' });
      return;
    }

    // Phase 2A — preserve childTasksMap across toggles so switching or
    // re-selecting a child restores their previous task selections.
    setChildTasksMap((prev) => (prev[cid] ? prev : { ...prev, [cid]: [] }));

    // Clicking a child while "All" is on deselects All and picks this one.
    if (allChildrenSelected) {
      setAllChildrenSelected(false);
      setSelectedChildIds([cid]);
      setActiveChildTaskId(cid);
      return;
    }

    const already = selectedChildIds.includes(cid);

    if (already) {
      const next = selectedChildIds.filter((id) => id !== cid);
      setSelectedChildIds(next);
      if (activeChildTaskId === cid) {
        setActiveChildTaskId(next[0] ?? null);
      }
      return;
    }

    // Cap rule: block if selecting this would equal ALL children.
    if (children.length > 1 && selectedChildIds.length + 1 === children.length) {
      showToast?.(
        "To select every child, use 'Take Care for All Children' above.",
        { type: 'error' }
      );
      return;
    }

    setSelectedChildIds([...selectedChildIds, cid]);
    if (!activeChildTaskId) {
      setActiveChildTaskId(cid);
    }
  };

  const handleConfirmBooking = async () => {
    // Phase 8K: skip schedule validation in the replacement flow — the schedule
    // comes from the existing job and the inputs are not rendered.
    if (!isReplacement && availabilityType === 'Repeat Days') {
      if (!startDate || !endDate) {
        setScheduleError('Please set both start and end dates.');
        return;
      }
      if (new Date(endDate) < new Date(startDate)) {
        setScheduleError('End date must be on or after start date.');
        return;
      }
      // Phase 1A removed the old client-side "Series cannot exceed 30 days"
      // gate — the 30-day window is a DEFAULT, not a limit.
      // Phase C: validate with the shared helper that mirrors JobService's
      // CURRENT server rules and messages in the same order (weekday set →
      // zero matches → 6000-occurrence cap → 1,000-day span gate). The backend
      // still has the final say; this only stops a doomed request early with
      // the exact text the server would return (explicit rejection, never
      // silent truncation).
      const rangeCheck = validateSeriesRange(startDate, endDate, selectedDays);
      if (!rangeCheck.ok) {
        setScheduleError(rangeCheck.error);
        return;
      }
    }

    setScheduleError('');

    if (!allChildrenSelected && selectedChildIds.length === 0) {
      showToast?.('Please select at least one child.', { type: 'warning' });
      return;
    }
    setRequesting(true);
    try {
      // Phase 8K: replacement flow — invite the picked sitter to the EXISTING
      // job (Job 152 in this case) instead of creating a brand-new one.
      // Contract (JobInvitationsController.Invite, PHASE D):
      //   POST /api/jobs/{jobId}/invite   body: { ParentId, SitterIds: [] }
      // ParentId is REQUIRED and must equal the authenticated parent, else 403.
      if (isReplacement) {
        if (!sitterId) {
          showToast?.('Sitter missing.', { type: 'warning' });
          setRequesting(false);
          return;
        }
        const parentId = userId ?? user?.Parent_ID;
        if (!parentId) {
          showToast?.('Could not identify your account.', { type: 'error' });
          setRequesting(false);
          return;
        }
        await API.inviteSitters(replacementFlow.targetJobId, {
          ParentId: parentId,
          SitterIds: [sitterId],
        });
        showToast?.('Replacement request sent.', { type: 'success' });
        setShowChildModal(false);
        // Clear the flow so a later normal booking is not mistaken for one.
        setReplacementFlow(null);
        try { localStorage.removeItem('lastBookingSearch'); } catch { /* storage unavailable */ }
        navigate('/my-jobs');
        return;
      }

      const allChildIds = children.map((c) => c.Child_ID ?? c.id).filter(Boolean);

      const finalChildIds = allChildrenSelected
        ? allChildIds
        : selectedChildIds;

      if (finalChildIds.length === 0) {
        showToast?.('Please select at least one eligible child.', { type: 'warning' });
        setRequesting(false);
        return;
      }

      const ineligibleSelected = finalChildIds
        .map((cid) => childEligibilityMap[cid])
        .find((elig) => elig && elig.IsEligible === false);
      if (ineligibleSelected) {
        const msg = ineligibleSelected.Reason || 'One or more selected children are ineligible for this babysitter.';
        setScheduleError(msg);
        showToast?.(msg, { type: 'warning' });
        setRequesting(false);
        return;
      }

      const isMulti = finalChildIds.length > 1;

      const childTasksPayload = finalChildIds.map((cid) => ({
        ChildId: cid,
        Tasks: normalizeTaskIds(childTasksMap[cid] || []),
      }));

      const flatAssignedTasks = normalizeTaskIds(
        childTasksPayload.flatMap((ct) => ct.Tasks)
      );

      // Matches backend CreateJobDto (POST /api/parent/create-job)
      // Pulls from lockedSearch (inherited from Find a Sitter)
      const payload = {
        ParentId: userId ?? user?.Parent_ID,
        ChildId: finalChildIds[0],                     // backend requires one
        SitterId: sitterId,
        City: finalCity || sitter.City || '',
        StartDate: startDate,
        StartTime: toTime24(finalStartTime),
        EndTime: toTime24(finalEndTime),
        Latitude: finalLat,
        Longitude: finalLng,
        MinAge: lockedSearch?.MinAge ?? undefined,
        MaxAge: lockedSearch?.MaxAge ?? undefined,
        PreferredGender: lockedSearch?.PreferredGender ?? undefined,
        IsForAllChildren: isMulti,
        AllChildIds: isMulti ? finalChildIds : [],
        EndDate: availabilityType === 'Repeat Days' ? endDate : startDate,
        AvailabilityType: availabilityType === 'Repeat Days' ? 'Repeat Days' : 'Single Day',
        SelectedDays: availabilityType === 'Repeat Days' ? selectedDays : [],
        SelectedOccurrences: selectedOccurrences && selectedOccurrences.length > 0 ? selectedOccurrences : undefined,
        // Phase 2A — authoritative per-child task allocation + compatibility mirror
        ChildTasks: childTasksPayload,
        AssignedTasks: flatAssignedTasks,
        // Phase 1A — idempotency key (see clientRequestIdRef above).
        ClientRequestId: (clientRequestIdRef.current ??= (
          typeof crypto !== 'undefined' && crypto.randomUUID
            ? crypto.randomUUID()
            : `r-${Date.now()}-${Math.random().toString(36).slice(2)}`
        )),
      };

      lastPayloadRef.current = payload;
      const res = await API.createJob(payload);
      clientRequestIdRef.current = null; // logical request completed — next booking gets a fresh key

      showToast?.('Booking request sent. Waiting for confirmation.', { type: 'success' });
      const created = res?.SeriesCount ?? res?.seriesCount ?? 1;
      if (created > 1) {
        showToast?.(`Booking request sent for ${created} dates.`, { type: 'success' });
      } else {
        showToast?.('Booking request sent.', { type: 'success' });
      }

      setShowChildModal(false);
      navigate('/my-jobs');
    } catch (err) {
      // Phase 1A: surface the server's validation text (E1–E6 / kill-switch) in
      // the modal as well as the toast, verbatim. A 503 with PreferSingleDay
      // means the server's dbo.JobSeries schema is absent; surface a friendly
      // message and offer a single-day conversion instead of a raw error.
      const status = err?.status ?? err?.response?.status;
      const data = err?.data ?? err?.response?.data;
      if (status === 503 && (data?.PreferSingleDay === true || data?.preferSingleDay === true)) {
        setSeriesUnavailable(true);
        setScheduleError(
          "Recurring bookings are temporarily unavailable. Please book a single day instead."
        );
        showToast?.(
          "Recurring bookings are unavailable. We're booking your request as a single day instead.",
          { type: 'warning' }
        );
        return;
      }
      const rawMsg = err?.message || `Booking request failed for ${name}.`;
      const errMsg = typeof rawMsg === 'string' ? rawMsg : JSON.stringify(rawMsg);
      setScheduleError(errMsg);
      showToast?.(errMsg, { type: 'warning' });
    } finally {
      setRequesting(false);
    }
  };

  return (
    <div className={styles.detailsContainer}>
      {/* Universal Top Bar */}
      <header className={styles.topBar}>
        <BackButton />
        <h1 className={styles.topTitle}>Caregiver Details</h1>
        <div className={styles.headerSpacer} />
      </header>

      {/* Pediatric Hero Section */}
      <section className={styles.heroCard}>
        {/* Perfect 120px Circular Avatar */}
        <div className={styles.avatarContainer}>
          <UserAvatar
            src={pic}
            name={name}
            size={120}
            shape="circle"
            type="Sitters"
            className={styles.pediatricAvatar}
          />
          <div className={styles.trustShieldBadge} title="Verified Pediatric Caregiver">
            <svg width="16" height="16" viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="3" strokeLinecap="round" strokeLinejoin="round">
              <polyline points="20 6 9 17 4 12" />
            </svg>
          </div>
        </div>

        <h2 className={styles.sitterName}>{name}</h2>
        <span className={styles.cityBadge}>
          📍 {city}
          {sitter.Age ? ` • ${sitter.Age} yrs` : ''}
          {sitter.Gender ? ` • ${sitter.Gender}` : ''}
        </span>
        {(sitter.PreferredChildMinAgeYears != null || sitter.PreferredChildMaxAgeYears != null || sitter.PreferredChildGender) && (
          <span className={styles.cityBadge} style={{ marginTop: 4 }}>
            🧸 Accepts children
            {sitter.PreferredChildMinAgeYears != null || sitter.PreferredChildMaxAgeYears != null
              ? ` ${sitter.PreferredChildMinAgeYears ?? 0}–${sitter.PreferredChildMaxAgeYears ?? '18+'} yrs`
              : ''}
            {sitter.PreferredChildGender ? ` • ${sitter.PreferredChildGender}` : ''}
          </span>
        )}
        <span className={styles.verifiedTag}>
          <svg width="12" height="12" viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="3" strokeLinecap="round" strokeLinejoin="round">
            <polyline points="20 6 9 17 4 12" />
          </svg>
          Certified Childcare Provider
        </span>

        {/* Phase 4A: Persistent Favorite & Block actions */}
        <div style={{ display: 'flex', gap: 10, justifyContent: 'center', marginTop: 12, flexWrap: 'wrap' }}>
          <button
            type="button"
            disabled={favoriteBusy || isBlocked}
            onClick={handleToggleFavorite}
            style={{
              padding: '8px 14px',
              borderRadius: 999,
              border: '1px solid var(--color-border)',
              background: isFavorite ? 'rgba(232, 98, 42, 0.12)' : 'var(--color-surface)',
              color: isFavorite ? '#E8622A' : 'var(--color-text)',
              fontWeight: 700,
              fontSize: 13,
              cursor: favoriteBusy || isBlocked ? 'not-allowed' : 'pointer',
              opacity: isBlocked ? 0.5 : 1,
            }}
          >
            {isFavorite ? '♥ Favorited' : '♡ Save Favorite'}
          </button>
          <button
            type="button"
            disabled={blockBusy}
            onClick={handleToggleBlock}
            style={{
              padding: '8px 14px',
              borderRadius: 999,
              border: isBlocked ? '1px solid #dc2626' : '1px solid var(--color-border)',
              background: isBlocked ? '#fee2e2' : 'var(--color-surface)',
              color: isBlocked ? '#b91c1c' : 'var(--color-text-secondary)',
              fontWeight: 700,
              fontSize: 13,
              cursor: blockBusy ? 'wait' : 'pointer',
            }}
          >
            {blockBusy ? 'Updating...' : isBlocked ? 'Unblock Sitter' : 'Block Sitter'}
          </button>
        </div>
        {isBlocked && (
          <div
            role="status"
            style={{
              marginTop: 12,
              padding: '10px 14px',
              borderRadius: 12,
              background: '#fef2f2',
              border: '1px solid #fecaca',
              color: '#991b1b',
              fontSize: 13,
              fontWeight: 600,
              textAlign: 'center',
            }}
          >
            You have blocked this babysitter. They are excluded from your search results and unavailable for new bookings. Existing active or completed bookings are not altered.
          </div>
        )}
      </section>

      {/* Pediatric Bento Stats Grid */}
      <section className={styles.bentoGrid} aria-label="Caregiver Qualifications">
        {/* Experience Card with Building Block / Teddy Bear Icon */}
        <div className={styles.bentoCard}>
          <div className={`${styles.bentoIconCircle} ${styles.bentoIconTeddy}`}>
            <svg width="22" height="22" viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="2" strokeLinecap="round" strokeLinejoin="round">
              <rect x="3" y="3" width="8" height="8" rx="2" />
              <rect x="13" y="3" width="8" height="8" rx="2" />
              <rect x="8" y="13" width="8" height="8" rx="2" />
              <circle cx="7" cy="7" r="1" fill="currentColor" />
              <circle cx="17" cy="7" r="1" fill="currentColor" />
              <circle cx="12" cy="17" r="1" fill="currentColor" />
            </svg>
          </div>
          <span className={styles.bentoValue}>{exp}+ Yrs</span>
          <span className={styles.bentoLabel}>EXPERIENCE</span>
        </div>

        {/* Safety/Certified Shield Card */}
        <div className={styles.bentoCard}>
          <div className={`${styles.bentoIconCircle} ${styles.bentoIconShield}`}>
            <svg width="22" height="22" viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="2" strokeLinecap="round" strokeLinejoin="round">
              <path d="M12 22s8-4 8-10V5l-8-3-8 3v7c0 6 8 10 8 10z" />
              <polyline points="9 12 11 14 15 10" strokeWidth="2.5" />
            </svg>
          </div>
          <span className={styles.bentoValue}>{rating > 0 ? `★ ${rating.toFixed(1)}` : '★ New'}</span>
          <span className={styles.bentoLabel}>SAFETY RATED</span>
        </div>

        {/* Hourly Rate Piggy/Coin Card */}
        <div className={styles.bentoCard}>
          <div className={`${styles.bentoIconCircle} ${styles.bentoIconCoin}`}>
            <svg width="22" height="22" viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="2" strokeLinecap="round" strokeLinejoin="round">
              <circle cx="12" cy="12" r="9" />
              <path d="M14.8 9A2 2 0 0 0 13 8h-2a2 2 0 1 0 0 4h2a2 2 0 1 1 0 4h-2a2 2 0 0 1-1.8-1" />
              <line x1="12" y1="6" x2="12" y2="8" />
              <line x1="12" y1="16" x2="12" y2="18" />
            </svg>
          </div>
          <span className={styles.bentoValue}>{rate} PKR</span>
          <span className={styles.bentoLabel}>HOURLY RATE</span>
        </div>
      </section>

      {/* About Section */}
      <section className={styles.bioCard}>
        <h3 className={styles.bioTitle}>About {name}</h3>
        <p className={styles.bioText}>{bio}</p>
      </section>

      {/* Direct Contact Card (if available) */}
      {phone && (
        <section className={styles.quickInfoCard}>
          <div>
            <span className={styles.phoneLabel}>Direct Phone</span>
            <a href={`tel:${phone}`} className={styles.phoneLink}>
              📞 {phone}
            </a>
          </div>
          <span style={{ fontSize: '12px', color: 'var(--color-success-strong)', fontWeight: 700 }}>
            Active Line
          </span>
        </section>
      )}

      {/* Pill-shaped Request Booking Action */}
      <div className={styles.bottomActionWrap}>
        <button
          type="button"
          className={styles.requestBookingBtn}
          onClick={handleHireClick}
          disabled={isBlocked}
          style={isBlocked ? { opacity: 0.5, cursor: 'not-allowed' } : undefined}
        >
          <span>{isBlocked ? 'Sitter Blocked' : 'Request Booking'}</span>
          <svg width="18" height="18" viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="2.5" strokeLinecap="round" strokeLinejoin="round">
            <line x1="5" y1="12" x2="19" y2="12" />
            <polyline points="12 5 19 12 12 19" />
          </svg>
        </button>
      </div>

      {/* Child Selection Modal */}
      <Modal
        open={showChildModal}
        onClose={() => !requesting && setShowChildModal(false)}
      >
        <div style={{
          background: 'var(--color-surface)',
          border: 'none',
          borderRadius: '24px',
          padding: '20px 16px',
          maxHeight: '82vh',
          overflowY: 'auto',
          boxShadow: 'none',
        }}>
          <div style={{ textAlign: 'center', marginBottom: '16px' }}>
            <div style={{ fontSize: 32, marginBottom: 4 }}>⭐</div>
            <h3 style={{ margin: 0, fontSize: '20px', fontWeight: 800, color: 'var(--color-text)', letterSpacing: '-0.3px' }}>Confirm Booking</h3>
            <p style={{ margin: '6px 0 0', fontSize: '13px', color: 'var(--color-text-secondary)', fontWeight: 500 }}>Select a child and confirm your request</p>
          </div>
          <p style={{ margin: '0 0 8px', fontSize: '12px', fontWeight: 700, color: 'var(--color-text-secondary)', textTransform: 'uppercase', letterSpacing: '0.6px' }}>Step 1: Select Child for Care</p>
          {eligibilityLoading && (
            <p style={{ margin: '0 0 8px', fontSize: 12, color: 'var(--color-text-muted)' }}>Checking child eligibility for {finalStart}...</p>
          )}
          {children.length > 1 && (() => {
            const hasAnyIneligible = children.some((c) => {
              const cid = c.Child_ID ?? c.id;
              return childEligibilityMap[cid]?.IsEligible === false;
            });
            return (
              <button
                type="button"
                disabled={hasAnyIneligible}
                onClick={() => {
                  if (hasAnyIneligible) return;
                  if (allChildrenSelected) {
                    setAllChildrenSelected(false);
                    setSelectedChildIds([]);
                    setActiveChildTaskId(null);
                  } else {
                    setAllChildrenSelected(true);
                    setSelectedChildIds([]);
                    setChildTasksMap((prev) => {
                      const next = { ...prev };
                      children.forEach((c) => {
                        const cid = c.Child_ID ?? c.id;
                        if (cid && !next[cid]) next[cid] = [];
                      });
                      return next;
                    });
                    const firstCid = children[0]?.Child_ID ?? children[0]?.id ?? null;
                    setActiveChildTaskId(firstCid);
                  }
                }}
                style={{
                  width: '100%',
                  padding: '12px 16px',
                  borderRadius: '16px',
                  border: allChildrenSelected ? '2px solid #E8622A' : '2px dashed #CBD5E1',
                  background: hasAnyIneligible ? '#f1f5f9' : (allChildrenSelected ? '#FFF1E7' : '#FFFFFF'),
                  color: hasAnyIneligible ? '#94a3b8' : (allChildrenSelected ? '#E8622A' : '#64748B'),
                  fontWeight: 700,
                  fontSize: '14px',
                  cursor: hasAnyIneligible ? 'not-allowed' : 'pointer',
                  display: 'flex',
                  alignItems: 'center',
                  justifyContent: 'center',
                  gap: '8px',
                  marginBottom: '8px',
                  transition: 'all 0.2s ease',
                }}
              >
                🧸 {hasAnyIneligible ? 'All Children Unavailable (some children ineligible)' : (allChildrenSelected ? 'All Children Selected' : 'Take Care for All Children')}
              </button>
            );
          })()}
          <div style={{ display: 'flex', flexDirection: 'column', gap: '8px', marginBottom: '20px', opacity: allChildrenSelected ? 0.5 : 1, transition: 'opacity 0.2s' }}>
            {children.map((child) => {
              const cid = child.Child_ID ?? child.id;
              const cname = child.ChildName ?? child.name ?? 'Child';
              const elig = childEligibilityMap[cid];
              const isIneligible = elig && elig.IsEligible === false;
              const isSelected = !isIneligible && selectedChildIds.includes(cid);
              const badgeLabel = elig?.ReasonCode === 'AGE_EXCEEDED'
                ? 'Age exceeded'
                : elig?.ReasonCode === 'BELOW_MIN_AGE'
                ? 'Below minimum accepted age'
                : elig?.ReasonCode === 'GENDER_MISMATCH'
                ? 'Child gender not accepted'
                : 'Child information unavailable';
              return (
                <button
                  key={cid}
                  type="button"
                  onClick={() => toggleChildSelection(cid)}
                  disabled={allChildrenSelected || isIneligible}
                  style={{
                    padding: '12px 16px',
                    borderRadius: '16px',
                    border: isIneligible ? '1px solid #fecaca' : (isSelected ? '2px solid #E8622A' : '2px solid transparent'),
                    background: isIneligible ? '#fef2f2' : (isSelected ? '#FFFFFF' : 'rgba(255, 255, 255, 0.6)'),
                    boxShadow: isSelected ? '0 4px 12px rgba(232, 98, 42, 0.15)' : 'none',
                    color: isIneligible ? '#991b1b' : (isSelected ? '#E8622A' : '#1A1D2E'),
                    fontWeight: isSelected ? 700 : 600,
                    fontSize: '14px',
                    textAlign: 'left',
                    cursor: isIneligible ? 'not-allowed' : 'pointer',
                    opacity: isIneligible ? 0.85 : 1,
                    display: 'flex',
                    justifyContent: 'space-between',
                    alignItems: 'center',
                    gap: 8,
                    transition: 'all 0.2s ease',
                  }}
                >
                  <span style={{ display: 'flex', alignItems: 'center', gap: '10px', flexWrap: 'wrap' }}>
                    <span style={{ width: 36, height: 36, borderRadius: '50%', background: isIneligible ? '#fee2e2' : (isSelected ? '#FFF1E7' : '#FFFFFF'), display: 'flex', alignItems: 'center', justifyContent: 'center', fontSize: 18 }}>🧸</span>
                    <span>
                      {cname}
                      {elig?.CalculatedAgeYears != null ? ` (${elig.CalculatedAgeYears} yrs)` : ''}
                      {isIneligible && (
                        <span style={{ display: 'block', fontSize: 12, fontWeight: 700, color: '#b91c1c', marginTop: 2 }}>
                          {badgeLabel} — {elig.Reason}
                        </span>
                      )}
                    </span>
                  </span>
                  {isSelected && <span style={{ width: 24, height: 24, borderRadius: '50%', background: 'var(--color-primary)', display: 'flex', alignItems: 'center', justifyContent: 'center', color: 'var(--color-text-inverse)', fontSize: 12, fontWeight: 700 }}>✓</span>}
                </button>
              );
            })}
          </div>
          {/* Remediation — Step 3 (task allocation) now renders IMMEDIATELY
              after Step 1 so the six predefined tasks are unmissable in the
              normal booking flow, before the schedule. Hidden ONLY while a
              validated replacement is active: the submit path then invites a
              sitter to an EXISTING job and cannot change that job's allocation.
              Disabled until a child is selected so tasks never belong to an
              ambiguous booking, and disabled while a request is in flight. */}
          {!isReplacement && (
            <div>
              {activeBookingChildren.length > 1 && (
                <div style={{ display: 'flex', flexWrap: 'wrap', gap: '8px', marginBottom: '10px' }}>
                  {activeBookingChildren.map((child) => {
                    const cid = child.Child_ID ?? child.id;
                    const count = (childTasksMap[cid] || []).length;
                    const isActive = cid === currentActiveCid;
                    return (
                      <button
                        key={cid}
                        type="button"
                        onClick={() => setActiveChildTaskId(cid)}
                        style={{
                          padding: '7px 12px',
                          borderRadius: '999px',
                          border: isActive ? '2px solid #E8622A' : '1px solid #CBD5E1',
                          background: isActive ? '#FFF1E7' : '#FFFFFF',
                          color: isActive ? '#E8622A' : '#334155',
                          fontWeight: 700,
                          fontSize: '13px',
                          cursor: 'pointer',
                          display: 'inline-flex',
                          alignItems: 'center',
                          gap: '6px',
                        }}
                      >
                        <span>🧸 {child.ChildName ?? child.name ?? 'Child'}</span>
                        {count > 0 && (
                          <span style={{
                            background: '#E8622A',
                            color: '#FFFFFF',
                            borderRadius: '999px',
                            padding: '1px 7px',
                            fontSize: '11px',
                            fontWeight: 800,
                          }}>{count}</span>
                        )}
                      </button>
                    );
                  })}
                </div>
              )}
              <AssignedTaskSelector
                selectedTasks={currentActiveCid ? (childTasksMap[currentActiveCid] || []) : []}
                onChange={(tasks) => {
                  if (!currentActiveCid) return;
                  setChildTasksMap((prev) => ({ ...prev, [currentActiveCid]: tasks }));
                }}
                disabled={requesting || activeBookingChildren.length === 0}
              />
            </div>
          )}
          {/* Step 2 is ALWAYS read-only (Phase 8L): the parent already chose this
              schedule in the search filters (lockedSearch / lastBookingSearch).
              Re-asking here invited the parent to change dates or weekdays and
              silently diverge from what they searched for. In the replacement
              flow the schedule is additionally fixed by the target job. */}
          <div className="schedule-step">
            <label style={{ fontWeight: 700, display: 'block', marginBottom: 8, fontSize: 13, color: 'var(--color-text-secondary)', textTransform: 'uppercase', letterSpacing: '0.6px' }}>
              Step 2: Schedule {isReplacement ? '(locked — replacement)' : '(from your search)'}
            </label>

            <div style={{
              background: 'rgb(var(--surface-rgb) / 0.7)',
              borderRadius: 16,
              padding: 14,
              border: '1px solid rgb(var(--primary-rgb) / 0.15)',
              display: 'flex',
              flexDirection: 'column',
              gap: 10,
            }}>
              <div style={{ display: 'flex', alignItems: 'center', gap: 10 }}>
                <span>📅</span>
                <div>
                  <div style={{ fontSize: 12, fontWeight: 700, color: 'var(--color-text-muted)', textTransform: 'uppercase', letterSpacing: 0.4 }}>Date{finalAvailType === 'Repeat Days' ? 's' : ''}</div>
                  <div style={{ fontSize: 14, fontWeight: 600, color: 'var(--color-text)' }}>
                    {finalAvailType === 'Repeat Days' && finalEnd && finalEnd !== finalStart
                      ? `${formatLocalDate(finalStart)} – ${formatLocalDate(finalEnd)}`
                      : formatLocalDate(finalStart)}
                  </div>
                </div>
              </div>

              <div style={{ display: 'flex', alignItems: 'center', gap: 10 }}>
                <span>🕒</span>
                <div>
                  <div style={{ fontSize: 12, fontWeight: 700, color: 'var(--color-text-muted)', textTransform: 'uppercase', letterSpacing: 0.4 }}>Time</div>
                  <div style={{ fontSize: 14, fontWeight: 600, color: 'var(--color-text)' }}>
                    {finalStartTime} – {finalEndTime}
                  </div>
                </div>
              </div>

              {finalAvailType === 'Repeat Days' && finalDays && finalDays.length > 0 && (
                <div style={{ display: 'flex', alignItems: 'flex-start', gap: 10 }}>
                  <span>🔁</span>
                  <div>
                    <div style={{ fontSize: 12, fontWeight: 700, color: 'var(--color-text-muted)', textTransform: 'uppercase', letterSpacing: 0.4 }}>Repeats On</div>
                    <div style={{ fontSize: 14, fontWeight: 600, color: 'var(--color-text)' }}>
                      {finalDays.join(' · ')}
                    </div>
                  </div>
                </div>
              )}

              {finalAvailType !== 'Repeat Days' && (
                <div style={{ display: 'flex', alignItems: 'center', gap: 10 }}>
                  <span>📌</span>
                  <div>
                    <div style={{ fontSize: 12, fontWeight: 700, color: 'var(--color-text-muted)', textTransform: 'uppercase', letterSpacing: 0.4 }}>Type</div>
                    <div style={{ fontSize: 14, fontWeight: 600, color: 'var(--color-text)' }}>
                      Single Day
                    </div>
                  </div>
                </div>
              )}

              {selectedOccurrences && selectedOccurrences.length > 0 ? (() => {
                const breakdown = Array.isArray(sitter?.AvailabilityBreakdown) ? sitter.AvailabilityBreakdown : [];
                const totalSelectedPeriods = selectedOccurrences.reduce((sum, o) => sum + (o.SlotIds?.length || 0), 0);
                const bookedCount = breakdown.filter((b) => b.Status === 'Booked').length;
                const availCount = breakdown.filter((b) => b.Status === 'Available').length;
                const unselectedAvailCount = Math.max(0, availCount - totalSelectedPeriods);
                return (
                  <div style={{ fontSize: 13, padding: '8px 10px', borderRadius: 10, background: 'var(--color-surface-sunken, #f8fafc)', border: '1px solid var(--color-border)' }}>
                    <div style={{ fontWeight: 700, color: 'var(--color-text-strong)' }}>
                      Partial Allocation Summary
                    </div>
                    <div style={{ color: 'var(--color-text)', marginTop: 4 }}>
                      ✓ Requesting <strong>{selectedOccurrences.length}</strong> date(s) ({totalSelectedPeriods} period(s)) from {name}
                    </div>
                    {unselectedAvailCount > 0 && (
                      <div style={{ color: 'var(--color-text-muted)', marginTop: 2 }}>
                        • {unselectedAvailCount} available period(s) left unselected
                      </div>
                    )}
                    {bookedCount > 0 && (
                      <div style={{ color: '#b45309', marginTop: 2 }}>
                        • {bookedCount} period(s) already booked (you can choose another sitter for those dates)
                      </div>
                    )}
                  </div>
                );
              })() : (
                finalAvailType === 'Repeat Days' && finalDays.length > 0 && finalStart && finalEnd && (
                  <p style={{ margin: 0, fontSize: 13, color: 'var(--color-text-muted)' }}>
                    🔁 Creates {countSelectedWeekdays(finalStart, finalEnd, finalDays)}{' '}
                    bookings ({finalDays.join(', ')}) between {finalStart} and {finalEnd}
                  </p>
                )
              )}

              {scheduleError && (
                <p style={{ margin: 0, fontSize: 13, color: 'var(--color-error)' }}>
                  {scheduleError}
                </p>
              )}

              {seriesUnavailable && (
                <div style={{ marginBottom: 12, padding: '10px 12px', border: '1px solid rgb(var(--warning-rgb) / 0.35)', borderRadius: 8, background: 'rgb(var(--warning-rgb) / 0.08)', color: 'var(--color-warning)' }}>
                  <strong>Recurring bookings are unavailable.</strong>
                  <div style={{ fontSize: 13, color: 'var(--color-text-muted)', marginTop: 4 }}>
                    The babysitter's recurring schedule could not be created on the server. To keep your booking, please confirm and book a single day instead. Your selected child, time, and location are unchanged.
                  </div>
                  <button
                    type="button"
                    disabled={requesting}
                    onClick={async () => {
                      if (requesting) return;
                      // Rebuild from the snapshot of the failed submit so the
                      // child/time/location and idempotency key carry over.
                      const base = lastPayloadRef.current;
                      if (!base) return;
                      setSeriesUnavailable(false);
                      setRequesting(true);
                      try {
                        const singleDayPayload = {
                          ...base,
                          AvailabilityType: 'Single Day',
                          EndDate: startDate,
                          SelectedDays: [],
                        };
                        const res = await API.createJob(singleDayPayload);
                        if (res?.Success === false && res?.PreferSingleDay === true) {
                          throw new Error('Could not switch to a single day right now.');
                        }
                        clientRequestIdRef.current = null;
                        setShowChildModal(false);
                        navigate('/my-jobs');
                      } catch (err) {
                        const rawMsg = err?.message || 'Booking request failed.';
                        const errMsg = typeof rawMsg === 'string' ? rawMsg : JSON.stringify(rawMsg);
                        setScheduleError(errMsg);
                        showToast?.(errMsg, { type: 'warning' });
                        setRequesting(false);
                      }
                    }}
                    style={{ marginTop: 8, padding: '8px 14px', borderRadius: 6, background: 'var(--color-primary)', color: 'white', border: 'none', cursor: 'pointer', fontWeight: 700, fontSize: '13px' }}
                  >
                    Book single day instead
                  </button>
                </div>
              )}
            </div>
          </div>
          {/* Locked Booking Summary Card */}
          <p style={{ margin: '0 0 8px', fontSize: '12px', fontWeight: 700, color: 'var(--color-text-secondary)', textTransform: 'uppercase', letterSpacing: '0.6px' }}>Step 3: Booking Summary</p>
          <div style={{ background: 'rgb(var(--surface-rgb) / 0.7)', borderRadius: 16, padding: 14, marginBottom: 20, border: '1px solid rgb(var(--primary-rgb) / 0.15)' }}>
            <div style={{ fontSize: 12, fontWeight: 700, letterSpacing: 0.5, color: 'var(--color-text-muted)', marginBottom: 8 }}>BOOKING SUMMARY (LOCKED FROM YOUR SEARCH)</div>
            <div style={{ display: 'flex', gap: 10, marginBottom: 8 }}>
              <span>📅</span>
              <div>
                <div style={{ fontWeight: 600 }}>Schedule</div>
                <div style={{ fontSize: 13, color: 'var(--color-text-muted)' }}>
                  {finalAvailType === 'One Day' ? finalStart : `${finalStart} → ${finalEnd}`}
                  {finalDays && finalDays.length > 0 ? ` · ${finalDays.join(', ')}` : ''}
                </div>
              </div>
            </div>
            <div style={{ display: 'flex', gap: 10, marginBottom: 8 }}>
              <span>⏰</span>
              <div>
                <div style={{ fontWeight: 600 }}>Care Hours</div>
                <div style={{ fontSize: 13, color: 'var(--color-text-muted)' }}>{finalStartTime} – {finalEndTime}</div>
              </div>
            </div>
            <div style={{ display: 'flex', gap: 10, marginBottom: 8 }}>
              <span>📍</span>
              <div>
                <div style={{ fontWeight: 600 }}>Location</div>
                <div style={{ fontSize: 13, color: 'var(--color-text-muted)' }}>{finalAddress}</div>
              </div>
            </div>
            {/* Phase 10.0 — the task allocation is echoed in the summary so
                the parent reviews exactly what will be sent. Hidden in the
                replacement flow, which cannot change an existing job's tasks. */}
            {!isReplacement && (
              <div style={{ display: 'flex', gap: 10 }}>
                <span>✅</span>
                <div>
                  <div style={{ fontWeight: 600 }}>Today&apos;s Required Tasks</div>
                  {summaryTasks.length === 0 ? (
                    <div style={{ fontSize: 13, color: 'var(--color-text-muted)' }}>No additional tasks selected</div>
                  ) : (
                    <div style={{ display: 'flex', flexDirection: 'column', gap: 2, marginTop: 2 }}>
                      {summaryTasks.map((task) => (
                        <div key={task.id} style={{ fontSize: 13, color: 'var(--color-text-muted)', fontWeight: 600 }}>
                          ✓ {task.label}
                        </div>
                      ))}
                    </div>
                  )}
                </div>
              </div>
            )}
          </div>
          <div style={{ display: 'flex', gap: '12px' }}>
            <button type="button" disabled={requesting} onClick={() => setShowChildModal(false)} style={{ flex: 1, padding: '14px 24px', borderRadius: '999px', background: 'rgb(var(--surface-rgb) / 0.5)', color: 'var(--color-text-secondary)', fontWeight: 700, fontSize: '14px', border: 'none', cursor: 'pointer', transition: 'all 0.2s ease' }}>Cancel</button>
            <button type="button" disabled={requesting} onClick={handleConfirmBooking} style={{ flex: 1, padding: '14px 24px', borderRadius: '999px', background: 'linear-gradient(135deg, var(--color-primary) 0%, var(--color-primary) 100%)', color: 'var(--color-text-inverse)', fontWeight: 700, fontSize: '14px', border: 'none', boxShadow: '0 8px 20px rgb(var(--primary-rgb) / 0.3)', cursor: requesting ? 'wait' : 'pointer', opacity: requesting ? 0.7 : 1, transition: 'all 0.2s ease' }}>{requesting ? 'Booking...' : 'Confirm & Send Request'}</button>
          </div>
        </div>
      </Modal>

      <ParentBottomNav />
    </div>
  );
}
