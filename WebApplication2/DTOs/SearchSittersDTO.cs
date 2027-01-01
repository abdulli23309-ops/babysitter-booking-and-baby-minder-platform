using System;
using System.Collections.Generic;
using System.Linq;
using System.Web;

namespace WebApplication2.DTOs
{
    public class SearchSittersDTO
    {
        public string City { get; set; }
        public int MinRating { get; set; }
        public int? MinExperienceYears { get; set; }
        public string StartDate { get; set; }
        public string EndDate { get; set; }
        public string StartTime { get; set; }
        public string EndTime { get; set; }

        public List<string> SelectedDays { get; set; }
        public List<string> SelectedDates { get; set; }
        public List<int> RequestedSlotIds { get; set; }
        public string AvailabilityType { get; set; }
        public bool EnableFallback { get; set; } = false;

        // Geo-matching fields
        public double? Latitude { get; set; }
        public double? Longitude { get; set; }

        // Workstream A: Optional babysitter age & gender eligibility preferences
        public int? MinAge { get; set; }
        public int? MaxAge { get; set; }
        public string PreferredGender { get; set; }

        // Multi-child capacity filter (optional; derived server-side when ChildIds is supplied)
        public int? ChildCount { get; set; }

        // Authenticated parent's selected child IDs (validated for ownership, age, gender, and capacity)
        public List<int> ChildIds { get; set; }
    }
}