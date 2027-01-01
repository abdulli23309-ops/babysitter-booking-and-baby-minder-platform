/*
  Little Care - Phase 3 Additive Schema (Isolated DB Only)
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

-- Workstream A: Babysitter Task Completion persistence
IF OBJECT_ID('dbo.JobTaskCompletion', 'U') IS NULL
BEGIN
    CREATE TABLE dbo.JobTaskCompletion (
        Completion_ID        INT IDENTITY(1,1) NOT NULL PRIMARY KEY,
        Job_ID               INT NOT NULL,
        Child_ID             INT NOT NULL,
        TaskId               NVARCHAR(64) NOT NULL,
        CompletedBySitterId  INT NOT NULL,
        CompletedAtUtc       DATETIME2 NOT NULL CONSTRAINT DF_JobTaskComp_At DEFAULT (SYSUTCDATETIME()),
        IsDeleted            BIT NOT NULL CONSTRAINT DF_JobTaskComp_Del DEFAULT (0),
        CONSTRAINT FK_JobTaskCompletion_Job FOREIGN KEY (Job_ID) REFERENCES dbo.Job(Job_ID),
        CONSTRAINT FK_JobTaskCompletion_Child FOREIGN KEY (Child_ID) REFERENCES dbo.Child(Child_ID)
    );
END
GO

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE name = 'UX_JobTaskCompletion_Active' AND object_id = OBJECT_ID('dbo.JobTaskCompletion')
)
BEGIN
    CREATE UNIQUE NONCLUSTERED INDEX UX_JobTaskCompletion_Active
        ON dbo.JobTaskCompletion (Job_ID, Child_ID, TaskId)
        WHERE IsDeleted = 0;
END
GO

-- Workstream C: Manual parent-triggered soothing playback on paired nursery device
IF OBJECT_ID('dbo.ManualSoothingPlaybackRequest', 'U') IS NULL
BEGIN
    CREATE TABLE dbo.ManualSoothingPlaybackRequest (
        Request_ID           INT IDENTITY(1,1) NOT NULL PRIMARY KEY,
        Child_ID             INT NOT NULL,
        RequestedByUserId    INT NOT NULL,
        Status               NVARCHAR(20) NOT NULL CONSTRAINT DF_ManualSoothe_Status DEFAULT ('Pending'),
        CreatedAtUtc         DATETIME2 NOT NULL CONSTRAINT DF_ManualSoothe_Created DEFAULT (SYSUTCDATETIME()),
        ClaimedAtUtc         DATETIME2 NULL,
        CompletedAtUtc       DATETIME2 NULL,
        FailureReason        NVARCHAR(200) NULL,
        IsDeleted            BIT NOT NULL CONSTRAINT DF_ManualSoothe_Del DEFAULT (0),
        CONSTRAINT FK_ManualSoothing_Child FOREIGN KEY (Child_ID) REFERENCES dbo.Child(Child_ID),
        CONSTRAINT CK_ManualSoothing_Status CHECK (Status IN ('Pending', 'Claimed', 'Playing', 'Completed', 'Failed', 'Expired'))
    );
END
GO

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE name = 'UX_ManualSoothing_Pending' AND object_id = OBJECT_ID('dbo.ManualSoothingPlaybackRequest')
)
BEGIN
    CREATE UNIQUE NONCLUSTERED INDEX UX_ManualSoothing_Pending
        ON dbo.ManualSoothingPlaybackRequest (Child_ID)
        WHERE Status = 'Pending' AND IsDeleted = 0;
END
GO

SELECT
    DB_NAME() AS TargetDb,
    CASE WHEN OBJECT_ID('dbo.JobTaskCompletion', 'U') IS NOT NULL THEN 1 ELSE 0 END AS HasJobTaskCompletion,
    CASE WHEN OBJECT_ID('dbo.ManualSoothingPlaybackRequest', 'U') IS NOT NULL THEN 1 ELSE 0 END AS HasManualSoothingPlaybackRequest;
GO
