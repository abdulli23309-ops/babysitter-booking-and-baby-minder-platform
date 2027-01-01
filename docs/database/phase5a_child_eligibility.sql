-- Phase 5A: Babysitter Child Age & Gender Preferences (B1-B7)
-- Target database: LittleCare_E2E_Isolated ONLY.
-- Additive, idempotent raw SQL script. Never run against BabySitterBooking or BabyMinder.

IF DB_NAME() <> N'LittleCare_E2E_Isolated'
BEGIN
    THROW 51000, 'Safety guard: phase5a_child_eligibility.sql may only execute against LittleCare_E2E_Isolated.', 1;
END
GO

IF COL_LENGTH(N'dbo.Babysitter', N'PreferredChildMinAgeYears') IS NULL
BEGIN
    ALTER TABLE dbo.Babysitter ADD PreferredChildMinAgeYears INT NULL;
END
GO

IF COL_LENGTH(N'dbo.Babysitter', N'PreferredChildMaxAgeYears') IS NULL
BEGIN
    ALTER TABLE dbo.Babysitter ADD PreferredChildMaxAgeYears INT NULL;
END
GO

IF COL_LENGTH(N'dbo.Babysitter', N'PreferredChildGender') IS NULL
BEGIN
    ALTER TABLE dbo.Babysitter ADD PreferredChildGender NVARCHAR(20) NULL;
END
GO

SELECT
    DB_NAME() AS TargetDb,
    CASE WHEN COL_LENGTH(N'dbo.Babysitter', N'PreferredChildMinAgeYears') IS NOT NULL THEN 1 ELSE 0 END AS HasMinChildAge,
    CASE WHEN COL_LENGTH(N'dbo.Babysitter', N'PreferredChildMaxAgeYears') IS NOT NULL THEN 1 ELSE 0 END AS HasMaxChildAge,
    CASE WHEN COL_LENGTH(N'dbo.Babysitter', N'PreferredChildGender') IS NOT NULL THEN 1 ELSE 0 END AS HasChildGenderPref;
GO
