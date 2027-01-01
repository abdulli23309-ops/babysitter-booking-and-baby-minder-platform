import { useState } from 'react';
import { API } from '../../services/api';
import { useToast } from '../../components/ui/ToastContext';

const DEFAULT_MSG = 'I am here, taking care of baby, you relax.';

/**
 * MON-005: One-tap babysitter quick reassurance message during an active job.
 */
export default function QuickReassuranceButton({ jobId, childId = null, message = DEFAULT_MSG }) {
  const toast = useToast();
  const [sending, setSending] = useState(false);
  const [sent, setSent] = useState(false);

  const handleSend = async () => {
    if (!jobId || sending) return;
    setSending(true);
    try {
      await API.sendQuickReassurance({
        JobId: jobId,
        ChildId: childId,
        MessageText: message,
        ClientMessageKey: `reassure-${jobId}-${Date.now()}`,
      });
      setSent(true);
      toast?.success?.('Reassurance message sent to parent.');
    } catch (err) {
      toast?.error?.(err?.message || 'Could not send reassurance message.');
    } finally {
      setSending(false);
    }
  };

  return (
    <button
      type="button"
      onClick={handleSend}
      disabled={sending || !jobId}
      data-testid="quick-reassurance-btn"
      style={{
        padding: '10px 14px',
        borderRadius: '999px',
        border: '1px solid var(--color-primary)',
        background: sent ? 'var(--color-primary-tint)' : 'var(--color-surface)',
        color: 'var(--color-primary)',
        fontSize: '12px',
        fontWeight: 700,
        cursor: sending ? 'not-allowed' : 'pointer',
      }}
    >
      {sending ? 'Sending...' : sent ? 'Reassurance Sent ✓' : message}
    </button>
  );
}
