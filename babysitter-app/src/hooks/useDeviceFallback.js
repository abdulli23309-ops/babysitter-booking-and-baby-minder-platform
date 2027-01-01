import { useCallback, useEffect, useRef, useState } from 'react';
import {
  deviceGetPendingFallback,
  deviceReportFallbackStatus,
  deviceFetchFallbackMediaBlob,
} from '../services/independentMonitoringApi';

const POLL_INTERVAL_MS = 10000;

/**
 * useDeviceFallback - drives Phase 5 nursery-device fallback playback.
 *
 * Runs only on Phone 2 (when paired with a valid device credential).
 * Polls for Stage 5 UnacknowledgedFallback requests for its authorized child.
 * Safely handles:
 *  - Autoplay restrictions (provides manual trigger when blocked)
 *  - Child name personalization
 *  - Missing media fallback
 *  - Status telemetry (Started, Completed, Failed)
 */
export default function useDeviceFallback({ credential }) {
  const [fallbackState, setFallbackState] = useState({
    active: false,
    alertId: null,
    childName: '',
    mediaAvailable: false,
    streamUrl: null,
    contentType: 'video/mp4',
    isPlaying: false,
    autoplayBlocked: false,
    noMediaMessage: null,
  });

  const busyRef = useRef(false);
  const mediaElementRef = useRef(null);
  const mountedRef = useRef(true);
  const objectUrlRef = useRef(null);

  useEffect(() => {
    mountedRef.current = true;
    return () => {
      mountedRef.current = false;
      if (objectUrlRef.current) {
        URL.revokeObjectURL(objectUrlRef.current);
        objectUrlRef.current = null;
      }
    };
  }, []);

  const dismissFallback = useCallback(() => {
    busyRef.current = false;
    if (objectUrlRef.current) {
      URL.revokeObjectURL(objectUrlRef.current);
      objectUrlRef.current = null;
    }
    setFallbackState({
      active: false,
      alertId: null,
      manualRequestId: null,
      childName: '',
      mediaAvailable: false,
      streamUrl: null,
      contentType: 'video/mp4',
      isPlaying: false,
      autoplayBlocked: false,
      noMediaMessage: null,
    });
  }, []);

  const handleEnded = useCallback(async () => {
    if (!fallbackState.alertId && !fallbackState.manualRequestId) return;
    try {
      await deviceReportFallbackStatus({
        alertId: fallbackState.alertId,
        manualRequestId: fallbackState.manualRequestId,
        status: 'Completed',
      });
    } catch {
      /* Telemetry is best-effort */
    }
    dismissFallback();
  }, [fallbackState.alertId, fallbackState.manualRequestId, dismissFallback]);

  const handleError = useCallback(async (err) => {
    if (!fallbackState.alertId && !fallbackState.manualRequestId) return;
    try {
      await deviceReportFallbackStatus({
        alertId: fallbackState.alertId,
        manualRequestId: fallbackState.manualRequestId,
        status: 'Failed',
        reason: err?.message || 'Media playback error',
      });
    } catch {
      /* Telemetry is best-effort */
    }
    dismissFallback();
  }, [fallbackState.alertId, fallbackState.manualRequestId, dismissFallback]);

  const playFallbackManually = useCallback(async () => {
    if (!mediaElementRef.current) return;
    try {
      mediaElementRef.current.muted = false;
      await mediaElementRef.current.play();
      setFallbackState((prev) => ({ ...prev, isPlaying: true, autoplayBlocked: false }));
      if (fallbackState.alertId || fallbackState.manualRequestId) {
        await deviceReportFallbackStatus({
          alertId: fallbackState.alertId,
          manualRequestId: fallbackState.manualRequestId,
          status: 'Started',
        });
      }
    } catch (err) {
      handleError(err);
    }
  }, [fallbackState.alertId, fallbackState.manualRequestId, handleError]);

  // Polling loop for pending fallback
  useEffect(() => {
    if (!credential) return undefined;

    const checkPendingFallback = async () => {
      if (busyRef.current || !mountedRef.current) return;

      try {
        const data = await deviceGetPendingFallback();
        if (!data?.hasPending || !mountedRef.current) return;

        busyRef.current = true;
        const alertId = data.alertId || null;
        const manualRequestId = data.manualRequestId || null;
        const childName = data.childName || 'Baby';
        const mediaAvailable = Boolean(data.mediaAvailable);
        const contentType = data.contentType || 'video/mp4';

        if (!mediaAvailable) {
          setFallbackState({
            active: true,
            alertId,
            manualRequestId,
            childName,
            mediaAvailable: false,
            streamUrl: null,
            contentType,
            isPlaying: false,
            autoplayBlocked: false,
            noMediaMessage: data.message || `No soothing recording configured for ${childName}.`,
          });

          // Report failed due to missing media
          try {
            await deviceReportFallbackStatus({
              alertId,
              manualRequestId,
              status: 'Failed',
              reason: 'No soothing recording configured on server.',
            });
          } catch {
            /* Telemetry */
          }

          // Auto-dismiss the missing media card after 10s
          setTimeout(() => {
            if (mountedRef.current) dismissFallback();
          }, 10000);
          return;
        }

        // Valid media exists: fetch securely via authenticated header (X-Monitor-Device)
        try {
          const mediaBlob = await deviceFetchFallbackMediaBlob(alertId, manualRequestId);
          if (!mountedRef.current) return;
          if (!mediaBlob || mediaBlob.size === 0) {
            throw new Error('Retrieved soothing media stream is empty.');
          }

          if (objectUrlRef.current) {
            URL.revokeObjectURL(objectUrlRef.current);
          }
          const blobUrl = URL.createObjectURL(mediaBlob);
          objectUrlRef.current = blobUrl;

          setFallbackState({
            active: true,
            alertId,
            manualRequestId,
            childName,
            mediaAvailable: true,
            streamUrl: blobUrl,
            contentType,
            isPlaying: false,
            autoplayBlocked: false,
            noMediaMessage: null,
          });
        } catch (mediaErr) {
          if (!mountedRef.current) return;
          setFallbackState({
            active: true,
            alertId,
            manualRequestId,
            childName,
            mediaAvailable: false,
            streamUrl: null,
            contentType,
            isPlaying: false,
            autoplayBlocked: false,
            noMediaMessage: `Failed to stream soothing media for ${childName}.`,
          });
          try {
            await deviceReportFallbackStatus({
              alertId,
              manualRequestId,
              status: 'Failed',
              reason: mediaErr?.message || 'Authenticated media fetch failed',
            });
          } catch {
            /* Telemetry */
          }
          setTimeout(() => {
            if (mountedRef.current) dismissFallback();
          }, 10000);
        }
      } catch {
        /* Device might be reconnecting or offline */
      }
    };

    const timer = setInterval(checkPendingFallback, POLL_INTERVAL_MS);
    // Initial check
    checkPendingFallback();

    return () => {
      clearInterval(timer);
    };
  }, [credential, dismissFallback]);

  // Effect to handle automatic playback start once streamUrl is active
  useEffect(() => {
    if (!fallbackState.active || !fallbackState.streamUrl || !mediaElementRef.current) return;

    let cancelled = false;
    const attemptAutoplay = async () => {
      try {
        mediaElementRef.current.muted = false;
        await mediaElementRef.current.play();
        if (!cancelled && mountedRef.current) {
          setFallbackState((prev) => ({ ...prev, isPlaying: true, autoplayBlocked: false }));
          if (fallbackState.alertId) {
            await deviceReportFallbackStatus({
              alertId: fallbackState.alertId,
              status: 'Started',
            });
          }
        }
      } catch (err) {
        // Browser autoplay blocked
        if (!cancelled && mountedRef.current) {
          if (err.name === 'NotAllowedError') {
            setFallbackState((prev) => ({ ...prev, autoplayBlocked: true, isPlaying: false }));
          } else {
            handleError(err);
          }
        }
      }
    };

    attemptAutoplay();

    return () => {
      cancelled = true;
    };
  }, [fallbackState.active, fallbackState.streamUrl, fallbackState.alertId, handleError]);

  return {
    fallbackState,
    mediaElementRef,
    playFallbackManually,
    dismissFallback,
    handleEnded,
    handleError,
  };
}
