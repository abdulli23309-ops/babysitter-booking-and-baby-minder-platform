-- ============================================================================
-- Phase 7: Authoritative Sitter Work Area & Radius (Additive & Idempotent)
-- Target: dbo.Babysitter (LittleCare_E2E_Isolated)
-- Does NOT modify Model1.edmx, primary DBs, or existing schedule/day-off rows.
-- ============================================================================

IF COL_LENGTH(N'dbo.Babysitter', N'WorkAreaCity') IS NULL
BEGIN
    ALTER TABLE dbo.Babysitter ADD WorkAreaCity NVARCHAR(200) NULL;
END
GO

IF COL_LENGTH(N'dbo.Babysitter', N'WorkAreaLatitude') IS NULL
BEGIN
    ALTER TABLE dbo.Babysitter ADD WorkAreaLatitude FLOAT NULL;
END
GO

IF COL_LENGTH(N'dbo.Babysitter', N'WorkAreaLongitude') IS NULL
BEGIN
    ALTER TABLE dbo.Babysitter ADD WorkAreaLongitude FLOAT NULL;
END
GO

IF COL_LENGTH(N'dbo.Babysitter', N'WorkAreaRadiusKm') IS NULL
BEGIN
    ALTER TABLE dbo.Babysitter ADD WorkAreaRadiusKm FLOAT NULL;
END
GO

-- Idempotent backfill ONLY for sitters without an authoritative WorkArea yet.
-- Uses latest active SitterRecurringRule -> SitterCustomDateInterval -> SitterAvailability.
UPDATE b
SET
    b.WorkAreaCity = src.City,
    b.WorkAreaLatitude = src.Latitude,
    b.WorkAreaLongitude = src.Longitude,
    b.WorkAreaRadiusKm = src.RadiusKm
FROM dbo.Babysitter b
CROSS APPLY (
    SELECT TOP 1 r.City, r.Latitude, r.Longitude, r.RadiusKm
    FROM (
        SELECT 1 AS SrcOrder, Rule_ID AS RowId, City, Latitude, Longitude, RadiusKm
        FROM dbo.SitterRecurringRule
        WHERE Sitter_ID = b.Sitter_ID AND IsDeleted = 0 AND IsActive = 1
          AND Latitude IS NOT NULL AND Longitude IS NOT NULL AND RadiusKm IS NOT NULL
        UNION ALL
        SELECT 2 AS SrcOrder, Interval_ID AS RowId, City, Latitude, Longitude, RadiusKm
        FROM dbo.SitterCustomDateInterval
        WHERE Sitter_ID = b.Sitter_ID AND IsDeleted = 0
          AND Latitude IS NOT NULL AND Longitude IS NOT NULL AND RadiusKm IS NOT NULL
        UNION ALL
        SELECT 3 AS SrcOrder, Availability_ID AS RowId, City, Latitude, Longitude, RadiusKm
        FROM dbo.SitterAvailability
        WHERE Sitter_ID = b.Sitter_ID AND IsDeleted = 0
          AND Latitude IS NOT NULL AND Longitude IS NOT NULL AND RadiusKm IS NOT NULL
    ) r
    ORDER BY r.SrcOrder ASC, r.RowId DESC
) src
WHERE b.IsDeleted = 0
  AND b.WorkAreaLatitude IS NULL
  AND b.WorkAreaLongitude IS NULL;
GO
