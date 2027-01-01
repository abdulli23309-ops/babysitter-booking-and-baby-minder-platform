-- Little Care Final Completion — Additive, Idempotent Schema
-- Target Database: LittleCare_E2E_Isolated ONLY.
-- Zero modifications to Model1.edmx, BabySitterBooking, or BabyMinder.
-- No EF migrations.

SET NOCOUNT ON;
SET XACT_ABORT ON;
SET QUOTED_IDENTIFIER ON;
SET ANSI_NULLS ON;

IF DB_NAME() <> 'LittleCare_E2E_Isolated'
    THROW 50001, 'Refusing to execute: DB_NAME() is not LittleCare_E2E_Isolated!', 1;

-- 1. Cancellation Compensation Ledger (CAN-003, CAN-004, CAN-005, ERN-003)
IF OBJECT_ID('dbo.CancellationCompensationLedger', 'U') IS NULL
BEGIN
    CREATE TABLE dbo.CancellationCompensationLedger (
        Ledger_ID           INT IDENTITY(1,1) PRIMARY KEY,
        Job_ID              INT NOT NULL,
        CancelledByRole     NVARCHAR(20) NOT NULL, -- 'Parent' | 'Sitter'
        CancelledByUserId   INT NOT NULL,
        PayeeRole           NVARCHAR(20) NOT NULL, -- 'Sitter' | 'Parent'
        PayeeUserId         INT NOT NULL,
        BaseAmountPkr       DECIMAL(12,2) NOT NULL,
        CompensationRate    DECIMAL(5,4) NOT NULL, -- Default configurable prototype: 0.7000
        CompensationPkr     DECIMAL(12,2) NOT NULL,
        Timing              NVARCHAR(20) NOT NULL, -- 'BeforeStart' | 'AfterStart'
        IsEmergencyOrIllness BIT NOT NULL DEFAULT (0),
        PolicyNote          NVARCHAR(400) NULL,
        Status              NVARCHAR(20) NOT NULL DEFAULT ('Recorded'), -- Simulated ledger only
        IsDeleted           BIT NOT NULL DEFAULT (0),
        CreatedAtUtc        DATETIME2 NOT NULL DEFAULT (SYSUTCDATETIME())
    );
    CREATE UNIQUE INDEX UX_CancelComp_JobRole
        ON dbo.CancellationCompensationLedger (Job_ID, CancelledByRole)
        WHERE IsDeleted = 0;
END;

-- 2. Trusted Substitute / Delegate Profiles & Requests (SUB-001, SUB-002, SUB-003)
IF OBJECT_ID('dbo.SitterSubstituteProfile', 'U') IS NULL
BEGIN
    CREATE TABLE dbo.SitterSubstituteProfile (
        SubstituteLink_ID   INT IDENTITY(1,1) PRIMARY KEY,
        OwnerSitter_ID      INT NOT NULL,
        SubstituteSitter_ID INT NOT NULL,
        RelationshipLabel   NVARCHAR(80) NULL,
        IsActive            BIT NOT NULL DEFAULT (1),
        IsDeleted           BIT NOT NULL DEFAULT (0),
        CreatedAtUtc        DATETIME2 NOT NULL DEFAULT (SYSUTCDATETIME()),
        CONSTRAINT CK_SitterSub_NotSelf CHECK (OwnerSitter_ID <> SubstituteSitter_ID)
    );
    CREATE UNIQUE INDEX UX_SitterSub_Pair
        ON dbo.SitterSubstituteProfile (OwnerSitter_ID, SubstituteSitter_ID)
        WHERE IsDeleted = 0;
END;

