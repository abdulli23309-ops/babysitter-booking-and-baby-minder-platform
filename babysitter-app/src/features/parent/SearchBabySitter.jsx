import { useState, useEffect, useCallback, useMemo, useRef } from 'react';
import { useNavigate } from 'react-router-dom';
import ParentBottomNav from '../../components/layout/ParentBottomNav';
import BackButton from '../../components/ui/BackButton';
import UserAvatar from '../../components/ui/UserAvatar';
import { useAuth } from '../auth/AuthContext';
import { useToast } from '../../components/ui/ToastContext';
import { API } from '../../services/api';
import { formatLocalDate, todayISO, addDaysISO, daysBetweenISO, validateSeriesRange, DEFAULT_SERIES_WINDOW_DAYS, MAX_SERIES_SPAN_DAYS } from '../../utils/dateUtils';
import LocationPointPicker from '../../components/ui/LocationPointPicker';
import HomeLocationModal from '../../components/ui/HomeLocationModal';
import styles from './search-babysitter.module.css';

const AVAILABILITY_TYPES = ['One Day', 'Repeat Days'];
const DAYS_COL1 = ['Monday', 'Wednesday', 'Friday', 'Sunday'];
const DAYS_COL2 = ['Tuesday', 'Thursday', 'Saturday'];

const ALL_DAYS = ['Monday', 'Tuesday', 'Wednesday', 'Thursday', 'Friday', 'Saturday', 'Sunday'];

// eslint-disable-next-line no-unused-vars
const TIME_SLOT_OPTIONS = [
  { id: 1, label: '08:00–10:00' },
  { id: 2, label: '11:00–13:00' },
  { id: 3, label: '14:00–16:00' },
  { id: 4, label: '17:00–19:00' },
  { id: 5, label: '20:00–22:00' },
  { id: 8, label: '23:00–23:59' },
];

const WEEKDAY_INDEX_TO_NAME = ['Sunday', 'Monday', 'Tuesday', 'Wednesday', 'Thursday', 'Friday', 'Saturday'];

function generateMatchingDates(startStr, endStr, daysMap) {
  if (!startStr || !endStr || !daysMap) return [];
  const activeNames = new Set(Object.keys(daysMap).filter((k) => daysMap[k]));
  if (activeNames.size === 0) return [];
  const start = new Date(`${startStr}T00:00:00`);
  const end = new Date(`${endStr}T00:00:00`);
  if (Number.isNaN(start.getTime()) || Number.isNaN(end.getTime()) || end < start) return [];

  const dates = [];
  const cur = new Date(start);
  let guard = 0;
  while (cur <= end && guard < 1826) {
    const dayName = WEEKDAY_INDEX_TO_NAME[cur.getDay()];
    if (activeNames.has(dayName)) {
      const y = cur.getFullYear();
      const m = String(cur.getMonth() + 1).padStart(2, '0');
      const d = String(cur.getDate()).padStart(2, '0');
      dates.push(`${y}-${m}-${d}`);
    }
    cur.setDate(cur.getDate() + 1);
    guard += 1;
  }
  return dates;
}

/**
 * Phase 8D — reads the stored booking search.
 *
 * Written by SearchBabySitter itself after a successful search, and by
 * BookingStatus's "Find Replacement" CTA (D3), which writes a same-day
 * 'One Day' request for the day a sitter declined.
 *
 * Two time formats reach this function:
 *   "08:00 AM" — a normal search (stored straight from the 12-hour state)
 *   "08:00"    — the BookingStatus CTA (raw 24-hour slot time)
 * so both are normalised to the 12-hour shape the form's state uses.
 */
const readStoredSearch = () => {
  let stored;
  try {
    stored = JSON.parse(localStorage.getItem('lastBookingSearch') || 'null');
  } catch {
    return null;
  }
  if (!stored || typeof stored !== 'object') return null;

  const toTwelveHour = (value) => {
    const raw = String(value ?? '').trim();
    if (!raw) return null;
    const match = raw.match(/^(\d{1,2}):(\d{2})$/);
    if (!match) return raw; // already "hh:mm AM/PM"
    let h = parseInt(match[1], 10);
    const mm = match[2];
    const ampm = h >= 12 ? 'PM' : 'AM';
    let hh12 = h % 12;
    if (hh12 === 0) hh12 = 12;
    return `${String(hh12).padStart(2, '0')}:${mm} ${ampm}`;
  };

  // SelectedDays is an ARRAY from the CTA and an object map from a search.
  let days = null;
  if (Array.isArray(stored.SelectedDays) && stored.SelectedDays.length > 0) {
    days = ALL_DAYS.reduce((acc, d) => ({ ...acc, [d]: false }), {});
    stored.SelectedDays.forEach((d) => { days[d] = true; });
  } else if (stored.SelectedDays && typeof stored.SelectedDays === 'object') {
    days = stored.SelectedDays;
  }

  return {
    city: stored.City || '',
    availabilityType: stored.AvailabilityType || null,
    startDate: stored.StartDate ? String(stored.StartDate).substring(0, 10) : null,
    endDate: stored.EndDate ? String(stored.EndDate).substring(0, 10) : null,
    startTime: toTwelveHour(stored.StartTime),
    endTime: toTwelveHour(stored.EndTime),
    minRating: stored.MinRating ?? null,
    lat: stored.Latitude ?? null,
    lng: stored.Longitude ?? null,
    // Phase 8H: set by BookingStatus's "Find Replacement" / "Find a Sitter for
    // This Day" CTA. The mount effect below consumes and clears it so the search
    // fires exactly once per CTA tap.
    autoSearch: stored.autoSearch === true,
    days,
    selectedDates: Array.isArray(stored.SelectedDates) ? stored.SelectedDates : null,
    requestedSlotIds: Array.isArray(stored.RequestedSlotIds) ? stored.RequestedSlotIds : [],
    childIds: Array.isArray(stored.ChildIds) ? stored.ChildIds : [],
  };
};

