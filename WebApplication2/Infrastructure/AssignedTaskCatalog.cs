using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using WebApplication2.DTOs;

namespace WebApplication2.Infrastructure
{
    /// <summary>
    /// Phase 10.0 + Phase 2A — the single authoritative catalogue of bookable care tasks
    /// ("Today's Required Tasks"). The browser is never trusted: every incoming
    /// list is validated against these stable identifiers before anything is
    /// persisted, duplicates are removed, and null/empty input is handled safely.
    ///
    /// The identifiers MUST stay in sync with the frontend display catalogue
    /// (babysitter-app/src/utils/assignedTasks.js). Labels live only on the
    /// frontend; the server stores and returns identifiers.
    /// </summary>
    public static class AssignedTaskCatalog
    {
        /// <summary>
        /// Canonical, ordered list of allowed task identifiers.
        /// </summary>
        public static readonly IReadOnlyList<string> AllowedIds = new[]
        {
            "bottle-feeding",
            "diaper-change",
            "stroller-walk",
            "put-to-sleep",
            "playtime",
            "prepare-meals"
        };

        public class StoredChildTaskEntry
        {
            [JsonProperty("childId")]
            public int ChildId { get; set; }

            [JsonProperty("tasks")]
            public List<string> Tasks { get; set; } = new List<string>();
        }

        public class StoredJobTasksPayload
        {
            [JsonProperty("version")]
            public int Version { get; set; } = 2;

            [JsonProperty("childTasks")]
            public List<StoredChildTaskEntry> ChildTasks { get; set; } = new List<StoredChildTaskEntry>();
        }

        public class DeserializedTaskResult
        {
            /// <summary>
            /// 0 = None (empty/null/canonical zero), 1 = Legacy Flat Array, 2 = Version 2 Child Tasks
            /// </summary>
            public int TaskAllocationVersion { get; set; }
            public List<ChildTaskAssignmentDto> ChildTasks { get; set; } = new List<ChildTaskAssignmentDto>();
            public List<string> AllTasksFlat { get; set; } = new List<string>();
        }

        /// <summary>
        /// Validates and normalizes child-specific task allocations (Null-Safe Preconditions).
        /// Treats entry.Tasks == null as empty list. Rejects invalid client submissions with ArgumentException.
        /// </summary>
        public static List<ChildTaskAssignmentDto> NormalizeChildTasks(
            IEnumerable<ChildTaskAssignmentDto> requested,
            ICollection<int> validBookingChildIds)
        {
            if (validBookingChildIds == null)
                throw new ArgumentNullException(nameof(validBookingChildIds));

            var result = new List<ChildTaskAssignmentDto>();
            if (requested == null)
                return result;

            var seenChildIds = new HashSet<int>();

            foreach (var entry in requested)
            {
                if (entry == null)
                    throw new ArgumentException("Child task assignment entry cannot be null.");

                if (entry.ChildId <= 0)
                    throw new ArgumentException("Child task assignment entry must specify a positive child ID.");

                if (!validBookingChildIds.Contains(entry.ChildId))
                    throw new ArgumentException($"Child ID {entry.ChildId} does not belong to this booking.");

                if (!seenChildIds.Add(entry.ChildId))
                    throw new ArgumentException($"Duplicate task assignment for child ID {entry.ChildId}.");

                var tasksList = entry.Tasks ?? new List<string>();
                var normalizedTasks = Normalize(tasksList);

                result.Add(new ChildTaskAssignmentDto
                {
                    ChildId = entry.ChildId,
                    Tasks = normalizedTasks
                });
            }

            // Ensure all booked children have an entry in the returned allocation (defaulting to empty)
            foreach (var childId in validBookingChildIds)
            {
                if (seenChildIds.Add(childId))
                {
                    result.Add(new ChildTaskAssignmentDto
                    {
                        ChildId = childId,
                        Tasks = new List<string>()
                    });
                }
            }

            return result;
        }

