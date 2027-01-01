using System;
using System.Collections.Generic;
using System.Data;
using System.Data.SqlClient;
using System.Linq;
using WebApplication2.Enums;
using WebApplication2.Models;

namespace WebApplication2.Infrastructure
{
    public class SimulateCheckoutRequestDto
    {
        public string PaymentMethod { get; set; }
        public string Notes { get; set; }
    }

    public class PaymentTransactionDto
    {
        public int TransactionId { get; set; }
        public int JobId { get; set; }
        public int ParentId { get; set; }
        public int SitterId { get; set; }
        public string ParentName { get; set; }
        public string SitterName { get; set; }
        public DateTime? JobDate { get; set; }
        public decimal Amount { get; set; }
        public string Currency { get; set; }
        public string PaymentMethod { get; set; }
        public string Status { get; set; }
        public bool IsSimulated { get; set; }
        public string ReferenceCode { get; set; }
        public string Notes { get; set; }
        public DateTime CreatedAtUtc { get; set; }
    }

    public class JobPaymentStatusDto
    {
        public int JobId { get; set; }
        public decimal AmountDue { get; set; }
        public string Currency { get; set; }
        public string JobStatus { get; set; }
        public bool IsPaid { get; set; }
        public bool IsSimulated { get; set; }
        public PaymentTransactionDto Transaction { get; set; }
    }

    public sealed class PaymentUnavailableException : Exception
    {
        public PaymentUnavailableException(string message) : base(message) { }
    }

    public sealed class DuplicatePaymentException : Exception
    {
        public DuplicatePaymentException(string message) : base(message) { }
    }

    /// <summary>
    /// Simulated payment and earnings ledger backed by additive dbo.PaymentTransaction.
    /// Preserves schema compatibility when the table is absent.
    /// </summary>
    public static class PaymentLedgerHelper
    {
        private static readonly HashSet<string> AllowedMethods = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "SimulatedCard",
            "SimulatedWallet",
            "SimulatedCash"
        };

        public static bool HasPaymentTable(BabySitterBooking_and_BabyMinderEntities db)
        {
            if (db == null) return false;
            try
            {
                return db.Database.SqlQuery<int>(
                    "SELECT CASE WHEN OBJECT_ID(N'dbo.PaymentTransaction', N'U') IS NOT NULL THEN 1 ELSE 0 END")
                    .FirstOrDefault() == 1;
            }
            catch
            {
                return false;
            }
        }

        public static JobPaymentStatusDto GetJobPaymentStatus(
            BabySitterBooking_and_BabyMinderEntities db,
            int jobId,
            int callerUserId,
            string callerRole)
        {
            if (jobId <= 0)
                throw new ArgumentException("Job ID must be a positive integer.");

            var job = db.Jobs.FirstOrDefault(j => j.Job_ID == jobId && !j.IsDeleted);
            if (job == null)
                throw new KeyNotFoundException("Booking not found.");

            bool isParent = string.Equals(callerRole, UserRole.Parent.ToDisplayString(), StringComparison.OrdinalIgnoreCase);
            bool isSitter = string.Equals(callerRole, UserRole.Sitter.ToDisplayString(), StringComparison.OrdinalIgnoreCase);

            if (isParent)
            {
                if (!GuardianAccessHelper.ParentCanAccessJob(db, callerUserId, job))
                    throw new UnauthorizedAccessException("You are not authorized to view payment details for this booking.");
            }
            else if (isSitter)
            {
                if (!job.AssignedSitter_ID.HasValue || job.AssignedSitter_ID.Value != callerUserId)
                    throw new UnauthorizedAccessException("You are not authorized to view payment details for this booking.");
            }
            else
            {
                throw new UnauthorizedAccessException("Invalid role.");
            }

            PaymentTransactionDto tx = null;
            if (HasPaymentTable(db))
            {
                tx = db.Database.SqlQuery<PaymentTransactionDto>(
                    "SELECT TOP 1 pt.Transaction_ID AS TransactionId, pt.Job_ID AS JobId, pt.Parent_ID AS ParentId, pt.Sitter_ID AS SitterId, " +
                    "p.FullName AS ParentName, b.FullName AS SitterName, j.JobDate, pt.Amount, pt.Currency, pt.PaymentMethod, pt.Status, " +
                    "pt.IsSimulated, pt.ReferenceCode, pt.Notes, pt.CreatedAtUtc " +
                    "FROM dbo.PaymentTransaction pt " +
                    "INNER JOIN dbo.Job j ON j.Job_ID = pt.Job_ID " +
                    "LEFT JOIN dbo.Parent p ON p.Parent_ID = pt.Parent_ID " +
                    "LEFT JOIN dbo.Babysitter b ON b.Sitter_ID = pt.Sitter_ID " +
                    "WHERE pt.Job_ID = @p0 AND pt.Status = N'Completed' " +
                    "ORDER BY pt.Transaction_ID DESC",
                    jobId).FirstOrDefault();
            }

            return new JobPaymentStatusDto
            {
                JobId = job.Job_ID,
                AmountDue = job.Payment ?? 0m,
                Currency = "PKR",
                JobStatus = job.Status,
                IsPaid = tx != null,
                IsSimulated = true,
                Transaction = tx
            };
        }

