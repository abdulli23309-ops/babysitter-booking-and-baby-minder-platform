-- ============================================================================
-- Phase 6: Multi-Child Accommodation (Additive & Idempotent)
-- Target: dbo.Babysitter (LittleCare_E2E_Isolated)
-- Does NOT modify Model1.edmx or alter existing booking/availability rows.
-- ============================================================================

IF COL_LENGTH(N'dbo.Babysitter', N'AcceptsMultipleChildren') IS NULL
BEGIN
    ALTER TABLE dbo.Babysitter
        ADD AcceptsMultipleChildren BIT NOT NULL
            CONSTRAINT DF_Babysitter_AcceptsMultipleChildren DEFAULT (0);
END
GO

IF COL_LENGTH(N'dbo.Babysitter', N'MaxChildrenPerBooking') IS NULL
BEGIN
    ALTER TABLE dbo.Babysitter
        ADD MaxChildrenPerBooking INT NULL;
END
GO
