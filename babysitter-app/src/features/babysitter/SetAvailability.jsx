import React, { useState, useEffect, useCallback, useRef } from 'react';
import BabysitterBottomNav from '../../components/layout/BabysitterBottomNav';
import BackButton from '../../components/ui/BackButton';
import GoogleMapRadiusPicker from '../../components/ui/GoogleMapRadiusPicker';
import ChildEligibilityPreferencesCard from './ChildEligibilityPreferencesCard';
import { API } from '../../services/api';
import { useAuth } from '../auth/AuthContext';
import { useToast } from '../../components/ui/ToastContext';
import styles from './set-availability.module.css';

// ---------------------------------------------------------------------------
// Set Availability — Weekly Timetable Grid
// Features: 7 day columns (Mon–Sun), 7 standard time slot rows (08:00 AM – 10:00 PM),
// 48px row heights with 6px commute gap spacing, sticky time column on mobile,
// bulk Select All / Clear All, Google Map radius picker, and 4-week per-date save.
// ---------------------------------------------------------------------------

const DAYS_OF_WEEK = [
  { key: 'Monday', label: 'Mon' },
  { key: 'Tuesday', label: 'Tue' },
  { key: 'Wednesday', label: 'Wed' },
  { key: 'Thursday', label: 'Thu' },
  { key: 'Friday', label: 'Fri' },
  { key: 'Saturday', label: 'Sat' },
  { key: 'Sunday', label: 'Sun' },
];

const TIME_SLOTS = [
  { id: 1, label: '08:00 AM – 10:00 AM' },
  { id: 2, label: '11:00 AM – 01:00 PM' },
  { id: 3, label: '02:00 PM – 04:00 PM' },
  { id: 4, label: '05:00 PM – 07:00 PM' },
  { id: 5, label: '08:00 PM – 10:00 PM' },
  // Slot_ID 8 in the DB (identity) = 23:00 – 23:59 late-night slot
  { id: 8, label: '11:00 PM – 11:59 PM' },
];

const formatTime12h = (hhmm) => {
  const [hStr, mStr] = String(hhmm || '00:00').split(':');
  const h = Number(hStr);
  const m = mStr || '00';
  const ampm = h >= 12 ? 'PM' : 'AM';
  const h12 = h % 12 === 0 ? 12 : h % 12;
  return `${String(h12).padStart(2, '0')}:${m} ${ampm}`;
};

const formatLocalDate = (date) => {
  const y = date.getFullYear();
  const m = String(date.getMonth() + 1).padStart(2, '0');
  const d = String(date.getDate()).padStart(2, '0');
  return `${y}-${m}-${d}`;
};

const getNext12WeekDates = (weekdayName) => {
  const dayMap = {
    Sunday: 0,
    Monday: 1,
    Tuesday: 2,
    Wednesday: 3,
    Thursday: 4,
    Friday: 5,
    Saturday: 6,
  };
  const targetDay = dayMap[weekdayName];
  if (targetDay === undefined) return [];

  const dates = [];
  const now = new Date();
  const base = new Date(now.getFullYear(), now.getMonth(), now.getDate());
  const currentDay = base.getDay();
  const daysUntilTarget = (targetDay - currentDay + 7) % 7;

  // 12-week authoring horizon (84 days)
  for (let w = 0; w < 12; w += 1) {
    const d = new Date(base);
    d.setDate(base.getDate() + daysUntilTarget + w * 7);
    dates.push(formatLocalDate(d));
  }
  return dates;
};

const getNext4WeekDates = getNext12WeekDates;

// Phase 8Q: weekday name for a local YYYY-MM-DD key (0 = Sunday, matching
// Date#getDay). Translates a booked/availability date into a grid column key.
const DAY_KEYS = ['Sunday', 'Monday', 'Tuesday', 'Wednesday', 'Thursday', 'Friday', 'Saturday'];

const weekdayKeyFromISO = (isoDate) => {
  if (!isoDate) return null;
  const d = new Date(`${String(isoDate).slice(0, 10)}T00:00:00`);
  if (Number.isNaN(d.getTime())) return null;
  return DAY_KEYS[d.getDay()] ?? null;
};

