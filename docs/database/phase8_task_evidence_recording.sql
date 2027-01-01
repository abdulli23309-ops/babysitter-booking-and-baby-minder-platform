-- ============================================================================
-- Phase 8: Nursery-device Task Video Evidence Recording Request Queue
-- Target DB: LittleCare_E2E_Isolated ONLY (additive, idempotent; no Model1.edmx change)
-- Keeps feeding recordings (dbo.FeedingRecording) completely separate from task evidence.
-- ============================================================================
SET QUOTED_IDENTIFIER ON;
SET ANSI_NULLS ON;

IF DB_NAME() <> N'LittleCare_E2E_Isolated'
BEGIN
    RAISERROR(N'SAFETY ABORT: This script must run against LittleCare_E2E_Isolated only.', 16, 1);
    RETURN;
END;

IF OBJECT_ID(N'dbo.JobTaskEvidenceRequest', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.JobTaskEvidenceRequest (
        Request_ID INT IDENTITY(1,1) NOT NULL PRIMARY KEY,
        PublicId UNIQUEIDENTIFIER NOT NULL CONSTRAINT DF_JobTaskEvidenceRequest_PublicId DEFAULT (NEWID()),
        Job_ID INT NOT NULL,
        Child_ID INT NOT NULL,
        TaskKey NVARCHAR(128) NOT NULL,
        RequestedByUserId INT NOT NULL,
        RequestedByRole NVARCHAR(20) NOT NULL,
        Status NVARCHAR(24) NOT NULL CONSTRAINT DF_JobTaskEvidenceRequest_Status DEFAULT (N'Requested'),
        CreatedAtUtc DATETIME2 NOT NULL CONSTRAINT DF_JobTaskEvidenceRequest_Created DEFAULT (SYSUTCDATETIME()),
        CompletedAtUtc DATETIME2 NULL,
        DurationSeconds INT NULL,
        Evidence_ID INT NULL,
        FailureReason NVARCHAR(250) NULL,
        IsDeleted BIT NOT NULL CONSTRAINT DF_JobTaskEvidenceRequest_IsDeleted DEFAULT (0)
    );

    CREATE UNIQUE INDEX UX_JobTaskEvidenceRequest_PublicId
        ON dbo.JobTaskEvidenceRequest (PublicId);

    CREATE UNIQUE INDEX UX_JobTaskEvidenceRequest_Active
        ON dbo.JobTaskEvidenceRequest (Job_ID, Child_ID)
        WHERE Status = N'Requested' AND IsDeleted = 0;

    CREATE INDEX IX_JobTaskEvidenceRequest_Job_Time
        ON dbo.JobTaskEvidenceRequest (Job_ID, CreatedAtUtc DESC);

    PRINT N'Created dbo.JobTaskEvidenceRequest.';
END
ELSE
BEGIN
    PRINT N'dbo.JobTaskEvidenceRequest already exists (no-op).';
END;
