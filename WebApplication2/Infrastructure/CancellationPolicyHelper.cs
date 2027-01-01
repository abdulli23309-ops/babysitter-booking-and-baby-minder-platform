using System;
using System.Collections.Generic;
using System.Data;
using System.Data.SqlClient;
using System.Linq;
using WebApplication2.Models;

namespace WebApplication2.Infrastructure
{
    public class CancellationPolicyQuote
    {
        public int JobId { get; set; }
        public string CancelledByRole { get; set; }
        public decimal BaseAmountPkr { get; set; }
        public decimal CompensationRate { get; set; }
        public decimal CompensationPkr { get; set; }
        public string Timing { get; set; }
        public bool IsEmergencyOrIllness { get; set; }
        public string PolicyNote { get; set; }
    }

    public class CancellationLedgerEntryDto
    {
        public int LedgerId { get; set; }
        public int JobId { get; set; }
        public string CancelledByRole { get; set; }
        public string PayeeRole { get; set; }
        public decimal BaseAmountPkr { get; set; }
        public decimal CompensationRate { get; set; }
        public decimal CompensationPkr { get; set; }
        public string Timing { get; set; }
        public bool IsEmergencyOrIllness { get; set; }
        public string PolicyNote { get; set; }
        public string Status { get; set; }
        public DateTime CreatedAtUtc { get; set; }
    }

    /// <summary>
    /// Configurable cancellation compensation policy engine (CAN-003, CAN-004, CAN-005, ERN-003).
    /// Uses a reversible prototype default rate of 0.70 (70%) until supervisor finalizes
    /// illness/emergency and pre- vs post-start financial exceptions.
    /// Simulated ledger only — zero real payment transfers.
    /// </summary>
    public static class CancellationPolicyHelper
    {
        public const decimal DefaultPrototypeRate = 0.70m;

        public static CancellationPolicyQuote Calculate(
            int jobId,
            string cancelledByRole,
            decimal baseAmountPkr,
            string timing = "BeforeStart",
            bool isEmergencyOrIllness = false,
            decimal? overrideRate = null)
        {
            if (baseAmountPkr < 0)
                throw new ArgumentException("Base amount cannot be negative.");

            string normRole = string.Equals(cancelledByRole, "Sitter", StringComparison.OrdinalIgnoreCase)
                ? "Sitter"
                : string.Equals(cancelledByRole, "Parent", StringComparison.OrdinalIgnoreCase)
                    ? "Parent"
                    : throw new ArgumentException("cancelledByRole must be 'Parent' or 'Sitter'.");

            string normTiming = string.Equals(timing, "AfterStart", StringComparison.OrdinalIgnoreCase)
                ? "AfterStart"
                : "BeforeStart";

            decimal rate = overrideRate ?? DefaultPrototypeRate;
            if (rate < 0 || rate > 1)
                throw new ArgumentException("Compensation rate must be between 0 and 1.");

            string note = isEmergencyOrIllness
                ? "Emergency/illness flagged for supervisor policy review (simulated ledger entry only)."
                : "Configurable prototype 70% compensation rule (simulated ledger entry only).";

            decimal amount = Math.Round(baseAmountPkr * rate, 2, MidpointRounding.AwayFromZero);

            return new CancellationPolicyQuote
            {
                JobId = jobId,
                CancelledByRole = normRole,
                BaseAmountPkr = baseAmountPkr,
                CompensationRate = rate,
                CompensationPkr = amount,
                Timing = normTiming,
                IsEmergencyOrIllness = isEmergencyOrIllness,
                PolicyNote = note
            };
        }

        public static CancellationLedgerEntryDto RecordCompensation(
            BabySitterBooking_and_BabyMinderEntities db,
            CancellationPolicyQuote quote,
            int cancelledByUserId,
            int payeeUserId)
        {
            if (db == null) throw new ArgumentNullException(nameof(db));
            if (quote == null) throw new ArgumentNullException(nameof(quote));

            string payeeRole = quote.CancelledByRole == "Parent" ? "Sitter" : "Parent";

            // Idempotent: prevent duplicate compensation ledger entries per (Job_ID, CancelledByRole)
            var existing = db.Database.SqlQuery<CancellationLedgerEntryDto>(
                @"SELECT Ledger_ID AS LedgerId, Job_ID AS JobId, CancelledByRole, PayeeRole,
                         BaseAmountPkr, CompensationRate, CompensationPkr, Timing,
                         IsEmergencyOrIllness, PolicyNote, Status, CreatedAtUtc
                  FROM dbo.CancellationCompensationLedger
                  WHERE Job_ID = @p0 AND CancelledByRole = @p1 AND IsDeleted = 0",
                new SqlParameter("@p0", quote.JobId),
                new SqlParameter("@p1", quote.CancelledByRole)).FirstOrDefault();

            if (existing != null) return existing;

            int id = db.Database.SqlQuery<int>(
                @"INSERT INTO dbo.CancellationCompensationLedger
                    (Job_ID, CancelledByRole, CancelledByUserId, PayeeRole, PayeeUserId,
                     BaseAmountPkr, CompensationRate, CompensationPkr, Timing, IsEmergencyOrIllness, PolicyNote)
                  VALUES (@p0, @p1, @p2, @p3, @p4, @p5, @p6, @p7, @p8, @p9, @p10);
                  SELECT CAST(SCOPE_IDENTITY() AS INT);",
                new SqlParameter("@p0", quote.JobId),
                new SqlParameter("@p1", quote.CancelledByRole),
                new SqlParameter("@p2", cancelledByUserId),
                new SqlParameter("@p3", payeeRole),
                new SqlParameter("@p4", payeeUserId),
                new SqlParameter("@p5", quote.BaseAmountPkr),
                new SqlParameter("@p6", quote.CompensationRate),
                new SqlParameter("@p7", quote.CompensationPkr),
                new SqlParameter("@p8", quote.Timing),
                new SqlParameter("@p9", quote.IsEmergencyOrIllness),
                new SqlParameter("@p10", (object)quote.PolicyNote ?? DBNull.Value)).First();

            return db.Database.SqlQuery<CancellationLedgerEntryDto>(
                @"SELECT Ledger_ID AS LedgerId, Job_ID AS JobId, CancelledByRole, PayeeRole,
                         BaseAmountPkr, CompensationRate, CompensationPkr, Timing,
                         IsEmergencyOrIllness, PolicyNote, Status, CreatedAtUtc
                  FROM dbo.CancellationCompensationLedger
                  WHERE Ledger_ID = @p0",
                new SqlParameter("@p0", id)).First();
        }
    }
}