export default function SetAvailability() {
  const { userId } = useAuth();
  const toast = useToast();

  // Weekly timetable state: keys are weekday names, values are arrays of slot IDs (1-7)
  const [weeklyGrid, setWeeklyGrid] = useState({
    Monday: [],
    Tuesday: [],
    Wednesday: [],
    Thursday: [],
    Friday: [],
    Saturday: [],
    Sunday: [],
  });

  // Modal state for custom confirm dialogs (Clear All, etc.)
  const [showClearConfirm, setShowClearConfirm] = useState(false);
  const [pendingClearAction, setPendingClearAction] = useState(null);
  // Guard against duplicate Clear All submissions while one is in flight.
  const [isClearing, setIsClearing] = useState(false);
  // Request-generation counter to prevent stale polling responses from
  // overwriting newer state after Clear All hydration.
  const availabilityRequestGen = useRef(0);

  // Hourly Rate (PKR) state — hydrated from sitter profile, saved with availability
  const [hourlyRate, setHourlyRate] = useState('');
  const [globalPaused, setGlobalPaused] = useState(false);
  const [globalStatusBusy, setGlobalStatusBusy] = useState(false);

  // Phase 5D (G5/G6): Individual calendar days off state
  const [daysOff, setDaysOff] = useState([]);
  const [daysOffLoading, setDaysOffLoading] = useState(false);
  const [daysOffBusy, setDaysOffBusy] = useState(false);
  const [selectedOffDate, setSelectedOffDate] = useState(() => formatLocalDate(new Date()));
  const [offReason, setOffReason] = useState('');
  const [daysOffError, setDaysOffError] = useState(null);

  // Set to true once the server's saved pin (Latitude/Longitude) has been
  // applied to the map. When true, the geolocation auto-detect effect must
  // NOT run — otherwise it would overwrite the restored saved pin ~200ms
  // after hydration (location-revert bug).
  const hydratedFromServer = useRef(false);

  // Preferred areas
  const [selectedAreas, setSelectedAreas] = useState(() => {
    try {
      const saved = JSON.parse(localStorage.getItem('preferredAreas') || 'null');
      if (Array.isArray(saved) && saved.length > 0) return saved;
    } catch {
      /* ignore */
    }
    return ['DHA Phase 6, Lahore', 'Gulberg III'];
  });

  // Smart Geocoded Area state (auto-updated from Google Map pin)
  const [preferredAreaText, setPreferredAreaText] = useState(() => {
    try {
      const saved = localStorage.getItem('preferredAreaText');
      if (saved) return saved;
      const savedAreas = JSON.parse(localStorage.getItem('preferredAreas') || 'null');
      if (Array.isArray(savedAreas) && savedAreas.length > 0) return savedAreas[0];
    } catch {
      /* ignore */
    }
    return '';
  });

  const [userLocation, setUserLocation] = useState(null);
  const [geoStatus, setGeoStatus] = useState('idle');
  const [saving, setSaving] = useState(false);

  // Unified Save Availability modal state (Weekly Recurring vs One-Time date(s))
  const [saveModalStep, setSaveModalStep] = useState(null); // null | 'choose' | 'oneTimeDates'
  const [modalSelectedDates, setModalSelectedDates] = useState([]);
  const [modalCustomDateInput, setModalCustomDateInput] = useState(() => formatLocalDate(new Date()));
  const [editingCustomIntervalId, setEditingCustomIntervalId] = useState(null);
  const [modalError, setModalError] = useState('');

  // Custom time-slot rows preserved only for hydrating/editing non-standard saved rules.
  const [customSlotRows, setCustomSlotRows] = useState([]);

  // Saved one-time custom-date availability intervals (independent from recurring rules)
  const [customDates, setCustomDates] = useState([]);
  const [customDatesLoading, setCustomDatesLoading] = useState(false);
  const [showCustomDates, setShowCustomDates] = useState(true);

  // Map / location state (lat/lng and radius in km)
  // SSOT Rule: the backend (GetSitterAvailability) is the single source of truth.
  // localStorage is NOT read on init — a stale cached value would override the
  // server's hydrated pin/radius. The server always wins on mount.
  const [mapPosition, setMapPosition] = useState(null);
  const [mapRadiusKm, setMapRadiusKm] = useState(3); // hydrated from server on mount
  const [savingWorkArea, setSavingWorkArea] = useState(false);
  const [workAreaError, setWorkAreaError] = useState('');

  // Server-backed list of existing availability (refreshed via polling)
  const [existingAvailability, setExistingAvailability] = useState([]);
  const [availabilityLoading, setAvailabilityLoading] = useState(false);
  const hydratedRef = useRef(false);

  // Phase 8Q: locked (booked) cells from the server, keyed "weekday|slotId"
  // (e.g. "Tuesday|1"). Derived from the raw booked set the endpoint returns, so
  // a cell locks when ANY upcoming booking in the next 4 weeks lands on that
  // weekday+slot. The grid renders one representative date per weekday, so a
  // date-exact key could only ever lock one occurrence per weekday and left
  // every other booked cell showing a checkmark.
  const [lockedWeekdaySlotSet, setLockedWeekdaySlotSet] = useState(() => new Set());

  // Sitter-level 3-hour lockout from Babysitter.SitterLockedUntil (via profile endpoint)
  const [lockoutUntil, setLockoutUntil] = useState(null);

  // Recurring weekly availability rules (durable SitterRecurringRule rows).
  // Only usable when EnableRecurringRules = "true" on the backend; when off,
  // API calls return 400 and the UI shows a graceful message.
  const [recurringRules, setRecurringRules] = useState([]);
  const [recurringRulesLoading, setRecurringRulesLoading] = useState(false);
  const [showRecurringRules, setShowRecurringRules] = useState(false);

  // Map slot ID -> { start, end } for building recurring-rule request payloads.
  const SLOT_TIME_MAP = {
    1: { start: '08:00', end: '10:00' },
    2: { start: '11:00', end: '13:00' },
    3: { start: '14:00', end: '16:00' },
    4: { start: '17:00', end: '19:00' },
    5: { start: '20:00', end: '22:00' },
    8: { start: '23:00', end: '23:59' },
  };

  // Weekday name -> System.DayOfWeek number (0=Sunday, matching backend convention).
  const WEEKDAY_NAME_TO_NUMBER = {
    Sunday: 0, Monday: 1, Tuesday: 2, Wednesday: 3, Thursday: 4, Friday: 5, Saturday: 6,
  };

  const WEEKDAY_NUMBER_TO_NAME = ['Sunday', 'Monday', 'Tuesday', 'Wednesday', 'Thursday', 'Friday', 'Saturday'];

  // One-time lockout check on mount. Graceful degradation: if the profile endpoint
  // doesn't return SitterLockedUntil yet, the banner simply stays hidden (no error shown).
  useEffect(() => {
    if (!userId) return;
    (async () => {
      try {
        const profile = await API.getSitterProfile(userId);
        if (profile && profile.SitterLockedUntil) {
          const until = new Date(profile.SitterLockedUntil);
          if (until > new Date()) {
            setLockoutUntil(until);
          }
        }
        if (profile) {
          if (profile.HourlyRate != null && Number(profile.HourlyRate) > 0) {
            setHourlyRate(String(profile.HourlyRate));
          } else if (profile.hourlyRate != null && Number(profile.hourlyRate) > 0) {
            setHourlyRate(String(profile.hourlyRate));
          }
          if (profile.AvailabilityStatus) {
            setGlobalPaused(String(profile.AvailabilityStatus).trim().toLowerCase() === 'paused');
          }
          if (profile.SitterLockedUntil) {
            const until = new Date(profile.SitterLockedUntil);
            if (until > new Date()) {
              setLockoutUntil(until);
            }
          }
        }
      } catch {
        // Silent — banner simply not shown
      }
    })();
  }, [userId]);

  const handleRadiusChange = useCallback((km) => {
    setMapRadiusKm(km);
    setWorkAreaError('');
    if (hydratedFromServer.current) setGeoStatus('draft');
    try {
      localStorage.setItem('workAreaRadius', String(km));
    } catch {
      /* ignore */
    }
  }, []);

  const handleSaveWorkArea = useCallback(async () => {
    setWorkAreaError('');
    if (!userId) {
      toast.warning('Please sign in to save your work area and radius.');
      return;
    }
    if (!mapPosition || mapPosition.lat == null || mapPosition.lng == null) {
      const msg = 'Please select a work-area location on the map first.';
      setWorkAreaError(msg);
      toast.warning(msg);
      return;
    }
    const numericRadius = Number(mapRadiusKm);
    if (!Number.isFinite(numericRadius) || numericRadius <= 0 || numericRadius > 100) {
      const msg = 'Service radius must be between 0.1 and 100 km.';
      setWorkAreaError(msg);
      toast.warning(msg);
      return;
    }

    setSavingWorkArea(true);
    try {
      const saved = await API.saveSitterWorkArea({
        City: preferredAreaText || selectedAreas[0] || null,
        Latitude: Number(mapPosition.lat),
        Longitude: Number(mapPosition.lng),
        RadiusKm: numericRadius,
      });
      if (!saved || saved.HasWorkArea === false) {
        throw new Error('Server did not confirm the saved work area.');
      }
      hydratedFromServer.current = true;
      setMapPosition({ lat: saved.Latitude ?? saved.latitude, lng: saved.Longitude ?? saved.longitude });
      setMapRadiusKm(saved.RadiusKm ?? saved.radiusKm ?? numericRadius);
      if (saved.City || saved.city) {
        setPreferredAreaText(saved.City || saved.city);
      }
      setGeoStatus('saved');
      toast.success(`Work area saved (${saved.RadiusKm ?? numericRadius} km radius). Existing schedule and days off were unchanged.`);
    } catch (err) {
      const msg = err?.message || 'Could not save work area and radius.';
      setWorkAreaError(msg);
      toast.error(msg);
    } finally {
      setSavingWorkArea(false);
    }
  }, [userId, mapPosition, mapRadiusKm, preferredAreaText, selectedAreas, toast]);

  const handleLocationChange = useCallback((coords) => {
    setMapPosition(coords);
    setUserLocation(coords);
    setGeoStatus('draft');
    try {
      localStorage.setItem('workAreaCoords', JSON.stringify(coords));
    } catch {
      /* ignore */
    }
  }, []);

  // Auto-geolocation on mount has been intentionally removed so navigating back
  // to Availability always preserves the sitter's persisted saved pin and
  // address label. Live GPS only runs when the user explicitly clicks "Use my location".

  

  // Slot toggle handler
  const resolveSlotTime = useCallback((slotKey) => {
    if (SLOT_TIME_MAP[slotKey]) return SLOT_TIME_MAP[slotKey];
    const s = String(slotKey || '');
    if (s.startsWith('custom:')) {
      const [start, end] = s.slice(7).split('-');
      if (start && end) return { start, end };
    }
    return null;
  }, []);

  const handleRemoveCustomSlotRow = (rowId) => {
    setCustomSlotRows((prev) => prev.filter((r) => r.id !== rowId));
    setWeeklyGrid((prev) => {
      const next = { ...prev };
      Object.keys(next).forEach((d) => {
        next[d] = (next[d] || []).filter((id) => id !== rowId);
      });
      return next;
    });
  };

  const toggleSlot = (dayKey, slotId) => {
    setWeeklyGrid((prev) => {
      const currentSlots = prev[dayKey] || [];
      const updated = currentSlots.includes(slotId)
        ? currentSlots.filter((id) => id !== slotId)
        : [...currentSlots, slotId];
      return {
        ...prev,
        [dayKey]: updated,
      };
    });
  };

  // Bulk actions
  const handleSelectToday = () => {
    const jsDay = new Date().getDay();
    const todayKey = DAY_KEYS[jsDay];
    if (!todayKey) return;

    const ALL_SLOT_IDS = [1, 2, 3, 4, 5, 8];
    const cellDate = getNext4WeekDates(todayKey)[0];
    // Phase 8Q: skip any cell booked on this weekday within the next 4 weeks.
    const weekday = weekdayKeyFromISO(cellDate) ?? todayKey;
    const availableSlots = ALL_SLOT_IDS.filter(
      (id) => !lockedWeekdaySlotSet.has(`${weekday}|${id}`)
    );

    setWeeklyGrid((prev) => {
      const next = { ...prev };
      const existing = Array.isArray(next[todayKey]) ? next[todayKey] : [];
      const merged = Array.from(new Set([...existing, ...availableSlots])).sort((a, b) => a - b);
      next[todayKey] = merged;
      return next;
    });
  };

  const handleSelectAll = () => {
    const allSlotIds = [1, 2, 3, 4, 5, 8];
    const nextGrid = {};
    DAYS_OF_WEEK.forEach((day) => {
      const cellDate = getNext4WeekDates(day.key)[0];
      // Phase 8Q: skip any cell booked on this weekday within the next 4 weeks.
      const weekday = weekdayKeyFromISO(cellDate) ?? day.key;
      nextGrid[day.key] = allSlotIds.filter(
        (id) => !lockedWeekdaySlotSet.has(`${weekday}|${id}`)
      );
    });
    setWeeklyGrid(nextGrid);
  };

  const handleClearAll = () => {
    if (isClearing) return;
    setPendingClearAction(() => {
      return async () => {
        setIsClearing(true);
        // Increment generation so any in-flight polling responses are ignored.
        availabilityRequestGen.current += 1;
        try {
          if (userId) {
            await API.clearAllAvailability(userId);
          }
          // Backend confirmed success — refresh both concrete availability
          // and recurring rules from the server so UI matches database.
          availabilityRequestGen.current += 1;
          await hydrateAvailabilityState(availabilityRequestGen.current);
          toast.success('Availability cleared.');
        } catch (err) {
          toast.error(err?.message || 'Could not clear availability.');
        } finally {
          setIsClearing(false);
        }
      };
    });
    setShowClearConfirm(true);
  };

  const handleClearConfirmOk = async () => {
    const action = pendingClearAction;
    setShowClearConfirm(false);
    setPendingClearAction(null);
    if (action) await action();
  };

  const handleClearConfirmCancel = () => {
    setShowClearConfirm(false);
    setPendingClearAction(null);
  };

  const handleAreaDetected = useCallback((area) => {
    if (area) {
      setPreferredAreaText(area);
      try {
        localStorage.setItem('preferredAreaText', area);
      } catch {
        /* ignore */
      }
      setSelectedAreas([area]);
    }
  }, []);

  // Save handler: translates weeklyGrid to per-date payload across next 4 weeks
  const handleSave = async () => {
    const hasSlots = Object.values(weeklyGrid).some((arr) => arr && arr.length > 0);
    if (!hasSlots) {
      toast.warning('Please select at least one time slot in the weekly schedule.');
      return;
    }

    // 10-Hour Continuous Work Limit Validation
    // A sitter cannot work continuously for more than 10 hours (max 5 consecutive 2-hr slots) in a single day
    for (const dayKey of Object.keys(weeklyGrid)) {
      const slots = weeklyGrid[dayKey];
      if (slots && slots.length > 5) {
        const sorted = [...slots].sort((a, b) => a - b);
        let currentRun = 1;
        let maxRun = 1;
        for (let i = 1; i < sorted.length; i += 1) {
          if (sorted[i] === sorted[i - 1] + 1) {
            currentRun += 1;
            if (currentRun > maxRun) maxRun = currentRun;
          } else {
            currentRun = 1;
          }
        }
        if (maxRun > 5) {
          toast.warning(
            `Cannot work continuously for more than 10 hours on ${dayKey} (maximum 5 consecutive slots). Please include a break.`
          );
          return;
        }
      }
    }

    if (hourlyRate !== '' && Number(hourlyRate) < 0) {
      toast.warning('Hourly rate cannot be negative.');
      return;
    }

    if (!userId) {
      toast.info('Availability preferences updated locally.');
      return;
    }

    setSaving(true);
    const primaryCity = preferredAreaText || selectedAreas[0] || '';
    const parsedRate = hourlyRate !== '' && !Number.isNaN(Number(hourlyRate)) ? Number(hourlyRate) : null;

    try {
      // Save weekly schedule strictly as SitterRecurringRule records (no 12-week
      // concrete SitterAvailability expansion, leaving individual-date entries and
      // days off untouched).
      const existingRaw = await API.getRecurringRules();
      const existingRules = Array.isArray(existingRaw) ? existingRaw : [];
      const activeExisting = existingRules.filter((r) => r && r.IsActive !== false);

      const desiredKeys = new Set();
      const desiredEntries = [];
      for (const dayKey of Object.keys(weeklyGrid)) {
        const weekday = WEEKDAY_NAME_TO_NUMBER[dayKey];
        if (weekday === undefined) continue;
        const slots = weeklyGrid[dayKey] || [];
        for (const slotId of slots) {
          const times = resolveSlotTime(slotId);
          if (!times) continue;
          const key = `${weekday}|${times.start}|${times.end}`;
          if (!desiredKeys.has(key)) {
            desiredKeys.add(key);
            desiredEntries.push({ weekday, start: times.start, end: times.end, key });
          }
        }
      }

      const existingByKey = new Map();
      for (const rule of activeExisting) {
        const rStart = typeof rule.StartTime === 'string' ? rule.StartTime.slice(0, 5) : '';
        const rEnd = typeof rule.EndTime === 'string' ? rule.EndTime.slice(0, 5) : '';
        const key = `${rule.Weekday}|${rStart}|${rEnd}`;
        if (!existingByKey.has(key)) existingByKey.set(key, rule);
      }

      const toDelete = activeExisting.filter((rule) => {
        const rStart = typeof rule.StartTime === 'string' ? rule.StartTime.slice(0, 5) : '';
        const rEnd = typeof rule.EndTime === 'string' ? rule.EndTime.slice(0, 5) : '';
        const key = `${rule.Weekday}|${rStart}|${rEnd}`;
        return !desiredKeys.has(key);
      });

      const toCreate = desiredEntries.filter((entry) => !existingByKey.has(entry.key));
      const todayIso = formatLocalDate(new Date());
      const effectiveEnd = '9999-12-31';

      let createdCount = 0;
      let removedCount = 0;
      for (const rule of toDelete) {
        await API.deleteRecurringRule(rule.RuleId ?? rule.Rule_ID);
        removedCount += 1;
      }
      for (const entry of toCreate) {
        await API.createRecurringRule({
          SitterId: userId,
          Weekday: entry.weekday,
          StartTime: entry.start,
          EndTime: entry.end,
          EffectiveStart: todayIso,
          EffectiveEnd: effectiveEnd,
          City: primaryCity || null,
          Latitude: mapPosition?.lat ?? null,
          Longitude: mapPosition?.lng ?? null,
          RadiusKm: mapRadiusKm ?? 3,
          HourlyRate: parsedRate,
        });
        createdCount += 1;
      }

      if (mapPosition?.lat != null && mapPosition?.lng != null) {
        setGeoStatus('saved');
      }
      availabilityRequestGen.current += 1;
      await hydrateAvailabilityState(availabilityRequestGen.current);

      toast.success(
        `Weekly recurring schedule saved (${desiredEntries.length} active rule${desiredEntries.length === 1 ? '' : 's'}; +${createdCount}, -${removedCount}). Individual dates and days off were unchanged.`
      );
    } catch (err) {
      toast.error(err?.message || 'Could not save weekly recurring schedule.');
    } finally {
      setSaving(false);
    }
  };

  // Hydrate from existing availability (polling / background refresh).
  // gen: optional request-generation token; if provided, state is only
  // applied when it matches the current generation, preventing stale
  // polling responses from overwriting newer Clear All hydration.
  const fetchAvailability = useCallback(async (bg = false, gen) => {
    if (!userId) {
      setExistingAvailability([]);
      return [];
    }
    if (!bg) setAvailabilityLoading(true);
    try {
      const raw = await API.getSitterAvailability(userId);
      const list = Array.isArray(raw)
        ? raw
        : (Array.isArray(raw?.Items) ? raw.Items : (Array.isArray(raw?.data) ? raw.data : []));
      const bookedSlots = Array.isArray(raw?.BookedSlots) ? raw.BookedSlots : [];

      const today = new Date();
      today.setHours(0, 0, 0, 0);
      const futureRows = list.filter(r => {
        const d = new Date(r.AvailableDate);
        d.setHours(0, 0, 0, 0);
        return d >= today;
      });

      // Only apply state if this request's generation is current.
      if (gen !== undefined && gen !== availabilityRequestGen.current) {
        return list;
      }

      setExistingAvailability(futureRows);

      const lockedCellPairs = new Set();
      const horizon = new Date(today);
      horizon.setDate(horizon.getDate() + 28); // 4 weeks

      bookedSlots.forEach((b) => {
        const d = new Date(b.JobDate);
        if (Number.isNaN(d.getTime())) return;
        if (d < today || d > horizon) return;
        const key = weekdayKeyFromISO(b.JobDate);
        const sid = Number(b.Slot_ID);
        if (key && sid >= 1 && sid <= 8) {
          lockedCellPairs.add(`${key}|${sid}`);
        }
      });
      setLockedWeekdaySlotSet(lockedCellPairs);

      return list;
    } catch {
      return [];
    } finally {
      if (!bg) setAvailabilityLoading(false);
    }
  }, [userId]);

  const fetchRecurringRules = useCallback(async () => {
    if (!userId) return;
    setRecurringRulesLoading(true);
    try {
      const rules = await API.getRecurringRules();
      setRecurringRules(Array.isArray(rules) ? rules : []);
    } catch (err) {
      if (err?.message && err.message.includes('disabled')) {
        setRecurringRules([]);
      } else {
        toast.error('Could not load recurring rules.');
      }
    } finally {
      setRecurringRulesLoading(false);
    }
  }, [userId, toast]);

  // Unified initial hydration: reads both recurring rules and concrete availability
  // without races. Priority: durable recurring rules -> concrete availability -> empty state.
  // gen: optional request-generation token; if provided, state is only
  // applied when it matches the current generation.
  const hydrateAvailabilityState = useCallback(async (gen) => {
    if (!userId) return;
    setAvailabilityLoading(true);
    setRecurringRulesLoading(true);
    try {
      const [rawAvail, rawRules, rawWorkArea] = await Promise.all([
        API.getSitterAvailability(userId).catch(() => null),
        API.getRecurringRules().catch(() => null),
        API.getSitterWorkArea().catch(() => null),
      ]);

      const authoritativeHasWorkArea = Boolean(
        rawWorkArea &&
        (rawWorkArea.HasWorkArea || rawWorkArea.hasWorkArea) &&
        (rawWorkArea.Latitude ?? rawWorkArea.latitude) != null &&
        (rawWorkArea.Longitude ?? rawWorkArea.longitude) != null &&
        (rawWorkArea.RadiusKm ?? rawWorkArea.radiusKm) != null
      );

      if (authoritativeHasWorkArea) {
        const waLat = rawWorkArea.Latitude ?? rawWorkArea.latitude;
        const waLng = rawWorkArea.Longitude ?? rawWorkArea.longitude;
        const waRad = rawWorkArea.RadiusKm ?? rawWorkArea.radiusKm;
        const waCity = rawWorkArea.City ?? rawWorkArea.city;
        hydratedFromServer.current = true;
        setMapPosition({ lat: waLat, lng: waLng });
        setMapRadiusKm(waRad);
        if (waCity && typeof setPreferredAreaText === 'function') {
          setPreferredAreaText(waCity);
          setSelectedAreas([waCity]);
        }
        setGeoStatus('saved');
      }

      // Only apply state if this request's generation is current.
      if (gen !== undefined && gen !== availabilityRequestGen.current) {
        return;
      }

      // 1. Process recurring rules
      const rulesList = Array.isArray(rawRules) ? rawRules : [];
      setRecurringRules(rulesList);
      const activeRules = rulesList.filter((r) => r.IsActive && !r.IsDeleted);

      // 2. Process concrete availability
      const list = Array.isArray(rawAvail)
        ? rawAvail
        : (Array.isArray(rawAvail?.Items) ? rawAvail.Items : (Array.isArray(rawAvail?.data) ? rawAvail.data : []));
      const bookedSlots = Array.isArray(rawAvail?.BookedSlots) ? rawAvail.BookedSlots : [];

      const today = new Date();
      today.setHours(0, 0, 0, 0);
      const futureRows = list.filter((r) => {
        const d = new Date(r.AvailableDate);
        d.setHours(0, 0, 0, 0);
        return d >= today;
      });

      // Re-check generation after async fetch before applying availability state.
      if (gen !== undefined && gen !== availabilityRequestGen.current) {
        return;
      }

      setExistingAvailability(futureRows);

      // 3. Process booked lockouts
      const lockedCellPairs = new Set();
      const horizon = new Date(today);
      horizon.setDate(horizon.getDate() + 28);
      bookedSlots.forEach((b) => {
        const d = new Date(b.JobDate);
        if (Number.isNaN(d.getTime())) return;
        if (d < today || d > horizon) return;
        const key = weekdayKeyFromISO(b.JobDate);
        const sid = Number(b.Slot_ID);
        if (key && sid >= 1 && sid <= 8) {
          lockedCellPairs.add(`${key}|${sid}`);
        }
      });
      setLockedWeekdaySlotSet(lockedCellPairs);

      // 4. Hydrate weeklyGrid, preferredAreaText, mapPosition
      if (activeRules.length > 0) {
        // Priority 1: Recurring weekly rules
        const grid = {
          Monday: [], Tuesday: [], Wednesday: [], Thursday: [],
          Friday: [], Saturday: [], Sunday: []
        };
        activeRules.forEach((rule) => {
          const dayName = WEEKDAY_NUMBER_TO_NAME[rule.Weekday];
          if (!dayName || !grid[dayName]) return;
          const rStart = typeof rule.StartTime === 'string' ? rule.StartTime.slice(0, 5) : '';
          const rEnd = typeof rule.EndTime === 'string' ? rule.EndTime.slice(0, 5) : '';
          for (const [id, t] of Object.entries(SLOT_TIME_MAP)) {
            if (t.start === rStart && t.end === rEnd) {
              const sid = Number(id);
              if (!grid[dayName].includes(sid)) {
                grid[dayName].push(sid);
              }
            }
          }
        });
        Object.keys(grid).forEach((k) => grid[k].sort((a, b) => a - b));
        setWeeklyGrid(grid);

        // Restore preferred work area text from latest rule with city
        const latestWithCity = [...activeRules].reverse().find((r) => r.City && r.City.trim());
        if (latestWithCity && typeof setPreferredAreaText === 'function') {
          setPreferredAreaText(latestWithCity.City);
          setSelectedAreas([latestWithCity.City]);
          try {
            localStorage.setItem('preferredAreaText', latestWithCity.City);
          } catch {
            /* ignore */
          }
        }

        // Restore map marker + radius from rules only if no authoritative work area exists
        if (!authoritativeHasWorkArea) {
          const latestWithCoords = [...activeRules].reverse().find((r) => r.Latitude != null && r.Longitude != null);
          if (latestWithCoords) {
            hydratedFromServer.current = true;
            setMapPosition({ lat: latestWithCoords.Latitude, lng: latestWithCoords.Longitude });
            setMapRadiusKm(latestWithCoords.RadiusKm ?? 3);
            setGeoStatus('saved');
          }
        }

        // Restore hourly rate
        const latestWithRate = [...activeRules].reverse().find((r) => r.HourlyRate != null && Number(r.HourlyRate) > 0);
        if (latestWithRate) {
          setHourlyRate(String(latestWithRate.HourlyRate));
        }
      } else if (futureRows.length > 0) {
        // Priority 2: Concrete availability rows
        const latest = futureRows.reduce((max, r) =>
          (!max || r.Availability_ID > max.Availability_ID) ? r : max, null);

        const sameSaveRows = futureRows.filter(r =>
          r.City === latest.City &&
          r.Latitude === latest.Latitude &&
          r.Longitude === latest.Longitude &&
          r.RadiusKm === latest.RadiusKm
        );

        if (!authoritativeHasWorkArea && latest.Latitude != null && latest.Longitude != null) {
          hydratedFromServer.current = true;
          setMapPosition({ lat: latest.Latitude, lng: latest.Longitude });
          setMapRadiusKm(latest.RadiusKm ?? 3);
          setGeoStatus('saved');
        }
        if (latest.HourlyRate != null && latest.HourlyRate !== '') {
          setHourlyRate(String(latest.HourlyRate));
        }

        const emptyGrid = {
          Monday: [], Tuesday: [], Wednesday: [], Thursday: [],
          Friday: [], Saturday: [], Sunday: []
        };
        const DAY_NAMES = ['Sunday','Monday','Tuesday','Wednesday','Thursday','Friday','Saturday'];
        sameSaveRows.forEach(r => {
          const d = new Date(r.AvailableDate);
          const dayName = DAY_NAMES[d.getDay()];
          if (!emptyGrid[dayName].includes(r.Slot_ID)) {
            emptyGrid[dayName].push(r.Slot_ID);
          }
        });
        Object.keys(emptyGrid).forEach(k => emptyGrid[k].sort((a, b) => a - b));
        setWeeklyGrid(emptyGrid);

        if (typeof setPreferredAreaText === 'function' && latest.City) {
          setPreferredAreaText(latest.City);
        }
      } else {
        // Priority 3: Neither exists -> clear grid selection only.
        // Preserve independently loaded mapPosition, mapRadiusKm, address, rate,
        // and child preferences so clearing/having no schedule never wipes work-area state.
        setWeeklyGrid({
          Monday: [], Tuesday: [], Wednesday: [], Thursday: [],
          Friday: [], Saturday: [], Sunday: []
        });
      }

      hydratedRef.current = true;
    } catch {
      // Graceful degradation
    } finally {
      setAvailabilityLoading(false);
      setRecurringRulesLoading(false);
    }
  }, [userId]);

  const toggleRecurringRuleActive = async (rule) => {
    if (!userId || !rule?.RuleId) return;
    const nextActive = !rule.IsActive;
    try {
      await API.setRecurringRuleActive(rule.RuleId, nextActive);
      toast.success(
        nextActive
          ? 'Recurring rule activated for future unbooked dates.'
          : 'Recurring rule paused for future unbooked dates. Confirmed bookings remain preserved.'
      );
      await fetchRecurringRules();
    } catch {
      toast.error('Could not update recurring rule status.');
    }
  };

  const deleteRecurringRule = async (ruleId) => {
    if (!userId) return;
    if (!window.confirm('Delete this recurring rule?')) return;
    try {
      await API.deleteRecurringRule(ruleId);
      toast.success('Recurring rule deleted.');
      await fetchRecurringRules();
    } catch {
      toast.error('Could not delete recurring rule.');
    }
  };



  const fetchCustomDates = useCallback(async () => {
    if (!userId) return;
    setCustomDatesLoading(true);
    try {
      const res = await API.getCustomDateIntervals();
      const items = Array.isArray(res?.intervals) ? res.intervals : (Array.isArray(res) ? res : []);
      setCustomDates(items);
    } catch {
      setCustomDates([]);
    } finally {
      setCustomDatesLoading(false);
    }
  }, [userId]);

  const deleteCustomDate = async (intervalId) => {
    if (!userId || !intervalId) return;
    if (!window.confirm('Delete this one-time availability entry? Your weekly schedule will remain unchanged.')) return;
    try {
      await API.deleteCustomDateInterval(intervalId);
      toast.success('One-time availability deleted. Weekly schedule unchanged.');
      await fetchCustomDates();
    } catch (err) {
      toast.error(err?.message || 'Could not delete one-time availability.');
    }
  };

  const openEditCustomDate = (item) => {
    const start = String(item.StartTime).slice(0, 5);
    const end = String(item.EndTime).slice(0, 5);
    const matchStd = Object.entries(SLOT_TIME_MAP).find(([, t]) => t.start === start && t.end === end);
    const slotKey = matchStd ? Number(matchStd[0]) : `custom:${start}-${end}`;
    if (!matchStd) {
      setCustomSlotRows((prev) =>
        prev.some((r) => r.id === slotKey)
          ? prev
          : [...prev, { id: slotKey, start, end, label: `${formatTime12h(start)} – ${formatTime12h(end)}`, isCustom: true }]
      );
    }
    const wd = weekdayKeyFromISO(item.AvailableDate) || 'Monday';
    setWeeklyGrid((prev) => {
      const cur = Array.isArray(prev[wd]) ? prev[wd] : [];
      return cur.includes(slotKey) ? prev : { ...prev, [wd]: [...cur, slotKey] };
    });
    setEditingCustomIntervalId(item.IntervalId);
    setModalSelectedDates([item.AvailableDate]);
    setModalCustomDateInput(item.AvailableDate);
    setModalError('');
    setSaveModalStep('oneTimeDates');
  };

  // ---- Recurring weekly availability rules (hydration on mount) ----

  useEffect(() => {
    // Reset the one-shot hydration guard so every fresh mount re-hydrates the
    // grid + pin from the server (restores saved selections on navigation away/back).
    if (!userId) return;
    hydratedRef.current = false;
    let cancelled = false;

    const run = async () => {
      if (!cancelled) {
        await hydrateAvailabilityState();
        await fetchCustomDates();
        setDaysOffLoading(true);
        try {
          const res = await API.getSitterDaysOff();
          if (!cancelled) setDaysOff(Array.isArray(res?.daysOff) ? res.daysOff : []);
        } catch {
          if (!cancelled) setDaysOff([]);
        } finally {
          if (!cancelled) setDaysOffLoading(false);
        }
      }
    };
    run();

    const intervalId = setInterval(() => {
      if (!cancelled) {
        // Capture generation before starting this polling request so stale
        // responses cannot overwrite newer Clear All hydration.
        const pollGen = availabilityRequestGen.current;
        fetchAvailability(true, pollGen);
        if (userId) {
          API.getRecurringRules()
            .then((rules) => {
              if (!cancelled && Array.isArray(rules) && pollGen === availabilityRequestGen.current) {
                setRecurringRules(rules);
              }
            })
            .catch(() => {
              // Silent — background poll failures don't disturb the UI.
            });
        }
      }
    }, 5000);

    return () => {
      cancelled = true;
      clearInterval(intervalId);
    };
  }, [userId, hydrateAvailabilityState, fetchAvailability, fetchCustomDates]);

  const hasAnyAvailability = existingAvailability.length > 0 || recurringRules.length > 0;
  const availabilitySummary = hasAnyAvailability
    ? `${existingAvailability.length + recurringRules.length} saved slot(s)/rule(s) • auto-refreshes every 5s`
    : 'You haven\'t added your weekly schedule yet.';

  return (
    <div className={styles.availContainer}>
      {/* Top Header with BackButton, title, subtitle */}
      <header className={styles.topBar}>
        <BackButton />
        <div className={styles.headerCenter}>
          <h1 className={styles.pageTitle}>Set Availability</h1>
        </div>
        <div className={styles.topBarSpacer} aria-hidden="true" />
      </header>

      <p className={styles.subtitle}>
        Choose the days and times you're regularly available to babysit. Parents can find you
        when searching for care on those days.
      </p>

      {/* Workstream B: Global Availability Pause / Resume */}
      <div
        style={{
          display: 'flex',
          alignItems: 'center',
          justifyContent: 'space-between',
          gap: '12px',
          background: globalPaused ? 'rgba(239, 68, 68, 0.08)' : 'rgba(34, 197, 94, 0.08)',
          border: `1px solid ${globalPaused ? 'rgba(220, 38, 38, 0.3)' : 'rgba(34, 197, 94, 0.3)'}`,
          borderRadius: '14px',
          padding: '12px 14px',
          marginBottom: '12px',
        }}
      >
        <div style={{ minWidth: 0 }}>
          <div style={{ fontSize: '13px', fontWeight: 700, color: globalPaused ? '#b91c1c' : '#15803d' }}>
            {globalPaused ? 'Availability Paused' : 'Accepting New Bookings'}
          </div>
          <div style={{ fontSize: '12px', color: 'var(--color-text-secondary, #4b5563)' }}>
            {globalPaused
              ? 'Hidden from new search/bookings. Existing bookings and saved rules are preserved.'
              : 'Pause anytime without losing your saved schedule or existing bookings.'}
          </div>
        </div>
        <button
          type="button"
          disabled={globalStatusBusy}
          onClick={async () => {
            if (globalStatusBusy) return;
            setGlobalStatusBusy(true);
            try {
              const res = globalPaused
                ? await API.resumeSitterAvailability()
                : await API.pauseSitterAvailability();
              setGlobalPaused(Boolean(res?.isPaused));
              toast?.showToast?.(res?.message || (globalPaused ? 'Availability resumed.' : 'Availability paused.'), 'success');
            } catch (err) {
              toast?.showToast?.(err?.message || 'Could not update availability status.', 'error');
            } finally {
              setGlobalStatusBusy(false);
            }
          }}
          style={{
            flexShrink: 0,
            padding: '8px 14px',
            borderRadius: '10px',
            border: 'none',
            fontWeight: 700,
            fontSize: '12px',
            cursor: globalStatusBusy ? 'not-allowed' : 'pointer',
            background: globalPaused ? '#16a34a' : '#dc2626',
            color: '#fff',
          }}
        >
          {globalStatusBusy ? 'Updating...' : (globalPaused ? 'Resume' : 'Pause All')}
        </button>
      </div>

      {/* Phase 5D (G5/G6): Individual Calendar Days Off */}
      <div
        data-testid="sitter-days-off-card"
        style={{
          background: 'var(--color-surface, #fff)',
          border: '1px solid var(--color-surface-sunken, #e5e7eb)',
          borderRadius: '14px',
          padding: '12px 14px',
          marginBottom: '12px',
          boxShadow: '0 2px 8px rgb(var(--ink-rgb) / 0.04)',
        }}
      >
        <div style={{ display: 'flex', justifyContent: 'space-between', alignItems: 'center', marginBottom: '6px' }}>
          <div style={{ fontSize: '13px', fontWeight: 700, color: 'var(--color-text, #111827)' }}>
            Individual Calendar Days Off
          </div>
          <span style={{ fontSize: '11px', color: 'var(--color-text-secondary, #6b7280)' }}>
            {daysOffLoading ? 'Loading...' : `${daysOff.length} day(s) off`}
          </span>
        </div>
        <div style={{ fontSize: '12px', color: 'var(--color-text-secondary, #4b5563)', marginBottom: '10px' }}>
          Mark specific dates off without changing your weekly schedule or global pause. Your normal availability returns automatically after each day off.
        </div>
        <div style={{ display: 'flex', flexWrap: 'wrap', gap: '8px', alignItems: 'center', marginBottom: '8px' }}>
          <input
            type="date"
            aria-label="Select day off date"
            min={formatLocalDate(new Date())}
            value={selectedOffDate}
            onChange={(e) => {
              setSelectedOffDate(e.target.value);
              setDaysOffError(null);
            }}
            style={{
              padding: '7px 10px',
              borderRadius: '10px',
              border: '1px solid var(--color-border-subtle, #d1d5db)',
              fontSize: '12px',
            }}
          />
          <input
            type="text"
            placeholder="Optional note (e.g. Family event)"
            maxLength={120}
            value={offReason}
            onChange={(e) => setOffReason(e.target.value)}
            style={{
              flex: 1,
              minWidth: '140px',
              padding: '7px 10px',
              borderRadius: '10px',
              border: '1px solid var(--color-border-subtle, #d1d5db)',
              fontSize: '12px',
            }}
          />
          <button
            type="button"
            disabled={daysOffBusy || !selectedOffDate}
            onClick={async () => {
              if (daysOffBusy || !selectedOffDate) return;
              setDaysOffBusy(true);
              setDaysOffError(null);
              try {
                const res = await API.addSitterDayOff(selectedOffDate, offReason.trim() || null);
                const refreshed = await API.getSitterDaysOff();
                setDaysOff(Array.isArray(refreshed?.daysOff) ? refreshed.daysOff : []);
                setOffReason('');
                toast.success(res?.message || `Marked ${selectedOffDate} as a day off.`);
              } catch (err) {
                const msg = err?.message || 'Could not mark day off.';
                setDaysOffError(msg);
                toast.error(msg);
              } finally {
                setDaysOffBusy(false);
              }
            }}
            style={{
              padding: '8px 12px',
              borderRadius: '10px',
              border: 'none',
              background: '#f59e0b',
              color: '#fff',
              fontWeight: 700,
              fontSize: '12px',
              cursor: daysOffBusy || !selectedOffDate ? 'not-allowed' : 'pointer',
            }}
          >
            {daysOffBusy ? 'Saving...' : 'Mark Day Off'}
          </button>
        </div>
        {daysOffError && (
          <div role="alert" style={{ fontSize: '12px', color: '#b91c1c', marginBottom: '8px' }}>
            {daysOffError}
          </div>
        )}
        {daysOff.length > 0 && (
          <div style={{ display: 'flex', flexWrap: 'wrap', gap: '6px' }}>
            {daysOff.map((d) => (
              <span
                key={d.OffDate}
                data-testid={`day-off-pill-${d.OffDate}`}
                style={{
                  display: 'inline-flex',
                  alignItems: 'center',
                  gap: '6px',
                  padding: '4px 10px',
                  borderRadius: '999px',
                  background: '#fef3c7',
                  border: '1px solid #fcd34d',
                  color: '#92400e',
                  fontSize: '12px',
                  fontWeight: 600,
                }}
              >
                <span>
                  {d.OffDate}
                  {d.Reason ? ` (${d.Reason})` : ''}
                </span>
                <button
                  type="button"
                  disabled={daysOffBusy}
                  aria-label={`Remove day off ${d.OffDate}`}
                  onClick={async () => {
                    if (daysOffBusy) return;
                    setDaysOffBusy(true);
                    setDaysOffError(null);
                    try {
                      const res = await API.removeSitterDayOff(d.OffDate);
                      const refreshed = await API.getSitterDaysOff();
                      setDaysOff(Array.isArray(refreshed?.daysOff) ? refreshed.daysOff : []);
                      toast.success(res?.message || `Removed day off ${d.OffDate}.`);
                    } catch (err) {
                      const msg = err?.message || 'Could not remove day off.';
                      setDaysOffError(msg);
                      toast.error(msg);
                    } finally {
                      setDaysOffBusy(false);
                    }
                  }}
                  style={{
                    border: 'none',
                    background: 'transparent',
                    color: '#92400e',
                    fontWeight: 800,
                    cursor: 'pointer',
                    padding: '0 2px',
                    fontSize: '13px',
                    lineHeight: 1,
                  }}
                >
                  ×
                </button>
              </span>
            ))}
          </div>
        )}
      </div>

      {/* Existing availability summary (refreshed every 5s) */}
      <div
        style={{
          display: 'flex',
          alignItems: 'center',
          gap: '8px',
          background: 'rgb(var(--surface-rgb) / 0.7)',
          border: '1px solid var(--color-surface-sunken)',
          borderRadius: '14px',
          padding: '8px 12px',


          boxShadow: '0 2px 8px rgb(var(--ink-rgb) / 0.04)',
        }}
      >
        <span
          style={{
            width: '8px',
            height: '8px',
            borderRadius: '50%',
            background: availabilityLoading ? '#F59E0B' : '#22C55E',
            flexShrink: 0,
          }}
        />
        <span
          style={{
            fontSize: '12px',
            fontWeight: 600,
            color: 'var(--color-text-secondary)',
            flex: 1,
          }}
        >
          {availabilitySummary}
        </span>
        <svg width="14" height="14" viewBox="0 0 24 24" fill="none" stroke="var(--color-text-faint)" strokeWidth="2.5">
          <path d="M21 12a9 9 0 1 1-2.64-6.36" />
          <polyline points="21 3 21 9 15 9" />
        </svg>
      </div>

      {lockoutUntil && (
        <div className={styles.lockoutBanner}>
          <strong>Schedule temporarily locked.</strong>{' '}
          Your next booking was cancelled because a previous session ran late.
          You can resume bookings after{' '}
          {lockoutUntil.toLocaleTimeString([], { hour: '2-digit', minute: '2-digit' })}.
        </div>
      )}

      {/* Weekly Timetable Grid Card */}
      <section className={styles.timetableCard} aria-label="Weekly Timetable">
        <div className={styles.timetableHeader}>
          <h2 className={styles.sectionTitle}>Weekly Schedule</h2>
          <div className={styles.bulkActionsRow}>
            <button
              type="button"
              className={styles.bulkBtn}
              onClick={handleSelectToday}
            >
              Select Today
            </button>
            <button
              type="button"
              className={styles.bulkBtn}
              onClick={handleSelectAll}
            >
              Select All
            </button>
            <button
              type="button"
              className={styles.bulkBtn}
              onClick={handleClearAll}
            >
              Clear All
            </button>
          </div>
        </div>

        <div className={styles.timetableScrollContainer}>
          <div className={styles.timetableGrid}>
            {/* Header Row: corner time cell + 7 day labels */}
            <div className={`${styles.gridHeaderCell} ${styles.stickyCol}`}>Time</div>
            {DAYS_OF_WEEK.map((d) => (
              <div key={d.key} className={styles.gridHeaderCell}>
                {d.label}
              </div>
            ))}

            {/* Standard + Custom Slot Rows (single unified time selector) */}
            {[...TIME_SLOTS, ...customSlotRows].map((slot) => (
              <React.Fragment key={slot.id}>
                <div className={`${styles.timeLabelCell} ${styles.stickyCol}`} style={{ display: 'flex', alignItems: 'center', justifyContent: 'space-between', gap: '4px' }}>
                  <span>{slot.label}</span>
                  {slot.isCustom && (
                    <button
                      type="button"
                      onClick={() => handleRemoveCustomSlotRow(slot.id)}
                      style={{ background: 'none', border: 'none', color: 'var(--color-danger)', fontWeight: 700, cursor: 'pointer', padding: '0 2px', fontSize: '13px' }}
                      aria-label={`Remove ${slot.label}`}
                      title="Remove custom row"
                    >
                      ×
                    </button>
                  )}
                </div>
                {DAYS_OF_WEEK.map((day) => {
                  const isSelected = Boolean(weeklyGrid[day.key]?.includes(slot.id));
                  // Phase 8Q: locked when any of the next 4 weeks has a booking
                  // on this weekday+slot (see lockedWeekdaySlotSet above).
                  const isLocked =
                    lockedWeekdaySlotSet.has(`${day.key}|${slot.id}`) ||
                    Boolean(lockoutUntil);
                  return (
                    <button
                      key={`${day.key}-${slot.id}`}
                      type="button"
                      className={`${styles.slotCell} ${isSelected ? styles.slotCellActive : ''} ${isLocked ? styles.cellLocked : ''}`}
                      onClick={() => {
                        if (isLocked) return;
                        toggleSlot(day.key, slot.id);
                      }}
                      disabled={isLocked}
                      title={isLocked ? 'Booked — cannot be changed' : undefined}
                      aria-pressed={isSelected}
                      aria-label={`${day.key} ${slot.label} ${isLocked ? 'Booked' : isSelected ? 'Selected' : 'Available'}`}
                    >
                      {isSelected && !isLocked ? '✓' : ''}
                    </button>
                  );
                })}
              </React.Fragment>
            ))}
          </div>
        </div>
      </section>

      {/* Preferred Work Area Section */}
      <section className={styles.areaSection} aria-label="Preferred Work Area">
        <h2 className={styles.sectionTitle}>Preferred Work Area</h2>

        {(geoStatus === 'error' || geoStatus === 'unsupported') && (
          <div
            style={{
              display: 'flex',
              alignItems: 'flex-start',
              gap: '8px',
              background: 'var(--color-primary-tint-light)',
              border: '1px solid var(--color-warning-border)',
              color: 'var(--color-warning-strong)',
              borderRadius: '12px',
              padding: '8px 12px',
              fontSize: '12px',
              fontWeight: 600,
              marginBottom: '10px',
            }}
          >
            <span>⚠️</span>
            <span>
              Couldn&apos;t access your location{geoStatus === 'unsupported' ? ' (browser location unsupported)' : ''}. Drop
              the pin manually on the map — nothing is saved automatically until you confirm.
            </span>
          </div>
        )}

        <div className={styles.smartAreaWrapper}>
          <span className={styles.smartAreaPin}>
            <svg width="20" height="20" viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="2.3">
              <path d="M21 10c0 7-9 13-9 13s-9-6-9-13a9 9 0 0 1 18 0z" />
              <circle cx="12" cy="10" r="3" />
            </svg>
          </span>
          <input
            type="text"
            readOnly
            value={preferredAreaText}
            placeholder="Move map pin to detect area"
            className={styles.smartAreaInput}
            aria-label="Selected Work Area"
          />
          <span className={styles.smartAreaBadge}>
            {geoStatus === 'saved' ? 'Saved Pin' : geoStatus === 'draft' ? 'Unsaved Pin' : 'Manual Pin'}
          </span>
        </div>

        <div style={{ marginTop: '8px' }}>
          <GoogleMapRadiusPicker
            center={mapPosition}
            initialCenter={userLocation || undefined}
            radiusKm={mapRadiusKm}
            onRadiusChange={handleRadiusChange}
            onLocationChange={handleLocationChange}
            onAreaDetected={handleAreaDetected}
          />
        </div>
        {workAreaError && (
          <p role="alert" style={{ margin: '8px 0 0', fontSize: '12px', fontWeight: 600, color: '#b91c1c' }}>
            {workAreaError}
          </p>
        )}
        <button
          type="button"
          onClick={handleSaveWorkArea}
          disabled={savingWorkArea || !userId}
          data-testid="save-work-area-btn"
          style={{
            marginTop: '10px',
            width: '100%',
            padding: '11px 16px',
            borderRadius: '999px',
            border: 'none',
            background: 'var(--color-primary)',
            color: 'var(--color-text-inverse)',
            fontSize: '14px',
            fontWeight: 700,
            cursor: savingWorkArea ? 'not-allowed' : 'pointer',
            opacity: savingWorkArea ? 0.7 : 1,
          }}
        >
          {savingWorkArea ? 'Saving Work Area...' : `Save Work Area & Radius (${mapRadiusKm} km)`}
        </button>
      </section>

      {/* Rate Per Hour Section */}
      <section className={styles.rateSection} aria-label="Hourly Rate">
        <div style={{ display: 'flex', alignItems: 'center', justifyContent: 'space-between' }}>
          <h2 className={styles.sectionTitle} style={{ margin: 0 }}>Rate Per Hour (PKR)</h2>
          <span style={{ fontSize: '12px', color: 'var(--color-text-tertiary)', fontWeight: 500 }}>Standard pricing</span>
        </div>
        <div className={styles.rateInputWrapper}>
          <span className={styles.rateCurrencyBadge}>PKR</span>
          <input
            type="number"
            min="0"
            step="50"
            placeholder="e.g. 500"
            value={hourlyRate}
            onChange={(e) => setHourlyRate(e.target.value)}
            className={styles.rateInput}
            aria-label="Hourly Rate in PKR"
          />
          <span style={{ fontSize: '13px', color: 'var(--color-text-faint)', fontWeight: 600 }}>/ hour</span>
        </div>
      </section>

      {/* Single Save Availability Button — opens unified choice modal */}
      <button
        type="button"
        className={styles.saveBtn}
        onClick={() => {
          const hasAnySlot = Object.values(weeklyGrid).some((arr) => arr && arr.length > 0);
          if (!hasAnySlot) {
            toast.warning('Please select at least one time slot on the Weekly Schedule grid first.');
            return;
          }
          setEditingCustomIntervalId(null);
          setModalSelectedDates([]);
          setModalCustomDateInput(formatLocalDate(new Date()));
          setModalError('');
          setSaveModalStep('choose');
        }}
        disabled={saving || !!lockoutUntil}
      >
        {saving ? 'Saving...' : lockoutUntil ? 'Locked — resume later' : 'Save Availability'}
      </button>

      {/* Recurring rules section (collapsed by default) */}
      <div style={{ marginTop: '16px', borderTop: '1px solid var(--color-border)', paddingTop: '12px' }}>
        <button
          type="button"
          onClick={() => setShowRecurringRules(!showRecurringRules)}
          style={{
            background: 'none', border: 'none', color: 'var(--color-primary)',
            fontWeight: 600, fontSize: '13px', cursor: 'pointer', display: 'flex', alignItems: 'center', gap: '6px',
          }}
        >
          {showRecurringRules ? '▲' : '▾'} My Weekly Schedule ({recurringRulesLoading ? '…' : recurringRules.length})
        </button>

        {showRecurringRules && (
          <div style={{ marginTop: '10px', padding: '12px', background: 'var(--color-surface-muted)', borderRadius: '8px' }}>
            {recurringRules.length === 0 && (
              <p style={{ fontSize: '13px', color: 'var(--color-text-secondary)', margin: '0' }}>
                You haven't added your weekly schedule yet.
              </p>
            )}
            {recurringRules.length > 0 && (
              <div>
                <p style={{ fontSize: '12px', color: 'var(--color-text-secondary)', margin: '0 0 8px 0' }}>
                  Your weekly schedule repeats every week:
                </p>
                <div style={{ display: 'flex', flexDirection: 'column', gap: '6px' }}>
                  {recurringRules.map((rule) => (
                    <div
                      key={rule.RuleId}
                      style={{
                        display: 'flex', alignItems: 'center', justifyContent: 'space-between',
                        padding: '6px 8px', background: 'var(--color-surface)', borderRadius: '6px',
                        fontSize: '12px',
                      }}
                    >
                      <span style={{ color: 'var(--color-text)' }}>
                        {WEEKDAY_NUMBER_TO_NAME[rule.Weekday]} {rule.StartTime}–{rule.EndTime}
                        {' • '}
                        {rule.City || '—'}
                        {' • '}
                        {rule.IsActive ? 'Active' : 'Inactive'}
                      </span>
                      <div style={{ display: 'flex', alignItems: 'center', gap: '8px' }}>
                        <button
                          type="button"
                          onClick={() => toggleRecurringRuleActive(rule)}
                          style={{
                            background: 'none', border: '1px solid var(--color-border)', borderRadius: '4px',
                            color: rule.IsActive ? 'var(--color-warning-strong)' : 'var(--color-primary)',
                            fontSize: '11px', cursor: 'pointer', padding: '3px 8px', fontWeight: 600,
                          }}
                        >
                          {rule.IsActive ? 'Pause' : 'Activate'}
                        </button>
                        <button
                          type="button"
                          onClick={() => deleteRecurringRule(rule.RuleId)}
                          style={{
                            background: 'none', border: 'none', color: 'var(--color-danger)',
                            fontSize: '12px', cursor: 'pointer', padding: '4px',
                          }}
                        >
                          Delete
                        </button>
                      </div>
                    </div>
                  ))}
                </div>
              </div>
            )}
          </div>
        )}
      </div>

      {/* Saved One-Time Availability section (independent & additive with weekly schedule) */}
      <div style={{ marginTop: '14px', borderTop: '1px solid var(--color-border)', paddingTop: '12px' }}>
        <button
          type="button"
          onClick={() => setShowCustomDates(!showCustomDates)}
          style={{
            background: 'none', border: 'none', color: 'var(--color-primary)',
            fontWeight: 600, fontSize: '13px', cursor: 'pointer', display: 'flex', alignItems: 'center', gap: '6px',
          }}
        >
          {showCustomDates ? '▲' : '▾'} Saved One-Time Availability ({customDates.length})
        </button>

        {showCustomDates && (
          <div style={{ marginTop: '10px', padding: '12px', background: 'var(--color-surface-muted)', borderRadius: '8px' }}>
            {customDatesLoading && (
              <p style={{ fontSize: '12px', color: 'var(--color-text-secondary)', margin: 0 }}>
                Loading one-time availability...
              </p>
            )}
            {!customDatesLoading && customDates.length === 0 && (
              <p style={{ fontSize: '13px', color: 'var(--color-text-secondary)', margin: 0 }}>
                No one-time dates saved. Use Save Availability → One-Time Availability to add extra hours on specific dates.
              </p>
            )}
            {!customDatesLoading && customDates.length > 0 && (
              <div style={{ display: 'flex', flexDirection: 'column', gap: '6px' }}>
                <p style={{ fontSize: '12px', color: 'var(--color-text-secondary)', margin: '0 0 4px 0' }}>
                  Combined additively with your weekly schedule on each date (overridden only by Pause or Days Off):
                </p>
                {customDates.map((item) => {
                  const weekdayName = weekdayKeyFromISO(item.AvailableDate) || '';
                  return (
                    <div
                      key={item.IntervalId}
                      style={{
                        display: 'flex', alignItems: 'center', justifyContent: 'space-between', gap: '8px',
                        padding: '8px 10px', background: 'var(--color-surface)', borderRadius: '6px',
                        fontSize: '12px',
                      }}
                    >
                      <span style={{ color: 'var(--color-text)' }}>
                        <strong>{weekdayName} {item.AvailableDate}</strong>
                        {' • '}
                        {String(item.StartTime).slice(0, 5)}–{String(item.EndTime).slice(0, 5)}
                        {item.City ? ` • ${item.City}` : ''}
                      </span>
                      <div style={{ display: 'flex', alignItems: 'center', gap: '6px', flexShrink: 0 }}>
                        <button
                          type="button"
                          onClick={() => openEditCustomDate(item)}
                          style={{
                            background: 'none', border: '1px solid var(--color-border)', borderRadius: '4px',
                            color: 'var(--color-primary)', fontSize: '11px', cursor: 'pointer', padding: '3px 8px', fontWeight: 600,
                          }}
                        >
                          Edit
                        </button>
                        <button
                          type="button"
                          onClick={() => deleteCustomDate(item.IntervalId)}
                          style={{
                            background: 'none', border: 'none', color: 'var(--color-danger)',
                            fontSize: '12px', cursor: 'pointer', padding: '4px',
                          }}
                        >
                          Delete
                        </button>
                      </div>
                    </div>
                  );
                })}
              </div>
            )}
          </div>
        )}
      </div>

      {/* Custom Confirm Modal — Clear All */}
      {showClearConfirm && (
        <div
          style={{
            position: 'fixed',
            inset: 0,
            background: 'rgb(var(--shadow-ink-rgb) / 0.5)',
            display: 'flex',
            alignItems: 'center',
            justifyContent: 'center',
            zIndex: 9999,
            padding: '24px',
          }}
        >
          <div
            style={{
              background: 'var(--color-surface)',
              borderRadius: '16px',
              padding: '24px',
              width: '100%',
              maxWidth: '320px',
              boxShadow: '0 12px 40px rgb(var(--shadow-ink-rgb) / 0.15)',
              textAlign: 'center',
            }}
          >
            <div
              style={{
                fontSize: '15px',
                fontWeight: 700,
                color: 'var(--color-text)',
                marginBottom: '12px',
              }}
            >
              Clear All Availability?
            </div>
            <p
              style={{
                fontSize: '13px',
                color: 'var(--color-text-secondary)',
                lineHeight: 1.5,
                margin: '0 0 20px',
              }}
            >
              This will remove all future availability except slots already booked by active jobs. Continue?
            </p>
            <div style={{ display: 'flex', gap: '10px' }}>
              <button
                type="button"
                style={{
                  flex: 1,
                  padding: '12px',
                  borderRadius: '999px',
                  border: '1px solid var(--color-border-subtle)',
                  background: 'var(--color-surface-muted)',
                  color: 'var(--color-text-secondary)',
                  fontWeight: 600,
                  fontSize: '14px',
                  cursor: 'pointer',
                }}
                onClick={handleClearConfirmCancel}
              >
                Cancel
              </button>
              <button
                type="button"
                style={{
                  flex: 1,
                  padding: '12px',
                  borderRadius: '999px',
                  border: 'none',
                  background: 'var(--color-primary)',
                  color: 'var(--color-text-inverse)',
                  fontWeight: 700,
                  fontSize: '14px',
                  cursor: 'pointer',
                  boxShadow: '0 4px 12px rgb(var(--primary-rgb) / 0.35)',
                }}
                onClick={handleClearConfirmOk}
              >
                Continue
              </button>
            </div>
          </div>
        </div>
      )}

      <ChildEligibilityPreferencesCard sitterId={userId} />

      {/* Unified Save Availability Choice Modal (Weekly Recurring vs One-Time Date(s)) */}
      {saveModalStep && (
        <div
          role="dialog"
          aria-modal="true"
          data-testid="save-availability-modal"
          style={{
            position: 'fixed',
            inset: 0,
            background: 'rgb(var(--shadow-ink-rgb) / 0.55)',
            display: 'flex',
            alignItems: 'center',
            justifyContent: 'center',
            zIndex: 10000,
            padding: '16px',
          }}
        >
          <div
            style={{
              background: 'var(--color-surface)',
              borderRadius: '18px',
              padding: '20px',
              width: '100%',
              maxWidth: '380px',
              maxHeight: '88vh',
              overflowY: 'auto',
              boxShadow: '0 16px 48px rgb(var(--shadow-ink-rgb) / 0.25)',
            }}
          >
            {saveModalStep === 'choose' ? (
              <>
                <h3 style={{ margin: '0 0 8px', fontSize: '16px', fontWeight: 700, color: 'var(--color-text)' }}>
                  How would you like to save your selected availability?
                </h3>
                <p style={{ margin: '0 0 16px', fontSize: '12px', color: 'var(--color-text-secondary)', lineHeight: 1.45 }}>
                  Choose whether your checked grid slots repeat every week or apply only to specific upcoming dates.
                </p>
                <div style={{ display: 'flex', flexDirection: 'column', gap: '10px' }}>
                  <button
                    type="button"
                    disabled={saving}
                    onClick={async () => {
                      const hasAnySlot = Object.values(weeklyGrid).some((arr) => arr && arr.length > 0);
                      if (!hasAnySlot) {
                        toast.warning('Please select at least one time slot on the grid for Weekly Recurring Availability.');
                        return;
                      }
                      setSaveModalStep(null);
                      await handleSave();
                    }}
                    style={{
                      padding: '12px 14px',
                      borderRadius: '12px',
                      border: 'none',
                      background: 'var(--color-primary)',
                      color: 'var(--color-text-inverse)',
                      fontSize: '14px',
                      fontWeight: 700,
                      cursor: 'pointer',
                    }}
                  >
                    1. Weekly Recurring Availability
                  </button>
                  <button
                    type="button"
                    disabled={saving}
                    onClick={() => {
                      setEditingCustomIntervalId(null);
                      setModalError('');
                      setSaveModalStep('oneTimeDates');
                    }}
                    style={{
                      padding: '12px 14px',
                      borderRadius: '12px',
                      border: '1.5px solid var(--color-primary)',
                      background: 'var(--color-surface)',
                      color: 'var(--color-primary)',
                      fontSize: '14px',
                      fontWeight: 700,
                      cursor: 'pointer',
                    }}
                  >
                    2. One-Time Availability
                  </button>
                  <button
                    type="button"
                    onClick={() => setSaveModalStep(null)}
                    style={{
                      padding: '10px 14px',
                      borderRadius: '12px',
                      border: '1px solid var(--color-border-subtle)',
                      background: 'var(--color-surface-muted)',
                      color: 'var(--color-text-secondary)',
                      fontSize: '13px',
                      fontWeight: 600,
                      cursor: 'pointer',
                    }}
                  >
                    Cancel
                  </button>
                </div>
              </>
            ) : (
              <>
                <h3 style={{ margin: '0 0 10px', fontSize: '15px', fontWeight: 700, color: 'var(--color-text)' }}>
                  Which date(s) would you like to save these selected time slots for?
                </h3>

                {/* Quick weekday pills (resolves next upcoming date for each weekday) */}
                {!editingCustomIntervalId && (
                  <div style={{ marginBottom: '10px' }}>
                    <div style={{ fontSize: '11px', fontWeight: 700, color: 'var(--color-text-secondary)', marginBottom: '4px' }}>
                      Quick-add next upcoming weekday:
                    </div>
                    <div style={{ display: 'flex', flexWrap: 'wrap', gap: '4px' }}>
                      {DAYS_OF_WEEK.map((d) => {
                        const targetDow = WEEKDAY_NAME_TO_NUMBER[d.key];
                        const targetDate = new Date();
                        targetDate.setHours(0, 0, 0, 0);
                        const delta = (targetDow - targetDate.getDay() + 7) % 7;
                        targetDate.setDate(targetDate.getDate() + delta);
                        const iso = formatLocalDate(targetDate);
                        const shortDate = targetDate.toLocaleDateString('en-US', { month: 'short', day: 'numeric' });
                        return (
                          <button
                            key={d.key}
                            type="button"
                            onClick={() => {
                              setModalError('');
                              setModalSelectedDates((prev) =>
                                prev.includes(iso) ? prev : [...prev, iso].sort()
                              );
                            }}
                            style={{
                              padding: '4px 8px',
                              borderRadius: '999px',
                              border: '1px solid var(--color-border-subtle)',
                              background: 'var(--color-surface-muted)',
                              color: 'var(--color-text)',
                              fontSize: '11px',
                              fontWeight: 600,
                              cursor: 'pointer',
                            }}
                          >
                            {d.label} ({shortDate})
                          </button>
                        );
                      })}
                    </div>
                  </div>
                )}

                {/* Calendar date picker (no 14-day limit) */}
                <div style={{ display: 'flex', gap: '6px', marginBottom: '8px' }}>
                  <input
                    type="date"
                    min={formatLocalDate(new Date())}
                    value={modalCustomDateInput}
                    onChange={(e) => {
                      const val = e.target.value;
                      setModalCustomDateInput(val);
                      if (editingCustomIntervalId && val) {
                        setModalSelectedDates([val]);
                      }
                    }}
                    style={{
                      flex: 1,
                      padding: '7px 10px',
                      borderRadius: '8px',
                      border: '1px solid var(--color-border-subtle)',
                      fontSize: '13px',
                    }}
                  />
                  {!editingCustomIntervalId && (
                    <button
                      type="button"
                      onClick={() => {
                        const val = modalCustomDateInput;
                        const todayIso = formatLocalDate(new Date());
                        if (!val) return;
                        if (val < todayIso) {
                          setModalError('Cannot select a past date.');
                          return;
                        }
                        setModalError('');
                        setModalSelectedDates((prev) =>
                          prev.includes(val) ? prev : [...prev, val].sort()
                        );
                      }}
                      style={{
                        padding: '7px 12px',
                        borderRadius: '8px',
                        border: 'none',
                        background: 'var(--color-primary)',
                        color: 'var(--color-text-inverse)',
                        fontSize: '12px',
                        fontWeight: 700,
                        cursor: 'pointer',
                      }}
                    >
                      + Date
                    </button>
                  )}
                </div>

                {/* Selected dates list */}
                {modalSelectedDates.length > 0 && (
                  <div style={{ display: 'flex', flexWrap: 'wrap', gap: '6px', marginBottom: '12px' }}>
                    {modalSelectedDates.map((iso) => (
                      <span
                        key={iso}
                        style={{
                          display: 'inline-flex',
                          alignItems: 'center',
                          gap: '6px',
                          padding: '4px 8px',
                          borderRadius: '999px',
                          background: 'var(--color-primary-tint)',
                          border: '1px solid var(--color-primary)',
                          fontSize: '11px',
                          fontWeight: 700,
                        }}
                      >
                        {weekdayKeyFromISO(iso)} {iso}
                        {!editingCustomIntervalId && (
                          <button
                            type="button"
                            onClick={() => setModalSelectedDates((prev) => prev.filter((x) => x !== iso))}
                            style={{
                              background: 'none',
                              border: 'none',
                              padding: 0,
                              cursor: 'pointer',
                              fontWeight: 700,
                              color: 'var(--color-text)',
                            }}
                            aria-label={`Remove ${iso}`}
                          >
                            ×
                          </button>
                        )}
                      </span>
                    ))}
                  </div>
                )}

                {modalError && (
                  <div role="alert" style={{ fontSize: '12px', fontWeight: 600, color: '#b91c1c', marginBottom: '8px' }}>
                    {modalError}
                  </div>
                )}
                <div style={{ display: 'flex', gap: '8px' }}>
                  <button
                    type="button"
                    disabled={saving}
                    onClick={() => {
                      setEditingCustomIntervalId(null);
                      setSaveModalStep(null);
                    }}
                    style={{
                      flex: 1,
                      padding: '10px',
                      borderRadius: '999px',
                      border: '1px solid var(--color-border-subtle)',
                      background: 'var(--color-surface-muted)',
                      color: 'var(--color-text-secondary)',
                      fontWeight: 600,
                      cursor: 'pointer',
                    }}
                  >
                    Cancel
                  </button>
                  <button
                    type="button"
                    disabled={saving}
                    onClick={async () => {
                      const todayIso = formatLocalDate(new Date());
                      if (modalSelectedDates.length === 0) {
                        setModalError('Please add at least one date.');
                        return;
                      }
                      if (modalSelectedDates.some((iso) => iso < todayIso)) {
                        setModalError('Past dates cannot be saved for one-time availability.');
                        return;
                      }
                      const primaryCity = preferredAreaText || selectedAreas[0] || '';
                      const parsedRate = hourlyRate !== '' && !Number.isNaN(Number(hourlyRate)) ? Number(hourlyRate) : null;
                      // Per-weekday scoping: each selected date reads ONLY its own weekday column
                      // from the grid so existing Mon–Fri recurring slots never leak onto Sat/Sun dates.
                      const jobsToSave = [];
                      for (const iso of modalSelectedDates) {
                        const dayName = weekdayKeyFromISO(iso);
                        const daySlots = Array.from(new Set(weeklyGrid[dayName] || []))
                          .map((k) => resolveSlotTime(k))
                          .filter(Boolean)
                          .sort((a, b) => a.start.localeCompare(b.start));
                        if (daySlots.length === 0) {
                          setModalError(`No time slots selected for ${dayName} (${iso}). Check at least one slot in the ${dayName} column.`);
                          return;
                        }
                        for (const iv of daySlots) {
                          jobsToSave.push({ iso, iv });
                        }
                      }
                      setSaving(true);
                      let okCount = 0;
                      const errs = [];
                      for (const { iso, iv } of jobsToSave) {
                        try {
                          await API.saveCustomDateInterval({
                            IntervalId: editingCustomIntervalId || undefined,
                            AvailableDate: iso,
                            StartTime: iv.start,
                            EndTime: iv.end,
                            City: primaryCity || null,
                            Latitude: mapPosition?.lat ?? null,
                            Longitude: mapPosition?.lng ?? null,
                            RadiusKm: mapRadiusKm ?? 3,
                            HourlyRate: parsedRate,
                          });
                          okCount += 1;
                        } catch (err) {
                          errs.push(`${iso} ${iv.start}–${iv.end}: ${err?.message || 'Failed'}`);
                        }
                      }
                      setSaving(false);
                      setEditingCustomIntervalId(null);
                      await fetchCustomDates();
                      if (errs.length === 0) {
                        setSaveModalStep(null);
                        toast.success(
                          `Saved ${okCount} one-time interval(s). Weekly recurring rules were unchanged.`
                        );
                      } else {
                        setModalError(errs.join(' | '));
                        toast.warning(`Saved ${okCount}; ${errs.length} rejected.`);
                      }
                    }}
                    style={{
                      flex: 1,
                      padding: '10px',
                      borderRadius: '999px',
                      border: 'none',
                      background: 'var(--color-primary)',
                      color: 'var(--color-text-inverse)',
                      fontWeight: 700,
                      cursor: saving ? 'not-allowed' : 'pointer',
                    }}
                  >
                    {saving ? 'Saving...' : 'Confirm'}
                  </button>
                </div>
              </>
            )}
          </div>
        </div>
      )}

      <BabysitterBottomNav />
    </div>
  );
}