        /// <summary>
        /// Self-validating serializer: verifies ALL V2 invariants before producing JSON.
        /// Rejects null entries, invalid child IDs, unknown task IDs, or duplicate task IDs.
        /// Returns NULL if all children have zero tasks (Zero-Task Canonical Storage Invariant).
        /// </summary>
        public static string Serialize(IEnumerable<ChildTaskAssignmentDto> childTasks)
        {
            if (childTasks == null)
                return null;

            var list = childTasks.ToList();
            if (list.Count == 0)
                return null;

            var seenChildIds = new HashSet<int>();

            foreach (var ct in list)
            {
                if (ct == null)
                    throw new ArgumentException("Child task assignment collection cannot contain null elements.");

                if (ct.ChildId <= 0)
                    throw new ArgumentException($"Child task assignment entry specifies invalid child ID {ct.ChildId}.");

                if (!seenChildIds.Add(ct.ChildId))
                    throw new ArgumentException($"Duplicate task assignment for child ID {ct.ChildId}.");

                if (ct.Tasks == null)
                    throw new ArgumentException($"Task list for child ID {ct.ChildId} cannot be null.");

                var seenTasks = new HashSet<string>();
                foreach (var rawTask in ct.Tasks)
                {
                    if (string.IsNullOrWhiteSpace(rawTask))
                        throw new ArgumentException($"Task list for child ID {ct.ChildId} contains a null or empty task identifier.");

                    string id = rawTask.Trim().ToLowerInvariant();
                    if (!AllowedIds.Contains(id))
                        throw new ArgumentException($"Unknown task identifier '{rawTask}' for child ID {ct.ChildId}. Valid tasks are: {string.Join(", ", AllowedIds)}.");

                    if (!seenTasks.Add(id))
                        throw new ArgumentException($"Duplicate task identifier '{id}' for child ID {ct.ChildId}.");
                }
            }

            if (list.All(ct => ct.Tasks.Count == 0))
                return null;

            var payload = new StoredJobTasksPayload
            {
                Version = 2,
                ChildTasks = list.Select(ct => new StoredChildTaskEntry
                {
                    ChildId = ct.ChildId,
                    Tasks = ct.Tasks.Select(t => t.Trim().ToLowerInvariant()).ToList()
                }).ToList()
            };

            return JsonConvert.SerializeObject(payload);
        }

        /// <summary>
        /// Serializes a legacy flat task list into a JSON array string.
        /// Returns NULL if empty.
        /// </summary>
        public static string SerializeLegacy(IEnumerable<string> tasks)
        {
            var normalized = Normalize(tasks);
            if (normalized.Count == 0)
                return null;

            return JsonConvert.SerializeObject(normalized);
        }

