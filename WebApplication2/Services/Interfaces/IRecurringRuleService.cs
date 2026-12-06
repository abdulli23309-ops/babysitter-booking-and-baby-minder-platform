using System.Collections.Generic;
using WebApplication2.DTOs;

namespace WebApplication2.Services.Interfaces
{
    /// <summary>
    /// CRUD over durable recurring weekly availability rules (dbo.SitterRecurringRule).
    ///
    /// Contract:
    ///  - Every method enforces the EnableRecurringRules feature flag FIRST
    ///    (InvalidOperationException with the disabled message when off).
    ///  - Ownership is always scoped to the authenticated sitter id supplied by the
    ///    controller; another sitter's rule is never returned or mutated (IDOR-safe
    ///    queries include Sitter_ID = authenticatedId).
    ///  - Soft delete only (IsDeleted = 1); deleted rules never appear in reads and
    ///    are never silently restored or reactivated.
    /// </summary>
    public interface IRecurringRuleService
    {
        RecurringRuleDto Create(RecurringRuleRequestDto dto, int authenticatedSitterId);
        List<RecurringRuleDto> CreateSchedule(List<RecurringRuleRequestDto> dtos, int authenticatedSitterId);
        List<RecurringRuleDto> GetRules(int authenticatedSitterId);
        RecurringRuleDto GetRule(int ruleId, int authenticatedSitterId);
        RecurringRuleDto Update(int ruleId, RecurringRuleRequestDto dto, int authenticatedSitterId);
        RecurringRuleDto SetActive(int ruleId, bool isActive, int authenticatedSitterId);
        bool Delete(int ruleId, int authenticatedSitterId);
    }
}