export default function SearchBabySitter() {
  const navigate = useNavigate();
  const { user, userId } = useAuth();
  const { showToast } = useToast?.() ?? { showToast: () => {} };

  // Phase 8D — every filter starts from the stored search when one exists, so
  // a parent arriving from BookingStatus's "Find Replacement" CTA lands on a
  // form already filled in for the declined day. Lazy initialisers are used
  // (rather than an effect) so the first paint already has the right values.
  const stored = useMemo(() => readStoredSearch(), []);

  // Filter States (Phase F-UI-12: Age Group & Experience removed)
  const [city, setCity] = useState(stored?.city ?? '');
  const [availabilityType, setAvailabilityType] = useState(stored?.availabilityType || 'Repeat Days');
  const [startDate, setStartDate] = useState(
    stored?.startDate || todayISO()
  );
  const [endDate, setEndDate] = useState(
    stored?.endDate || addDaysISO(todayISO(), 29)
  );
  const [startTime, setStartTime] = useState(stored?.startTime || '08:00 AM');
  const [endTime, setEndTime] = useState(stored?.endTime || '05:00 PM');
  const [timeError, setTimeError] = useState('');
  const [selectedDays, setSelectedDays] = useState(stored?.days || {
    Monday: true,
    Tuesday: false,
    Wednesday: true,
    Thursday: false,
    Friday: true,
    Saturday: false,
    Sunday: false,
  });
  const [minRating, setMinRating] = useState(stored?.minRating ?? 0);
  // eslint-disable-next-line no-unused-vars
  const [preferredGender, setPreferredGender] = useState(stored?.preferredGender ?? '');
  // eslint-disable-next-line no-unused-vars
  const [minAge, setMinAge] = useState(stored?.minAge ?? '');
  // eslint-disable-next-line no-unused-vars
  const [maxAge, setMaxAge] = useState(stored?.maxAge ?? '');
  const [favorites, setFavorites] = useState({});
  const favoriteBusyIdsRef = useRef(new Set());
  const [registeredChildren, setRegisteredChildren] = useState([]);
  const [childrenLoading, setChildrenLoading] = useState(Boolean(userId));
  const [childrenError, setChildrenError] = useState('');
  const [selectedChildIds, setSelectedChildIds] = useState(() =>
    Array.isArray(stored?.childIds) ? stored.childIds.map(Number).filter((n) => n > 0) : []
  );
  const [childSelectionError, setChildSelectionError] = useState('');
  // eslint-disable-next-line no-unused-vars
  const [selectedSlotIds, setSelectedSlotIds] = useState(stored?.requestedSlotIds || []);
  const [expandedSitterId, setExpandedSitterId] = useState(null);
  const [selectedBreakdownKeys, setSelectedBreakdownKeys] = useState({});

  const generatedDates = useMemo(() => {
    if (availabilityType !== 'Repeat Days') return [];
    return generateMatchingDates(startDate, endDate, selectedDays);
  }, [availabilityType, startDate, endDate, selectedDays]);

  const activeSelectedDates = useMemo(() => {
    if (availabilityType !== 'Repeat Days') return startDate ? [startDate] : [];
    return generatedDates;
  }, [availabilityType, startDate, generatedDates]);

  // Geo-matching: parent location from LocationPointPicker (null = search without location filter)
  const [parentLat, setParentLat] = useState(stored?.lat ?? null);
  const [parentLng, setParentLng] = useState(stored?.lng ?? null);
  const [resolvedAddress, setResolvedAddress] = useState('');
  const [resolvedCity, setResolvedCity] = useState(stored?.city ?? '');

  // Phase 5E: Saved parent OSM home location (independent from manual search pin)
  const [savedHomeLocation, setSavedHomeLocation] = useState(null);
  const [missingHomePrompt, setMissingHomePrompt] = useState(false);
  const [homeModalOpen, setHomeModalOpen] = useState(false);
  const [homeSaving, setHomeSaving] = useState(false);

  const normalizeHomeResponse = (res) => {
    if (!res) return null;
    const lat = res.homeLatitude ?? res.HomeLatitude ?? null;
    const lng = res.homeLongitude ?? res.HomeLongitude ?? null;
    const has = Boolean((res.hasHomeLocation ?? res.HasHomeLocation) && lat != null && lng != null);
    return {
      hasHomeLocation: has,
      homeLatitude: has ? Number(lat) : null,
      homeLongitude: has ? Number(lng) : null,
      homeAddressLabel: res.homeAddressLabel ?? res.HomeAddressLabel ?? null,
    };
  };

  useEffect(() => {
    let mounted = true;
    API.getParentHomeLocation()
      .then((res) => {
        if (mounted && res) setSavedHomeLocation(normalizeHomeResponse(res));
      })
      .catch(() => {});
    return () => { mounted = false; };
  }, []);

  // Phase 8I: where the search map should open. D1 — the JOB site, not the
  // parent's saved home and not the hardcoded Islamabad default that
  // LocationPointPicker falls back to. Only falls back when the stored payload
  // has no coords (an organic search), in which case the child keeps its own
  // default and behaves exactly as before.
  const mapCenter = (stored?.lat != null && stored?.lng != null)
    ? { lat: stored.lat, lng: stored.lng }
    : undefined;

  // Phase 8I: human summary of the ACTIVE criteria for the empty state, e.g.
  // "28 Sep 2026 · 11:00 AM–1:00 PM". Each part is omitted when blank so the
  // sentence never reads "for  · –".
  const emptyStateCriteria = (() => {
    const parts = [];
    if (startDate) {
      const d = formatLocalDate(startDate);
      if (d) parts.push(d);
    }
    if (startTime && endTime && startTime !== endTime) {
      parts.push(`${startTime}–${endTime}`);
    } else if (startTime) {
      parts.push(startTime);
    }
    if (city) parts.push(city);
    return parts.length ? parts.join(' · ') : null;
  })();

  // Live Caregivers state
  const [sitters, setSitters] = useState([]);
  const [loading, setLoading] = useState(true);
  // Phase 8I: true once fetchSitters has completed at least once.
  const [lastSearchRan, setLastSearchRan] = useState(false);

  // Convert 12-hour time ("08:00 AM") to 24-hour with seconds ("08:00:00") for the backend
  const toTime24 = (t) => {
    if (!t) return undefined;
    const match = t.trim().match(/^(\d{1,2}):(\d{2})\s*(AM|PM)$/i);
    if (!match) return t;
    let [, hh, mm, ampm] = match;
    let h = parseInt(hh, 10);
    if (ampm.toUpperCase() === 'PM' && h < 12) h += 12;
    if (ampm.toUpperCase() === 'AM' && h === 12) h = 0;
    return `${String(h).padStart(2, '0')}:${mm}:00`;
  };

  // Convert 12-hour state ("08:00 AM") to 24-hour HH:mm for the native time input value
  const toTimeInputValue = (t) => {
    if (!t) return '';
    const match = t.trim().match(/^(\d{1,2}):(\d{2})\s*(AM|PM)$/i);
    if (!match) return t;
    let [, hh, mm, ampm] = match;
    let h = parseInt(hh, 10);
    if (ampm.toUpperCase() === 'PM' && h < 12) h += 12;
    if (ampm.toUpperCase() === 'AM' && h === 12) h = 0;
    return `${String(h).padStart(2, '0')}:${mm}`;
  };

  // Convert native time input "HH:mm" back to 12-hour state ("hh:mm AM/PM")
  const fromTimeInputValue = (v) => {
    if (!v) return '';
    const match = v.trim().match(/^(\d{1,2}):(\d{2})$/);
    if (!match) return v;
    let h = parseInt(match[1], 10);
    const mm = match[2];
    const ampm = h >= 12 ? 'PM' : 'AM';
    let hh12 = h % 12;
    if (hh12 === 0) hh12 = 12;
    return `${String(hh12).padStart(2, '0')}:${mm} ${ampm}`;
  };

  const fetchSitters = useCallback(async (overrides = {}) => {
    setLoading(true);
    const activeCity = overrides.city !== undefined ? overrides.city : city;
    const activeAvail = overrides.availabilityType !== undefined ? overrides.availabilityType : availabilityType;
    const activeStartD = overrides.startDate !== undefined ? overrides.startDate : startDate;
    const activeEndD = overrides.endDate !== undefined ? overrides.endDate : endDate;
    const activeStartT = overrides.startTime !== undefined ? overrides.startTime : startTime;
    const activeEndT = overrides.endTime !== undefined ? overrides.endTime : endTime;
    const activeRating = overrides.minRating !== undefined ? overrides.minRating : minRating;
    const activeDaysObj = overrides.selectedDays !== undefined ? overrides.selectedDays : selectedDays;
    const activeLat = overrides.parentLat !== undefined ? overrides.parentLat : parentLat;
    const activeLng = overrides.parentLng !== undefined ? overrides.parentLng : parentLng;
    const activeChildIds = overrides.childIds !== undefined ? overrides.childIds : selectedChildIds;

    const t1 = toTime24(activeStartT);
    const t2 = toTime24(activeEndT);
    if (!t1 || !t2) {
      setTimeError('Please select both start and end times.');
      return;
    }
    const toMin = (s) => {
      const [h, m] = String(s || '00:00').split(':').map(Number);
      return (h || 0) * 60 + (m || 0);
    };
    if (toMin(t2) <= toMin(t1)) {
      setTimeError('End time must be after start time.');
      return;
    }
    setTimeError('');

    const isOneDay = activeAvail === 'One Day';
    const sanitizedEndDate = isOneDay ? activeStartD : (activeEndD || undefined);
    const sanitizedDaysList = isOneDay ? [] : Object.keys(activeDaysObj).filter((d) => activeDaysObj[d]);
    const activeDatesForPayload = !isOneDay && activeSelectedDates.length > 0 ? activeSelectedDates : undefined;

    const payload = {
      City: resolvedCity || activeCity.trim() || undefined,
      Latitude: activeLat ?? null,
      Longitude: activeLng ?? null,
      StartDate: activeStartD || undefined,
      EndDate: sanitizedEndDate,
      StartTime: toTime24(activeStartT),
      EndTime: toTime24(activeEndT),
      SelectedDays: sanitizedDaysList.length > 0 ? sanitizedDaysList : undefined,
      SelectedDates: activeDatesForPayload,
      RequestedSlotIds: selectedSlotIds.length > 0 ? selectedSlotIds : undefined,
      MinRating: activeRating > 0 ? activeRating : undefined,
      MinAge: minAge !== '' && Number(minAge) >= 18 ? Number(minAge) : undefined,
      MaxAge: maxAge !== '' && Number(maxAge) >= 18 ? Number(maxAge) : undefined,
      PreferredGender: preferredGender || undefined,
      AvailabilityType: activeAvail || undefined,
      ChildIds: activeChildIds.length > 0 ? activeChildIds : undefined,
    };

    try {
      const data = await API.searchSitters(payload);
      if (Array.isArray(data)) {
        // Filter out deleted/inactive sitters
        const activeOnly = data.filter((s) => !s.IsDeleted && s.IsActive !== false);
        setSitters(activeOnly);
        // Initialize per-sitter available breakdown selections (all Available periods checked by default)
        const nextSel = {};
        activeOnly.forEach((s) => {
          const sid = s.Sitter_ID ?? s.BabySitter_ID ?? s.id;
          const map = {};
          (s.AvailabilityBreakdown || []).forEach((item) => {
            if (item.Status === 'Available') {
              map[`${item.Date}|${item.SlotId}`] = true;
            }
          });
          nextSel[sid] = map;
        });
        setSelectedBreakdownKeys(nextSel);
        try {
          // Phase 8K: preserve the flow keys the BookingStatus CTA wrote.
          // Write search parameters to lastBookingSearch. Only carry
          // targetJobId if this search is explicitly in an active replacement flow.
          const existing = (() => {
            try { return JSON.parse(localStorage.getItem('lastBookingSearch') || 'null'); }
            catch { return null; }
          })();

          const searchPayload = {
            StartDate: activeStartD,
            EndDate: sanitizedEndDate,
            StartTime: activeStartT,
            EndTime: activeEndT,
            SelectedDays: sanitizedDaysList,
            SelectedDates: activeDatesForPayload,
            RequestedSlotIds: selectedSlotIds.length > 0 ? selectedSlotIds : undefined,
            MinRating: activeRating,
            MinAge: minAge !== '' && Number(minAge) >= 18 ? Number(minAge) : undefined,
            MaxAge: maxAge !== '' && Number(maxAge) >= 18 ? Number(maxAge) : undefined,
            PreferredGender: preferredGender || undefined,
            AvailabilityType: activeAvail,
            ChildIds: activeChildIds.length > 0 ? activeChildIds : undefined,
            City: resolvedCity,
            Address: resolvedAddress,
            Latitude: activeLat,
            Longitude: activeLng,
          };

          if (stored?.autoSearch && existing?.targetJobId) {
            searchPayload.targetJobId = existing.targetJobId;
          }

          localStorage.setItem('lastBookingSearch', JSON.stringify(searchPayload));
        } catch { /* storage full or unavailable */ }
      } else {
        setSitters([]);
      }
    } catch {
      setSitters([]);
    } finally {
      setLoading(false);
      // Phase 8I: distinguishes "a search ran and found nobody" (show the
      // guided empty state) from "no search has run yet" (stay quiet).
      setLastSearchRan(true);
    }
  }, [
    city,
    availabilityType,
    startDate,
    endDate,
    startTime,
    endTime,
    selectedDays,
    activeSelectedDates,
    selectedSlotIds,
    minRating,
    minAge,
    maxAge,
    preferredGender,
    parentLat,
    parentLng,
    resolvedCity,
    resolvedAddress,
    selectedChildIds,
    stored?.autoSearch,
  ]);

  // Phase 8H — auto-fire the search when arriving from BookingStatus's
  // "Find Replacement" / "Find a Sitter for This Day" CTA.
  //
  // The flag is cleared from localStorage BEFORE fetchSitters() runs, so:
  //   - a re-render / StrictMode double-invoke cannot loop, and
  //   - coming back to this screen later does not re-fire.
  // No dependency array on purpose: this must run exactly once, after the
  // lazy useState initialisers have hydrated the form from the stored payload.
  const autoSearchFiredRef = useRef(false);
  useEffect(() => {
    if (autoSearchFiredRef.current) return;
    autoSearchFiredRef.current = true;

    if (!stored?.autoSearch) return;

    try {
      const raw = JSON.parse(localStorage.getItem('lastBookingSearch') || 'null');
      if (raw) {
        delete raw.autoSearch;
        localStorage.setItem('lastBookingSearch', JSON.stringify(raw));
      }
    } catch { /* storage full or unavailable */ }

    // Reads the already-hydrated filter state; overrides = {} keeps every
    // current value. Deferred to a microtask so this effect performs no
    // synchronous setState (setLoading is called inside fetchSitters).
    queueMicrotask(() => fetchSitters({}));
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, []);

  // Fetch the authenticated parent's registered children dynamically
  useEffect(() => {
    let ignore = false;
    if (!userId) {
      return undefined;
    }
    async function loadChildren() {
      setChildrenLoading(true);
      setChildrenError('');
      try {
        const list = await API.getChildren(userId);
        if (ignore) return;
        const active = Array.isArray(list) ? list.filter((c) => !c.IsDeleted) : [];
        setRegisteredChildren(active);
        const validIds = new Set(active.map((c) => Number(c.Child_ID ?? c.id)));
        setSelectedChildIds((prev) => prev.filter((id) => validIds.has(id)));
      } catch (err) {
        if (!ignore) {
          setChildrenError(err?.message || 'Could not load registered children.');
          setRegisteredChildren([]);
        }
      } finally {
        if (!ignore) setChildrenLoading(false);
      }
    }
    loadChildren();
    return () => {
      ignore = true;
    };
  }, [userId]);

  // Phase 4A: Hydrate persistent favorites from backend
  useEffect(() => {
    let ignore = false;
    async function loadFavorites() {
      try {
        const list = await API.getFavorites();
        if (!ignore && Array.isArray(list)) {
          const map = {};
          list.forEach((f) => {
            const sid = f.SitterId ?? f.Sitter_ID ?? f.sitterId;
            if (sid) map[sid] = true;
          });
          setFavorites(map);
        }
      } catch {
        // Non-blocking: search still works even if favorites fail to load
      }
    }
    loadFavorites();
    return () => {
      ignore = true;
    };
  }, []);

  // Phase 8D: only run the hardcoded demo search when there is nothing stored to
  // restore. Otherwise it would immediately overwrite the hydrated form.
  useEffect(() => {
    if (readStoredSearch()) return undefined;

    let ignore = false;
    async function loadInitial() {
      try {
        const data = await API.searchSitters({
          City: 'Lahore',
          AvailabilityType: 'Repeat Days',
          StartDate: todayISO(),
          EndDate: addDaysISO(todayISO(), 29),
          SelectedDays: ['Monday', 'Wednesday', 'Friday'],
          MinRating: 4,
          StartTime: '08:00:00',
          EndTime: '17:00:00',
        });
        if (!ignore && Array.isArray(data)) {
          const activeOnly = data.filter((s) => !s.IsDeleted && s.IsActive !== false);
          setSitters(activeOnly);
        } else if (!ignore) {
          setSitters([]);
        }
      } catch {
        if (!ignore) setSitters([]);
      } finally {
        if (!ignore) setLoading(false);
      }
    }
    loadInitial();
    return () => {
      ignore = true;
    };
  }, []);

  const handleToggleDay = (day) => {
    setSelectedDays((prev) => ({ ...prev, [day]: !prev[day] }));
  };

  const handleResetFilters = () => {
    const defaults = {
      city: '',
      availabilityType: 'Repeat Days',
      startDate: todayISO(),
      endDate: addDaysISO(todayISO(), 29),
      startTime: '08:00 AM',
      endTime: '05:00 PM',
      selectedDays: {
        Monday: true,
        Tuesday: false,
        Wednesday: true,
        Thursday: false,
        Friday: true,
        Saturday: false,
        Sunday: false,
      },
      minRating: 4,
    };
    setCity(defaults.city);
    setAvailabilityType(defaults.availabilityType);
    setStartDate(defaults.startDate);
    setEndDate(defaults.endDate);
    setStartTime(defaults.startTime);
    setEndTime(defaults.endTime);
    setSelectedDays(defaults.selectedDays);
    setMinRating(defaults.minRating);
    setParentLat(null);
    setParentLng(null);
    setResolvedAddress('');
    setResolvedCity('');
    setSelectedChildIds([]);
    setChildSelectionError('');
    fetchSitters({ ...defaults, parentLat: null, parentLng: null, childIds: [] });
    showToast?.('Filters reset to default', { type: 'info' });
  };

  const handleSaveFilters = () => {
    if (registeredChildren.length > 0 && selectedChildIds.length === 0) {
      const msg = 'Please select at least one child who needs babysitting.';
      setChildSelectionError(msg);
      showToast?.(msg, { type: 'warning' });
      return;
    }
    setChildSelectionError('');
    fetchSitters();
    showToast?.('Filters saved & applied!', { type: 'success' });
  };

  const allChildrenSelected =
    registeredChildren.length > 0 &&
    registeredChildren.every((c) => selectedChildIds.includes(Number(c.Child_ID ?? c.id)));

  const handleToggleChild = (childId) => {
    const id = Number(childId);
    setChildSelectionError('');
    setSelectedChildIds((prev) =>
      prev.includes(id) ? prev.filter((item) => item !== id) : [...prev, id]
    );
  };

  const handleToggleAllChildren = () => {
    setChildSelectionError('');
    if (allChildrenSelected) {
      setSelectedChildIds([]);
    } else {
      setSelectedChildIds(registeredChildren.map((c) => Number(c.Child_ID ?? c.id)));
    }
  };

  const getChildAgeLabel = (dob) => {
    if (!dob) return null;
    const birth = new Date(dob);
    if (Number.isNaN(birth.getTime())) return null;
    const ref = startDate ? new Date(`${startDate}T00:00:00`) : new Date();
    let age = ref.getFullYear() - birth.getFullYear();
    const m = ref.getMonth() - birth.getMonth();
    if (m < 0 || (m === 0 && ref.getDate() < birth.getDate())) age -= 1;
    return age >= 0 ? `${age} yr${age === 1 ? '' : 's'}` : null;
  };

  const handleToggleFavorite = async (e, id) => {
    e.stopPropagation();
    if (!id || favoriteBusyIdsRef.current.has(id)) return;
    const wasFav = !!favorites[id];
    favoriteBusyIdsRef.current.add(id);
    setFavorites((prev) => ({ ...prev, [id]: !wasFav }));
    try {
      if (wasFav) {
        await API.removeFavorite(id);
        showToast?.('Removed from favorites', { type: 'info' });
      } else {
        await API.addFavorite(id);
        showToast?.('Added to favorites', { type: 'success' });
      }
    } catch (err) {
      setFavorites((prev) => ({ ...prev, [id]: wasFav }));
      showToast?.(err?.message || 'Could not update favorite.', { type: 'error' });
    } finally {
      favoriteBusyIdsRef.current.delete(id);
    }
  };

  const handleSitterClick = (sitter, customOccurrences = null) => {
    const isOneDay = availabilityType === 'One Day';
    const sanitizedEndDate = isOneDay ? startDate : endDate;
    const daysList = isOneDay ? [] : Object.keys(selectedDays).filter((d) => selectedDays[d]);
    const storedSearch = (() => {
      try { return JSON.parse(localStorage.getItem('lastBookingSearch') || 'null'); }
      catch { return null; }
    })();
    const targetJobId = storedSearch?.targetJobId || null;
    const isReplacement = Boolean(targetJobId);

    const sitterId = sitter.Sitter_ID ?? sitter.BabySitter_ID ?? sitter.id;
    let selectedOccurrences = customOccurrences;
    if (!selectedOccurrences && Array.isArray(sitter.AvailabilityBreakdown)) {
      const selMap = selectedBreakdownKeys[sitterId] || {};
      const byDate = {};
      sitter.AvailabilityBreakdown.forEach((item) => {
        if (item.Status === 'Available' && selMap[`${item.Date}|${item.SlotId}`]) {
          if (!byDate[item.Date]) byDate[item.Date] = [];
          byDate[item.Date].push(item.SlotId);
        }
      });
      selectedOccurrences = Object.keys(byDate).sort().map((d) => ({ Date: d, SlotIds: byDate[d] }));
    }

    navigate('/babysitter-details', {
      state: {
        sitter,
        selectedOccurrences,
        isReplacement,
        targetJobId,
        searchParams: {
          startDate,
          endDate: sanitizedEndDate,
          startTime,
          endTime,
          availabilityType,
          selectedDays: daysList,
          selectedDates: activeSelectedDates,
          requestedSlotIds: selectedSlotIds,
          selectedChildIds,
          parentLat,
          parentLng,
          resolvedAddress,
        },
      },
    });
  };

  // Phase 5.1 fix — include the camelCase `pictureAddress` returned by
  // POST /api/parent/login (previously missed, so this header avatar always fell
  // back to the initial letter).
  const parentAvatar =
    user?.pictureAddress ??
    user?.PictureAddress ??
    user?.profilePicture ??
    user?.ProfilePicture ??
    null;
  const parentName = user?.name ?? user?.FullName ?? 'Parent';

  const geocodeSavedAddress = async (address) => {
    const cleaned = String(address || '').trim();
    if (!cleaned) return null;

    const parts = cleaned.split(',').map((p) => p.trim()).filter(Boolean);
    const candidates = [cleaned];
    if (parts.length > 4) {
      candidates.push(parts.slice(-5).join(', '));
      candidates.push(parts.slice(-4).join(', '));
    }
    if (parts.length > 3) {
      candidates.push(parts.slice(-3).join(', '));
    }
    if (parts.length >= 2) {
      const filtered = parts.filter((p) => !/^(Metropolitan Corporation|Tehsil|Division)/i.test(p));
      if (filtered.length >= 2) {
        candidates.push(filtered.join(', '));
        candidates.push(filtered.slice(-4).join(', '));
      }
    }

    const seen = new Set();
    for (const q of candidates) {
      const key = q.toLowerCase();
      if (seen.has(key) || q.length < 4) continue;
      seen.add(key);
      try {
        const url =
          `https://nominatim.openstreetmap.org/search?format=jsonv2&addressdetails=1&limit=1` +
          `&q=${encodeURIComponent(q)}`;
        const res = await fetch(url, { headers: { 'Accept-Language': 'en' } });
        if (!res.ok) continue;
        const data = await res.json();
        if (Array.isArray(data) && data.length > 0) {
          const hit = data[0];
          const gLat = Number(hit.lat);
          const gLng = Number(hit.lon);
          if (Number.isFinite(gLat) && Number.isFinite(gLng)) {
            const a = hit.address || {};
            const gCity = a.city || a.town || a.village || a.municipality || a.county || '';
            return { lat: gLat, lng: gLng, city: gCity };
          }
        }
      } catch {
        // Try next candidate
      }
    }
    return null;
  };

  const handleUseHomeLocation = async () => {
    let home = savedHomeLocation;
    if (!home || (!home.hasHomeLocation && !home.homeAddressLabel)) {
      try {
        const raw = await API.getParentHomeLocation();
        home = normalizeHomeResponse(raw);
        setSavedHomeLocation(home);
      } catch {
        home = null;
      }
    }

    let lat = home?.homeLatitude != null ? Number(home.homeLatitude) : null;
    let lng = home?.homeLongitude != null ? Number(home.homeLongitude) : null;
    let cityName = '';
    const savedLabel = String(home?.homeAddressLabel || user?.address || user?.Address || '').trim();

    if (lat == null || lng == null) {
      if (!savedLabel) {
        setMissingHomePrompt(true);
        return;
      }
      // Fall back to read-only geocoding of Parent.Address; never writes to DB or uses device GPS.
      const geocoded = await geocodeSavedAddress(savedLabel);
      if (!geocoded) {
        setMissingHomePrompt(true);
        showToast?.('Could not locate coordinates for your saved home address. Please pin it on the map.', { type: 'warning' });
        return;
      }
      lat = geocoded.lat;
      lng = geocoded.lng;
      cityName = geocoded.city || '';
    }

    setMissingHomePrompt(false);
    setParentLat(lat);
    setParentLng(lng);
    if (cityName) setResolvedCity(cityName);
    setResolvedAddress(savedLabel || `Saved Home (${lat.toFixed(4)}, ${lng.toFixed(4)})`);
    fetchSitters({ parentLat: lat, parentLng: lng });
  };

  return (
    <div className={styles.searchContainer}>
      {/* Top Header */}
      <header className={styles.topBar}>
        <BackButton />
        <h1 className={styles.pageTitle}>Find a Sitter</h1>
        <div className={styles.headerActions}>
          <button
            type="button"
            className={styles.tuneBtn}
            onClick={handleResetFilters}
            aria-label="Reset Filters"
            title="Reset Filters"
          >
            <svg width="20" height="20" viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="2.2" strokeLinecap="round" strokeLinejoin="round">
              <line x1="4" y1="21" x2="4" y2="14" />
              <line x1="4" y1="10" x2="4" y2="3" />
              <line x1="12" y1="21" x2="12" y2="12" />
              <line x1="12" y1="8" x2="12" y2="3" />
              <line x1="20" y1="21" x2="20" y2="16" />
              <line x1="20" y1="12" x2="20" y2="3" />
              <line x1="1" y1="14" x2="7" y2="14" />
              <line x1="9" y1="8" x2="15" y2="8" />
              <line x1="17" y1="16" x2="23" y2="16" />
            </svg>
          </button>
          <button
            type="button"
            className={styles.userAvatarBtn}
            onClick={() => navigate('/my-profile')}
            aria-label="User Profile"
          >
            <UserAvatar
              src={parentAvatar}
              name={parentName}
              size={38}
              type="Parents"
            />
          </button>
        </div>
      </header>

      {/* Optimized Filter Card (Phase F-UI-12: Age Group & Experience removed) */}
      <section className={styles.filterCard} aria-label="Sitter Search Filters">
        {/* Geo-matching: location search (search + GPS, no map — parent pins an exact point) */}
        <div className={styles.filterGroup}>
          <div style={{ display: 'flex', justifyContent: 'space-between', alignItems: 'center', marginBottom: 6 }}>
            <span className={styles.filterLabel} style={{ marginBottom: 0 }}>SEARCH BY LOCATION</span>
            <button
              type="button"
              onClick={handleUseHomeLocation}
              data-testid="search-home-location-btn"
              style={{
                display: 'inline-flex',
                alignItems: 'center',
                gap: '5px',
                padding: '5px 12px',
                borderRadius: '999px',
                border: '1px solid var(--color-primary)',
                background: 'var(--color-surface)',
                color: 'var(--color-primary)',
                fontSize: '12px',
                fontWeight: 700,
                cursor: 'pointer',
              }}
            >
              🏠 Home
            </button>
          </div>
          {missingHomePrompt && (
            <div
              role="alert"
              data-testid="missing-home-location-alert"
              style={{
                marginBottom: 8,
                padding: '10px 12px',
                borderRadius: '10px',
                background: '#fef3c7',
                border: '1px solid #fcd34d',
                color: '#92400e',
                fontSize: '12px',
                display: 'flex',
                flexWrap: 'wrap',
                alignItems: 'center',
                justifyContent: 'space-between',
                gap: '8px',
              }}
            >
              <span>No saved home location found. Please pin your home on the map first.</span>
              <button
                type="button"
                onClick={() => setHomeModalOpen(true)}
                data-testid="set-home-from-search-btn"
                style={{
                  padding: '5px 10px',
                  borderRadius: '8px',
                  border: 'none',
                  background: '#d97706',
                  color: '#fff',
                  fontSize: '12px',
                  fontWeight: 700,
                  cursor: 'pointer',
                }}
              >
                Set Home Location
              </button>
            </div>
          )}
          <LocationPointPicker
            showSearch
            showMap={true}
            center={mapCenter}
            value={parentLat != null && parentLng != null ? { lat: parentLat, lng: parentLng } : undefined}
            address={resolvedAddress}
            onChange={(pos) => {
              setParentLat(pos.lat);
              setParentLng(pos.lng);
              setResolvedAddress(pos.address || '');
              setResolvedCity(pos.city || '');
              setMissingHomePrompt(false);
            }}
            onResolved={(r) => {
              if (r?.lat != null && r?.lng != null) {
                setParentLat(r.lat);
                setParentLng(r.lng);
              }
              setResolvedAddress(r?.address || r?.city || '');
              setResolvedCity(r?.city || '');
            }}
          />
          <HomeLocationModal
            isOpen={homeModalOpen}
            saving={homeSaving}
            initialLocation={
              savedHomeLocation?.hasHomeLocation
                ? {
                    lat: savedHomeLocation.homeLatitude,
                    lng: savedHomeLocation.homeLongitude,
                    label: savedHomeLocation.homeAddressLabel,
                  }
                : null
            }
            onClose={() => setHomeModalOpen(false)}
            onConfirm={async (loc) => {
              setHomeSaving(true);
              try {
                const res = await API.saveParentHomeLocation({
                  HomeLatitude: loc.lat,
                  HomeLongitude: loc.lng,
                  HomeAddressLabel: loc.label || null,
                });
                setSavedHomeLocation(normalizeHomeResponse(res));
                setMissingHomePrompt(false);
                setHomeModalOpen(false);
                setParentLat(loc.lat);
                setParentLng(loc.lng);
                setResolvedAddress(loc.label || `Saved Home (${loc.lat.toFixed(4)}, ${loc.lng.toFixed(4)})`);
                showToast('Home location saved.', { type: 'success' });
                fetchSitters({ parentLat: loc.lat, parentLng: loc.lng });
              } catch (err) {
                showToast(err?.message || 'Could not save home location.', { type: 'error' });
              } finally {
                setHomeSaving(false);
              }
            }}
          />
          {resolvedAddress && (
            <p style={{ fontSize: 12, color: 'var(--color-text-tertiary)', marginTop: 6 }}>
              {resolvedAddress} — sitters are filtered by their saved work radius.
            </p>
          )}
        </div>

        {/* Availability Type — iOS Segmented Control */}
        <div className={styles.filterGroup}>
          <span className={styles.filterLabel}>AVAILABILITY TYPE</span>
          <div className={styles.segmentedControl} role="radiogroup" aria-label="Availability Type">
            {AVAILABILITY_TYPES.map((avail) => (
              <button
                key={avail}
                type="button"
                className={`${styles.segmentBtn} ${availabilityType === avail ? styles.segmentBtnActive : ''}`}
                onClick={() => setAvailabilityType(avail)}
              >
                {avail}
              </button>
            ))}
          </div>
        </div>

        {/* Date & Time Pickers Grid */}
        <div className={styles.pickersGrid}>
          {/* Start Date / Date */}
          <div className={`${styles.pickerBox} ${availabilityType === 'One Day' ? styles.pickerBoxFullWidth : ''}`}>
            <span className={styles.filterLabel}>
              {availabilityType === 'One Day' ? 'DATE' : 'START DATE'}
            </span>
            <div className={styles.pickerInputWrap}>
              <svg className={styles.pickerIcon} width="16" height="16" viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="2" strokeLinecap="round" strokeLinejoin="round">
                <rect x="3" y="4" width="18" height="18" rx="2" ry="2" />
                <line x1="16" y1="2" x2="16" y2="6" />
                <line x1="8" y1="2" x2="8" y2="6" />
                <line x1="3" y1="10" x2="21" y2="10" />
              </svg>
              <input
                type="date"
                className={styles.pickerInput}
                value={startDate}
                onChange={(e) => setStartDate(e.target.value)}
              />
            </div>
          </div>

          {/* End Date (Only in Repeat Days mode) */}
          {availabilityType === 'Repeat Days' && (
            <div className={styles.pickerBox}>
              <span className={styles.filterLabel}>END DATE</span>
              <div className={styles.pickerInputWrap}>
                <svg className={styles.pickerIcon} width="16" height="16" viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="2" strokeLinecap="round" strokeLinejoin="round">
                  <rect x="3" y="4" width="18" height="18" rx="2" ry="2" />
                  <line x1="16" y1="2" x2="16" y2="6" />
                  <line x1="8" y1="2" x2="8" y2="6" />
                  <line x1="3" y1="10" x2="21" y2="10" />
                </svg>
                <input
                  type="date"
                  className={styles.pickerInput}
                  value={endDate}
                  onChange={(e) => setEndDate(e.target.value)}
                  min={startDate}
                  max={startDate ? addDaysISO(startDate, MAX_SERIES_SPAN_DAYS - 1) : undefined}
                />
              </div>
            </div>
          )}

          {/* Start Time */}
          <div className={styles.pickerBox}>
            <span className={styles.filterLabel}>START TIME</span>
            <div className={styles.pickerInputWrap}>
              <svg className={styles.pickerIcon} width="16" height="16" viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="2" strokeLinecap="round" strokeLinejoin="round">
                <circle cx="12" cy="12" r="10" />
                <polyline points="12 6 12 12 16 14" />
              </svg>
              <input
                type="time"
                className={styles.pickerInput}
                value={toTimeInputValue(startTime)}
                onChange={(e) => setStartTime(fromTimeInputValue(e.target.value))}
              />
            </div>
          </div>

          {/* End Time */}
          <div className={styles.pickerBox}>
            <span className={styles.filterLabel}>END TIME</span>
            <div className={styles.pickerInputWrap}>
              <svg className={styles.pickerIcon} width="16" height="16" viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="2" strokeLinecap="round" strokeLinejoin="round">
                <circle cx="12" cy="12" r="10" />
                <polyline points="12 6 12 12 16 14" />
              </svg>
              <input
                type="time"
                className={styles.pickerInput}
                value={toTimeInputValue(endTime)}
                onChange={(e) => setEndTime(fromTimeInputValue(e.target.value))}
              />
            </div>
          </div>
        </div>

        {/* Phase C: the END DATE above is pre-filled with a 30-calendar-day
            window (today .. today + 29) as a DEFAULT — not a cap. Say so
            explicitly, and mirror the server's span/occurrence rules live so a
            parent never carries a range JobService will reject into the
            booking modal. Validation only runs once at least one weekday is
            selected, so an untouched form shows no spurious error. */}
        {availabilityType === 'Repeat Days' && (() => {
          const activeDays = Object.keys(selectedDays).filter((d) => selectedDays[d]);
          const isDefaultWindow = endDate === addDaysISO(startDate || todayISO(), DEFAULT_SERIES_WINDOW_DAYS);
          const rawSpan = daysBetweenISO(startDate, endDate);
          const check = activeDays.length > 0
            ? validateSeriesRange(startDate, endDate, activeDays)
            : null;
          return (
            <div
              role="status"
              style={{
                display: 'flex',
                flexDirection: 'column',
                gap: 6,
                padding: '10px 14px',
                borderRadius: 12,
                background: check && !check.ok
                  ? 'var(--color-danger-tint, rgba(220, 38, 38, 0.08))'
                  : 'var(--color-surface-sunken)',
                border: check && !check.ok
                  ? '1px solid var(--color-danger-border-strong, rgba(220, 38, 38, 0.35))'
                  : '1px solid var(--color-border-subtle)',
                fontSize: 13,
                color: 'var(--color-text-muted)',
              }}
            >
              <span>
                {isDefaultWindow
                  ? `📅 Showing a ${DEFAULT_SERIES_WINDOW_DAYS + 1}-day window by default — extend the end date to book a longer period (up to ${MAX_SERIES_SPAN_DAYS} days).`
                  : `📅 Custom range of ${Number.isNaN(rawSpan) ? 0 : rawSpan + 1} calendar days.`}
              </span>
              {check && check.ok && (
                <span style={{ color: 'var(--color-success-strong, #15803d)', fontWeight: 600 }}>
                  ✔ {check.occurrenceCount} booking day{check.occurrenceCount === 1 ? '' : 's'} will be created.
                </span>
              )}
              {check && !check.ok && (
                <span style={{ color: 'var(--color-danger-strong, #b91c1c)', fontWeight: 600 }}>
                  ⚠ {check.error}
                </span>
              )}
            </div>
          );
        })()}

        {/* Select Days (Only rendered for Repeat Days) */}
        {availabilityType === 'Repeat Days' && (
          <div className={styles.filterGroup}>
            <span className={styles.filterLabel}>SELECT DAYS</span>
            <div className={styles.daysGrid}>
              <div>
                {DAYS_COL1.map((day) => (
                  <label key={day} className={styles.dayCheckboxLabel}>
                    <div
                      className={`${styles.circularCheckbox} ${selectedDays[day] ? styles.circularCheckboxChecked : ''}`}
                      onClick={() => handleToggleDay(day)}
                      role="checkbox"
                      aria-checked={selectedDays[day]}
                      tabIndex={0}
                      onKeyDown={(e) => (e.key === ' ' || e.key === 'Enter') && handleToggleDay(day)}
                    >
                      {selectedDays[day] && (
                        <svg width="11" height="11" viewBox="0 0 24 24" fill="none" stroke="var(--color-text-inverse)" strokeWidth="3.5" strokeLinecap="round" strokeLinejoin="round">
                          <polyline points="20 6 9 17 4 12" />
                        </svg>
                      )}
                    </div>
                    <span className={styles.dayText}>{day}</span>
                  </label>
                ))}
              </div>

              <div>
                {DAYS_COL2.map((day) => (
                  <label key={day} className={styles.dayCheckboxLabel}>
                    <div
                      className={`${styles.circularCheckbox} ${selectedDays[day] ? styles.circularCheckboxChecked : ''}`}
                      onClick={() => handleToggleDay(day)}
                      role="checkbox"
                      aria-checked={selectedDays[day]}
                      tabIndex={0}
                      onKeyDown={(e) => (e.key === ' ' || e.key === 'Enter') && handleToggleDay(day)}
                    >
                      {selectedDays[day] && (
                        <svg width="11" height="11" viewBox="0 0 24 24" fill="none" stroke="var(--color-text-inverse)" strokeWidth="3.5" strokeLinecap="round" strokeLinejoin="round">
                          <polyline points="20 6 9 17 4 12" />
                        </svg>
                      )}
                    </div>
                    <span className={styles.dayText}>{day}</span>
                  </label>
                ))}
              </div>
            </div>
          </div>
        )}

        {/* Independent Time Periods (optional quick multi-period selection) — commented out from frontend UI */}
        {/*
        <div className={styles.filterGroup}>
          <span className={styles.filterLabel}>
            SPECIFIC PERIODS (OPTIONAL — APPLIES TO ALL SELECTED DATES)
          </span>
          <div style={{ display: 'flex', flexWrap: 'wrap', gap: 6 }}>
            {TIME_SLOT_OPTIONS.map((slot) => {
              const active = selectedSlotIds.includes(slot.id);
              return (
                <button
                  key={slot.id}
                  type="button"
                  onClick={() => {
                    setSelectedSlotIds((prev) =>
                      prev.includes(slot.id) ? prev.filter((id) => id !== slot.id) : [...prev, slot.id]
                    );
                  }}
                  style={{
                    padding: '5px 10px',
                    borderRadius: 999,
                    fontSize: 12,
                    fontWeight: 600,
                    cursor: 'pointer',
                    border: active ? '1px solid var(--color-primary)' : '1px solid var(--color-border)',
                    background: active ? 'var(--color-primary)' : 'var(--color-surface)',
                    color: active ? '#fff' : 'var(--color-text)',
                  }}
                >
                  {slot.label}
                </button>
              );
            })}
          </div>
        </div>
        */}

        {/* Which child needs babysitting? (multi-select checkboxes + All Children shortcut) */}
        <div className={styles.filterGroup} data-testid="child-selection-section">
          <span className={styles.filterLabel}>Which child needs babysitting?</span>
          {childrenLoading ? (
            <p style={{ margin: 0, fontSize: 12, color: 'var(--color-text-muted)' }}>
              Loading your registered children...
            </p>
          ) : childrenError ? (
            <p role="alert" style={{ margin: 0, fontSize: 12, color: 'var(--color-error, #dc2626)' }}>
              {childrenError}
            </p>
          ) : registeredChildren.length === 0 ? (
            <p style={{ margin: 0, fontSize: 12, color: 'var(--color-text-secondary)' }}>
              No registered children found yet. You can add a child from Children Profiles.
            </p>
          ) : (
            <div style={{ display: 'flex', flexDirection: 'column', gap: 8 }}>
              {registeredChildren.length > 1 && (
                <label
                  style={{
                    display: 'flex',
                    alignItems: 'center',
                    gap: 8,
                    padding: '8px 10px',
                    borderRadius: 10,
                    border: allChildrenSelected ? '1.5px solid var(--color-primary)' : '1px solid var(--color-border-strong)',
                    background: allChildrenSelected ? 'var(--color-primary-soft)' : 'var(--color-surface)',
                    cursor: 'pointer',
                    fontSize: 13,
                    fontWeight: 700,
                    color: allChildrenSelected ? 'var(--color-primary)' : 'var(--color-text)',
                  }}
                >
                  <input
                    type="checkbox"
                    checked={allChildrenSelected}
                    onChange={handleToggleAllChildren}
                    aria-label="Select all children"
                    data-testid="child-select-all"
                    style={{ accentColor: 'var(--color-primary)', width: 16, height: 16 }}
                  />
                  <span>All Children ({registeredChildren.length})</span>
                </label>
              )}

              <div style={{ display: 'flex', flexDirection: 'column', gap: 6 }}>
                {registeredChildren.map((child) => {
                  const cid = Number(child.Child_ID ?? child.id);
                  const checked = selectedChildIds.includes(cid);
                  const name = child.ChildName || child.Name || `Child ${cid}`;
                  const ageLabel = getChildAgeLabel(child.DOB ?? child.dob);
                  const genderLabel = child.Gender || child.gender || '';
                  const meta = [ageLabel, genderLabel].filter(Boolean).join(' • ');

                  return (
                    <label
                      key={cid}
                      style={{
                        display: 'flex',
                        alignItems: 'center',
                        justifyContent: 'space-between',
                        gap: 8,
                        padding: '8px 10px',
                        borderRadius: 10,
                        border: checked ? '1.5px solid var(--color-primary)' : '1px solid var(--color-border-subtle)',
                        background: checked ? 'rgb(var(--primary-rgb) / 0.08)' : 'var(--color-surface)',
                        cursor: 'pointer',
                        fontSize: 13,
                        color: 'var(--color-text)',
                      }}
                    >
                      <span style={{ display: 'flex', alignItems: 'center', gap: 8, minWidth: 0 }}>
                        <input
                          type="checkbox"
                          checked={checked}
                          onChange={() => handleToggleChild(cid)}
                          aria-label={name}
                          data-testid={`child-checkbox-${cid}`}
                          style={{ accentColor: 'var(--color-primary)', width: 16, height: 16, flexShrink: 0 }}
                        />
                        <span style={{ fontWeight: 600, overflow: 'hidden', textOverflow: 'ellipsis', whiteSpace: 'nowrap' }}>
                          {name}
                        </span>
                      </span>
                      {meta && (
                        <span style={{ fontSize: 11, fontWeight: 600, color: 'var(--color-text-secondary)', flexShrink: 0 }}>
                          {meta}
                        </span>
                      )}
                    </label>
                  );
                })}
              </div>

              {childSelectionError && (
                <p role="alert" style={{ margin: 0, fontSize: 12, fontWeight: 600, color: 'var(--color-error, #dc2626)' }}>
                  {childSelectionError}
                </p>
              )}
            </div>
          )}
        </div>

        {/* Workstream A: Optional Sitter Age & Gender Preferences — commented out from frontend UI */}
        {/*
        <div className={styles.filterGroup}>
          <span className={styles.filterLabel}>SITTER PREFERENCES (OPTIONAL)</span>
          <div style={{ display: 'flex', gap: '8px', flexWrap: 'wrap', alignItems: 'center' }}>
            <select
              aria-label="Preferred Gender"
              value={preferredGender}
              onChange={(e) => setPreferredGender(e.target.value)}
              style={{
                padding: '8px 10px',
                borderRadius: '10px',
                border: '1px solid var(--color-border, #d1d5db)',
                background: 'var(--color-surface)',
                color: 'var(--color-text)',
                fontSize: '13px',
              }}
            >
              <option value="">Any Gender</option>
              <option value="Female">Female</option>
              <option value="Male">Male</option>
            </select>
            <input
              type="number"
              min="18"
              max="80"
              placeholder="Min Age"
              aria-label="Minimum Age"
              value={minAge}
              onChange={(e) => setMinAge(e.target.value)}
              style={{
                width: '86px',
                padding: '8px 10px',
                borderRadius: '10px',
                border: '1px solid var(--color-border, #d1d5db)',
                background: 'var(--color-surface)',
                color: 'var(--color-text)',
                fontSize: '13px',
              }}
            />
            <input
              type="number"
              min="18"
              max="80"
              placeholder="Max Age"
              aria-label="Maximum Age"
              value={maxAge}
              onChange={(e) => setMaxAge(e.target.value)}
              style={{
                width: '86px',
                padding: '8px 10px',
                borderRadius: '10px',
                border: '1px solid var(--color-border, #d1d5db)',
                background: 'var(--color-surface)',
                color: 'var(--color-text)',
                fontSize: '13px',
              }}
            />
          </div>
        </div>
        */}

        {/* Minimum Rating with Golden Stars */}
        <div className={styles.filterGroup}>
          <span className={styles.filterLabel}>MINIMUM RATING</span>
          <div className={styles.ratingFilterRow}>
            <div className={styles.starsGroup} role="radiogroup" aria-label="Minimum Rating Stars">
              {[1, 2, 3, 4, 5].map((star) => (
                <button
                  key={star}
                  type="button"
                  className={`${styles.starBtn} ${star <= minRating ? styles.starActive : ''}`}
                  onClick={() => setMinRating(star)}
                  aria-label={`${star} star`}
                >
                  ★
                </button>
              ))}
            </div>
            <span className={styles.ratingFilterText}>{minRating}.0 & Up</span>
          </div>
        </div>

        {/* Action Buttons */}
        <div className={styles.filterActionsRow}>
          <button
            type="button"
            className={styles.resetBtn}
            onClick={handleResetFilters}
          >
            Reset
          </button>
          {timeError && (
            <p role="alert" style={{ margin: '0 0 8px', fontSize: 13, color: 'var(--color-error, #dc2626)' }}>
              {timeError}
            </p>
          )}
          <button
            type="button"
            className={styles.saveFiltersBtn}
            onClick={handleSaveFilters}
            disabled={
              !parentLat ||
              !parentLng ||
              !startDate ||
              (availabilityType === 'Repeat Days' && !endDate) ||
              (availabilityType === 'Repeat Days' && !Object.values(selectedDays).some(Boolean))
            }
          >
            Save Filters
          </button>
        </div>
      </section>

      {/* Available Sitters Section */}
      <section className={styles.resultsSection}>
        <div className={styles.resultsHeader}>
          <div>
            <h2 className={styles.resultsTitle}>Available Sitters</h2>
            <p className={styles.resultsCount}>
              {loading
                ? 'Searching...'
                : sitters.length === 0
                ? 'No sitters found for your criteria'
                : `${sitters.length} match${sitters.length !== 1 ? 'es' : ''} found for your area`}
            </p>
          </div>
          <button
            type="button"
            className={styles.viewAllLink}
            onClick={() => {
              setCity('');
              setMinRating(0);
              fetchSitters({ city: '', minRating: 0 });
            }}
          >
            View All
          </button>
        </div>

        {loading ? (
          <div style={{ textAlign: 'center', padding: '40px 0', color: 'var(--color-text-tertiary)', fontWeight: 600 }}>
            Finding certified sitters...
          </div>
        ) : sitters.length === 0 ? (
          /* Surgical Fix 4: The Empty State Masterpiece */
          <div className={styles.emptyStateModule}>
            <div className={styles.emptyCircleWrapper} aria-hidden="true">
              <svg width="36" height="36" viewBox="0 0 24 24" fill="none" stroke="var(--color-primary)" strokeWidth="2.5" strokeLinecap="round" strokeLinejoin="round">
                <circle cx="11" cy="11" r="8" />
                <line x1="21" y1="21" x2="16.65" y2="16.65" />
                <path d="M11 8a3 3 0 0 0-3 3" />
              </svg>
            </div>
            <h3 className={styles.emptyStateTitle}>No Caregivers Found</h3>
            <p className={styles.emptyStateSubtitle}>
              We couldn&apos;t find any certified babysitters matching your exact filters in this area.
            </p>

            {/* Phase 8I: guided recovery. This is the dead-end the parent hits
                after tapping "Find Replacement" — the auto-search is already
                rating-free (MinRating: 0), so the remaining filters are the
                narrow date/time window. Offer the three next-most-likely widenings
                instead of a dead end. Only shown once a search has actually
                completed, so it never appears on a fresh/loading screen. */}
            {lastSearchRan && (
              <div
                style={{
                  display: 'flex',
                  flexDirection: 'column',
                  gap: 8,
                  marginTop: 16,
                  width: '100%',
                  maxWidth: 320,
                }}
              >
                {emptyStateCriteria && (
                  <p
                    style={{
                      margin: '0 0 4px',
                      fontSize: 12,
                      color: 'var(--color-text-tertiary)',
                      textAlign: 'center',
                    }}
                  >
                    No one has published availability for {emptyStateCriteria}.
                  </p>
                )}
                <button
                  type="button"
                  className={styles.widenBtn}
                  onClick={() => {
                    setMinRating(0);
                    fetchSitters({ minRating: 0 });
                  }}
                >
                  Remove rating filter
                </button>
                <button
                  type="button"
                  className={styles.widenBtn}
                  onClick={() => {
                    setStartTime('06:00 AM');
                    setEndTime('10:00 PM');
                    fetchSitters({ startTime: '06:00 AM', endTime: '10:00 PM' });
                  }}
                >
                  Widen time window
                </button>
                <button
                  type="button"
                  className={styles.widenBtn}
                  onClick={() => {
                    setStartDate('');
                    setEndDate('');
                    fetchSitters({ startDate: '', endDate: '' });
                  }}
                >
                  Search a different day
                </button>
                <p
                  style={{
                    margin: '8px 0 4px',
                    fontSize: 12,
                    color: 'var(--color-text-tertiary)',
                    textAlign: 'center',
                  }}
                >
                  or
                </p>
              </div>
            )}
            <button
              type="button"
              className={styles.clearFiltersBtn}
              onClick={handleResetFilters}
              style={{ marginTop: lastSearchRan ? 0 : 16 }}
            >
              Clear All Filters
            </button>
          </div>
        ) : (
          <div className={styles.sitterCardsList}>
            {sitters.map((sitter, idx) => {
              const sitterId = sitter.Sitter_ID ?? sitter.BabySitter_ID ?? sitter.id ?? idx;
              const name = sitter.FullName ?? sitter.name ?? 'Caregiver';
              const expVal = sitter.ExperienceYears ?? 1;
              const rate = sitter.HourlyRate ?? 1000;
              const rawRating = Number(sitter.Rating) || 0;
              const ratingVal = rawRating > 0 ? rawRating.toFixed(1) : 'New';
              const reviewsCount = Number(sitter.ReviewsCount ?? 0);
              const pic = sitter.PictureAddress ?? sitter.profilePicture;
              const isFav = !!favorites[sitterId];
              const isCommitted = sitter.IsCommitted === true;
              // Geo-matching: show distance when the backend returned it (shortest
              // match among the sitter's availability rows; null = no pin data).
              const distKm =
                sitter.DistanceKm === null || sitter.DistanceKm === undefined
                  ? null
                  : Number(sitter.DistanceKm);

              const cardClass = isCommitted
                ? `${styles.sitterCard} ${styles.committedCard}`
                : styles.sitterCard;

              return (
                <div
                  key={sitterId}
                  className={cardClass}
                  onClick={isCommitted ? undefined : () => handleSitterClick(sitter)}
                >
                  {/* Sitter Avatar */}
                  <div className={styles.avatarWrap}>
                    <UserAvatar
                      src={pic}
                      name={name}
                      size={60}
                      shape="circle"
                      type="Sitters"
                    />
                  </div>

                  {/* Sitter Body */}
                  <div className={styles.cardBody}>
                    <h3 className={styles.sitterName}>{name}</h3>
                    <div className={styles.ratingRow}>
                      <span className={styles.starIconGold}>★</span>
                      <span>{ratingVal}</span>
                      <span className={styles.reviewsCount}>({reviewsCount} reviews)</span>
                    </div>
                    <span className={styles.expPill}>
                      {expVal}+ yrs exp
                    </span>
                    {(sitter.Age || sitter.Gender) && (
                      <span className={styles.expPill} style={{ marginTop: 4 }}>
                        {sitter.Age ? `${sitter.Age} yrs` : ''}
                        {sitter.Age && sitter.Gender ? ' • ' : ''}
                        {sitter.Gender || ''}
                      </span>
                    )}
                    {distKm !== null && (
                      <span className={styles.expPill} style={{ marginTop: 4 }}>
                        📍 {distKm.toFixed(1)} km away
                      </span>
                    )}
                    {sitter.AvailabilitySummary && (
                      <div style={{ marginTop: 6, fontSize: 12, fontWeight: 700, color: 'var(--color-primary)' }}>
                        ✓ {sitter.AvailabilitySummary}
                      </div>
                    )}
                    {Array.isArray(sitter.AvailabilityBreakdown) && sitter.AvailabilityBreakdown.length > 0 && (
                      <div style={{ marginTop: 8 }} onClick={(e) => e.stopPropagation()}>
                        <button
                          type="button"
                          onClick={(e) => {
                            e.stopPropagation();
                            setExpandedSitterId(expandedSitterId === sitterId ? null : sitterId);
                          }}
                          style={{
                            background: 'none',
                            border: '1px solid var(--color-border)',
                            borderRadius: 8,
                            padding: '4px 10px',
                            fontSize: 12,
                            fontWeight: 600,
                            color: 'var(--color-primary)',
                            cursor: 'pointer',
                          }}
                        >
                          {expandedSitterId === sitterId ? 'Hide Date Breakdown ▲' : 'Inspect Dates & Select ▾'}
                        </button>

                        {expandedSitterId === sitterId && (() => {
                          const selMap = selectedBreakdownKeys[sitterId] || {};
                          const availableSelectedCount = sitter.AvailabilityBreakdown.filter(
                            (b) => b.Status === 'Available' && selMap[`${b.Date}|${b.SlotId}`]
                          ).length;
                          return (
                            <div
                              style={{
                                marginTop: 8,
                                padding: 10,
                                borderRadius: 10,
                                background: 'var(--color-surface-sunken, #f8fafc)',
                                border: '1px solid var(--color-border)',
                                maxHeight: 260,
                                overflowY: 'auto',
                              }}
                            >
                              <div style={{ fontSize: 11, color: 'var(--color-text-muted)', marginBottom: 6 }}>
                                Select the available date/time periods you want to request ({availableSelectedCount} selected):
                              </div>
                              <table style={{ width: '100%', fontSize: 12, borderCollapse: 'collapse' }}>
                                <thead>
                                  <tr style={{ textAlign: 'left', borderBottom: '1px solid var(--color-border)' }}>
                                    <th style={{ padding: '4px 6px' }}>Pick</th>
                                    <th style={{ padding: '4px 6px' }}>Date</th>
                                    <th style={{ padding: '4px 6px' }}>Period</th>
                                    <th style={{ padding: '4px 6px' }}>Status</th>
                                  </tr>
                                </thead>
                                <tbody>
                                  {sitter.AvailabilityBreakdown.map((item) => {
                                    const key = `${item.Date}|${item.SlotId}`;
                                    const isAvail = item.Status === 'Available';
                                    const isBooked = item.Status === 'Booked';
                                    const checked = isAvail && !!selMap[key];
                                    return (
                                      <tr key={key} style={{ borderBottom: '1px solid var(--color-border)', opacity: isAvail ? 1 : 0.65 }}>
                                        <td style={{ padding: '4px 6px' }}>
                                          <input
                                            type="checkbox"
                                            disabled={!isAvail}
                                            checked={checked}
                                            onChange={() => {
                                              setSelectedBreakdownKeys((prev) => ({
                                                ...prev,
                                                [sitterId]: {
                                                  ...(prev[sitterId] || {}),
                                                  [key]: !checked,
                                                },
                                              }));
                                            }}
                                          />
                                        </td>
                                        <td style={{ padding: '4px 6px', whiteSpace: 'nowrap' }}>{item.Date}</td>
                                        <td style={{ padding: '4px 6px', whiteSpace: 'nowrap' }}>{item.Label}</td>
                                        <td style={{ padding: '4px 6px', fontWeight: 700, color: isAvail ? '#15803d' : isBooked ? '#b45309' : '#64748b' }}>
                                          {item.Status}
                                        </td>
                                      </tr>
                                    );
                                  })}
                                </tbody>
                              </table>
                              <div style={{ marginTop: 8, display: 'flex', justifyContent: 'flex-end' }}>
                                <button
                                  type="button"
                                  disabled={availableSelectedCount === 0}
                                  onClick={() => handleSitterClick(sitter)}
                                  style={{
                                    padding: '6px 14px',
                                    borderRadius: 999,
                                    border: 'none',
                                    background: availableSelectedCount > 0 ? 'var(--color-primary)' : '#cbd5e1',
                                    color: '#fff',
                                    fontSize: 12,
                                    fontWeight: 700,
                                    cursor: availableSelectedCount > 0 ? 'pointer' : 'not-allowed',
                                  }}
                                >
                                  Request Selected ({availableSelectedCount})
                                </button>
                              </div>
                            </div>
                          );
                        })()}
                      </div>
                    )}
                    {isCommitted && (
                      <div className={styles.committedMessage}>
                        Already committed to another family during your selected schedule.
                      </div>
                    )}
                  </div>

                  {/* Right Column: Heart & Rate Text */}
                  <div className={styles.cardRightCol}>
                    {!isCommitted && (
                      <button
                        type="button"
                        className={`${styles.heartBtn} ${isFav ? styles.heartBtnActive : ''}`}
                        onClick={(e) => handleToggleFavorite(e, sitterId)}
                        aria-label={isFav ? 'Remove from favorites' : 'Add to favorites'}
                      >
                        <svg width="20" height="20" viewBox="0 0 24 24" fill={isFav ? 'currentColor' : 'none'} stroke="currentColor" strokeWidth="2">
                          <path d="M20.84 4.61a5.5 5.5 0 0 0-7.78 0L12 5.67l-1.06-1.06a5.5 5.5 0 0 0-7.78 7.78l1.06 1.06L12 21.23l7.78-7.78 1.06-1.06a5.5 5.5 0 0 0 0-7.78z" />
                        </svg>
                      </button>
                    )}
                    <span className={styles.rateText}>
                      {rate.toLocaleString()} PKR/hr
                    </span>
                  </div>
                </div>
              );
            })}
          </div>
        )}
      </section>

      <ParentBottomNav />
    </div>
  );
}
