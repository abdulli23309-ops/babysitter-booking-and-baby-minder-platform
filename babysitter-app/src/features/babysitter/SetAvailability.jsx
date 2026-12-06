import React, { useState, useEffect, useCallback, useRef } from 'react';
import BabysitterBottomNav from '../../components/layout/BabysitterBottomNav';
import BackButton from '../../components/ui/BackButton';
import GoogleMapRadiusPicker from '../../components/ui/GoogleMapRadiusPicker';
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
    return 'DHA Phase 6, Lahore';
  });

  const [userLocation, setUserLocation] = useState(null);
  const [geoStatus, setGeoStatus] = useState(() =>
    typeof navigator !== 'undefined' && navigator?.geolocation ? 'pending' : 'unsupported'
  );
  const [saving, setSaving] = useState(false);

  // Map / location state (lat/lng and radius in km)
  // SSOT Rule: the backend (GetSitterAvailability) is the single source of truth.
  // localStorage is NOT read on init — a stale cached value would override the
  // server's hydrated pin/radius. The server always wins on mount.
  const [mapPosition, setMapPosition] = useState(null);
  const [mapRadiusKm, setMapRadiusKm] = useState(3); // hydrated from server on mount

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
    try {
      localStorage.setItem('workAreaRadius', String(km));
    } catch {
      /* ignore */
    }
  }, []);

  const handleLocationChange = useCallback((coords) => {
    setMapPosition(coords);
    setUserLocation(coords);
    try {
      localStorage.setItem('workAreaCoords', JSON.stringify(coords));
    } catch {
      /* ignore */
    }
  }, []);

  // Geolocation detection effect
  useEffect(() => {
    // If the server already restored a saved pin, never auto-detect —
    // it would overwrite the user's saved Latitude/Longitude.
    if (hydratedFromServer.current) return;
    // Do not auto-detect while the initial availability fetch is still in
    // flight — the hydrate block may be about to apply a saved pin.
    if (availabilityLoading) return;
    if (typeof window === 'undefined' || !navigator?.geolocation) {
      const t = setTimeout(() => setGeoStatus('unsupported'), 0);
      return () => clearTimeout(t);
    }
    try {
      navigator.geolocation.getCurrentPosition(
        (pos) => {
          handleLocationChange({
            lat: pos.coords.latitude,
            lng: pos.coords.longitude,
          });
          setGeoStatus('success');
        },
        () => setGeoStatus('error'),
        { enableHighAccuracy: false, timeout: 5000, maximumAge: 60000 }
      );
    } catch {
      const t = setTimeout(() => setGeoStatus('unsupported'), 0);
      return () => clearTimeout(t);
    }
    return undefined;
  }, [handleLocationChange, availabilityLoading]);

  

  // Slot toggle handler
  const toggleSlot = (dayKey, slotId) => {
    setWeeklyGrid((prev) => {
      const currentSlots = prev[dayKey] || [];
      const updated = currentSlots.includes(slotId)
        ? currentSlots.filter((id) => id !== slotId)
        : [...currentSlots, slotId].sort((a, b) => a - b);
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
    let successCount = 0;
    let errorCount = 0;
    const primaryCity = preferredAreaText || selectedAreas[0] || 'Lahore';
    const parsedRate = hourlyRate !== '' && !Number.isNaN(Number(hourlyRate)) ? Number(hourlyRate) : undefined;

    for (const dayKey of Object.keys(weeklyGrid)) {
      const slots = weeklyGrid[dayKey];
      if (slots && slots.length > 0) {
        const dates = getNext4WeekDates(dayKey);
        for (const date of dates) {
          try {
            await API.saveAvailability({
              BabySitter_ID: userId,
              Date: date,
              SlotIds: slots,
              City: primaryCity,
              Latitude: mapPosition?.lat ?? null,
              Longitude: mapPosition?.lng ?? null,
              RadiusKm: mapRadiusKm ?? 3,
              HourlyRate: parsedRate,
            });
            successCount += 1;
          } catch {
            errorCount += 1;
          }
        }
      }
    }

    setSaving(false);

    if (errorCount === 0 && successCount > 0) {
      toast.success(`Saved weekly availability across next 12 weeks (${successCount} date sessions configured)!`);
    } else if (errorCount > 0) {
      toast.info(`Saved ${successCount} date(s); ${errorCount} had errors.`);
    } else {
      toast.success('Availability preferences saved successfully!');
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
      const [rawAvail, rawRules] = await Promise.all([
        API.getSitterAvailability(userId).catch(() => null),
        API.getRecurringRules().catch(() => null),
      ]);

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

        // Restore map marker + radius if persisted coordinates exist (do not fabricate if null)
        const latestWithCoords = [...activeRules].reverse().find((r) => r.Latitude != null && r.Longitude != null);
        if (latestWithCoords) {
          hydratedFromServer.current = true;
          setMapPosition({ lat: latestWithCoords.Latitude, lng: latestWithCoords.Longitude });
          setMapRadiusKm(latestWithCoords.RadiusKm ?? 3);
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

        if (latest.Latitude != null && latest.Longitude != null) {
          hydratedFromServer.current = true;
          setMapPosition({ lat: latest.Latitude, lng: latest.Longitude });
          setMapRadiusKm(latest.RadiusKm ?? 3);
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
        // Priority 3: Neither exists -> clean empty state
        setWeeklyGrid({
          Monday: [], Tuesday: [], Wednesday: [], Thursday: [],
          Friday: [], Saturday: [], Sunday: []
        });
        setMapPosition(null);
        setMapRadiusKm(3);
      }

      hydratedRef.current = true;
    } catch {
      // Graceful degradation
    } finally {
      setAvailabilityLoading(false);
      setRecurringRulesLoading(false);
    }
  }, [userId]);

  const saveRecurringRules = async () => {
    if (!userId) return;
    const hasSlots = Object.values(weeklyGrid).some((arr) => arr && arr.length > 0);
    if (!hasSlots) {
      toast.warning('Please select at least one time slot in the weekly schedule.');
      return;
    }

    const primaryCity = preferredAreaText || selectedAreas[0] || 'Lahore';
    const parsedRate = hourlyRate !== '' && !Number.isNaN(Number(hourlyRate)) ? Number(hourlyRate) : undefined;
    const now = new Date();
    const effectiveStart = new Date(now.getFullYear(), now.getMonth(), now.getDate());
    const effectiveEnd = '9999-12-31'; // Indefinite weekly recurring rule until changed/deactivated

    const ruleDtos = [];
    for (const dayKey of Object.keys(weeklyGrid)) {
      const slots = weeklyGrid[dayKey];
      if (!slots || slots.length === 0) continue;

      const weekday = WEEKDAY_NAME_TO_NUMBER[dayKey];
      if (weekday === undefined) continue;

      for (const slotId of slots) {
        const time = SLOT_TIME_MAP[slotId];
        if (!time) continue;
        ruleDtos.push({
          SitterId: userId,
          Weekday: weekday,
          StartTime: time.start,
          EndTime: time.end,
          EffectiveStart: effectiveStart,
          EffectiveEnd: effectiveEnd,
          City: primaryCity,
          Latitude: mapPosition?.lat ?? null,
          Longitude: mapPosition?.lng ?? null,
          RadiusKm: mapRadiusKm ?? 3,
          HourlyRate: parsedRate,
          IsActive: true,
        });
      }
    }

    if (ruleDtos.length === 0) {
      toast.warning('No valid recurring rules to save.');
      return;
    }

    setRecurringRulesLoading(true);
    let existingList = [];
    try {
      const rules = await API.getRecurringRules();
      existingList = Array.isArray(rules) ? rules : [];
      setRecurringRules(existingList);
    } catch (err) {
      if (err?.message && err.message.includes('disabled')) {
        toast.info('Recurring rules are not enabled on this server yet.');
        setRecurringRulesLoading(false);
        return;
      }
      // If fetching fails for other reasons, proceed with empty existingList
    }

    // Helper to check if a requested rule already exists among active rules
    const isExactExistingMatch = (dto, existing) => {
      return existing.some((r) => {
        if (!r.IsActive) return false;
        if (Number(r.Weekday) !== Number(dto.Weekday)) return false;
        const rStart = typeof r.StartTime === 'string' ? r.StartTime.slice(0, 5) : '';
        const rEnd = typeof r.EndTime === 'string' ? r.EndTime.slice(0, 5) : '';
        const dStart = typeof dto.StartTime === 'string' ? dto.StartTime.slice(0, 5) : '';
        const dEnd = typeof dto.EndTime === 'string' ? dto.EndTime.slice(0, 5) : '';
        return rStart === dStart && rEnd === dEnd;
      });
    };

    const toCreate = [];
    let skippedCount = 0;

    for (const dto of ruleDtos) {
      if (isExactExistingMatch(dto, existingList)) {
        skippedCount += 1;
      } else {
        toCreate.push(dto);
      }
    }

    if (toCreate.length === 0) {
      toast.info(`All ${skippedCount} selected weekly schedule rule(s) already exist.`);
      setRecurringRulesLoading(false);
      return;
    }

    let successCount = 0;
    let errorCount = 0;
    const errorDetails = [];

    for (const dto of toCreate) {
      try {
        await API.createRecurringRule(dto);
        successCount += 1;
      } catch (err) {
        errorCount += 1;
        const errMsg = err?.message || 'unknown error';
        if (errMsg.includes('disabled')) {
          toast.info('Recurring rules are not enabled on this server yet.');
          break;
        }
        errorDetails.push(`${WEEKDAY_NUMBER_TO_NAME[dto.Weekday]} ${dto.StartTime}–${dto.EndTime}: ${errMsg}`);
      }
    }

    try {
      await fetchRecurringRules();
    } catch {
      /* ignore */
    }
    setRecurringRulesLoading(false);

    if (errorCount === 0 && successCount > 0) {
      if (skippedCount > 0) {
        toast.success(`Saved ${successCount} new weekly rule(s); ${skippedCount} already existed and were kept.`);
      } else {
        toast.success(`Saved all ${successCount} weekly recurring rule(s). Active until you change or deactivate them.`);
      }
    } else if (successCount > 0 && errorCount > 0) {
      toast.warning(
        `Saved ${successCount} rule(s); ${errorCount} failed${skippedCount > 0 ? `, ${skippedCount} already existed` : ''}.`
      );
    } else if (errorCount > 0 && successCount === 0) {
      toast.error(
        `Could not save recurring rules (${errorCount} failed${skippedCount > 0 ? `, ${skippedCount} already existed` : ''}).`
      );
    }
  };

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



  // ---- Recurring weekly availability rules (hydration on mount) ----

  useEffect(() => {
    // Reset the one-shot hydration guard so every fresh mount re-hydrates the
    // grid + pin from the server (restores saved selections on navigation away/back).
    if (!userId) return;
    hydratedRef.current = false;
    let cancelled = false;

    const run = async () => {
      if (!cancelled) await hydrateAvailabilityState();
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
  }, [userId, hydrateAvailabilityState, fetchAvailability]);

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

            {/* 7 Slot Rows */}
            {TIME_SLOTS.map((slot) => (
              <React.Fragment key={slot.id}>
                <div className={`${styles.timeLabelCell} ${styles.stickyCol}`}>
                  {slot.label}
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
            {geoStatus === 'success' ? 'Live Pin' : 'Manual Pin'}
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

      {/* Save Availability Button */}
      <button
        type="button"
        className={styles.saveBtn}
        onClick={handleSave}
        disabled={saving || !!lockoutUntil}
      >
        {saving ? 'Saving...' : lockoutUntil ? 'Locked — resume later' : 'Save Availability'}
      </button>

      {/* Save Weekly Availability button — durable weekly rule (requires EnableRecurringRules=true on backend) */}
      <button
        type="button"
        className={styles.saveBtn}
        onClick={saveRecurringRules}
        disabled={saving || recurringRulesLoading || !!lockoutUntil}
        style={{ marginLeft: '8px', background: 'var(--color-secondary)' }}
      >
        {recurringRulesLoading ? 'Saving Weekly Availability...' : 'Save Weekly Availability'}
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
          {showRecurringRules ? '▲' : '▾'} My Weekly Schedule ({recurringRules.length})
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

      <BabysitterBottomNav />
    </div>
  );
}