        public static PaymentTransactionDto SimulateCheckout(
            BabySitterBooking_and_BabyMinderEntities db,
            int jobId,
            int callerParentId,
            SimulateCheckoutRequestDto request)
        {
            if (jobId <= 0)
                throw new ArgumentException("Job ID must be a positive integer.");
            if (callerParentId <= 0)
                throw new UnauthorizedAccessException("Not authenticated.");

            if (!HasPaymentTable(db))
                throw new PaymentUnavailableException("Simulated payment ledger is unavailable because dbo.PaymentTransaction is not provisioned in this database.");

            string method = string.IsNullOrWhiteSpace(request?.PaymentMethod) ? "SimulatedCard" : request.PaymentMethod.Trim();
            if (!AllowedMethods.Contains(method))
                throw new ArgumentException("PaymentMethod must be SimulatedCard, SimulatedWallet, or SimulatedCash.");

            string notes = string.IsNullOrWhiteSpace(request?.Notes) ? null : request.Notes.Trim();
            if (notes != null && notes.Length > 250)
                notes = notes.Substring(0, 250);

            using (var tx = db.Database.BeginTransaction(IsolationLevel.ReadCommitted))
            {
                try
                {
                    int lockRes = db.Database.SqlQuery<int>(
                        "DECLARE @r INT; EXEC @r = sp_getapplock @Resource = @res, @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = 5000; SELECT @r;",
                        new SqlParameter("@res", $"PayJob:{jobId}")).FirstOrDefault();

                    if (lockRes < 0)
                        throw new InvalidOperationException("Could not acquire payment lock. Please try again.");

                    var job = db.Jobs.FirstOrDefault(j => j.Job_ID == jobId && !j.IsDeleted);
                    if (job == null)
                        throw new KeyNotFoundException("Booking not found.");

                    if (!GuardianAccessHelper.ParentCanAccessJob(db, callerParentId, job))
                        throw new UnauthorizedAccessException("You are not authorized to pay for this booking.");

                    string st = (job.Status ?? string.Empty).Trim();
                    bool statusEligible = string.Equals(st, JobStatus.Assigned.ToDisplayString(), StringComparison.OrdinalIgnoreCase)
                        || string.Equals(st, JobStatus.InProgress.ToDisplayString(), StringComparison.OrdinalIgnoreCase)
                        || string.Equals(st, JobStatus.Completed.ToDisplayString(), StringComparison.OrdinalIgnoreCase);

                    if (!statusEligible || !job.AssignedSitter_ID.HasValue)
                        throw new ArgumentException($"Booking status '{job.Status}' is not eligible for payment.");

                    decimal amount = job.Payment ?? 0m;
                    if (amount <= 0m)
                        throw new ArgumentException("Booking has no payable amount.");

                    int existingCount = db.Database.SqlQuery<int>(
                        "SELECT COUNT(*) FROM dbo.PaymentTransaction WHERE Job_ID = @p0 AND Status = N'Completed'",
                        jobId).FirstOrDefault();
                    if (existingCount > 0)
                        throw new DuplicatePaymentException("A simulated payment has already been recorded for this booking.");

                    string refCode = $"SIM-PAY-{jobId}-{Guid.NewGuid().ToString("N").Substring(0, 8).ToUpperInvariant()}";

                    int newId = db.Database.SqlQuery<int>(
                        "INSERT INTO dbo.PaymentTransaction (Job_ID, Parent_ID, Sitter_ID, Amount, Currency, PaymentMethod, Status, IsSimulated, ReferenceCode, Notes, CreatedAtUtc) " +
                        "VALUES (@p0, @p1, @p2, @p3, N'PKR', @p4, N'Completed', 1, @p5, @p6, SYSUTCDATETIME()); " +
                        "SELECT CAST(SCOPE_IDENTITY() AS INT);",
                        job.Job_ID,
                        callerParentId,
                        job.AssignedSitter_ID.Value,
                        amount,
                        method,
                        refCode,
                        (object)notes ?? DBNull.Value).FirstOrDefault();

                    tx.Commit();

                    return db.Database.SqlQuery<PaymentTransactionDto>(
                        "SELECT pt.Transaction_ID AS TransactionId, pt.Job_ID AS JobId, pt.Parent_ID AS ParentId, pt.Sitter_ID AS SitterId, " +
                        "p.FullName AS ParentName, b.FullName AS SitterName, j.JobDate, pt.Amount, pt.Currency, pt.PaymentMethod, pt.Status, " +
                        "pt.IsSimulated, pt.ReferenceCode, pt.Notes, pt.CreatedAtUtc " +
                        "FROM dbo.PaymentTransaction pt " +
                        "INNER JOIN dbo.Job j ON j.Job_ID = pt.Job_ID " +
                        "LEFT JOIN dbo.Parent p ON p.Parent_ID = pt.Parent_ID " +
                        "LEFT JOIN dbo.Babysitter b ON b.Sitter_ID = pt.Sitter_ID " +
                        "WHERE pt.Transaction_ID = @p0",
                        newId).FirstOrDefault();
                }
                catch
                {
                    tx.Rollback();
                    throw;
                }
            }
        }

