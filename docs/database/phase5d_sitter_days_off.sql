-- Phase 5D: Calendar Individual Days Off (G5 / G6)
-- Additive, idempotent schema script targeting ONLY LittleCare_E2E_Isolated.
-- Never run against BabySitterBooking or BabyMinder.

SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

IF DB_NAME() <> N'LittleCare_E2E_Isolated'
BEGIN
    THROW 50000, 'Safety guard: phase5d_sitter_days_off.sql must execute against LittleCare_E2E_Isolated only.', 1;
END
GO

IF OBJECT_ID(N'dbo.SitterDayOff', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.SitterDayOff
    (
        DayOff_ID INT IDENTITY(1,1) NOT NULL,
        Sitter_ID INT NOT NULL,
        OffDate DATE NOT NULL,
        Reason NVARCHAR(250) NULL,
        IsDeleted BIT NOT NULL CONSTRAINT DF_SitterDayOff_IsDeleted DEFAULT (0),
        CreatedAtUtc DATETIME2(3) NOT NULL CONSTRAINT DF_SitterDayOff_CreatedAtUtc DEFAULT (SYSUTCDATETIME()),
        UpdatedAtUtc DATETIME2(3) NULL,
        CONSTRAINT PK_SitterDayOff PRIMARY KEY CLUSTERED (DayOff_ID ASC),
        CONSTRAINT FK_SitterDayOff_Babysitter FOREIGN KEY (Sitter_ID) REFERENCES dbo.Babysitter (Sitter_ID)
    );
END
GO

IF NOT EXISTS (
    SELECT 1
    FROM sys.indexes
    WHERE name = N'UX_SitterDayOff_ActiveSitterDate'
      AND object_id = OBJECT_ID(N'dbo.SitterDayOff')
)
BEGIN
    CREATE UNIQUE NONCLUSTERED INDEX UX_SitterDayOff_ActiveSitterDate
        ON dbo.SitterDayOff (Sitter_ID ASC, OffDate ASC)
        WHERE (IsDeleted = 0);
END
GO

IF NOT EXISTS (
    SELECT 1
    FROM sys.indexes
    WHERE name = N'IX_SitterDayOff_OffDate_Active'
      AND object_id = OBJECT_ID(N'dbo.SitterDayOff')
)
BEGIN
    CREATE NONCLUSTERED INDEX IX_SitterDayOff_OffDate_Active
        ON dbo.SitterDayOff (OffDate ASC, Sitter_ID ASC)
        WHERE (IsDeleted = 0);
END
GO
