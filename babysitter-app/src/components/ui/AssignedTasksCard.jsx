import { resolveAssignedTasks } from '../../utils/assignedTasks';
import styles from '../../features/parent/live-session.module.css';

/**
 * Phase 10.0 + Phase 2A — read-only "Assigned Tasks" card shown on active-job
 * and invitation review screens of BOTH roles. Supports:
 * - Version 2: per-child grouped task allocations (taskAllocationVersion === 2)
 * - Version 1 / Legacy: flat booking-level task list
 * - Version 0 / None: calm empty state
 */
export default function AssignedTasksCard({
  taskAllocationVersion = 0,
  children = [],
  childTasks = [],
  assignedTasks = [],
}) {
  const version = Number(taskAllocationVersion) || 0;

  if (version === 2) {
    const childMap = new Map();
    if (Array.isArray(children)) {
      children.forEach((c) => {
        const id = c.Child_ID ?? c.child_ID ?? c.id;
        if (id) childMap.set(id, c);
      });
    }

    const displayEntries = [];
    if (Array.isArray(childTasks) && childTasks.length > 0) {
      childTasks.forEach((ct) => {
        const cid = ct.ChildId ?? ct.childId;
        const meta = childMap.get(cid) || {};
        displayEntries.push({
          childId: cid,
          name: meta.ChildName ?? meta.childName ?? `Child #${cid}`,
          age: meta.ChildAge ?? meta.childAge,
          tasks: resolveAssignedTasks(ct.Tasks ?? ct.tasks ?? []),
        });
      });
    } else if (Array.isArray(children)) {
      children.forEach((c) => {
        displayEntries.push({
          childId: c.Child_ID ?? c.child_ID ?? c.id,
          name: c.ChildName ?? c.childName ?? 'Child',
          age: c.ChildAge ?? c.childAge,
          tasks: resolveAssignedTasks(c.AssignedTasks ?? c.assignedTasks ?? []),
        });
      });
    }

    const allZeroTasks = displayEntries.every((e) => e.tasks.length === 0);

    return (
      <div className={styles.assignedTasksCard}>
        <div className={styles.assignedTasksHeader}>
          <span className={styles.assignedTasksLabel}>Assigned Tasks</span>
          <span className={styles.assignedTasksHint}>Tasks organized per child</span>
        </div>

        {allZeroTasks ? (
          <p className={styles.assignedTasksEmpty}>
            No specific tasks requested for this session.
          </p>
        ) : (
          <div className={styles.childTaskListWrapper}>
            {displayEntries.map((entry) => (
              <div key={entry.childId} className={styles.childTaskGroup}>
                <div className={styles.childGroupHeader}>
                  <span className={styles.childEmoji} aria-hidden="true">🧸</span>
                  <span className={styles.childGroupName}>{entry.name}</span>
                  {entry.age != null && (
                    <span className={styles.childGroupAge}>({entry.age} yrs)</span>
                  )}
                </div>
                {entry.tasks.length === 0 ? (
                  <p className={styles.childTaskQuiet}>No tasks requested for this child.</p>
                ) : (
                  <ul className={styles.assignedTasksList}>
                    {entry.tasks.map((task) => (
                      <li key={task.id} className={styles.assignedTaskRow}>
                        <span className={styles.assignedTaskCheck} aria-hidden="true">
                          <svg
                            width="13"
                            height="13"
                            viewBox="0 0 24 24"
                            fill="none"
                            stroke="currentColor"
                            strokeWidth="3"
                            strokeLinecap="round"
                            strokeLinejoin="round"
                          >
                            <polyline points="20 6 9 17 4 12" />
                          </svg>
                        </span>
                        <span className={styles.assignedTaskText}>{task.label}</span>
                      </li>
                    ))}
                  </ul>
                )}
              </div>
            ))}
          </div>
        )}
      </div>
    );
  }

  const tasks = resolveAssignedTasks(assignedTasks);

  return (
    <div className={styles.assignedTasksCard}>
      <div className={styles.assignedTasksHeader}>
        <span className={styles.assignedTasksLabel}>Assigned Tasks</span>
        <span className={styles.assignedTasksHint}>Today&apos;s requested care tasks</span>
      </div>

      {tasks.length === 0 ? (
        <p className={styles.assignedTasksEmpty}>
          No specific tasks requested for this session.
        </p>
      ) : (
        <ul className={styles.assignedTasksList}>
          {tasks.map((task) => (
            <li key={task.id} className={styles.assignedTaskRow}>
              <span className={styles.assignedTaskCheck} aria-hidden="true">
                <svg
                  width="13"
                  height="13"
                  viewBox="0 0 24 24"
                  fill="none"
                  stroke="currentColor"
                  strokeWidth="3"
                  strokeLinecap="round"
                  strokeLinejoin="round"
                >
                  <polyline points="20 6 9 17 4 12" />
                </svg>
              </span>
              <span className={styles.assignedTaskText}>{task.label}</span>
            </li>
          ))}
        </ul>
      )}
    </div>
  );
}
