import { useState } from 'react';
import { API } from '../../services/api';
import { useToast } from '../../components/ui/ToastContext';

/**
 * FYP-004: Parent-to-sitter active-job instructions input panel.
 */
export default function ParentInstructionsPanel({ jobId, childId = null, onSent = null }) {
  const toast = useToast();
  const [text, setText] = useState('');
  const [saving, setSaving] = useState(false);

  const handleSubmit = async () => {
    if (!jobId || !text.trim() || saving) return;
    setSaving(true);
    try {
      const res = await API.addParentInstruction({
        JobId: jobId,
        ChildId: childId,
        InstructionText: text.trim(),
      });
      setText('');
      toast?.success?.('Instruction sent to babysitter.');
      if (onSent) onSent(res);
    } catch (err) {
      toast?.error?.(err?.message || 'Could not send instruction.');
    } finally {
      setSaving(false);
    }
  };

  return (
    <div style={{ display: 'flex', gap: '8px', alignItems: 'center' }}>
      <input
        type="text"
        value={text}
        onChange={(e) => setText(e.target.value)}
        placeholder="Send an instruction to babysitter..."
        disabled={saving}
        style={{
          flex: 1,
          padding: '10px 12px',
          borderRadius: '10px',
          border: '1px solid var(--color-border-strong)',
          background: 'var(--color-surface)',
          color: 'var(--color-text)',
          fontSize: '13px',
        }}
      />
      <button
        type="button"
        onClick={handleSubmit}
        disabled={saving || !text.trim()}
        style={{
          padding: '10px 14px',
          borderRadius: '10px',
          border: 'none',
          background: 'var(--color-primary)',
          color: 'var(--color-text-inverse)',
          fontSize: '13px',
          fontWeight: 700,
          cursor: saving || !text.trim() ? 'not-allowed' : 'pointer',
        }}
      >
        {saving ? '...' : 'Send'}
      </button>
    </div>
  );
}
