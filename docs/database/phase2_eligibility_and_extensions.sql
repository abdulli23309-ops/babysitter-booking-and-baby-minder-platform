/*
  Little Care - Phase 2 Additive Schema (Isolated DB Only)
  Target DB: LittleCare_E2E_Isolated
  Safety: Idempotent, additive only. Does NOT touch Model1.edmx or primary DB.
*/

SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

IF DB_NAME() <> 'LittleCare_E2E_Isolated'
BEGIN
    RAISERROR('Safety abort: this script may only run against LittleCare_E2E_Isolated.', 16, 1);
    RETURN;
END
GO

-- Workstream A: Optional Babysitter Gender column (NULL = unspecified; never invented)
IF COL_LENGTH('dbo.Babysitter', 'Gender') IS NULL
BEGIN
    ALTER TABLE dbo.Babysitter ADD Gender NVARCHAR(20) NULL;
END
GO

-- Workstream C: Controlled Booking Time Extension requests
IF OBJECT_ID('dbo.JobExtensionRequest', 'U') IS NULL
BEGIN
    CREATE TABLE dbo.JobExtensionRequest (
        Extension_ID         INT IDENTITY(1,1) NOT NULL PRIMARY KEY,
        Job_ID               INT NOT NULL,
        RequestedByParentId  INT NOT NULL,
        Sitter_ID            INT NOT NULL,
        AdditionalMinutes    INT NOT NULL,
        PreviousEndAt        DATETIME2 NOT NULL,
        ProposedEndAt        DATETIME2 NOT NULL,
        Status               NVARCHAR(20) NOT NULL CONSTRAINT DF_JobExt_Status DEFAULT ('Pending'),
        CreatedAtUtc         DATETIME2 NOT NULL CONSTRAINT DF_JobExt_Created DEFAULT (SYSUTCDATETIME()),
        RespondedAtUtc       DATETIME2 NULL,
        RespondedByUserId    INT NULL,
        RejectionReason      NVARCHAR(300) NULL,
        IsDeleted            BIT NOT NULL CONSTRAINT DF_JobExt_IsDeleted DEFAULT (0),
        CONSTRAINT FK_JobExtensionRequest_Job FOREIGN KEY (Job_ID) REFERENCES dbo.Job(Job_ID),
        CONSTRAINT CK_JobExt_Minutes CHECK (AdditionalMinutes >= 15 AND AdditionalMinutes <= 240),
        CONSTRAINT CK_JobExt_Status CHECK (Status IN ('Pending', 'Accepted', 'Rejected', 'Cancelled'))
    );
END
GO

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE name = 'UX_JobExtensionRequest_Pending' AND object_id = OBJECT_ID('dbo.JobExtensionRequest')
)
BEGIN
    CREATE UNIQUE NONCLUSTERED INDEX UX_JobExtensionRequest_Pending
        ON dbo.JobExtensionRequest (Job_ID)
        WHERE Status = 'Pending' AND IsDeleted = 0;
END
GO

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE name = 'IX_JobExtensionRequest_Job_Status' AND object_id = OBJECT_ID('dbo.JobExtensionRequest')
)
BEGIN
    CREATE NONCLUSTERED INDEX IX_JobExtensionRequest_Job_Status
        ON dbo.JobExtensionRequest (Job_ID, Status, IsDeleted)
        INCLUDE (AdditionalMinutes, ProposedEndAt);
END
GO

SELECT
    DB_NAME() AS TargetDb,
    CASE WHEN COL_LENGTH('dbo.Babysitter', 'Gender') IS NOT NULL THEN 1 ELSE 0 END AS HasBabysitterGender,
    CASE WHEN OBJECT_ID('dbo.JobExtensionRequest', 'U') IS NOT NULL THEN 1 ELSE 0 END AS HasJobExtensionRequest;
GO