IF OBJECT_ID('dbo.JobSubstitutionRequest', 'U') IS NULL
BEGIN
    CREATE TABLE dbo.JobSubstitutionRequest (
        Request_ID          INT IDENTITY(1,1) PRIMARY KEY,
        Job_ID              INT NOT NULL,
        OriginalSitter_ID   INT NOT NULL,
        SubstituteSitter_ID INT NOT NULL,
        Parent_ID           INT NOT NULL,
        Reason              NVARCHAR(400) NULL,
        Status              NVARCHAR(20) NOT NULL DEFAULT ('Pending'), -- Pending | Approved | Rejected | Cancelled
        ParentDecisionNote  NVARCHAR(400) NULL,
        CreatedAtUtc        DATETIME2 NOT NULL DEFAULT (SYSUTCDATETIME()),
        DecidedAtUtc        DATETIME2 NULL
    );
    CREATE INDEX IX_JobSubReq_JobStatus
        ON dbo.JobSubstitutionRequest (Job_ID, Status);
END;

-- 3. Urgent Day-Off Requests for Already-Booked Dates (AVL-007)
IF OBJECT_ID('dbo.UrgentDayOffRequest', 'U') IS NULL
BEGIN
    CREATE TABLE dbo.UrgentDayOffRequest (
        UrgentRequest_ID    INT IDENTITY(1,1) PRIMARY KEY,
        Sitter_ID           INT NOT NULL,
        Job_ID              INT NOT NULL,
        Parent_ID           INT NOT NULL,
        OffDate             DATE NOT NULL,
        Reason              NVARCHAR(400) NOT NULL,
        Status              NVARCHAR(20) NOT NULL DEFAULT ('Pending'), -- Pending | Approved | Rejected
        ParentDecisionNote  NVARCHAR(400) NULL,
        CreatedAtUtc        DATETIME2 NOT NULL DEFAULT (SYSUTCDATETIME()),
        DecidedAtUtc        DATETIME2 NULL
    );
    CREATE UNIQUE INDEX UX_UrgentDayOff_PendingJob
        ON dbo.UrgentDayOffRequest (Sitter_ID, Job_ID, OffDate)
        WHERE Status = 'Pending';
END;

-- 4. Task-Specific Video Evidence Metadata (TSK-003, separate from FeedingRecordings)
IF OBJECT_ID('dbo.JobTaskEvidence', 'U') IS NULL
BEGIN
    CREATE TABLE dbo.JobTaskEvidence (
        Evidence_ID         INT IDENTITY(1,1) PRIMARY KEY,
        Job_ID              INT NOT NULL,
        TaskKey             NVARCHAR(120) NOT NULL,
        Sitter_ID           INT NOT NULL,
        Child_ID            INT NULL,
        RelativeFilePath    NVARCHAR(400) NOT NULL,
        MimeType            NVARCHAR(80) NOT NULL,
        FileSizeBytes       BIGINT NOT NULL,
        ClientUploadKey     NVARCHAR(100) NULL,
        IsDeleted           BIT NOT NULL DEFAULT (0),
        CreatedAtUtc        DATETIME2 NOT NULL DEFAULT (SYSUTCDATETIME())
    );
    CREATE INDEX IX_JobTaskEvidence_JobTask
        ON dbo.JobTaskEvidence (Job_ID, TaskKey)
        WHERE IsDeleted = 0;
    CREATE UNIQUE INDEX UX_JobTaskEvidence_ClientKey
        ON dbo.JobTaskEvidence (Job_ID, ClientUploadKey)
        WHERE ClientUploadKey IS NOT NULL AND IsDeleted = 0;
END;

-- 5. Parent-to-Parent Public Sitter Share Links (PAR-014)
IF OBJECT_ID('dbo.ParentShareLink', 'U') IS NULL
BEGIN
    CREATE TABLE dbo.ParentShareLink (
        ShareLink_ID        INT IDENTITY(1,1) PRIMARY KEY,
        ShareToken          NVARCHAR(64) NOT NULL,
        Sitter_ID           INT NOT NULL,
        CreatedByParent_ID  INT NOT NULL,
        IsActive            BIT NOT NULL DEFAULT (1),
        CreatedAtUtc        DATETIME2 NOT NULL DEFAULT (SYSUTCDATETIME()),
        ExpiresAtUtc        DATETIME2 NULL
    );
    CREATE UNIQUE INDEX UX_ParentShareLink_Token
        ON dbo.ParentShareLink (ShareToken);
