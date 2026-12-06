using System;

namespace WebApplication2.Infrastructure
{
    /// <summary>
    /// Thrown by <c>RecurringRuleService</c> when a create or update request would
    /// produce an exact duplicate recurring rule (sitter + weekday + start + end +
    /// effective start + effective end) among the non-deleted rules.
    ///
    /// The service raises this in two situations:
    ///  1. the proactive pre-check found an existing live row
    ///     (<see cref="ConflictingRuleId"/> carries its Rule_ID when known);
    ///  2. the database rejected the statement because the filtered unique index
    ///     <c>UX_SitterRecurringRule_ExactDup</c> fired (SQL Server error 2601 or
    ///     2627) — this is the concurrency backstop that closes the residual
    ///     check-then-insert race.
    ///
    /// The controller maps it to HTTP 409 Conflict, which is the correct status for
    /// "the request is well-formed and authorized, but it conflicts with the current
    /// state of the resource". The message is a fixed, user-safe string: it never
    /// contains SQL, table names or exception details.
    /// </summary>
    public class RecurringRuleConflictException : Exception
    {
        /// <summary>
        /// Rule_ID of the conflicting existing rule when it could be determined;
        /// null when the conflict was reported by the database (a concurrent write).
        /// </summary>
        public int? ConflictingRuleId { get; }

        public RecurringRuleConflictException(string message, int? conflictingRuleId = null)
            : base(message)
        {
            ConflictingRuleId = conflictingRuleId;
        }
    }
}