        /// <summary>
        /// Atomically deserializes stored task data with strict validation, zero-task canonicalization,
        /// and atomic error rejection.
        /// On ANY error in V2 data, discards the entire payload and returns version 0 (never partial).
        /// </summary>
        public static DeserializedTaskResult DeserializeSmart(string storedValue)
        {
            var result = new DeserializedTaskResult { TaskAllocationVersion = 0 };
            if (string.IsNullOrWhiteSpace(storedValue))
                return result;

            var trimmed = storedValue.Trim();

            try
            {
                if (trimmed.StartsWith("{"))
                {
                    JObject jObj;
                    try
                    {
                        jObj = JObject.Parse(trimmed);
                    }
                    catch (Exception ex)
                    {
                        Trace.TraceWarning("AssignedTaskCatalog: Failed to parse V2 JSON root object. " + ex.Message);
                        return result;
                    }

                    var versionToken = jObj["version"];
                    if (versionToken == null || versionToken.Type != JTokenType.Integer || (int)versionToken != 2)
                    {
                        Trace.TraceWarning("AssignedTaskCatalog: Unsupported or missing version token. Falling back to Version 0.");
                        return result;
                    }

                    var childTasksToken = jObj["childTasks"] as JArray;
                    if (childTasksToken == null)
                    {
                        Trace.TraceWarning("AssignedTaskCatalog: Missing or non-array childTasks token in V2 payload.");
                        return result;
                    }

                    var validatedChildTasks = new List<ChildTaskAssignmentDto>();
                    var seenChildIds = new HashSet<int>();

                    foreach (var token in childTasksToken)
                    {
                        var item = token as JObject;
                        if (item == null)
                        {
                            Trace.TraceWarning("AssignedTaskCatalog: V2 childTasks contains non-object element. Discarding payload.");
                            return result;
                        }

                        var childIdToken = item["childId"];
                        if (childIdToken == null || childIdToken.Type != JTokenType.Integer)
                        {
                            Trace.TraceWarning("AssignedTaskCatalog: V2 entry missing valid integer childId. Discarding payload.");
                            return result;
                        }

                        int childId = (int)childIdToken;
                        if (childId <= 0)
                        {
                            Trace.TraceWarning("AssignedTaskCatalog: V2 entry has non-positive childId. Discarding payload.");
                            return result;
                        }

                        if (!seenChildIds.Add(childId))
                        {
                            Trace.TraceWarning($"AssignedTaskCatalog: Duplicate childId {childId} in stored V2 payload. Discarding payload.");
                            return result;
                        }

                        var tasksToken = item["tasks"] as JArray;
                        if (tasksToken == null)
                        {
                            Trace.TraceWarning("AssignedTaskCatalog: V2 entry missing valid array tasks token. Discarding payload.");
                            return result;
                        }

                        var cleanTasks = new List<string>();
                        var seenTasks = new HashSet<string>();

                        foreach (var tToken in tasksToken)
                        {
                            if (tToken == null || tToken.Type != JTokenType.String)
                            {
                                Trace.TraceWarning("AssignedTaskCatalog: V2 tasks array contains non-string element. Discarding payload.");
                                return result;
                            }

                            string rawTaskId = (string)tToken;
                            if (string.IsNullOrWhiteSpace(rawTaskId))
                            {
                                Trace.TraceWarning("AssignedTaskCatalog: V2 tasks array contains null, empty, or whitespace task identifier. Discarding payload.");
                                return result;
                            }

                            string cleanId = rawTaskId.Trim().ToLowerInvariant();
                            if (!AllowedIds.Contains(cleanId))
                            {
                                Trace.TraceWarning($"AssignedTaskCatalog: V2 tasks contains unknown identifier '{rawTaskId}'. Discarding payload.");
                                return result;
                            }

                            if (!seenTasks.Add(cleanId))
                            {
                                Trace.TraceWarning($"AssignedTaskCatalog: V2 tasks contains duplicate identifier '{cleanId}'. Discarding payload.");
                                return result;
                            }

                            cleanTasks.Add(cleanId);
                        }

                        validatedChildTasks.Add(new ChildTaskAssignmentDto
                        {
                            ChildId = childId,
                            Tasks = cleanTasks
                        });
                    }

                    int totalTasksCount = validatedChildTasks.Sum(ct => ct.Tasks.Count);
                    if (totalTasksCount == 0)
                    {
                        return new DeserializedTaskResult
                        {
                            TaskAllocationVersion = 0,
                            ChildTasks = new List<ChildTaskAssignmentDto>(),
                            AllTasksFlat = new List<string>()
                        };
                    }

                    result.TaskAllocationVersion = 2;
                    result.ChildTasks = validatedChildTasks;
                    result.AllTasksFlat = validatedChildTasks
                        .SelectMany(ct => ct.Tasks)
                        .Distinct()
                        .ToList();
                }
                else if (trimmed.StartsWith("["))
                {
                    List<string> legacy;
                    try
                    {
                        legacy = JsonConvert.DeserializeObject<List<string>>(trimmed);
                    }
                    catch (Exception ex)
                    {
                        Trace.TraceWarning("AssignedTaskCatalog: Failed to deserialize legacy flat array. " + ex.Message);
                        return result;
                    }

                    if (legacy != null)
                    {
                        var clean = legacy
                            .Where(t => !string.IsNullOrWhiteSpace(t) && AllowedIds.Contains(t.Trim().ToLowerInvariant()))
                            .Select(t => t.Trim().ToLowerInvariant())
                            .Distinct()
                            .ToList();

                        result.TaskAllocationVersion = clean.Count > 0 ? 1 : 0;
                        result.AllTasksFlat = clean;
                    }
                }
            }
            catch (Exception ex)
            {
                Trace.TraceWarning("AssignedTaskCatalog: Unexpected error during deserialization. " + ex.Message);
                return new DeserializedTaskResult { TaskAllocationVersion = 0 };
            }

            return result;
        }

        /// <summary>
        /// Validates and normalizes an incoming task list.
        /// - null / empty input  -> empty list (zero tasks is a valid booking)
        /// - null or blank entries are skipped safely
        /// - surrounding whitespace and casing are normalized
        /// - duplicates are removed (first occurrence wins, order preserved)
        /// - UNKNOWN identifiers are rejected with ArgumentException so a
        ///   forged payload can never persist an arbitrary task name
        /// </summary>
        public static List<string> Normalize(IEnumerable<string> requested)
        {
            var normalized = new List<string>();
            if (requested == null)
                return normalized;

            foreach (var raw in requested)
            {
                if (raw == null)
                    continue;

                var id = raw.Trim().ToLowerInvariant();
                if (id.Length == 0)
                    continue;

                if (!AllowedIds.Contains(id))
                    throw new ArgumentException(
                        "Unknown task identifier: '" + raw.Trim() + "'. Valid tasks are: " +
                        string.Join(", ", AllowedIds) + ".");

                if (!normalized.Contains(id))
                    normalized.Add(id);
            }

            return normalized;
        }

        /// <summary>
        /// Deserializes the stored representation back into a flat task list.
        /// NULL (historical jobs), empty, or malformed values all degrade to an
        /// empty list so legacy bookings keep opening normally.
        /// </summary>
        public static List<string> Deserialize(string storedValue)
        {
            return DeserializeSmart(storedValue).AllTasksFlat;
        }
    }
}
