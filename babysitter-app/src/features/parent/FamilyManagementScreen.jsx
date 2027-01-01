import { useState, useEffect, useRef, useCallback } from 'react';
import ParentBottomNav from '../../components/layout/ParentBottomNav';
import BackButton from '../../components/ui/BackButton';
import { useAuth } from '../auth/AuthContext';
import { useToast } from '../../components/ui/ToastContext';
import { API } from '../../services/api';
import AlertOptOutCard from './AlertOptOutCard';
import styles from './family-management.module.css';

const INVITATION_RELATIONSHIPS = [
  { value: 'Father', label: 'Father', accessType: 'CoParent' },
  { value: 'Mother', label: 'Mother', accessType: 'CoParent' },
  { value: 'Grandmother', label: 'Grandmother', accessType: 'EmergencyGuardian' },
  { value: 'Grandfather', label: 'Grandfather', accessType: 'EmergencyGuardian' },
  { value: 'Aunt', label: 'Aunt', accessType: 'EmergencyGuardian' },
  { value: 'Uncle', label: 'Uncle', accessType: 'EmergencyGuardian' },
  { value: 'Elder sibling', label: 'Elder sibling', accessType: 'EmergencyGuardian' },
  { value: 'Family friend', label: 'Family friend', accessType: 'EmergencyGuardian' },
  { value: 'Other', label: 'Other', accessType: 'EmergencyGuardian' },
];

const VIDEO_MIME_CANDIDATES = [
  'video/webm;codecs=vp9,opus',
  'video/webm;codecs=vp8,opus',
  'video/webm',
  'video/mp4',
];

const AUDIO_MIME_CANDIDATES = [
  'audio/webm;codecs=opus',
  'audio/webm',
  'audio/ogg;codecs=opus',
  'audio/mp4',
];

function pickSupportedMimeType(candidates) {
  if (typeof MediaRecorder === 'undefined' || typeof MediaRecorder.isTypeSupported !== 'function') {
    return '';
  }
  return candidates.find((type) => MediaRecorder.isTypeSupported(type)) || '';
}

function formatFileSize(bytes) {
  if (!Number.isFinite(bytes) || bytes <= 0) return '0 KB';
  if (bytes < 1024 * 1024) return `${Math.max(1, Math.round(bytes / 1024))} KB`;
  return `${(bytes / (1024 * 1024)).toFixed(1)} MB`;
}

function describeMediaError(err, mode) {
  if (!window.isSecureContext) {
    return 'Camera and microphone recording requires HTTPS (or localhost). You can still upload a pre-recorded file.';
  }
  const name = err?.name || '';
  if (name === 'NotAllowedError' || name === 'PermissionDeniedError') {
    return mode === 'audio'
      ? 'Microphone permission was denied. Allow microphone access in your browser settings or upload an audio file.'
      : 'Camera/microphone permission was denied. Allow access in your browser settings or upload a video file.';
  }
  if (name === 'NotFoundError' || name === 'DevicesNotFoundError') {
    return mode === 'audio'
      ? 'No microphone was found on this device. Connect a microphone or upload an audio file.'
      : 'No camera or microphone was found on this device. You can upload a video/audio file instead.';
  }
  if (name === 'NotReadableError' || name === 'TrackStartError') {
    return 'Your camera or microphone is currently in use by another application.';
  }
  return err?.message || 'Could not start recording. You can upload a comfort video or audio file instead.';
}