        public static List<PaymentTransactionDto> GetSitterTransactions(BabySitterBooking_and_BabyMinderEntities db, int sitterId)
        {
            if (sitterId <= 0 || !HasPaymentTable(db))
                return new List<PaymentTransactionDto>();

            return db.Database.SqlQuery<PaymentTransactionDto>(
                "SELECT pt.Transaction_ID AS TransactionId, pt.Job_ID AS JobId, pt.Parent_ID AS ParentId, pt.Sitter_ID AS SitterId, " +
                "p.FullName AS ParentName, b.FullName AS SitterName, j.JobDate, pt.Amount, pt.Currency, pt.PaymentMethod, pt.Status, " +
                "pt.IsSimulated, pt.ReferenceCode, pt.Notes, pt.CreatedAtUtc " +
                "FROM dbo.PaymentTransaction pt " +
                "INNER JOIN dbo.Job j ON j.Job_ID = pt.Job_ID " +
                "LEFT JOIN dbo.Parent p ON p.Parent_ID = pt.Parent_ID " +
                "LEFT JOIN dbo.Babysitter b ON b.Sitter_ID = pt.Sitter_ID " +
                "WHERE pt.Sitter_ID = @p0 " +
                "ORDER BY pt.CreatedAtUtc DESC, pt.Transaction_ID DESC",
                sitterId).ToList();
        }

        public static List<PaymentTransactionDto> GetParentTransactions(BabySitterBooking_and_BabyMinderEntities db, int parentId)
        {
            if (parentId <= 0 || !HasPaymentTable(db))
                return new List<PaymentTransactionDto>();

            return db.Database.SqlQuery<PaymentTransactionDto>(
                "SELECT pt.Transaction_ID AS TransactionId, pt.Job_ID AS JobId, pt.Parent_ID AS ParentId, pt.Sitter_ID AS SitterId, " +
                "p.FullName AS ParentName, b.FullName AS SitterName, j.JobDate, pt.Amount, pt.Currency, pt.PaymentMethod, pt.Status, " +
                "pt.IsSimulated, pt.ReferenceCode, pt.Notes, pt.CreatedAtUtc " +
                "FROM dbo.PaymentTransaction pt " +
                "INNER JOIN dbo.Job j ON j.Job_ID = pt.Job_ID " +
                "LEFT JOIN dbo.Parent p ON p.Parent_ID = pt.Parent_ID " +
                "LEFT JOIN dbo.Babysitter b ON b.Sitter_ID = pt.Sitter_ID " +
                "WHERE pt.Parent_ID = @p0 " +
                "ORDER BY pt.CreatedAtUtc DESC, pt.Transaction_ID DESC",
                parentId).ToList();
        }
    }
}