END;

-- 6. Babysitter Quick Reassurance Messages (MON-005)
IF OBJECT_ID('dbo.JobQuickReassurance', 'U') IS NULL
BEGIN
    CREATE TABLE dbo.JobQuickReassurance (
        Reassurance_ID      INT IDENTITY(1,1) PRIMARY KEY,
        Job_ID              INT NOT NULL,
        Sitter_ID           INT NOT NULL,
        Child_ID            INT NULL,
        MessageText         NVARCHAR(300) NOT NULL,
        ClientMessageKey    NVARCHAR(100) NULL,
        CreatedAtUtc        DATETIME2 NOT NULL DEFAULT (SYSUTCDATETIME())
    );
    CREATE UNIQUE INDEX UX_JobQuickReassurance_ClientKey
        ON dbo.JobQuickReassurance (Job_ID, ClientMessageKey)
        WHERE ClientMessageKey IS NOT NULL;
END;

-- 7. Explicit Parent Alert Opt-Out / Preferences (ALT-002)
IF OBJECT_ID('dbo.ParentAlertPreference', 'U') IS NULL
BEGIN
    CREATE TABLE dbo.ParentAlertPreference (
        Preference_ID       INT IDENTITY(1,1) PRIMARY KEY,
        Parent_ID           INT NOT NULL,
        ReceivePrimaryAlerts BIT NOT NULL DEFAULT (1),
        EmergencyOnlyMode   BIT NOT NULL DEFAULT (0),
        UpdatedAtUtc        DATETIME2 NOT NULL DEFAULT (SYSUTCDATETIME())
    );
    CREATE UNIQUE INDEX UX_ParentAlertPref_Parent
        ON dbo.ParentAlertPreference (Parent_ID);
END;

-- 8. Parent-to-Sitter Active-Job Instructions (FYP-004)
IF OBJECT_ID('dbo.JobParentInstruction', 'U') IS NULL
BEGIN
    CREATE TABLE dbo.JobParentInstruction (
        Instruction_ID      INT IDENTITY(1,1) PRIMARY KEY,
        Job_ID              INT NOT NULL,
        Parent_ID           INT NOT NULL,
        Child_ID            INT NULL,
        InstructionText     NVARCHAR(1000) NOT NULL,
        IsDeleted           BIT NOT NULL DEFAULT (0),
        CreatedAtUtc        DATETIME2 NOT NULL DEFAULT (SYSUTCDATETIME()),
        UpdatedAtUtc        DATETIME2 NULL
    );
    CREATE INDEX IX_JobParentInstruction_Job
        ON dbo.JobParentInstruction (Job_ID)
        WHERE IsDeleted = 0;
END;

-- 9. Cry-Triggered Automatic Video Call Invitations (CRY-009)
IF OBJECT_ID('dbo.CryCallInvitation', 'U') IS NULL
BEGIN
    CREATE TABLE dbo.CryCallInvitation (
        CallInvite_ID       INT IDENTITY(1,1) PRIMARY KEY,
        IncidentKey         NVARCHAR(120) NOT NULL,
        Job_ID              INT NULL,
        Child_ID            INT NULL,
        TargetParent_ID     INT NOT NULL,
        MiroTalkRoomId      NVARCHAR(120) NULL,
        State               NVARCHAR(20) NOT NULL DEFAULT ('Calling'), -- Calling | Ringing | Connecting | Declined | TimedOut | Ended
        CreatedAtUtc        DATETIME2 NOT NULL DEFAULT (SYSUTCDATETIME()),
        UpdatedAtUtc        DATETIME2 NULL
    );
    CREATE UNIQUE INDEX UX_CryCallInvite_IncidentTarget
        ON dbo.CryCallInvitation (IncidentKey, TargetParent_ID);
END;
