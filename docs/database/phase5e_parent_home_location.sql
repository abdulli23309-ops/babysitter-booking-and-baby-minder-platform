-- Phase 5E: Persistent Parent OSM Home Location
-- Additive, idempotent schema script targeting ONLY LittleCare_E2E_Isolated.
-- Never run against BabySitterBooking or BabyMinder.

SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

IF DB_NAME() <> N'LittleCare_E2E_Isolated'
BEGIN
    THROW 50000, 'Safety guard: phase5e_parent_home_location.sql must execute against LittleCare_E2E_Isolated only.', 1;
END
GO

IF COL_LENGTH(N'dbo.Parent', N'HomeLatitude') IS NULL
BEGIN
    ALTER TABLE dbo.Parent ADD HomeLatitude FLOAT NULL;
END
GO

IF COL_LENGTH(N'dbo.Parent', N'HomeLongitude') IS NULL
BEGIN
    ALTER TABLE dbo.Parent ADD HomeLongitude FLOAT NULL;
END
GO

IF COL_LENGTH(N'dbo.Parent', N'HomeAddressLabel') IS NULL
BEGIN
    ALTER TABLE dbo.Parent ADD HomeAddressLabel NVARCHAR(300) NULL;
END
GO

UPDATE dbo.Parent
SET HomeLatitude = Latitude,
    HomeLongitude = Longitude
WHERE HomeLatitude IS NULL
  AND HomeLongitude IS NULL
  AND Latitude IS NOT NULL
  AND Longitude IS NOT NULL;
GO