export default function FamilyManagementScreen() {
  const { userId } = useAuth();
  const { showToast } = useToast();

  const [loading, setLoading] = useState(true);
  const [family, setFamily] = useState(null);
  const [members, setMembers] = useState([]);
  const [children, setChildren] = useState([]);
  const [selectedChildIds, setSelectedChildIds] = useState([]);
  const [activeChildId, setActiveChildId] = useState(null);
  const [inviteRelation, setInviteRelation] = useState('');
  const [customRelation, setCustomRelation] = useState('');
  const [pairingError, setPairingError] = useState('');
  const [pairingSuccess, setPairingSuccess] = useState('');
  const [generatedInvite, setGeneratedInvite] = useState(null);
  const [countdown, setCountdown] = useState(0);
  const [generating, setGenerating] = useState(false);
  const [copied, setCopied] = useState(false);
  const [familyError, setFamilyError] = useState(null);
  const [childrenError, setChildrenError] = useState(null);
  const [membersError, setMembersError] = useState(null);

  // Join a Family (recipient-side) state
  const [inputCode, setInputCode] = useState('');
  const [validating, setValidating] = useState(false);
  const [joinError, setJoinError] = useState('');
  const [joinSuccess, setJoinSuccess] = useState('');
  const [previewData, setPreviewData] = useState(null);
  const [previewModalOpen, setPreviewModalOpen] = useState(false);
  const [consentChildren, setConsentChildren] = useState(false);
  const [consentUpgrades, setConsentUpgrades] = useState(false);
  const [consentRetireSolo, setConsentRetireSolo] = useState(false);
  const [accepting, setAccepting] = useState(false);

  // Parent-tier ordering draft state
  const [parentDraft, setParentDraft] = useState([]);
  const [savingParentOrder, setSavingParentOrder] = useState(false);

  // Child-specific emergency guardian management & authoritative sequence
  const [emergencyGuardians, setEmergencyGuardians] = useState([]);
  const [guardiansByChild, setGuardiansByChild] = useState({});
  const [myGuardianAccess, setMyGuardianAccess] = useState([]);
  const [childSequence, setChildSequence] = useState(null);
  const [sequenceLoading, setSequenceLoading] = useState(false);

  // Per-child Emergency Guardian priority & timeout modal state
  const [guardianEscModalOpen, setGuardianEscModalOpen] = useState(false);
  const [targetGuardian, setTargetGuardian] = useState(null);
  const [guardianPriorityInput, setGuardianPriorityInput] = useState('');
  const [guardianTimeoutInput, setGuardianTimeoutInput] = useState(30);
  const [savingGuardianEsc, setSavingGuardianEsc] = useState(false);

  // Soothing Media state
  const [soothingMedia, setSoothingMedia] = useState(null);

  // Independent Test Cry Alert state
  const [testAlertState, setTestAlertState] = useState(null);
  const [testAlertHistory, setTestAlertHistory] = useState([]);
  const [testAlertBusy, setTestAlertBusy] = useState(false);
  const [savedMediaBlobUrl, setSavedMediaBlobUrl] = useState(null);
  const [mediaLoading, setMediaLoading] = useState(false);
  const [mediaSaving, setMediaSaving] = useState(false);
  const [mediaError, setMediaError] = useState('');
  const [recordingMode, setRecordingMode] = useState(null); // null | 'video' | 'audio'
  const [pendingMedia, setPendingMedia] = useState(null); // { blob, url, fileName, contentType, kind, durationSeconds }
  const mediaRecorderRef = useRef(null);
  const recordedChunksRef = useRef([]);
  const mediaStreamRef = useRef(null);
  const videoPreviewRef = useRef(null);
  const fileInputRef = useRef(null);
  const recordingStartRef = useRef(0);

  const hasFamily = Boolean(family && (family.HasFamily || family.hasFamily));
  const isPrimaryParent = hasFamily && Number(family.PrimaryParentId) === Number(userId);
  const isCoParent =
    hasFamily &&
    members.some((m) => Number(m.ParentId) === Number(userId) && m.MemberRole === 'CoParent');
  const isEmergencyGuardian = !isPrimaryParent && !isCoParent && myGuardianAccess.length > 0;
  const canManageAsParent = isPrimaryParent || isCoParent || (!hasFamily && children.length > 0);
  const isOwnerOfActiveChild =
    Boolean(activeChildId) &&
    (isPrimaryParent ||
      (!hasFamily &&
        children.some(
          (c) => Number(c.Child_ID) === Number(activeChildId) && Number(c.Parent_ID) === Number(userId)
        )));

  const selectedRelationOption = INVITATION_RELATIONSHIPS.find((r) => r.value === inviteRelation) || null;
  const allChildrenSelected =
    children.length > 0 &&
    children.every((child) => selectedChildIds.some((id) => Number(id) === Number(child.Child_ID)));

  const loadChildSequenceAndGuardians = useCallback(async (childId) => {
    if (!childId) {
      setEmergencyGuardians([]);
      setChildSequence(null);
      return;
    }
    setSequenceLoading(true);
    try {
      const [guardianList, seq] = await Promise.all([
        API.getEmergencyGuardians(childId).catch(() => []),
        API.getChildEscalationSequence(childId).catch(() => null),
      ]);
      setEmergencyGuardians(Array.isArray(guardianList) ? guardianList : []);
      setChildSequence(seq);
    } finally {
      setSequenceLoading(false);
    }
  }, []);

  const loadChildSoothingMedia = useCallback(async (childId) => {
    if (!childId) {
      setSoothingMedia(null);
      setSavedMediaBlobUrl((prev) => {
        if (prev) URL.revokeObjectURL(prev);
        return null;
      });
      return;
    }
    setMediaLoading(true);
    setMediaError('');
    try {
      const media = await API.getSoothingMedia(childId).catch(() => null);
      setSoothingMedia(media || null);

      if (media) {
        const blob = await API.getSoothingMediaBlob(childId);
        const nextUrl = URL.createObjectURL(blob);
        setSavedMediaBlobUrl((prev) => {
          if (prev) URL.revokeObjectURL(prev);
          return nextUrl;
        });
      } else {
        setSavedMediaBlobUrl((prev) => {
          if (prev) URL.revokeObjectURL(prev);
          return null;
        });
      }
    } catch {
      setMediaError('Saved media metadata was found, but the media stream could not be loaded for playback.');
      setSavedMediaBlobUrl((prev) => {
        if (prev) URL.revokeObjectURL(prev);
        return null;
      });
    } finally {
      setMediaLoading(false);
    }
  }, []);

  const loadData = useCallback(async () => {
    setLoading(true);
    setFamilyError(null);
    setChildrenError(null);
    setMembersError(null);
    try {
      const fam = await API.getFamilyAccount().catch((err) => {
        if (err.response?.status === 401 || err.response?.status === 403) {
          setFamilyError('Authentication or session failed. Please sign in again.');
          return null;
        }
        if (err.response?.status === 0) {
          setFamilyError('Network or proxy failure. Could not reach the server.');
          return null;
        }
        setFamilyError(err.message || 'Failed to load family account');
        return null;
      });
      setFamily(fam);

      const memList = await API.getFamilyMembers().catch((err) => {
        if (err.response?.status === 401 || err.response?.status === 403) {
          setMembersError('Authentication or session failed. Please sign in again.');
          return [];
        }
        if (err.response?.status === 0) {
          setMembersError('Network or proxy failure. Could not reach the server.');
          return [];
        }
        setMembersError(err.message || 'Failed to load family members');
        return [];
      });
      const safeMembers = Array.isArray(memList) ? memList : [];
      setMembers(safeMembers);
      const parentRows = safeMembers
        .filter((m) => m.Status === 'Approved' && (m.IsPrimaryParent || m.MemberRole === 'CoParent'))
        .map((m, idx) => ({
          FamilyMemberId: m.FamilyMemberId,
          ParentId: m.ParentId,
          FullName: m.FullName || m.Username,
          Relation: m.Relation,
          IsPrimaryParent: Boolean(m.IsPrimaryParent),
          Priority: m.EmergencyPriority && m.EmergencyPriority >= 1 ? m.EmergencyPriority : idx + 1,
          TimeoutSeconds: m.EmergencyTimeoutSeconds >= 15 && m.EmergencyTimeoutSeconds <= 180 ? m.EmergencyTimeoutSeconds : 30,
        }))
        .sort((a, b) => a.Priority - b.Priority || (b.IsPrimaryParent ? 1 : 0) - (a.IsPrimaryParent ? 1 : 0));
      setParentDraft(parentRows);

      const kidList = await API.getFamilyChildren().catch((err) => {
        if (err.response?.status === 401 || err.response?.status === 403) {
          setChildrenError('Authentication or session failed. Please sign in again.');
          return [];
        }
        if (err.response?.status === 0) {
          setChildrenError('Network or proxy failure. Could not reach the server.');
          return [];
        }
        setChildrenError(err.message || 'Failed to load children');
        return [];
      });
      const kids = Array.isArray(kidList) ? kidList : [];
      setChildren(kids);

      if (kids.length > 0) {
        const guardianEntries = await Promise.all(
          kids.map(async (k) => {
            const list = await API.getEmergencyGuardians(k.Child_ID).catch(() => []);
            return [Number(k.Child_ID), Array.isArray(list) ? list : []];
          })
        );
        setGuardiansByChild(Object.fromEntries(guardianEntries));
      } else {
        setGuardiansByChild({});
      }

      const accessList = await API.getMyGuardianChildAccess().catch(() => []);
      setMyGuardianAccess(Array.isArray(accessList) ? accessList : []);

      setSelectedChildIds((prev) =>
        prev.filter((id) => kids.some((k) => Number(k.Child_ID) === Number(id)))
      );
      setActiveChildId((prev) => {
        if (prev !== null && kids.some((k) => Number(k.Child_ID) === Number(prev))) {
          return prev;
        }
        return kids.length > 0 ? Number(kids[0].Child_ID) : null;
      });
    } catch (err) {
      showToast(err.message || 'Unexpected error loading family data', 'error');
      setFamilyError('Unexpected error. Please try again.');
      setChildrenError('Unexpected error. Please try again.');
      setMembersError('Unexpected error. Please try again.');
    } finally {
      setLoading(false);
    }
  }, [showToast]);

  useEffect(() => {
    let active = true;
    (async () => {
      if (active) await loadData();
    })();
    return () => { active = false; };
  }, [loadData]);

  useEffect(() => {
    let active = true;
    (async () => {
      if (active) {
        await Promise.all([
          loadChildSoothingMedia(activeChildId),
          loadChildSequenceAndGuardians(activeChildId),
        ]);
      }
    })();
    return () => { active = false; };
  }, [activeChildId, loadChildSoothingMedia, loadChildSequenceAndGuardians]);

  // Attach live camera stream to <video> element once mounted
  useEffect(() => {
    if (recordingMode === 'video' && videoPreviewRef.current && mediaStreamRef.current) {
      videoPreviewRef.current.srcObject = mediaStreamRef.current;
    }
  }, [recordingMode]);

  // Cleanup media streams and object URLs on unmount
  useEffect(() => {
    return () => {
      if (mediaStreamRef.current) {
        mediaStreamRef.current.getTracks().forEach((t) => t.stop());
      }
      if (savedMediaBlobUrl) {
        URL.revokeObjectURL(savedMediaBlobUrl);
      }
      if (pendingMedia?.url) {
        URL.revokeObjectURL(pendingMedia.url);
      }
    };
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, []);

  // Countdown timer for generated invitation code
  useEffect(() => {
    if (!generatedInvite?.expiresAtUtc) return;
    const updateCountdown = () => {
      const remaining = Math.max(
        0,
        Math.floor((new Date(generatedInvite.expiresAtUtc).getTime() - Date.now()) / 1000)
      );
      setCountdown(remaining);
      if (remaining <= 0) setGeneratedInvite(null);
    };
    const immediate = setTimeout(updateCountdown, 0);
    const interval = setInterval(updateCountdown, 1000);
    return () => {
      clearTimeout(immediate);
      clearInterval(interval);
    };
  }, [generatedInvite]);

  const handleRelationshipChange = (val) => {
    setInviteRelation(val);
    if (val !== 'Other') setCustomRelation('');
    setPairingError('');
    setPairingSuccess('');
  };

  const handleGenerateInvitationCode = async () => {
    setPairingError('');
    setPairingSuccess('');
    if (selectedChildIds.length === 0) {
      setPairingError('Please select at least one child for this invitation.');
      return;
    }
    if (!inviteRelation) {
      setPairingError('Please select who you are inviting.');
      return;
    }
    if (inviteRelation === 'Other' && !customRelation.trim()) {
      setPairingError('Please specify your relationship with the child.');
      return;
    }
    setGenerating(true);
    setCopied(false);
    try {
      const res = await API.generateFamilyInvitationCode({
        selectedChildIds,
        relation: inviteRelation,
        customRelation,
      });
      const selectedChildNames = children
        .filter((c) => selectedChildIds.includes(Number(c.Child_ID)))
        .map((c) => c.ChildName);
      setGeneratedInvite({
        code: res.Code,
        expiresAtUtc: res.ExpiresAtUtc,
        childIds: res.ChildIds || res.SharedChildIds || selectedChildIds,
        childNames: selectedChildNames,
        relation: res.relation,
        accessType: res.accessType,
      });
      setPairingSuccess(
        res.accessType === 'CoParent'
          ? 'Co-Parent invitation code generated.'
          : 'Emergency Guardian invitation code generated.'
      );
      showToast('Invitation code generated! Share it securely.', 'success');
    } catch (err) {
      const msg = err.message || 'Could not generate invitation code.';
      setPairingError(msg);
      showToast(msg, 'error');
    } finally {
      setGenerating(false);
    }
  };

  const handleCopyCode = async () => {
    if (!generatedInvite?.code) return;
    try {
      await navigator.clipboard.writeText(generatedInvite.code);
      setCopied(true);
      showToast('Code copied to clipboard.', 'info');
      setTimeout(() => setCopied(false), 2500);
    } catch {
      showToast('Could not copy automatically. Please copy the code manually.', 'warning');
    }
  };

  const handleShareCode = async () => {
    if (!generatedInvite?.code) return;
    const childText =
      generatedInvite.childNames.length > 0 ? generatedInvite.childNames.join(', ') : 'our children';
    const text = `Join Little Care as ${generatedInvite.relation} (${
      generatedInvite.accessType === 'CoParent' ? 'Co-Parent' : 'Emergency Guardian'
    }) for ${childText}. Code: ${generatedInvite.code}`;
    if (navigator.share) {
      try {
        await navigator.share({ title: 'Little Care Family Invitation', text });
        return;
      } catch {
        // fallback to clipboard
      }
    }
    try {
      await navigator.clipboard.writeText(text);
      showToast('Invitation message copied to clipboard.', 'info');
    } catch {
      showToast(text, 'info');
    }
  };

  const handleValidateJoinCode = async (e) => {
    e.preventDefault();
    setJoinError('');
    setJoinSuccess('');
    const cleaned = inputCode.trim();
    if (!cleaned) {
      setJoinError('Please enter an invitation code.');
      return;
    }
    setValidating(true);
    try {
      const preview = await API.validateFamilyInvitationCode(cleaned);
      setPreviewData(preview);
      setConsentChildren(false);
      setConsentUpgrades(false);
      setConsentRetireSolo(false);
      setPreviewModalOpen(true);
    } catch (err) {
      const msg = err.message || 'Invalid or expired invitation code.';
      setJoinError(msg);
      showToast(msg, 'error');
    } finally {
      setValidating(false);
    }
  };

  const handleAcceptJoinCode = async () => {
    if (!previewData) return;
    if (!consentChildren) {
      showToast('Please confirm the invitation details before joining.', 'warning');
      return;
    }
    if (previewData.accessType === 'CoParent') {
      if (previewData.ExistingGuardianUpgrades?.length > 0 && !consentUpgrades) {
        showToast('Please confirm upgrading existing guardian access.', 'warning');
        return;
      }
      if (previewData.RequiresSoloFamilyRetirement && !consentRetireSolo) {
        showToast('Please confirm retiring your solo family account.', 'warning');
        return;
      }
    }

    setAccepting(true);
    try {
      const res = await API.acceptFamilyInvitationCode({
        code: inputCode.trim(),
        accessType: previewData.accessType,
        previewData,
        consentUpgrades,
      });
      const emergencyChildNames = Array.isArray(previewData.Children)
        ? previewData.Children.map((c) => c.ChildName).join(', ')
        : previewData.ChildName || 'selected child(ren)';

      const joinedMsg =
        previewData.accessType === 'CoParent'
          ? 'Account linked! You have joined as a Co-Parent.'
          : `Joined as Emergency Guardian (${res?.Relation || previewData.relation}) for ${emergencyChildNames}!`;

      setJoinSuccess(joinedMsg);
      showToast(joinedMsg, 'success');
      setPreviewModalOpen(false);
      setInputCode('');
      setPreviewData(null);
      await loadData();
      if (activeChildId) {
        await loadChildSequenceAndGuardians(activeChildId);
      }
    } catch (err) {
      const msg = err.message || 'Failed to accept invitation code.';
      setJoinError(msg);
      showToast(msg, 'error');
    } finally {
      setAccepting(false);
    }
  };

  const handleLeaveFamily = async () => {
    if (
      !window.confirm(
        'Are you sure you want to leave this family? You will lose shared guardian access to co-parent children.'
      )
    ) {
      return;
    }
    try {
      const res = await API.leaveFamily(true);
      showToast(res.Message || 'You have left the family.', 'info');
      await loadData();
    } catch (err) {
      showToast(err.message || 'Failed to leave family', 'error');
    }
  };

  const handleRevokeMember = async (memberId) => {
    if (!window.confirm('Revoke family access for this member? They will lose access to children and alerts.')) {
      return;
    }
    try {
      await API.revokeFamilyMember(memberId);
      showToast('Member access revoked.', 'info');
      await loadData();
      if (activeChildId) {
        await loadChildSequenceAndGuardians(activeChildId);
      }
    } catch (err) {
      showToast(err.message || 'Failed to revoke member', 'error');
    }
  };

  // ---- Parent-tier ordering handlers ----
  const moveParentContact = (index, direction) => {
    const target = index + direction;
    if (target < 0 || target >= parentDraft.length) return;
    const next = [...parentDraft];
    const [moved] = next.splice(index, 1);
    next.splice(target, 0, moved);
    setParentDraft(next.map((item, idx) => ({ ...item, Priority: idx + 1 })));
  };

  const updateParentTimeout = (familyMemberId, value) => {
    setParentDraft((prev) =>
      prev.map((p) => (p.FamilyMemberId === familyMemberId ? { ...p, TimeoutSeconds: value } : p))
    );
  };

  const handleSaveParentOrder = async () => {
    if (parentDraft.length === 0 || savingParentOrder) return;
    for (const p of parentDraft) {
      const t = Number(p.TimeoutSeconds);
      if (!Number.isFinite(t) || t < 15 || t > 180) {
        showToast(`Timeout for ${p.FullName} must be between 15 and 180 seconds.`, 'error');
        return;
      }
    }
    setSavingParentOrder(true);
    try {
      await API.reorderParentContacts(
        parentDraft.map((p, idx) => ({
          FamilyMemberId: p.FamilyMemberId,
          Priority: idx + 1,
          TimeoutSeconds: Number(p.TimeoutSeconds),
        }))
      );
      showToast('Parent-tier alert sequence updated.', 'success');
      await loadData();
      if (activeChildId) {
        await loadChildSequenceAndGuardians(activeChildId);
      }
    } catch (err) {
      showToast(err.message || 'Failed to save parent alert order', 'error');
    } finally {
      setSavingParentOrder(false);
    }
  };

  // ---- Emergency Guardian per-child handlers ----
  const openGuardianEscalationModal = (guardian, childIdOverride) => {
    const targetChildId = childIdOverride || activeChildId;
    if (!targetChildId || !guardian) return;
    if (Number(targetChildId) !== Number(activeChildId)) {
      setActiveChildId(Number(targetChildId));
    }
    setTargetGuardian({ ...guardian, _childId: Number(targetChildId) });
    setGuardianPriorityInput(
      guardian.EmergencyPriority !== null && guardian.EmergencyPriority !== undefined
        ? String(guardian.EmergencyPriority)
        : ''
    );
    setGuardianTimeoutInput(guardian.EmergencyTimeoutSeconds || 30);
    setGuardianEscModalOpen(true);
  };

  const handleSaveGuardianEscalation = async () => {
    const targetChildId = targetGuardian?._childId || activeChildId;
    if (!targetChildId || !targetGuardian || savingGuardianEsc) return;

    const parsedTimeout = Number(guardianTimeoutInput);
    if (!Number.isFinite(parsedTimeout) || parsedTimeout < 15 || parsedTimeout > 180) {
      showToast('Response timeout must be between 15 and 180 seconds.', 'error');
      return;
    }

    const parsedPriority =
      guardianPriorityInput === '' || guardianPriorityInput === null
        ? null
        : Number(guardianPriorityInput);

    if (parsedPriority !== null && (!Number.isInteger(parsedPriority) || parsedPriority < 1)) {
      showToast('Priority must be a positive whole number (1, 2, 3, ...) or blank for Access Only.', 'error');
      return;
    }

    const childList = (guardiansByChild[Number(targetChildId)] || emergencyGuardians).filter(
      (g) => !g.IsPrimary && g.MemberRole !== 'CoParent'
    );
    if (parsedPriority !== null) {
      const conflict = childList.find(
        (g) => g.ParentId !== targetGuardian.ParentId && Number(g.EmergencyPriority) === parsedPriority
      );
      if (conflict) {
        showToast(
          `Priority ${parsedPriority} is already assigned to ${conflict.FullName} for this child.`,
          'warning'
        );
        return;
      }
    }

    setSavingGuardianEsc(true);
    try {
      await API.setChildGuardianEscalation(
        targetGuardian.ParentId,
        targetChildId,
        parsedPriority,
        parsedTimeout
      );
      showToast(
        `Updated ${targetGuardian.FullName}: ${
          parsedPriority ? `Active Emergency Contact — Priority ${parsedPriority}` : 'Access Only — Not in Cry Alert Sequence'
        } (${parsedTimeout}s).`,
        'success'
      );
      setGuardianEscModalOpen(false);
      await loadData();
      await loadChildSequenceAndGuardians(targetChildId);
    } catch (err) {
      showToast(err.message || 'Failed to update guardian escalation settings', 'error');
    } finally {
      setSavingGuardianEsc(false);
    }
  };

  const handleAddToAlertSequence = async (guardian, childId) => {
    const targetChildId = Number(childId || activeChildId);
    if (!targetChildId || !guardian) return;
    const childList = (guardiansByChild[targetChildId] || []).filter(
      (g) => !g.IsPrimary && g.MemberRole !== 'CoParent'
    );
    const maxPriority = childList.reduce(
      (max, g) => (g.EmergencyPriority && g.EmergencyPriority > max ? g.EmergencyPriority : max),
      0
    );
    const nextPriority = maxPriority + 1;
    const timeout = guardian.EmergencyTimeoutSeconds >= 15 && guardian.EmergencyTimeoutSeconds <= 180
      ? guardian.EmergencyTimeoutSeconds
      : 30;
    try {
      await API.setChildGuardianEscalation(guardian.ParentId, targetChildId, nextPriority, timeout);
      showToast(`${guardian.FullName} added to Cry Alert Sequence (Priority ${nextPriority}).`, 'success');
      await loadData();
      if (Number(activeChildId) === targetChildId) {
        await loadChildSequenceAndGuardians(targetChildId);
      }
    } catch (err) {
      showToast(err.message || 'Failed to add guardian to alert sequence', 'error');
    }
  };

  const handleRemoveFromAlertSequence = async (guardian, childId) => {
    const targetChildId = Number(childId || activeChildId);
    if (!targetChildId || !guardian) return;
    const timeout = guardian.EmergencyTimeoutSeconds >= 15 && guardian.EmergencyTimeoutSeconds <= 180
      ? guardian.EmergencyTimeoutSeconds
      : 30;
    try {
      await API.setChildGuardianEscalation(guardian.ParentId, targetChildId, null, timeout);
      showToast(`${guardian.FullName} set to Access Only (removed from Cry Alert Sequence).`, 'info');
      await loadData();
      if (Number(activeChildId) === targetChildId) {
        await loadChildSequenceAndGuardians(targetChildId);
      }
    } catch (err) {
      showToast(err.message || 'Failed to remove guardian from alert sequence', 'error');
    }
  };

  const handleMoveGuardianInSequence = async (index, direction) => {
    if (!activeChildId || !childSequence?.EmergencyGuardians) return;
    const list = [...childSequence.EmergencyGuardians];
    const target = index + direction;
    if (target < 0 || target >= list.length) return;
    const [moved] = list.splice(index, 1);
    list.splice(target, 0, moved);

    const items = list.map((g, idx) => ({
      GuardianParentId: g.ParentId,
      EmergencyPriority: idx + 1,
      EmergencyTimeoutSeconds:
        g.EmergencyTimeoutSeconds >= 15 && g.EmergencyTimeoutSeconds <= 180
          ? g.EmergencyTimeoutSeconds
          : 30,
    }));

    try {
      await API.reorderChildGuardians(activeChildId, items);
      showToast('Emergency Guardian sequence reordered.', 'success');
      await loadData();
      await loadChildSequenceAndGuardians(activeChildId);
    } catch (err) {
      showToast(err.message || 'Failed to reorder emergency guardians', 'error');
    }
  };

  const handleToggleGuardianPausePermission = async (guardian, childIdOverride) => {
    const targetChildId = Number(childIdOverride || activeChildId);
    if (!targetChildId || !guardian) return;
    const nextValue = !guardian.CanApprovePause;
    try {
      const res = await API.setGuardianPausePermission(guardian.ParentId, targetChildId, nextValue);
      if (res?.Success) {
        showToast(
          nextValue
            ? `${guardian.FullName} can now acknowledge/pause alerts.`
            : `Alert acknowledge/pause permission disabled for ${guardian.FullName}.`,
          'success'
        );
        await loadData();
        if (Number(activeChildId) === targetChildId) {
          await loadChildSequenceAndGuardians(targetChildId);
        }
      }
    } catch (err) {
      showToast(err.message || 'Failed to update guardian permission', 'error');
    }
  };

  const handleRemoveGuardian = async (guardianParentId, childIdOverride) => {
    const targetChildId = Number(childIdOverride || activeChildId);
    if (!targetChildId) {
      showToast('Please select a child first.', 'warning');
      return;
    }
    if (!window.confirm("Revoke this emergency guardian's access for this child? They will lose access to this child only.")) {
      return;
    }
    try {
      const res = await API.removeEmergencyGuardian(guardianParentId, targetChildId);
      if (res.Success) {
        showToast('Guardian access removed for this child.', 'info');
        await loadData();
        if (Number(activeChildId) === targetChildId) {
          await loadChildSequenceAndGuardians(targetChildId);
        }
      } else {
        showToast(res.Message || 'Guardian not found for this child.', 'warning');
      }
    } catch (err) {
      showToast(err.message || 'Failed to remove guardian', 'error');
    }
  };

  // ---- Soothing Media Upload / Recording / Preview / Save / Delete ----
  const discardPendingMedia = () => {
    if (pendingMedia?.url) {
      URL.revokeObjectURL(pendingMedia.url);
    }
    setPendingMedia(null);
    setMediaError('');
  };

  const handleFileSelect = (e) => {
    const file = e.target.files?.[0];
    e.target.value = '';
    if (!file || !activeChildId) return;
    setMediaError('');

    if (file.size > 50 * 1024 * 1024) {
      setMediaError('File size must be under 50 MB.');
      showToast('File size must be under 50 MB', 'error');
      return;
    }

    const kind = file.type?.startsWith('audio/') ? 'audio' : 'video';
    const previewUrl = URL.createObjectURL(file);
    setPendingMedia((prev) => {
      if (prev?.url) URL.revokeObjectURL(prev.url);
      return {
        blob: file,
        url: previewUrl,
        fileName: file.name || (kind === 'audio' ? 'comfort_audio.mp3' : 'comfort_video.mp4'),
        contentType: file.type || (kind === 'audio' ? 'audio/mpeg' : 'video/mp4'),
        kind,
        durationSeconds: null,
      };
    });
  };

  const startRecording = async (mode) => {
    setMediaError('');
    if (!activeChildId) {
      setMediaError('Select a child first.');
      return;
    }
    if (!window.isSecureContext) {
      const msg = 'Camera and microphone recording requires HTTPS (or localhost). Upload a file instead.';
      setMediaError(msg);
      showToast(msg, 'error');
      return;
    }
    if (!navigator.mediaDevices?.getUserMedia || typeof MediaRecorder === 'undefined') {
      const msg = 'Browser media recording is not supported here. Please upload a comfort video or audio file.';
      setMediaError(msg);
      showToast(msg, 'error');
      return;
    }

    discardPendingMedia();

    try {
      const constraints = mode === 'audio' ? { audio: true } : { video: true, audio: true };
      const stream = await navigator.mediaDevices.getUserMedia(constraints);
      mediaStreamRef.current = stream;

      const mimeType = pickSupportedMimeType(
        mode === 'audio' ? AUDIO_MIME_CANDIDATES : VIDEO_MIME_CANDIDATES
      );
      const recorder = mimeType ? new MediaRecorder(stream, { mimeType }) : new MediaRecorder(stream);

      recordedChunksRef.current = [];
      recordingStartRef.current = Date.now();

      recorder.ondataavailable = (ev) => {
        if (ev.data && ev.data.size > 0) {
          recordedChunksRef.current.push(ev.data);
        }
      };

      recorder.onstop = () => {
        const elapsedSecs = Math.max(1, Math.round((Date.now() - recordingStartRef.current) / 1000));
        const actualType =
          recorder.mimeType || mimeType || (mode === 'audio' ? 'audio/webm' : 'video/webm');
        const blob = new Blob(recordedChunksRef.current, { type: actualType });

        if (mediaStreamRef.current) {
          mediaStreamRef.current.getTracks().forEach((t) => t.stop());
          mediaStreamRef.current = null;
        }
        setRecordingMode(null);

        if (blob.size === 0) {
          setMediaError('Recording was empty. Please try again.');
          return;
        }

        const ext = actualType.includes('mp4') ? 'mp4' : actualType.includes('ogg') ? 'ogg' : 'webm';
        const url = URL.createObjectURL(blob);
        setPendingMedia({
          blob,
          url,
          fileName: mode === 'audio' ? `comfort_voice.${ext}` : `comfort_video.${ext}`,
          contentType: actualType,
          kind: mode,
          durationSeconds: elapsedSecs,
        });
      };

      mediaRecorderRef.current = recorder;
      recorder.start();
      setRecordingMode(mode);
      showToast(
        mode === 'audio' ? 'Voice recording started...' : 'Video recording started...',
        'info'
      );
    } catch (err) {
      if (mediaStreamRef.current) {
        mediaStreamRef.current.getTracks().forEach((t) => t.stop());
        mediaStreamRef.current = null;
      }
      setRecordingMode(null);
      const msg = describeMediaError(err, mode);
      setMediaError(msg);
      showToast(msg, 'error');
    }
  };

  const stopRecording = () => {
    if (mediaRecorderRef.current && recordingMode) {
      mediaRecorderRef.current.stop();
    }
  };

  const cancelRecording = () => {
    if (mediaRecorderRef.current && recordingMode) {
      mediaRecorderRef.current.onstop = null;
      try {
        mediaRecorderRef.current.stop();
      } catch {
        // ignore
      }
    }
    if (mediaStreamRef.current) {
      mediaStreamRef.current.getTracks().forEach((t) => t.stop());
      mediaStreamRef.current = null;
    }
    recordedChunksRef.current = [];
    setRecordingMode(null);
    showToast('Recording discarded.', 'info');
  };

  const handleSavePendingMedia = async () => {
    if (!pendingMedia || !activeChildId || mediaSaving) return;
    if (
      soothingMedia &&
      !window.confirm('Replace the existing saved comfort media for this child?')
    ) {
      return;
    }

    setMediaSaving(true);
    setMediaError('');
    try {
      const formData = new FormData();
      formData.append('video', pendingMedia.blob, pendingMedia.fileName);
      if (pendingMedia.durationSeconds) {
        formData.append('durationSeconds', String(pendingMedia.durationSeconds));
      }

      await API.uploadSoothingMedia(activeChildId, formData);

      // Verify by re-fetching saved metadata and playable media stream
      const verifiedMeta = await API.getSoothingMedia(activeChildId);
      const verifiedBlob = await API.getSoothingMediaBlob(activeChildId);
      if (!verifiedMeta || !verifiedBlob || verifiedBlob.size === 0) {
        throw new Error('Upload completed, but saved media could not be verified for playback.');
      }

      const nextUrl = URL.createObjectURL(verifiedBlob);
      setSoothingMedia(verifiedMeta);
      setSavedMediaBlobUrl((prev) => {
        if (prev) URL.revokeObjectURL(prev);
        return nextUrl;
      });
      discardPendingMedia();
      await loadChildSequenceAndGuardians(activeChildId);
      showToast('Comfort media saved and verified for playback!', 'success');
    } catch (err) {
      const msg = err.message || 'Failed to save comfort media.';
      setMediaError(msg);
      showToast(msg, 'error');
    } finally {
      setMediaSaving(false);
    }
  };

  const handleDeleteSoothingMedia = async () => {
    if (!activeChildId) return;
    if (!window.confirm('Delete the saved comfort media for this child?')) return;
    try {
      await API.deleteSoothingMedia(activeChildId);
      setSoothingMedia(null);
      setSavedMediaBlobUrl((prev) => {
        if (prev) URL.revokeObjectURL(prev);
        return null;
      });
      await loadChildSequenceAndGuardians(activeChildId);
      showToast('Soothing media deleted.', 'info');
    } catch (err) {
      showToast(err.message || 'Failed to delete media', 'error');
    }
  };

  // ---- Independent Test Cry Alert ----
  const refreshTestCryAlert = async (alertId) => {
    if (!alertId) return;
    try {
      const [status, history] = await Promise.all([
        API.getCryEscalationStatus(alertId),
        API.getCryEscalationHistory(alertId).catch(() => []),
      ]);
      setTestAlertState(status);
      setTestAlertHistory(Array.isArray(history) ? history : []);
    } catch (err) {
      showToast(err.message || 'Could not refresh test cry alert', 'error');
    }
  };

  const handleTriggerTestCryAlert = async () => {
    if (!activeChildId || testAlertBusy) return;
    setTestAlertBusy(true);
    try {
      const state = await API.triggerTestCryAlert(activeChildId);
      setTestAlertState(state);
      const history = await API.getCryEscalationHistory(state.AlertId).catch(() => []);
      setTestAlertHistory(Array.isArray(history) ? history : []);
      showToast(`Test cry alert triggered for ${activeChildObj?.ChildName || 'child'}.`, 'info');
    } catch (err) {
      showToast(err.message || 'Could not trigger test cry alert', 'error');
    } finally {
      setTestAlertBusy(false);
    }
  };

  const handleAdvanceTestCryAlert = async () => {
    if (!testAlertState?.AlertId || testAlertBusy) return;
    setTestAlertBusy(true);
    try {
      const state = await API.advanceTestCryAlert(testAlertState.AlertId);
      setTestAlertState(state);
      const history = await API.getCryEscalationHistory(testAlertState.AlertId).catch(() => []);
      setTestAlertHistory(Array.isArray(history) ? history : []);
      showToast(`Escalation advanced: ${state.Status} (Stage ${state.CurrentStage}).`, 'info');
    } catch (err) {
      showToast(err.message || 'Could not advance test cry alert', 'error');
    } finally {
      setTestAlertBusy(false);
    }
  };

  const handleAcknowledgeTestCryAlert = async () => {
    if (!testAlertState?.AlertId || testAlertBusy) return;
    setTestAlertBusy(true);
    try {
      const state = await API.acknowledgeCryEscalation(testAlertState.AlertId);
      setTestAlertState(state);
      const history = await API.getCryEscalationHistory(testAlertState.AlertId).catch(() => []);
      setTestAlertHistory(Array.isArray(history) ? history : []);
      showToast('Test cry alert acknowledged and stopped.', 'success');
    } catch (err) {
      showToast(err.message || 'Could not acknowledge test cry alert', 'error');
    } finally {
      setTestAlertBusy(false);
    }
  };

  const formatCountdown = (secs) => {
    const m = Math.floor(secs / 60);
    const s = secs % 60;
    return `${m}:${s < 10 ? '0' : ''}${s}`;
  };

  const approvedMembers = members.filter((m) => m.Status === 'Approved');
  const allEmergencyGuardianLinks = Object.values(guardiansByChild).flatMap((list) =>
    Array.isArray(list) ? list.filter((g) => !g.IsPrimary && g.MemberRole !== 'CoParent') : []
  );
  const distinctEmergencyGuardianAccounts = new Set(
    allEmergencyGuardianLinks.map((g) => g.ParentId)
  ).size;
  const totalEmergencyGuardianLinks = allEmergencyGuardianLinks.length;
  const activeChildObj = activeChildId
    ? children.find((c) => Number(c.Child_ID) === Number(activeChildId)) || null
    : null;

  const isSavedAudio = Boolean(soothingMedia?.ContentType?.startsWith('audio/'));

  return (
    <div className={styles.container}>
      <header className={styles.topNav}>
        <BackButton />
        <h1 className={styles.pageTitle}>Family &amp; Guardians</h1>
        <div style={{ width: 40 }} />
      </header>

      <div className={styles.content}>
        {loading ? (
          <p style={{ textAlign: 'center', color: '#64748b' }}>Loading family details...</p>
        ) : (
          <>
            {(familyError || childrenError || membersError) && (
              <div role="alert" className={styles.inlineError}>
                {[familyError, childrenError, membersError].filter(Boolean).join(' ')}
              </div>
            )}

            {/* ============================================================= */}
            {/* A. FAMILY OVERVIEW (Primary Parent & Co-Parent)               */}
            {/* ============================================================= */}
            {canManageAsParent && (
              <div className={styles.card}>
                <div className={styles.cardHeader}>
                  <h2 className={styles.cardTitle}>
                    <span>🏡</span> {hasFamily ? family.FamilyName || 'Family Overview' : 'Family Overview'}
                  </h2>
                  <span className={`${styles.badge} ${isPrimaryParent ? styles.badgePrimary : styles.badgeSuccess}`}>
                    {isPrimaryParent ? 'Primary Parent' : isCoParent ? 'Co-Parent' : 'Parent Account'}
                  </span>
                </div>

                <div className={styles.overviewGrid}>
                  <div className={styles.overviewStat}>
                    <div className={styles.overviewStatLabel}>Children</div>
                    <div className={styles.overviewStatValue}>{children.length}</div>
                  </div>
                  <div className={styles.overviewStat}>
                    <div className={styles.overviewStatLabel}>Family Members</div>
                    <div className={styles.overviewStatValue}>{parentDraft.length || (hasFamily ? approvedMembers.length : 1)}</div>
                  </div>
                  <div className={styles.overviewStat}>
                    <div className={styles.overviewStatLabel}>Emergency Guardians</div>
                    <div className={styles.overviewStatValue}>{distinctEmergencyGuardianAccounts}</div>
                  </div>
                  <div className={styles.overviewStat}>
                    <div className={styles.overviewStatLabel}>Child Guardian Links</div>
                    <div className={styles.overviewStatValue}>{totalEmergencyGuardianLinks}</div>
                  </div>
                </div>

                {hasFamily && (
                  <div style={{ marginTop: 14, display: 'flex', justifyContent: 'flex-end' }}>
                    <button type="button" className={styles.btnDanger} onClick={handleLeaveFamily}>
                      Leave Family Household
                    </button>
                  </div>
                )}
              </div>
            )}

            {/* ============================================================= */}
            {/* B. FAMILY MEMBERS (PARENT CONTACTS + PAIRING)                 */}
            {/* ============================================================= */}
            {(isPrimaryParent || isCoParent) && (
              <div className={styles.card}>
                <div className={styles.cardHeader}>
                  <h2 className={styles.cardTitle}>
                    <span>👨‍👩‍👧</span> Family Members (Parent Contacts)
                  </h2>
                  <span className={`${styles.badge} ${styles.badgePrimary}`}>
                    {parentDraft.length} Parent{parentDraft.length !== 1 ? 's' : ''}
                  </span>
                </div>
                <p style={{ fontSize: 13, color: '#64748b', margin: '0 0 12px' }}>
                  Parents are notified first in priority order. Either parent&apos;s acknowledgement immediately stops cry escalation.
                  {!isPrimaryParent && ' Only the Primary Parent can change parent alert order.'}
                </p>

                <div className={styles.memberList}>
                  {parentDraft.length === 0 ? (
                    <p style={{ fontSize: 13, color: '#94a3b8', fontStyle: 'italic' }}>
                      No parent contacts found.
                    </p>
                  ) : (
                    parentDraft.map((p, idx) => (
                      <div key={p.FamilyMemberId} className={styles.memberItem}>
                        <div className={styles.memberInfo}>
                          <div style={{ display: 'flex', alignItems: 'center', gap: 8, flexWrap: 'wrap' }}>
                            <span className={styles.stepNumber}>{idx + 1}</span>
                            <span className={styles.memberName}>{p.FullName}</span>
                            <span
                              className={`${styles.badge} ${
                                p.IsPrimaryParent ? styles.badgeSuccess : styles.roleCoParent
                              }`}
                            >
                              {p.IsPrimaryParent ? 'Primary Parent' : 'Co-Parent'}
                            </span>
                            <span className={`${styles.badge} ${styles.badgePrimary}`}>
                              Priority {p.Priority}
                            </span>
                          </div>
                          <span className={styles.memberMeta}>
                            Relationship: {p.Relation || (p.IsPrimaryParent ? 'Primary Parent' : 'Co-Parent')} • Timeout: {p.TimeoutSeconds}s
                          </span>
                        </div>

                        {isPrimaryParent && (
                          <div className={styles.memberActions}>
                            <label style={{ fontSize: 12, color: '#475569', display: 'flex', alignItems: 'center', gap: 4 }}>
                              Timeout (s):
                              <input
                                type="number"
                                min={15}
                                max={180}
                                value={p.TimeoutSeconds}
                                onChange={(e) => updateParentTimeout(p.FamilyMemberId, e.target.value)}
                                className={styles.formInput}
                                style={{ width: 72, padding: '4px 8px', fontSize: 13 }}
                              />
                            </label>
                            <button
                              type="button"
                              className={styles.btnSecondary}
                              disabled={idx === 0}
                              onClick={() => moveParentContact(idx, -1)}
                              title="Move up"
                            >
                              ↑
                            </button>
                            <button
                              type="button"
                              className={styles.btnSecondary}
                              disabled={idx === parentDraft.length - 1}
                              onClick={() => moveParentContact(idx, 1)}
                              title="Move down"
                            >
                              ↓
                            </button>
                            {!p.IsPrimaryParent && (
                              <button
                                type="button"
                                className={styles.btnDanger}
                                onClick={() => handleRevokeMember(p.FamilyMemberId)}
                              >
                                Revoke
                              </button>
                            )}
                          </div>
                        )}
                      </div>
                    ))
                  )}
                </div>

                {isPrimaryParent && parentDraft.length > 0 && (
                  <div style={{ marginTop: 12, display: 'flex', justifyContent: 'flex-end' }}>
                    <button
                      type="button"
                      className={styles.btnPrimary}
                      onClick={handleSaveParentOrder}
                      disabled={savingParentOrder}
                    >
                      {savingParentOrder ? 'Saving...' : 'Save Parent Alert Order'}
                    </button>
                  </div>
                )}
              </div>
            )}

            {/* FAMILY INVITATIONS & PAIRING (Primary Parent generates; anyone can accept a code) */}
            {(isPrimaryParent || isCoParent || !hasFamily) && (
              <div className={styles.card}>
                <div className={styles.cardHeader}>
                  <h2 className={styles.cardTitle}>
                    <span>🤝</span> Invite &amp; Join Family
                  </h2>
                  {selectedRelationOption && (
                    <span
                      className={`${styles.badge} ${
                        selectedRelationOption.accessType === 'CoParent'
                          ? styles.roleCoParent
                          : styles.roleGuardian
                      }`}
                    >
                      {selectedRelationOption.accessType === 'CoParent' ? 'Co-Parent' : 'Emergency Guardian'}
                    </span>
                  )}
                </div>

                {isPrimaryParent || (!hasFamily && children.length > 0) ? (
                  <>
                    <p style={{ fontSize: 13, color: '#64748b', margin: '0 0 12px' }}>
                      Generate a single-use invitation code for a Co-Parent or Emergency Guardian. Invited Emergency Guardians receive access only and are not added to cry alerts until you enable them.
                    </p>
                    {children.length === 0 ? (
                      <div className={styles.limitAlert}>
                        Add a child profile first before generating an invitation code.
                      </div>
                    ) : (
                      <>
                        <div className={styles.formGroup}>
                          <label className={styles.formLabel}>Children for this invitation</label>
                          <div className={styles.childCheckboxContainer} style={{ display: 'flex', flexDirection: 'column', gap: 4 }}>
                            <label className={styles.selectAllLabel}>
                              <input
                                type="checkbox"
                                checked={allChildrenSelected}
                                onChange={(e) => {
                                  if (e.target.checked) {
                                    setSelectedChildIds(children.map((c) => Number(c.Child_ID)));
                                  } else {
                                    setSelectedChildIds([]);
                                  }
                                }}
                              />
                              Select All Children ({children.length})
                            </label>
                            {children.map((child) => (
                              <label key={child.Child_ID} className={styles.childLabel}>
                                <input
                                  type="checkbox"
                                  checked={selectedChildIds.some((id) => Number(id) === Number(child.Child_ID))}
                                  onChange={(e) => {
                                    if (e.target.checked) {
                                      setSelectedChildIds((prev) => [...prev, Number(child.Child_ID)]);
                                    } else {
                                      setSelectedChildIds((prev) =>
                                        prev.filter((id) => Number(id) !== Number(child.Child_ID))
                                      );
                                    }
                                  }}
                                />
                                {child.ChildName}
                              </label>
                            ))}
                          </div>
                        </div>

                        <div className={styles.formGroup}>
                          <label htmlFor="pairing-relation-select" className={styles.formLabel}>
                            Who are you inviting?
                          </label>
                          <select
                            id="pairing-relation-select"
                            className={styles.formSelect}
                            value={inviteRelation}
                            onChange={(e) => handleRelationshipChange(e.target.value)}
                            disabled={generating}
                          >
                            <option value="">Select relationship...</option>
                            {INVITATION_RELATIONSHIPS.map((opt) => (
                              <option key={opt.value} value={opt.value}>
                                {opt.label} ({opt.accessType === 'CoParent' ? 'Co-Parent' : 'Emergency Guardian'})
                              </option>
                            ))}
                          </select>
                        </div>

                        {inviteRelation === 'Other' && (
                          <div className={styles.formGroup}>
                            <label htmlFor="pairing-custom-relation" className={styles.formLabel}>
                              Specify relationship
                            </label>
                            <input
                              id="pairing-custom-relation"
                              type="text"
                              className={styles.formInput}
                              placeholder="e.g. Great-uncle, Cousin, Family neighbour"
                              value={customRelation}
                              maxLength={50}
                              onChange={(e) => {
                                setCustomRelation(e.target.value);
                                setPairingError('');
                              }}
                              disabled={generating}
                            />
                          </div>
                        )}

                        {pairingError && <div role="alert" className={styles.inlineError}>{pairingError}</div>}
                        {pairingSuccess && <div role="status" className={styles.inlineSuccess}>{pairingSuccess}</div>}

                        {generatedInvite ? (
                          <div>
                            <div className={styles.codeBox}>
                              <div>
                                <div style={{ fontSize: 11, color: '#64748b', fontWeight: 600 }}>
                                  {generatedInvite.relation} •{' '}
                                  {generatedInvite.accessType === 'CoParent' ? 'Co-Parent' : 'Emergency Guardian'} •{' '}
                                  {generatedInvite.childNames.join(', ')}
                                </div>
                                <span className={styles.codeText}>{generatedInvite.code}</span>
                              </div>
                              <div className={styles.codeActions}>
                                <button type="button" className={styles.btnSecondary} onClick={handleCopyCode}>
                                  {copied ? '✓ Copied' : 'Copy Code'}
                                </button>
                                <button type="button" className={styles.btnSecondary} onClick={handleShareCode}>
                                  Share
                                </button>
                              </div>
                            </div>
                            <div style={{ display: 'flex', justifyContent: 'space-between', alignItems: 'center' }}>
                              <span style={{ fontSize: 12, color: countdown > 60 ? '#059669' : '#dc2626', fontWeight: 600 }}>
                                Expires in {formatCountdown(countdown)}
                              </span>
                              <button type="button" className={styles.btnSecondary} onClick={handleGenerateInvitationCode} disabled={generating}>
                                Generate New Code
                              </button>
                            </div>
                          </div>
                        ) : (
                          <button
                            type="button"
                            className={styles.btnPrimary}
                            onClick={handleGenerateInvitationCode}
                            disabled={generating || selectedChildIds.length === 0 || !inviteRelation}
                            style={{ width: '100%' }}
                          >
                            {generating ? 'Generating Invitation Code...' : 'Generate Invitation Code'}
                          </button>
                        )}
                      </>
                    )}
                    <hr className={styles.sectionDivider} />
                  </>
                ) : isCoParent ? (
                  <div className={styles.limitAlert}>
                    Only the Primary Parent can generate new Co-Parent or Emergency Guardian invitation codes.
                  </div>
                ) : null}

                {/* Join with Invitation Code */}
                <h3 style={{ margin: '0 0 8px', fontSize: 14, fontWeight: 700, color: '#0f172a' }}>
                  Join with an Invitation Code
                </h3>
                {joinError && <div role="alert" className={styles.inlineError}>{joinError}</div>}
                {joinSuccess && <div role="status" className={styles.inlineSuccess}>{joinSuccess}</div>}
                <form onSubmit={handleValidateJoinCode} style={{ display: 'flex', gap: 8, flexWrap: 'wrap' }}>
                  <input
                    id="join-invitation-code"
                    type="text"
                    className={styles.formInput}
                    style={{ flex: 1, minWidth: 180 }}
                    placeholder="Enter invitation code (e.g. 7K2M9-X4P1Q)"
                    value={inputCode}
                    onChange={(e) => {
                      setInputCode(e.target.value.toUpperCase());
                      setJoinError('');
                    }}
                    maxLength={16}
                  />
                  <button type="submit" className={styles.btnPrimary} disabled={validating || !inputCode.trim()}>
                    {validating ? 'Verifying...' : 'Review Code'}
                  </button>
                </form>
              </div>
            )}

            {/* ============================================================= */}
            {/* EMERGENCY GUARDIAN VIEW (Only their assigned children + join) */}
            {/* ============================================================= */}
            {isEmergencyGuardian && (
              <>
                <div className={styles.card}>
                  <div className={styles.cardHeader}>
                    <h2 className={styles.cardTitle}>
                      <span>🛡️</span> Children You Guard
                    </h2>
                    <span className={`${styles.badge} ${styles.roleGuardian}`}>
                      {myGuardianAccess.length} Child{myGuardianAccess.length !== 1 ? 'ren' : ''}
                    </span>
                  </div>
                  <p style={{ fontSize: 13, color: '#64748b', margin: '0 0 12px' }}>
                    You have child-scoped Emergency Guardian access for the following children:
                  </p>
                  <div className={styles.memberList}>
                    {myGuardianAccess.map((item) => (
                      <div key={item.ChildId} className={styles.memberItem}>
                        <div className={styles.memberInfo}>
                          <div style={{ display: 'flex', alignItems: 'center', gap: 8, flexWrap: 'wrap' }}>
                            <span className={styles.memberName}>{item.ChildName}</span>
                            <span className={`${styles.badge} ${styles.roleGuardian}`}>Emergency Guardian</span>
                            <span className={`${styles.badge} ${item.CanApprovePause ? styles.badgeSuccess : styles.badgeWarning}`}>
                              {item.CanApprovePause ? 'Can Pause / Ack' : 'Notify Only'}
                            </span>
                          </div>
                          <span className={styles.memberMeta}>
                            Relationship: <strong>{item.Relation}</strong> • Primary Parent: {item.PrimaryParentName}
                          </span>
                        </div>
                      </div>
                    ))}
                  </div>
                </div>

                <div className={styles.card}>
                  <div className={styles.cardHeader}>
                    <h2 className={styles.cardTitle}>
                      <span>🔑</span> Accept Another Invitation
                    </h2>
                  </div>
                  {joinError && <div role="alert" className={styles.inlineError}>{joinError}</div>}
                  {joinSuccess && <div role="status" className={styles.inlineSuccess}>{joinSuccess}</div>}
                  <form onSubmit={handleValidateJoinCode} style={{ display: 'flex', gap: 8, flexWrap: 'wrap' }}>
                    <input
                      id="join-invitation-code"
                      type="text"
                      className={styles.formInput}
                      style={{ flex: 1, minWidth: 180 }}
                      placeholder="Enter invitation code"
                      value={inputCode}
                      onChange={(e) => {
                        setInputCode(e.target.value.toUpperCase());
                        setJoinError('');
                      }}
                      maxLength={16}
                    />
                    <button type="submit" className={styles.btnPrimary} disabled={validating || !inputCode.trim()}>
                      {validating ? 'Verifying...' : 'Review Code'}
                    </button>
                  </form>
                </div>
              </>
            )}

            {/* ============================================================= */}
            {/* C. CHILD GUARDIAN ACCESS (Grouped by Child)                   */}
            {/* ============================================================= */}
            {canManageAsParent && (
              <div className={styles.card}>
                <div className={styles.cardHeader}>
                  <h2 className={styles.cardTitle}>
                    <span>🛡️</span> Child Guardian Access
                  </h2>
                  <span className={`${styles.badge} ${styles.badgePrimary}`}>
                    {distinctEmergencyGuardianAccounts} Guardian Account{distinctEmergencyGuardianAccounts !== 1 ? 's' : ''} • {totalEmergencyGuardianLinks} Link{totalEmergencyGuardianLinks !== 1 ? 's' : ''}
                  </span>
                </div>
                <p style={{ fontSize: 13, color: '#64748b', margin: '0 0 14px' }}>
                  Guardians listed here have child access. Only guardians explicitly enabled with a priority participate in the cry-alert sequence.
                </p>

                {children.length === 0 ? (
                  <p style={{ fontSize: 13, color: '#94a3b8', fontStyle: 'italic' }}>No children registered yet.</p>
                ) : (
                  <div style={{ display: 'flex', flexDirection: 'column', gap: 16 }}>
                    {children.map((c) => {
                      const list = (guardiansByChild[Number(c.Child_ID)] || []).filter(
                        (g) => !g.IsPrimary && g.MemberRole !== 'CoParent'
                      );
                      return (
                        <div key={c.Child_ID} style={{ border: '1px solid #e2e8f0', borderRadius: 12, padding: 14, background: '#ffffff' }}>
                          <div style={{ display: 'flex', justifyContent: 'space-between', alignItems: 'center', marginBottom: 10 }}>
                            <strong style={{ fontSize: 15, color: '#0f172a' }}>{c.ChildName}</strong>
                            <span className={`${styles.badge} ${styles.badgePrimary}`}>
                              {list.length} Guardian{list.length !== 1 ? 's' : ''}
                            </span>
                          </div>

                          {list.length === 0 ? (
                            <p style={{ fontSize: 13, color: '#94a3b8', fontStyle: 'italic', margin: 0 }}>
                              No Emergency Guardians linked to {c.ChildName}.
                            </p>
                          ) : (
                            <div className={styles.memberList}>
                              {list.map((g) => {
                                const isActiveInAlerts = g.EmergencyPriority !== null && g.EmergencyPriority !== undefined;
                                return (
                                  <div key={g.ParentId} className={styles.memberItem}>
                                    <div className={styles.memberInfo}>
                                      <div style={{ display: 'flex', alignItems: 'center', gap: 8, flexWrap: 'wrap' }}>
                                        <span className={styles.memberName}>{g.FullName}</span>
                                        <span className={`${styles.badge} ${styles.badgeSuccess}`}>Access Active</span>
                                        <span className={`${styles.badge} ${isActiveInAlerts ? styles.badgePrimary : styles.badgeWarning}`}>
                                          {isActiveInAlerts
                                            ? `Active Emergency Contact — Priority ${g.EmergencyPriority}`
                                            : 'Access Only — Not in Cry Alert Sequence'}
                                        </span>
                                        <span className={`${styles.badge} ${g.CanApprovePause ? styles.badgeSuccess : styles.badgeWarning}`}>
                                          {g.CanApprovePause ? 'CanApprovePause: Yes' : 'CanApprovePause: No'}
                                        </span>
                                      </div>
                                      <span className={styles.memberMeta}>
                                        Relationship: <strong>{g.Relation}</strong> • Timeout: {g.EmergencyTimeoutSeconds || 30}s
                                      </span>
                                    </div>

                                    {isPrimaryParent && (
                                      <div className={styles.memberActions}>
                                        {isActiveInAlerts ? (
                                          <button
                                            type="button"
                                            className={styles.btnSecondary}
                                            onClick={() => handleRemoveFromAlertSequence(g, c.Child_ID)}
                                          >
                                            Disable Cry Alerts
                                          </button>
                                        ) : (
                                          <button
                                            type="button"
                                            className={styles.btnSuccess}
                                            onClick={() => handleAddToAlertSequence(g, c.Child_ID)}
                                          >
                                            Enable Cry Alerts
                                          </button>
                                        )}
                                        <button
                                          type="button"
                                          className={styles.btnSecondary}
                                          onClick={() => openGuardianEscalationModal(g, c.Child_ID)}
                                        >
                                          Priority &amp; Timeout
                                        </button>
                                        <button
                                          type="button"
                                          className={styles.btnSecondary}
                                          onClick={() => handleToggleGuardianPausePermission(g, c.Child_ID)}
                                        >
                                          {g.CanApprovePause ? 'Disable Pause' : 'Allow Pause'}
                                        </button>
                                        <button
                                          type="button"
                                          className={styles.btnDanger}
                                          onClick={() => handleRemoveGuardian(g.ParentId, c.Child_ID)}
                                        >
                                          Revoke Access
                                        </button>
                                      </div>
                                    )}
                                  </div>
                                );
                              })}
                            </div>
                          )}
                        </div>
                      );
                    })}
                  </div>
                )}
              </div>
            )}

            {/* ============================================================= */}
            {/* D. EMERGENCY ALERT SEQUENCE (Authoritative Backend Sequence)  */}
            {/* ============================================================= */}
            {canManageAsParent && (
              <div className={styles.card}>
                <div className={styles.cardHeader}>
                  <h2 className={styles.cardTitle}>
                    <span>🚨</span> Emergency Alert Sequence
                  </h2>
                  {activeChildObj && childSequence && (
                    <span className={`${styles.badge} ${styles.badgePrimary}`}>
                      {childSequence.EmergencyGuardians?.length || 0} Active Guardian{(childSequence.EmergencyGuardians?.length || 0) !== 1 ? 's' : ''}
                    </span>
                  )}
                </div>

                {children.length > 0 && (
                  <div className={styles.formGroup}>
                    <label htmlFor="sequence-child-select" className={styles.formLabel}>
                      Select Child
                    </label>
                    <select
                      id="sequence-child-select"
                      className={styles.formSelect}
                      value={activeChildId !== null ? String(activeChildId) : ''}
                      onChange={(e) => setActiveChildId(e.target.value ? Number(e.target.value) : null)}
                    >
                      <option value="">Select a child...</option>
                      {children.map((c) => (
                        <option key={c.Child_ID} value={String(c.Child_ID)}>
                          {c.ChildName}
                        </option>
                      ))}
                    </select>
                  </div>
                )}

                {!activeChildId ? (
                  <p style={{ fontSize: 13, color: '#94a3b8', fontStyle: 'italic' }}>
                    Select a child above to view or configure their alert sequence.
                  </p>
                ) : sequenceLoading ? (
                  <p style={{ fontSize: 13, color: '#94a3b8', fontStyle: 'italic' }}>
                    Loading alert sequence...
                  </p>
                ) : childSequence ? (
                  <>
                    <div className={styles.memberList}>
                      {(childSequence.Steps || []).map((step) => {
                        const isParent = step.Tier === 'Parent';
                        const isFallback = step.Tier === 'NurseryFallback';
                        const guardianIndex = !isParent && !isFallback
                          ? (childSequence.EmergencyGuardians || []).findIndex(
                              (g) => Number(g.ParentId) === Number(step.ParentId)
                            )
                          : -1;
                        const guardianObj = guardianIndex >= 0
                          ? childSequence.EmergencyGuardians[guardianIndex]
                          : null;

                        return (
                          <div
                            key={`${step.Tier}-${step.StepNumber}-${step.ParentId || 'sys'}`}
                            className={styles.memberItem}
                            style={
                              isParent
                                ? { background: '#f0fdf4', borderColor: '#bbf7d0' }
                                : isFallback
                                ? { background: '#f8fafc', borderColor: '#cbd5e1' }
                                : undefined
                            }
                          >
                            <div className={styles.memberInfo}>
                              <div style={{ display: 'flex', alignItems: 'center', gap: 8, flexWrap: 'wrap' }}>
                                <span className={styles.stepNumber}>{step.StepNumber}</span>
                                <span className={styles.memberName}>{step.FullName}</span>
                                <span
                                  className={`${styles.badge} ${
                                    isParent
                                      ? styles.badgeSuccess
                                      : isFallback
                                      ? styles.badgePrimary
                                      : styles.roleGuardian
                                  }`}
                                >
                                  {step.StatusLabel}
                                </span>
                                {!isFallback && (
                                  <span
                                    className={`${styles.badge} ${
                                      step.CanApprovePause ? styles.badgeSuccess : styles.badgeWarning
                                    }`}
                                  >
                                    {step.CanApprovePause ? 'Can Pause / Ack' : 'Notify Only'}
                                  </span>
                                )}
                              </div>
                              <span className={styles.memberMeta}>
                                {isFallback
                                  ? 'Activates only after every configured parent and guardian times out.'
                                  : `Relationship: ${step.Relation || step.MemberRole} • Timeout: ${step.TimeoutSeconds}s`}
                              </span>
                            </div>

                            {isPrimaryParent && guardianObj && (
                              <div className={styles.memberActions}>
                                <button
                                  type="button"
                                  className={styles.btnSecondary}
                                  disabled={guardianIndex <= 0}
                                  onClick={() => handleMoveGuardianInSequence(guardianIndex, -1)}
                                  title="Move up"
                                >
                                  ↑
                                </button>
                                <button
                                  type="button"
                                  className={styles.btnSecondary}
                                  disabled={guardianIndex >= (childSequence.EmergencyGuardians?.length || 0) - 1}
                                  onClick={() => handleMoveGuardianInSequence(guardianIndex, 1)}
                                  title="Move down"
                                >
                                  ↓
                                </button>
                                <button
                                  type="button"
                                  className={styles.btnSecondary}
                                  onClick={() => openGuardianEscalationModal(guardianObj, activeChildId)}
                                >
                                  Edit
                                </button>
                                <button
                                  type="button"
                                  className={styles.btnDanger}
                                  onClick={() => handleRemoveFromAlertSequence(guardianObj, activeChildId)}
                                >
                                  Remove
                                </button>
                              </div>
                            )}
                          </div>
                        );
                      })}
                    </div>

                    {isOwnerOfActiveChild && (
                  <div style={{ marginTop: 14, display: 'flex', justifyContent: 'space-between', alignItems: 'center', flexWrap: 'wrap', gap: 10 }}>
                    <button
                      type="button"
                      className={styles.btnPrimary}
                      onClick={handleTriggerTestCryAlert}
                      disabled={testAlertBusy}
                    >
                      {testAlertBusy ? 'Running Test...' : '🧪 Test Cry Alert'}
                    </button>
                    <span style={{ fontSize: 12, color: '#64748b' }}>
                      Triggers a real [TEST] escalation using this child&apos;s configured sequence (no booking required).
                    </span>
                  </div>
                )}

                {testAlertState && (
                  <div style={{ marginTop: 14, border: '1px solid #0284c7', borderRadius: 12, padding: 14, background: '#f0f9ff' }}>
                    <div style={{ display: 'flex', justifyContent: 'space-between', alignItems: 'center', flexWrap: 'wrap', gap: 8, marginBottom: 8 }}>
                      <strong style={{ fontSize: 14, color: '#0369a1' }}>
                        🧪 Test Cry Alert Result — {testAlertState.Status} (Stage {testAlertState.CurrentStage})
                      </strong>
                      <span className={`${styles.badge} ${testAlertState.Status === 'Acknowledged' ? styles.badgeSuccess : testAlertState.IsFallbackActive ? styles.badgeDanger : styles.badgePrimary}`}>
                        {testAlertState.CurrentContactName ? `Current: ${testAlertState.CurrentContactName}` : testAlertState.IsFallbackActive ? 'Nursery Fallback Active' : testAlertState.Status}
                      </span>
                    </div>
                    <div style={{ display: 'flex', gap: 8, flexWrap: 'wrap', marginBottom: 10 }}>
                      {testAlertState.Status === 'Escalating' && (
                        <>
                          <button type="button" className={styles.btnSecondary} onClick={handleAdvanceTestCryAlert} disabled={testAlertBusy}>
                            Simulate Timeout → Next Stage
                          </button>
                          <button type="button" className={styles.btnSuccess} onClick={handleAcknowledgeTestCryAlert} disabled={testAlertBusy}>
                            Acknowledge (Stop)
                          </button>
                        </>
                      )}
                      {testAlertState.Status === 'UnacknowledgedFallback' && (
                        <button type="button" className={styles.btnSuccess} onClick={handleAcknowledgeTestCryAlert} disabled={testAlertBusy}>
                          Acknowledge &amp; Stop Fallback
                        </button>
                      )}
                      <button type="button" className={styles.btnSecondary} onClick={() => refreshTestCryAlert(testAlertState.AlertId)} disabled={testAlertBusy}>
                        Refresh Status
                      </button>
                    </div>
                    {testAlertHistory.length > 0 && (
                      <div style={{ fontSize: 12, color: '#334155', display: 'flex', flexDirection: 'column', gap: 4 }}>
                        {testAlertHistory.map((h) => (
                          <div key={h.HistoryId}>
                            Stage {h.Stage}: <strong>{h.TargetUserName}</strong> ({h.TargetUserRelation}) — {h.ActionTaken} at{' '}
                            {new Date(h.ActionAtUtc || h.NotificationSentAtUtc).toLocaleTimeString()}
                          </div>
                        ))}
                      </div>
                    )}
                  </div>
                )}

                {(childSequence.EmergencyGuardians?.length || 0) === 0 && (
                      <div className={styles.limitAlert} style={{ marginTop: 12 }}>
                        No Emergency Guardians are enabled in the cry-alert sequence for {activeChildObj?.ChildName || 'this child'} yet.
                      </div>
                    )}

                    {/* Unassigned guardians shown separately */}
                    {(childSequence.UnassignedGuardians?.length || 0) > 0 && (
                      <div style={{ marginTop: 16 }}>
                        <h3 style={{ fontSize: 13, fontWeight: 700, color: '#475569', margin: '0 0 8px' }}>
                          Unassigned Guardians (Access Only — Not in Cry Alert Sequence)
                        </h3>
                        <div className={styles.memberList}>
                          {childSequence.UnassignedGuardians.map((g) => (
                            <div key={g.ParentId} className={styles.memberItem}>
                              <div className={styles.memberInfo}>
                                <div style={{ display: 'flex', alignItems: 'center', gap: 8, flexWrap: 'wrap' }}>
                                  <span className={styles.memberName}>{g.FullName}</span>
                                  <span className={`${styles.badge} ${styles.badgeWarning}`}>
                                    Access Only — Not in Cry Alert Sequence
                                  </span>
                                </div>
                                <span className={styles.memberMeta}>
                                  Relationship: {g.Relation} • Timeout: {g.EmergencyTimeoutSeconds || 30}s
                                </span>
                              </div>
                              {isPrimaryParent && (
                                <div className={styles.memberActions}>
                                  <button
                                    type="button"
                                    className={styles.btnSuccess}
                                    onClick={() => handleAddToAlertSequence(g, activeChildId)}
                                  >
                                    Add to Alert Sequence
                                  </button>
                                </div>
                              )}
                            </div>
                          ))}
                        </div>
                      </div>
                    )}
                  </>
                ) : null}
              </div>
            )}

            {/* ============================================================= */}
            {/* E. SOOTHING MEDIA (Upload, Record Video/Audio, Preview, Play) */}
            {/* ============================================================= */}
            {canManageAsParent && (
              <div className={styles.card}>
                <div className={styles.cardHeader}>
                  <h2 className={styles.cardTitle}>
                    <span>🧸</span> Personal Baby Comfort Media
                  </h2>
                  <span className={`${styles.badge} ${soothingMedia ? styles.badgeSuccess : styles.badgeWarning}`}>
                    {soothingMedia ? 'Saved' : 'No Media Saved'}
                  </span>
                </div>

                <p style={{ fontSize: 13, color: '#64748b', margin: '0 0 12px' }}>
                  {activeChildObj
                    ? `Manage fallback comfort video or voice recording for ${activeChildObj.ChildName}. Plays only if every configured parent and guardian times out.`
                    : 'Select a child in the Alert Sequence section above to manage their comfort media.'}
                </p>

                {mediaError && <div role="alert" className={styles.inlineError}>{mediaError}</div>}

                <div className={styles.videoSection}>
                  {!activeChildId ? (
                    <div className={styles.limitAlert}>Select a child above to view or manage comfort media.</div>
                  ) : mediaLoading ? (
                    <p style={{ fontSize: 13, color: '#64748b' }}>Loading saved comfort media...</p>
                  ) : soothingMedia && savedMediaBlobUrl ? (
                    <div>
                      {isSavedAudio ? (
                        <audio controls src={savedMediaBlobUrl} style={{ width: '100%' }} />
                      ) : (
                        <video controls playsInline className={styles.videoPlayer} src={savedMediaBlobUrl} />
                      )}
                      <div style={{ display: 'flex', justifyContent: 'space-between', alignItems: 'center', marginTop: 8, flexWrap: 'wrap', gap: 8 }}>
                        <span style={{ fontSize: 12, color: '#475569' }}>
                          ✓ Saved: <strong>{soothingMedia.FileName}</strong> ({soothingMedia.ContentType}, {formatFileSize(soothingMedia.FileSize)})
                        </span>
                        {isOwnerOfActiveChild && (
                          <button type="button" className={styles.btnDanger} onClick={handleDeleteSoothingMedia}>
                            Delete Saved Media
                          </button>
                        )}
                      </div>
                    </div>
                  ) : (
                    <div style={{ textAlign: 'center', padding: 16, background: '#f8fafc', borderRadius: 12, border: '1px dashed #cbd5e1' }}>
                      <p style={{ fontSize: 13, color: '#64748b', margin: 0 }}>
                        No comfort video or voice recording saved for {activeChildObj?.ChildName || 'this child'}.
                      </p>
                    </div>
                  )}

                  {/* Unsaved Recording / File Preview Before Saving */}
                  {pendingMedia && (
                    <div style={{ border: '1px solid #0284c7', borderRadius: 12, padding: 14, background: '#f0f9ff' }}>
                      <div style={{ fontSize: 13, fontWeight: 700, color: '#0369a1', marginBottom: 8 }}>
                        Preview Unsaved {pendingMedia.kind === 'audio' ? 'Voice Recording' : 'Video'} ({pendingMedia.fileName}, {formatFileSize(pendingMedia.blob.size)})
                      </div>
                      {pendingMedia.kind === 'audio' ? (
                        <audio controls src={pendingMedia.url} style={{ width: '100%' }} />
                      ) : (
                        <video controls playsInline className={styles.videoPlayer} src={pendingMedia.url} />
                      )}
                      <div style={{ display: 'flex', gap: 10, marginTop: 10, flexWrap: 'wrap' }}>
                        <button
                          type="button"
                          className={styles.btnPrimary}
                          onClick={handleSavePendingMedia}
                          disabled={mediaSaving}
                        >
                          {mediaSaving ? 'Saving & Verifying...' : soothingMedia ? 'Save & Replace Media' : 'Save Media'}
                        </button>
                        <button
                          type="button"
                          className={styles.btnSecondary}
                          onClick={discardPendingMedia}
                          disabled={mediaSaving}
                        >
                          Cancel &amp; Discard
                        </button>
                      </div>
                    </div>
                  )}

                  {isOwnerOfActiveChild && activeChildId && (
                    <div className={styles.mediaControls}>
                      <input
                        type="file"
                        ref={fileInputRef}
                        accept="video/mp4,video/webm,video/ogg,video/quicktime,audio/mp3,audio/wav,audio/mpeg,audio/ogg,audio/mp4,audio/webm"
                        style={{ display: 'none' }}
                        onChange={handleFileSelect}
                      />

                      {!recordingMode ? (
                        <>
                          <button
                            type="button"
                            className={styles.btnPrimary}
                            onClick={() => fileInputRef.current?.click()}
                            disabled={mediaLoading || mediaSaving}
                          >
                            📤 {soothingMedia ? 'Upload Replacement File' : 'Upload Video or Audio'}
                          </button>
                          <button
                            type="button"
                            className={styles.btnSecondary}
                            onClick={() => startRecording('video')}
                            disabled={mediaLoading || mediaSaving}
                          >
                            🎥 Record Video
                          </button>
                          <button
                            type="button"
                            className={styles.btnSecondary}
                            onClick={() => startRecording('audio')}
                            disabled={mediaLoading || mediaSaving}
                          >
                            🎙️ Record Voice
                          </button>
                        </>
                      ) : (
                        <div style={{ width: '100%' }}>
                          <div className={styles.recordingStatus}>
                            <span className={styles.recordingDot} />
                            {recordingMode === 'audio' ? 'Recording Voice...' : 'Recording Video & Voice...'}
                          </div>
                          {recordingMode === 'video' && (
                            <video ref={videoPreviewRef} autoPlay muted playsInline className={styles.videoPlayer} />
                          )}
                          <div style={{ display: 'flex', gap: 10, marginTop: 10 }}>
                            <button type="button" className={styles.btnPrimary} style={{ flex: 1 }} onClick={stopRecording}>
                              ⏹️ Stop &amp; Preview
                            </button>
                            <button type="button" className={styles.btnSecondary} onClick={cancelRecording}>
                              Cancel
                            </button>
                          </div>
                        </div>
                      )}
                    </div>
                  )}
                </div>
              </div>
            )}
          </>
        )}
      </div>

      {/* UNIFIED INVITATION CONFIRMATION MODAL */}
      {previewModalOpen && previewData && (
        <div
          style={{
            position: 'fixed',
            inset: 0,
            background: 'rgba(0,0,0,0.6)',
            display: 'flex',
            alignItems: 'center',
            justifyContent: 'center',
            zIndex: 110,
            padding: 16,
          }}
        >
          <div style={{ background: '#fff', borderRadius: 16, padding: 24, width: '100%', maxWidth: 440, maxHeight: '90vh', overflowY: 'auto' }}>
            <div style={{ display: 'flex', justifyContent: 'space-between', alignItems: 'center', marginBottom: 8 }}>
              <h3 style={{ margin: 0, fontSize: 17, fontWeight: 700, color: '#0f172a' }}>
                Confirm Joining Family
              </h3>
              <span className={`${styles.badge} ${previewData.accessType === 'CoParent' ? styles.roleCoParent : styles.roleGuardian}`}>
                {previewData.accessType === 'CoParent' ? 'Co-Parent' : 'Emergency Guardian'}
              </span>
            </div>

            {previewData.accessType === 'CoParent' ? (
              <>
                <p style={{ fontSize: 13, color: '#475569', marginBottom: 14 }}>
                  You are joining <strong>{previewData.InitiatorName}</strong> as a <strong>Co-Parent</strong>.
                </p>
                <div style={{ background: '#f1f5f9', padding: 12, borderRadius: 10, marginBottom: 14 }}>
                  <span style={{ fontSize: 12, fontWeight: 700, color: '#334155', textTransform: 'uppercase' }}>
                    Children Covered ({previewData.SharedChildren?.length || 0})
                  </span>
                  <ul style={{ margin: '6px 0 0 0', paddingLeft: 18, fontSize: 13, color: '#1e293b' }}>
                    {previewData.SharedChildren?.map((k) => (
                      <li key={k.ChildId}><strong>{k.ChildName}</strong></li>
                    ))}
                  </ul>
                </div>

                {previewData.ExistingGuardianUpgrades?.length > 0 && (
                  <div style={{ background: '#eff6ff', border: '1px solid #bfdbfe', padding: 12, borderRadius: 10, marginBottom: 14 }}>
                    <span style={{ fontSize: 12, fontWeight: 700, color: '#1e40af' }}>ℹ️ Guardian Role Upgrade Notice</span>
                    <ul style={{ margin: '4px 0 0', paddingLeft: 18, fontSize: 12, color: '#1e3a8a' }}>
                      {previewData.ExistingGuardianUpgrades.map((u) => (
                        <li key={u.ChildId}>Child #{u.ChildId}: {u.CurrentRelation} → {u.WillUpgradeTo}</li>
                      ))}
                    </ul>
                  </div>
                )}

                {previewData.RequiresSoloFamilyRetirement && (
                  <div style={{ background: '#fef3c7', border: '1px solid #fde68a', padding: 12, borderRadius: 10, marginBottom: 14 }}>
                    <span style={{ fontSize: 12, fontWeight: 700, color: '#92400e' }}>⚠️ Solo Family Retirement Notice</span>
                    <p style={{ fontSize: 12, color: '#78350f', margin: '4px 0 0' }}>
                      Your eligible solo family account will be retired so you can join this shared co-parent household.
                    </p>
                  </div>
                )}

                <div style={{ display: 'flex', flexDirection: 'column', gap: 10, margin: '16px 0' }}>
                  <label style={{ fontSize: 12, color: '#1e293b', display: 'flex', alignItems: 'flex-start', gap: 8 }}>
                    <input type="checkbox" checked={consentChildren} onChange={(e) => setConsentChildren(e.target.checked)} style={{ marginTop: 2 }} />
                    <span>I confirm joining as Co-Parent for the listed child(ren).</span>
                  </label>
                  {previewData.ExistingGuardianUpgrades?.length > 0 && (
                    <label style={{ fontSize: 12, color: '#1e293b', display: 'flex', alignItems: 'flex-start', gap: 8 }}>
                      <input type="checkbox" checked={consentUpgrades} onChange={(e) => setConsentUpgrades(e.target.checked)} style={{ marginTop: 2 }} />
                      <span>I confirm upgrading existing guardian relationships to Co-Parent.</span>
                    </label>
                  )}
                  {previewData.RequiresSoloFamilyRetirement && (
                    <label style={{ fontSize: 12, color: '#1e293b', display: 'flex', alignItems: 'flex-start', gap: 8 }}>
                      <input type="checkbox" checked={consentRetireSolo} onChange={(e) => setConsentRetireSolo(e.target.checked)} style={{ marginTop: 2 }} />
                      <span>I understand and confirm retiring my solo family account.</span>
                    </label>
                  )}
                </div>
              </>
            ) : (
              <>
                <div style={{ background: '#f8fafc', border: '1px solid #e2e8f0', padding: 14, borderRadius: 10, marginBottom: 14 }}>
                  <div style={{ fontSize: 13, marginBottom: 6 }}>
                    <strong>Child{(previewData.Children?.length || 0) > 1 ? `ren (${previewData.Children.length})` : ''}:</strong>{' '}
                    {Array.isArray(previewData.Children) && previewData.Children.length > 0
                      ? previewData.Children.map((c) => c.ChildName).join(', ')
                      : previewData.ChildName}
                  </div>
                  <div style={{ fontSize: 13, marginBottom: 6 }}>
                    <strong>Relationship:</strong> {previewData.Relation}
                  </div>
                  <div style={{ fontSize: 13 }}>
                    <strong>Access Type:</strong> Emergency Guardian (Access Only until enabled for cry alerts)
                  </div>
                </div>
                <label style={{ fontSize: 12, color: '#1e293b', display: 'flex', alignItems: 'flex-start', gap: 8, margin: '12px 0 16px' }}>
                  <input type="checkbox" checked={consentChildren} onChange={(e) => setConsentChildren(e.target.checked)} style={{ marginTop: 2 }} />
                  <span>
                    I confirm joining as <strong>{previewData.Relation}</strong> (Emergency Guardian).
                  </span>
                </label>
              </>
            )}

            <div style={{ display: 'flex', gap: 10, marginTop: 20 }}>
              <button type="button" className={styles.btnSecondary} style={{ flex: 1 }} onClick={() => setPreviewModalOpen(false)} disabled={accepting}>
                Cancel
              </button>
              <button type="button" className={styles.btnPrimary} style={{ flex: 1.5 }} onClick={handleAcceptJoinCode} disabled={accepting}>
                {accepting ? 'Joining...' : 'Confirm & Join'}
              </button>
            </div>
          </div>
        </div>
      )}

      {/* PER-CHILD GUARDIAN PRIORITY & TIMEOUT MODAL (Unlimited positive integer priorities) */}
      {guardianEscModalOpen && targetGuardian && (
        <div
          style={{
            position: 'fixed',
            inset: 0,
            background: 'rgba(0,0,0,0.5)',
            display: 'flex',
            alignItems: 'center',
            justifyContent: 'center',
            zIndex: 105,
            padding: 16,
          }}
        >
          <div style={{ background: '#fff', borderRadius: 16, padding: 24, width: '100%', maxWidth: 380 }}>
            <h3 style={{ margin: '0 0 10px', fontSize: 16, fontWeight: 700 }}>
              Guardian Cry Alert Settings
            </h3>
            <p style={{ fontSize: 13, color: '#64748b', marginBottom: 14 }}>
              Configure priority and individual response timeout for{' '}
              <strong>{targetGuardian.FullName}</strong> ({targetGuardian.Relation}):
            </p>

            <div className={styles.formGroup}>
              <label htmlFor="guardian-priority-input" className={styles.formLabel}>
                Alert Priority (1, 2, 3, ... or leave blank for Access Only)
              </label>
              <input
                id="guardian-priority-input"
                type="number"
                min={1}
                step={1}
                placeholder="Blank = Access Only (Not in Cry Alert Sequence)"
                className={styles.formInput}
                value={guardianPriorityInput}
                onChange={(e) => setGuardianPriorityInput(e.target.value)}
                disabled={savingGuardianEsc}
              />
            </div>

            <div className={styles.formGroup}>
              <label htmlFor="guardian-timeout-input" className={styles.formLabel}>
                Individual Response Timeout (15–180 seconds)
              </label>
              <input
                id="guardian-timeout-input"
                type="number"
                min={15}
                max={180}
                className={styles.formInput}
                value={guardianTimeoutInput}
                onChange={(e) => setGuardianTimeoutInput(e.target.value)}
                disabled={savingGuardianEsc}
              />
            </div>

            <div style={{ display: 'flex', gap: 10, marginTop: 20 }}>
              <button
                type="button"
                className={styles.btnSecondary}
                style={{ flex: 1 }}
                onClick={() => setGuardianEscModalOpen(false)}
                disabled={savingGuardianEsc}
              >
                Cancel
              </button>
              <button
                type="button"
                className={styles.btnPrimary}
                style={{ flex: 1 }}
                onClick={handleSaveGuardianEscalation}
                disabled={savingGuardianEsc}
              >
                {savingGuardianEsc ? 'Saving...' : 'Save Settings'}
              </button>
            </div>
          </div>
        </div>
      )}

      <div style={{ padding: '0 16px 16px' }}>
        <AlertOptOutCard />
      </div>

      <ParentBottomNav />
    </div>
  );
}
