import { useCallback, useEffect, useRef, useState } from 'react';

const POLL_MS = 5000;
const STATUS_POLL_MS = 2000;
const DEFAULT_MAX_MS = 30000;
const API_ROOT = () => import.meta.env.VITE_API_BASE || '/api';

async function reportTaskFailure({ credential, publicId, reason }) {
  if (!credential || !publicId) return;
  let safe = reason || 'Unknown failure';
  if (safe.length > 200) safe = safe.slice(0, 200);
  try {
    await fetch(`${API_ROOT()}/lc/device/task-evidence/fail`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json', 'X-Monitor-Device': credential },
      body: JSON.stringify({ PublicId: publicId, Reason: safe }),
    });
  } catch {
    /* telemetry only */
  }
}

/**
 * Nursery-device task-evidence recorder (Phone 2).
 * Mirrors useDeviceFeeding exactly:
 *   - Uses X-Monitor-Device boundary (never account bearer tokens).
 *   - Captures from the NURSERY monitoring device camera, never the sitter's device.
 *   - Never touches MiroTalk or interrupts continuous nursery monitoring.
 *   - Polls status during recording so the babysitter's Stop button stops cleanly.
 */
export default function useDeviceTaskEvidence({ credential }) {
  const [phase, setPhase] = useState('idle');
  const [taskKey, setTaskKey] = useState(null);
  const [failure, setFailure] = useState(null);

  const busyRef = useRef(false);
  const mountedRef = useRef(true);
  const publicIdRef = useRef(null);

  useEffect(() => {
    mountedRef.current = true;
    return () => { mountedRef.current = false; };
  }, []);

  const runOne = useCallback(async () => {
    if (!credential || busyRef.current) return;
    busyRef.current = true;
    try {
      let pending = null;
      try {
        const res = await fetch(`${API_ROOT()}/lc/device/task-evidence/pending`, {
          method: 'GET',
          headers: { 'X-Monitor-Device': credential },
        });
        if (!res.ok) return;
        const text = await res.text();
        if (!text || text === 'null') return;
        pending = JSON.parse(text);
      } catch {
        return;
      }

      if (!pending?.id) return;
      if (!mountedRef.current) return;

      publicIdRef.current = pending.id;
      setTaskKey(pending.taskKey || 'general');
      setFailure(null);
      setPhase('recording');

      const maxMs = pending.maxDurationMs || DEFAULT_MAX_MS;
      const startedAt = Date.now();

      let stream = null;
      let recorder = null;
      let stopPoll = null;
      let maxTimer = null;
      const chunks = [];

      try {
        if (!navigator.mediaDevices?.getUserMedia || typeof MediaRecorder === 'undefined') {
          throw new Error('MediaRecorder is not supported on this monitoring device.');
        }

        stream = await navigator.mediaDevices.getUserMedia({ video: true, audio: true });
        const mimeCandidates = ['video/webm;codecs=vp8,opus', 'video/webm', 'video/mp4'];
        const chosenMime = mimeCandidates.find((m) => MediaRecorder.isTypeSupported?.(m)) || '';
        recorder = chosenMime
          ? new MediaRecorder(stream, { mimeType: chosenMime })
          : new MediaRecorder(stream);

        const done = new Promise((resolve) => {
          recorder.ondataavailable = (ev) => {
            if (ev.data && ev.data.size > 0) chunks.push(ev.data);
          };
          recorder.onstop = () => {
            const finalMime = recorder.mimeType?.includes('mp4') ? 'video/mp4' : 'video/webm';
            resolve(new Blob(chunks, { type: finalMime }));
          };
          recorder.onerror = () => resolve(null);
        });

        const requestStop = () => {
          if (recorder && recorder.state !== 'inactive') {
            try { recorder.stop(); } catch { /* noop */ }
          }
        };

        recorder.start(500);

        maxTimer = window.setTimeout(requestStop, maxMs);
        stopPoll = window.setInterval(async () => {
          try {
            const sr = await fetch(`${API_ROOT()}/lc/device/task-evidence/${pending.id}/status`, {
              method: 'GET',
              headers: { 'X-Monitor-Device': credential },
            });
            if (!sr.ok) return;
            const sj = await sr.json();
            if (sj?.status === 'StopRequested' || sj?.status === 'Failed') {
              requestStop();
            }
          } catch { /* ignore transient poll error */ }
        }, STATUS_POLL_MS);

        const blob = await done;
        window.clearTimeout(maxTimer);
        window.clearInterval(stopPoll);
        stream.getTracks().forEach((t) => { try { t.stop(); } catch { /* noop */ } });
        stream = null;

        if (!blob || blob.size === 0) {
          throw new Error('Nursery recording produced no video data.');
        }

        const durationSeconds = Math.max(1, Math.round((Date.now() - startedAt) / 1000));
        if (mountedRef.current) setPhase('uploading');

        const isMp4 = blob.type?.includes('mp4');
        const fd = new FormData();
        fd.append('publicId', pending.id);
        fd.append('durationSeconds', String(durationSeconds));
        fd.append('file', blob, `task-evidence-${pending.id}.${isMp4 ? 'mp4' : 'webm'}`);

        const upRes = await fetch(`${API_ROOT()}/lc/device/task-evidence/upload`, {
          method: 'POST',
          headers: { 'X-Monitor-Device': credential },
          body: fd,
        });

        if (!upRes.ok) {
          const errText = await upRes.text().catch(() => 'Upload failed.');
          throw new Error(errText || 'Upload failed.');
        }

        if (mountedRef.current) setPhase('completed');
      } catch (err) {
        if (maxTimer) window.clearTimeout(maxTimer);
        if (stopPoll) window.clearInterval(stopPoll);
        if (stream) {
          stream.getTracks().forEach((t) => { try { t.stop(); } catch { /* noop */ } });
        }
        const reason = err?.message || 'Task evidence recording failed.';
        await reportTaskFailure({ credential, publicId: pending.id, reason });
        if (mountedRef.current) {
          setFailure(reason);
          setPhase('failed');
        }
      }
    } finally {
      busyRef.current = false;
    }
  }, [credential]);

  useEffect(() => {
    if (!credential) return undefined;
    const timer = window.setInterval(() => { runOne(); }, POLL_MS);
    const kick = window.setTimeout(() => { runOne(); }, 600);
    return () => {
      window.clearInterval(timer);
      window.clearTimeout(kick);
    };
  }, [credential, runOne]);

  return { phase, taskKey, failure };
}
