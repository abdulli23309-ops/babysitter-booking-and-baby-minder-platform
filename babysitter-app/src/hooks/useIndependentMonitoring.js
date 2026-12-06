import { useCallback, useEffect, useState } from 'react';
import { API } from '../services/api';
import {
  createPairingCode,
  getIndependentCry,
  getIndependentMedia,
  getIndependentSession,
  resolveIndependentCry,
  stopIndependentSession,
} from '../services/independentMonitoringApi';

const getStatus = (error) => error?.response?.status ?? error?.status ?? null;
const getErrorMessage = (error, fallback) =>
  error?.response?.data?.Message ||
  error?.response?.data?.message ||
  error?.message ||
  fallback;

const POLL_INTERVAL_MS = 6000;

/**
 * useIndependentMonitoring - parent-side hook for job-free Nursery Phone
 * (independent) monitoring.
 *
 * Keeps independent monitoring state, polling, pairing code generation,
 * incident resolution, and session stopping self-contained so it can run
 * alongside job-based `useMonitoring` on the unified `/baby-monitoring` page
 * without coupling their lifecycles or error states.
 */
export default function useIndependentMonitoring({ userId, enabled = false }) {
  const [children, setChildren] = useState([]);
  const [selectedChildId, setSelectedChildId] = useState('');
  const [session, setSession] = useState(null);
  const [incident, setIncident] = useState(null);
  const [media, setMedia] = useState(null);
  const [pairingCode, setPairingCode] = useState('');
  const [loading, setLoading] = useState(false);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState('');

  // Load parent's children for independent setup
  useEffect(() => {
    if (!enabled || !userId) return undefined;
    let alive = true;
    API.getFamilyChildren()
      .then((rows) => {
        if (!alive) return;
        const list = Array.isArray(rows) ? rows : [];
        setChildren(list);
        setSelectedChildId((current) =>
          current || String(list[0]?.Child_ID || list[0]?.ChildId || '')
        );
      })
      .catch((err) => {
        if (alive) {
          setError(getErrorMessage(err, 'Could not load children for nursery phone setup.'));
        }
      });
    return () => {
      alive = false;
    };
  }, [enabled, userId]);

  const refresh = useCallback(async () => {
    if (!enabled) return;
    try {
      const nextSession = await getIndependentSession();
      setSession(nextSession);
      setError('');

      const latestIncident = await getIndependentCry().catch((err) => {
        if (getStatus(err) === 404) return null;
        throw err;
      });
      const isOpen = latestIncident && (latestIncident.IsOpen ?? !latestIncident.ResolvedAtUtc);
      setIncident(isOpen ? latestIncident : null);

      if (nextSession?.Status === 'Active' && nextSession?.DeviceAuthorized) {
        const nextMedia = await getIndependentMedia().catch((err) => {
          if (getStatus(err) === 404) return null;
          throw err;
        });
        setMedia(nextMedia);
      } else {
        setMedia(null);
      }
    } catch (err) {
      if (getStatus(err) === 404) {
        setSession(null);
        setIncident(null);
        setMedia(null);
        setError('');
      } else {
        setError(getErrorMessage(err, 'Could not refresh nursery phone monitoring status.'));
      }
    }
  }, [enabled]);

  useEffect(() => {
    if (!enabled) return undefined;
    let cancelled = false;
    Promise.resolve().then(async () => {
      if (cancelled) return;
      setLoading(true);
      await refresh();
      if (!cancelled) setLoading(false);
    });
    const timer = window.setInterval(refresh, POLL_INTERVAL_MS);
    return () => {
      cancelled = true;
      window.clearInterval(timer);
    };
  }, [enabled, refresh]);

  const generateCode = useCallback(async (overrideChildId) => {
    const targetId = Number(overrideChildId || selectedChildId);
    if (!targetId) {
      setError('Please select a child before generating a pairing code.');
      return null;
    }
    setBusy(true);
    setError('');
    setPairingCode('');
    try {
      const result = await createPairingCode(targetId);
      setPairingCode(result?.code || '');
      return result?.code || null;
    } catch (err) {
      setError(getErrorMessage(err, 'A pairing code could not be created.'));
      return null;
    } finally {
      setBusy(false);
    }
  }, [selectedChildId]);

  const stopSession = useCallback(async () => {
    setBusy(true);
    setError('');
    try {
      await stopIndependentSession();
      setPairingCode('');
      await refresh();
      return true;
    } catch (err) {
      setError(getErrorMessage(err, 'Nursery phone monitoring could not be stopped.'));
      return false;
    } finally {
      setBusy(false);
    }
  }, [refresh]);

  const resolveIncident = useCallback(async () => {
    setError('');
    try {
      await resolveIndependentCry();
      await refresh();
      return true;
    } catch (err) {
      setError(getErrorMessage(err, 'The cry alert could not be resolved.'));
      return false;
    }
  }, [refresh]);

  const isActive = session?.Status === 'Active';
  const mediaStatus = !isActive
    ? 'no-session'
    : !session?.DeviceAuthorized
      ? 'no-session'
      : media?.Configured
        ? 'ready'
        : media
          ? 'unavailable'
          : 'loading';

  return {
    children,
    selectedChildId,
    setSelectedChildId,
    session,
    isActive,
    incident,
    media,
    mediaStatus,
    pairingCode,
    loading,
    busy,
    error,
    refresh,
    generateCode,
    stopSession,
    resolveIncident,
  };
}
