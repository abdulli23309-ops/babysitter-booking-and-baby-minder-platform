-- Additive migration & data correction for PHY_BS1 (Sitter_ID = 547, phy.bs1.hira@example.test)
-- Target database: LittleCare_E2E_Isolated ONLY.
-- Does NOT modify Model1.edmx, BabySitterBooking, or BabyMinder.
-- Does NOT touch any other sitter account.

SET NOCOUNT ON;
SET XACT_ABORT ON;
SET QUOTED_IDENTIFIER ON;
SET ANSI_NULLS ON;

IF DB_NAME() <> 'LittleCare_E2E_Isolated'
    THROW 50001, 'Refusing to execute: DB_NAME() is not LittleCare_E2E_Isolated!', 1;

-- Verify target sitter identity
IF NOT EXISTS (
    SELECT 1 FROM dbo.Babysitter
    WHERE Sitter_ID = 547 AND EmailAddress = 'phy.bs1.hira@example.test'
)
    THROW 50002, 'Identity check failed for Sitter_ID = 547 (phy.bs1.hira@example.test)!', 1;

-- 1. Additive table for custom single-day availability intervals (no EDMX changes required)
IF OBJECT_ID('dbo.SitterCustomDateInterval', 'U') IS NULL
BEGIN
    CREATE TABLE dbo.SitterCustomDateInterval (
        Interval_ID   INT IDENTITY(1,1) PRIMARY KEY,
        Sitter_ID     INT NOT NULL,
        AvailableDate DATE NOT NULL,
        StartTime     TIME NOT NULL,
        EndTime       TIME NOT NULL,
        City          NVARCHAR(200) NULL,
        Latitude      FLOAT NULL,
        Longitude     FLOAT NULL,
        RadiusKm      FLOAT NULL,
        HourlyRate    DECIMAL(10,2) NULL,
        IsDeleted     BIT NOT NULL CONSTRAINT DF_SitterCustomDateInterval_IsDeleted DEFAULT (0),
        CreatedAtUtc  DATETIME2 NOT NULL CONSTRAINT DF_SitterCustomDateInterval_CreatedAtUtc DEFAULT (SYSUTCDATETIME()),
        UpdatedAtUtc  DATETIME2 NULL,
        CONSTRAINT CK_SitterCustomDateInterval_Time CHECK (EndTime > StartTime)
    );

    CREATE INDEX IX_SitterCustomDateInterval_SitterDate
        ON dbo.SitterCustomDateInterval (Sitter_ID, AvailableDate)
        WHERE IsDeleted = 0;
END;

BEGIN TRANSACTION;

-- 2. Update PHY_BS1 profile preferences, hourly rate, and clear confirmed stock placeholder
UPDATE dbo.Babysitter
SET PreferredChildMinAgeYears = 0,
    PreferredChildMaxAgeYears = 5,
    PreferredChildGender      = 'Female',
    HourlyRate                = 500.00,
    PictureAddress            = CASE
                                  WHEN LOWER(LTRIM(RTRIM(PictureAddress))) = 'sitters/default_sitter.jpg' THEN NULL
                                  ELSE PictureAddress
                                END
WHERE Sitter_ID = 547 AND EmailAddress = 'phy.bs1.hira@example.test';

-- 3. Soft-delete ONLY the 6 unexpected Sat/Sun recurring rules (Rule_ID 435-440)
UPDATE dbo.SitterRecurringRule
SET IsActive  = 0,
    IsDeleted = 1,
    UpdatedAt = SYSUTCDATETIME()
WHERE Sitter_ID = 547
  AND IsDeleted = 0
  AND Weekday IN (0, 6)
  AND Rule_ID IN (435, 436, 437, 438, 439, 440);

-- 4. Soft-delete ONLY Sat/Sun materialized SitterAvailability rows for Sitter_ID = 547
--    Using DATEFIRST-independent weekday check: 1900-01-07 is a Sunday (0 = Sun, 6 = Sat).
UPDATE dbo.SitterAvailability
SET IsDeleted = 1
WHERE Sitter_ID = 547
  AND IsDeleted = 0
  AND (DATEDIFF(DAY, '19000107', AvailableDate) % 7) IN (0, 6);

-- 5. Insert the two exact single-day custom intervals (idempotent)
IF NOT EXISTS (
    SELECT 1 FROM dbo.SitterCustomDateInterval
    WHERE Sitter_ID = 547 AND AvailableDate = '2027-01-09'
      AND StartTime = '10:00:00' AND EndTime = '14:00:00' AND IsDeleted = 0
)
BEGIN
    INSERT INTO dbo.SitterCustomDateInterval
        (Sitter_ID, AvailableDate, StartTime, EndTime, City, Latitude, Longitude, RadiusKm, HourlyRate)
    VALUES
        (547, '2027-01-09', '10:00:00', '14:00:00',
         N'Satellite Town, Metropolitan Corporation Rawalpindi',
         33.643460337998832, 73.07041168212892, 2.0, 500.00);
END;

IF NOT EXISTS (
    SELECT 1 FROM dbo.SitterCustomDateInterval
    WHERE Sitter_ID = 547 AND AvailableDate = '2027-01-17'
      AND StartTime = '14:00:00' AND EndTime = '18:00:00' AND IsDeleted = 0
)
BEGIN
    INSERT INTO dbo.SitterCustomDateInterval
        (Sitter_ID, AvailableDate, StartTime, EndTime, City, Latitude, Longitude, RadiusKm, HourlyRate)
    VALUES
        (547, '2027-01-17', '14:00:00', '18:00:00',
         N'Satellite Town, Metropolitan Corporation Rawalpindi',
         33.643460337998832, 73.07041168212892, 2.0, 500.00);
END;

-- 6. Insert the Jan 11 (Monday) day-off override (idempotent)
IF NOT EXISTS (
    SELECT 1 FROM dbo.SitterDayOff
    WHERE Sitter_ID = 547 AND OffDate = '2027-01-11' AND IsDeleted = 0
)
BEGIN
    INSERT INTO dbo.SitterDayOff (Sitter_ID, OffDate, Reason, IsDeleted, CreatedAtUtc)
    VALUES (547, '2027-01-11', N'Scheduled day off (PHY_BS1 test)', 0, SYSUTCDATETIME());
END;

COMMIT TRANSACTION;
