import { useEffect, useMemo, useState } from 'react';
import { API } from '../../services/api';
import apiClient from '../../services/apiClient';
import { useToast } from '../ui/ToastContext';
import { normalizeTaskIds, resolveTaskLabel } from '../../utils/assignedTasks';

function formatTaskOptionLabel(taskId, childName) {
  const label = resolveTaskLabel(taskId) || taskId;
  return childName ? `${label} (${childName})` : label;
}

const ACTIVE_REQUEST_STATUSES = new Set(['Requested', 'Recording', 'StopRequested', 'Uploading']);

/**
 * TSK-003: Task-specific video evidence panel (distinct from FeedingRecordings).
 * - Record Video NEVER requests camera/microphone permission on the babysitter's
 *   device. It sends an authenticated recording request to the paired NURSERY
 *   monitoring device (same architecture as Feeding Video Recording).
 * - Upload Video remains available as a separate file-picker option for
 *   existing .mp4 / .webm / .mov files (max 50 MB).
 * - Evidence list displays the resolved task label with authenticated inline playback.
 */
export default function TaskEvidencePanel({
  jobId,
  canUpload = false,
  defaultTaskKey = 'general',
  children: jobChildren = [],
  childTasks = [],
  assignedTasks = [],
}) {
  const toast = useToast();
  const [items, setItems] = useState([]);
  const [requests, setRequests] = useState([]);
  const [loading, setLoading] = useState(Boolean(jobId));
  const [uploading, setUploading] = useState(false);
  const [requesting, setRequesting] = useState(false);
  const [stopping, setStopping] = useState(false);
  const [uploadStatus, setUploadStatus] = useState('');
  const [error, setError] = useState('');
  const [playingUrls, setPlayingUrls] = useState({});

  const taskOptions = useMemo(() => {
    const childNameMap = new Map();
    if (Array.isArray(jobChildren)) {
      jobChildren.forEach((c) => {
        const cid = Number(c?.Child_ID ?? c?.childId);
        const name = c?.ChildName ?? c?.childName;
        if (cid > 0 && name) childNameMap.set(cid, name);
      });
    }

    const opts = [];
    const seen = new Set();

    if (Array.isArray(childTasks) && childTasks.length > 0) {
      childTasks.forEach((entry) => {
        const cid = Number(entry?.ChildId ?? entry?.childId) || null;
        const cName = cid ? childNameMap.get(cid) || null : null;
        const ids = normalizeTaskIds(entry?.Tasks ?? entry?.tasks ?? []);
        ids.forEach((tid) => {
          const uniqueKey = `${cid || 0}:${tid}`;
          if (seen.has(uniqueKey)) return;
          seen.add(uniqueKey);
          opts.push({
            key: uniqueKey,
            taskKey: tid,
            childId: cid,
            label: formatTaskOptionLabel(tid, jobChildren.length > 1 ? cName : null),
          });
        });
      });
    }

    if (opts.length === 0) {
      const flat = normalizeTaskIds(assignedTasks);
      flat.forEach((tid) => {
        opts.push({
          key: `flat:${tid}`,
          taskKey: tid,
          childId: null,
          label: resolveTaskLabel(tid) || tid,
        });
      });
    }

    return opts;
  }, [jobChildren, childTasks, assignedTasks]);

  const [selectedOptionKey, setSelectedOptionKey] = useState('');

  const effectiveOptionKey = useMemo(() => {
    if (taskOptions.length === 0) return 'general';
    return taskOptions.some((o) => o.key === selectedOptionKey)
      ? selectedOptionKey
      : taskOptions[0].key;
  }, [taskOptions, selectedOptionKey]);

  const selectedOption = useMemo(() => {
    return taskOptions.find((o) => o.key === effectiveOptionKey) || {
      key: 'general',
      taskKey: defaultTaskKey || 'general',
      childId: null,
      label: 'General / Unassigned',
    };
  }, [taskOptions, effectiveOptionKey, defaultTaskKey]);

  const activeRequest = useMemo(() => {
    return requests.find((r) => ACTIVE_REQUEST_STATUSES.has(r?.status)) || null;
  }, [requests]);

  const latestRequest = requests.length > 0 ? requests[0] : null;

  const formatTimestamp = (iso) => {
    if (!iso) return null;
    try {
      const raw = typeof iso === 'string' && !iso.endsWith('Z') && !iso.includes('+') ? `${iso}Z` : iso;
      const d = new Date(raw);
      if (Number.isNaN(d.getTime())) return null;
      return d.toLocaleString(undefined, { dateStyle: 'medium', timeStyle: 'short' });
    } catch {
      return null;
    }
  };

  const resolveDisplayTask = (item) => {
    const rawKey = item?.TaskKey ?? item?.taskKey ?? 'general';
    const itemChildId = Number(item?.ChildId ?? item?.childId) || null;
    const childMatch = Array.isArray(jobChildren)
      ? jobChildren.find((c) => Number(c?.Child_ID ?? c?.childId) === itemChildId)
      : null;
    const childName = childMatch ? (childMatch.ChildName ?? childMatch.childName) : null;
    if (rawKey === 'general') return childName ? `General (${childName})` : 'General';
    return formatTaskOptionLabel(rawKey, childName);
  };

  useEffect(() => {
    let cancelled = false;
    if (!jobId) return undefined;

    const loadAll = async () => {
      try {
        const [evRes, reqRes] = await Promise.all([
          API.listTaskEvidence(jobId),
          API.listNurseryTaskEvidenceRequests(jobId).catch(() => ({ requests: [] })),
        ]);
        if (!cancelled) {
          setItems(Array.isArray(evRes?.evidence) ? evRes.evidence : []);
          setRequests(Array.isArray(reqRes?.requests) ? reqRes.requests : []);
        }
      } catch (err) {
        if (!cancelled) setError(err?.message || 'Could not load task evidence.');
      } finally {
        if (!cancelled) setLoading(false);
      }
    };

    loadAll();
    const timer = setInterval(loadAll, 4000);
    return () => {
      cancelled = true;
      clearInterval(timer);
    };
  }, [jobId]);

  useEffect(() => {
    return () => {
      Object.values(playingUrls).forEach((url) => {
        try { URL.revokeObjectURL(url); } catch { /* noop */ }
      });
    };
  }, [playingUrls]);

  const handleRequestNurseryRecording = async () => {
    if (!jobId || requesting || activeRequest) return;
    setError('');
    setUploadStatus('');
    setRequesting(true);
    try {
      const payload = {
        JobId: jobId,
        ChildId: selectedOption.childId || undefined,
        TaskKey: selectedOption.taskKey || 'general',
      };
      await API.requestNurseryTaskEvidence(payload);
      const reqRes = await API.listNurseryTaskEvidenceRequests(jobId);
      setRequests(Array.isArray(reqRes?.requests) ? reqRes.requests : []);
      setUploadStatus(`Recording requested on nursery device for "${selectedOption.label}".`);
      toast?.success?.(`Nursery recording requested for ${selectedOption.label}.`);
    } catch (err) {
      const msg = err?.message || 'Could not request recording on the nursery monitoring device.';
      setError(msg);
      toast?.error?.(msg);
    } finally {
      setRequesting(false);
    }
  };

  const handleStopNurseryRecording = async () => {
    if (!activeRequest?.publicId || stopping) return;
    setStopping(true);
    setError('');
    try {
      await API.stopNurseryTaskEvidence(activeRequest.publicId);
      const reqRes = await API.listNurseryTaskEvidenceRequests(jobId);
      setRequests(Array.isArray(reqRes?.requests) ? reqRes.requests : []);
      setUploadStatus('Stop requested — waiting for nursery device to finish uploading...');
    } catch (err) {
      setError(err?.message || 'Could not stop nursery recording.');
    } finally {
      setStopping(false);
    }
  };

  const handleFileUpload = async (e) => {
    const file = e.target.files?.[0];
    e.target.value = '';
    if (!file || !jobId) return;

    const ext = file.name.split('.').pop()?.toLowerCase();
    if (!['mp4', 'webm', 'mov'].includes(ext)) {
      setError('Only .mp4, .webm, and .mov video files are allowed.');
      return;
    }
    if (file.size <= 0 || file.size > 50 * 1024 * 1024) {
      setError('Video file must be between 1 byte and 50 MB.');
      return;
    }

    setError('');
    setUploadStatus('Uploading video evidence...');
    setUploading(true);
    try {
      const fd = new FormData();
      fd.append('jobId', String(jobId));
      fd.append('taskKey', (selectedOption.taskKey || 'general').trim());
      if (selectedOption.childId) {
        fd.append('childId', String(selectedOption.childId));
      }
      fd.append('clientUploadKey', `te-${jobId}-${selectedOption.taskKey}-${file.name}-${file.size}`);
      fd.append('file', file);

      await API.uploadTaskEvidence(fd);
      const refreshed = await API.listTaskEvidence(jobId);
      setItems(Array.isArray(refreshed?.evidence) ? refreshed.evidence : []);
      setUploadStatus(`Uploaded for "${selectedOption.label}".`);
      toast?.success?.(`Task video evidence uploaded for ${selectedOption.label}.`);
    } catch (err) {
      const msg = err?.message || 'Task evidence upload failed.';
      setError(msg);
      setUploadStatus('');
      toast?.error?.(msg);
    } finally {
      setUploading(false);
    }
  };

  const handlePlay = async (evidenceId) => {
    if (playingUrls[evidenceId]) return;
    setError('');
    try {
      const blob = await apiClient.get(`/lc/task-evidence/file/${evidenceId}`, { responseType: 'blob' });
      const data = blob instanceof Blob ? blob : blob?.data;
      if (!data) throw new Error('Empty media response.');
      const url = URL.createObjectURL(data);
      setPlayingUrls((prev) => ({ ...prev, [evidenceId]: url }));
    } catch (err) {
      setError(err?.message || 'Could not load video evidence.');
    }
  };

  const renderRequestStatusLabel = (req) => {
    if (!req) return null;
    if (req.status === 'Requested') return 'Waiting for nursery monitoring device...';
    if (req.status === 'Recording') return 'Recording on nursery monitoring device...';
    if (req.status === 'StopRequested') return 'Stopping nursery recording and uploading...';
    if (req.status === 'Uploading') return 'Uploading from nursery monitoring device...';
    if (req.status === 'Failed' && req.failureReason) return `Last nursery recording failed: ${req.failureReason}`;
    return null;
  };

  const requestBanner = renderRequestStatusLabel(activeRequest || (latestRequest?.status === 'Failed' ? latestRequest : null));

  return (
    <section
      data-testid="task-evidence-panel"
      style={{
        marginTop: '12px',
        padding: '12px',
        borderRadius: '14px',
        background: 'var(--color-surface)',
        border: '1px solid var(--color-border-subtle)',
      }}
    >
      <div style={{ fontSize: '13px', fontWeight: 700, color: 'var(--color-text)', marginBottom: '6px' }}>
        Task Video Evidence
      </div>

      {canUpload && (
        <div style={{ display: 'flex', flexDirection: 'column', gap: '8px', marginBottom: '10px' }}>
          <label style={{ fontSize: '11px', fontWeight: 700, color: 'var(--color-text-secondary)' }}>
            Select assigned task
            <select
              data-testid="task-evidence-select"
              value={effectiveOptionKey}
              onChange={(e) => setSelectedOptionKey(e.target.value)}
              disabled={uploading || requesting || Boolean(activeRequest)}
              style={{
                display: 'block',
                width: '100%',
                marginTop: '4px',
                padding: '8px 10px',
                borderRadius: '10px',
                border: '1px solid var(--color-border-strong)',
                background: 'var(--color-surface)',
                color: 'var(--color-text)',
                fontSize: '12px',
                fontWeight: 600,
              }}
            >
              {taskOptions.length > 0 ? (
                taskOptions.map((opt) => (
                  <option key={opt.key} value={opt.key}>{opt.label}</option>
                ))
              ) : (
                <option value="general">General / No assigned tasks</option>
              )}
            </select>
          </label>

          <div style={{ display: 'flex', flexWrap: 'wrap', gap: '8px', alignItems: 'center' }}>
            {!activeRequest ? (
              <button
                type="button"
                data-testid="task-evidence-record-btn"
                onClick={handleRequestNurseryRecording}
                disabled={uploading || requesting}
                style={{
                  padding: '8px 12px',
                  borderRadius: '999px',
                  border: 'none',
                  background: 'var(--color-primary)',
                  color: 'var(--color-text-inverse)',
                  fontSize: '12px',
                  fontWeight: 700,
                  cursor: uploading || requesting ? 'not-allowed' : 'pointer',
                }}
              >
                {requesting ? 'Requesting...' : 'Record Video'}
              </button>
            ) : (
              <button
                type="button"
                data-testid="task-evidence-stop-btn"
                onClick={handleStopNurseryRecording}
                disabled={stopping || activeRequest.status === 'StopRequested'}
                style={{
                  padding: '8px 12px',
                  borderRadius: '999px',
                  border: 'none',
                  background: '#dc2626',
                  color: '#fff',
                  fontSize: '12px',
                  fontWeight: 700,
                  cursor: stopping ? 'not-allowed' : 'pointer',
                }}
              >
                {stopping ? 'Stopping...' : 'Stop Recording'}
              </button>
            )}

            <label
              style={{
                padding: '8px 12px',
                borderRadius: '999px',
                border: '1px solid var(--color-primary)',
                color: 'var(--color-primary)',
                fontSize: '12px',
                fontWeight: 700,
                cursor: uploading ? 'not-allowed' : 'pointer',
              }}
            >
              {uploading ? 'Uploading...' : 'Upload Video'}
              <input
                type="file"
                accept=".mp4,.webm,.mov,video/mp4,video/webm,video/quicktime"
                onChange={handleFileUpload}
                disabled={uploading}
                style={{ display: 'none' }}
              />
            </label>
          </div>
          <div style={{ fontSize: '11px', color: 'var(--color-text-secondary)' }}>
            Record Video uses the paired nursery monitoring camera — not this device’s camera.
          </div>
        </div>
      )}

      {requestBanner && (
        <div
          role="status"
          style={{
            fontSize: '12px',
            fontWeight: 600,
            color: activeRequest ? '#9a3412' : '#b91c1c',
            background: activeRequest ? '#fff7ed' : '#fef2f2',
            border: `1px solid ${activeRequest ? '#fdba74' : '#fecaca'}`,
            borderRadius: '8px',
            padding: '6px 8px',
            marginBottom: '6px',
          }}
        >
          {requestBanner}
        </div>
      )}

      {uploadStatus && !error && !activeRequest && (
        <div role="status" style={{ fontSize: '12px', fontWeight: 600, color: '#15803d', marginBottom: '6px' }}>
          {uploadStatus}
        </div>
      )}
      {error && <div role="alert" style={{ fontSize: '12px', fontWeight: 600, color: '#b91c1c', marginBottom: '6px' }}>{error}</div>}

      {loading ? (
        <div style={{ fontSize: '12px', color: 'var(--color-text-secondary)' }}>Loading task evidence...</div>
      ) : items.length === 0 ? (
        <div style={{ fontSize: '12px', color: 'var(--color-text-secondary)' }}>No task video evidence uploaded yet.</div>
      ) : (
        <div style={{ display: 'flex', flexDirection: 'column', gap: '8px' }}>
          {items.map((item) => {
            const id = item.EvidenceId ?? item.evidenceId;
            const url = playingUrls[id];
            return (
              <div key={id} style={{ padding: '8px', borderRadius: '10px', background: 'var(--color-surface-muted)' }}>
                <div style={{ display: 'flex', justifyContent: 'space-between', alignItems: 'center', gap: '8px', fontSize: '12px' }}>
                  <div style={{ display: 'flex', flexDirection: 'column', gap: '2px' }}>
                    <span style={{ fontWeight: 600, color: 'var(--color-text)' }}>
                      {resolveDisplayTask(item)} ({Math.round(((item.FileSizeBytes ?? item.fileSizeBytes ?? 0) / 1024))} KB)
                    </span>
                    {formatTimestamp(item.CreatedAtUtc ?? item.createdAtUtc) && (
                      <span style={{ fontSize: '11px', color: 'var(--color-text-secondary)' }}>
                        Uploaded: {formatTimestamp(item.CreatedAtUtc ?? item.createdAtUtc)}
                      </span>
                    )}
                  </div>
                  {!url && (
                    <button
                      type="button"
                      onClick={() => handlePlay(id)}
                      style={{
                        padding: '4px 10px',
                        borderRadius: '8px',
                        border: 'none',
                        background: 'var(--color-primary)',
                        color: 'var(--color-text-inverse)',
                        fontSize: '11px',
                        fontWeight: 700,
                        cursor: 'pointer',
                      }}
                    >
                      Play
                    </button>
                  )}
                </div>
                {url && (
                  <video src={url} controls style={{ width: '100%', marginTop: '8px', borderRadius: '8px', maxHeight: '220px' }} />
                )}
              </div>
            );
          })}
        </div>
      )}
    </section>
  );
}
