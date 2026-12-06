using System;

namespace WebApplication2.DTOs
{
    /// <summary>
    /// Request DTO for creating or updating a recurring weekly availability rule
    /// (dbo.SitterRecurringRule — additive table, intentionally NOT in the frozen
    /// Model1.edmx).
    ///
    /// Weekday uses the project's documented convention: 0 = Sunday .. 6 = Saturday,
    /// matching System.DayOfWeek, SetAvailability.jsx getNext4WeekDates dayMap and
    /// RecurringAvailabilityService.DayOfWeekMap.
    ///
    /// SitterId must equal the authenticated session identity: the controller rejects
    /// any mismatch (403, mirroring POST availability/save) and the service re-checks
    /// it; persistence always uses the authenticated id, never a trusted body value.
    /// </summary>
    public class RecurringRuleRequestDto
    {
        public int SitterId { get; set; }
        public int Weekday { get; set; }

        /// <summary>"HH:mm" or "HH:mm:ss" (TimeSpan.TryParse, same style as search StartTime).</summary>
        public string StartTime { get; set; }

        /// <summary>"HH:mm" or "HH:mm:ss".</summary>
        public string EndTime { get; set; }

        /// <summary>Mandatory effective start date (inclusive).</summary>
        public DateTime? EffectiveStart { get; set; }

        /// <summary>Mandatory effective end date (inclusive). Open-ended rules do not exist.</summary>
        public DateTime? EffectiveEnd { get; set; }

        /// <summary>Optional operating area (max 100 chars, nvarchar(100) column).</summary>
        public string City { get; set; }

        /// <summary>Optional geo; when any of Latitude/Longitude/RadiusKm is supplied, all three are required.</summary>
        public double? Latitude { get; set; }

        public double? Longitude { get; set; }

        public double? RadiusKm { get; set; }

        /// <summary>Optional rule rate (decimal(10,2)); null = fall back per rate-resolution order.</summary>
        public decimal? HourlyRate { get; set; }

        /// <summary>Create: null => true. Update: null => keep current value (never silently reactivates).</summary>
        public bool? IsActive { get; set; }
    }

    /// <summary>
    /// Response/read model for a recurring rule. Property names match the
    /// SELECT aliases used by RecurringRuleService's raw-SQL projections
    /// (EF6 SqlQuery materialization).
    /// </summary>
    public class RecurringRuleDto
    {
        public int RuleId { get; set; }
        public int SitterId { get; set; }
        public int Weekday { get; set; }
        public TimeSpan StartTime { get; set; }
        public TimeSpan EndTime { get; set; }
        public DateTime EffectiveStart { get; set; }
        public DateTime EffectiveEnd { get; set; }
        public string City { get; set; }
        public double? Latitude { get; set; }
        public double? Longitude { get; set; }
        public double? RadiusKm { get; set; }
        public decimal? HourlyRate { get; set; }
        public bool IsActive { get; set; }
        public DateTime CreatedAt { get; set; }
        public DateTime? UpdatedAt { get; set; }
    }
}
