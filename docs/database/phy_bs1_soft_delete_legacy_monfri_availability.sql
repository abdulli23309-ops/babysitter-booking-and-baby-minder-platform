-- Guarded soft-deletion of the 180 conclusively verified legacy 12-week-expanded
-- Mon-Fri SitterAvailability rows for PHY_BS1 (Sitter_ID = 547).
-- Target database: LittleCare_E2E_Isolated ONLY.
-- Precondition verified: 0 Jobs for Sitter_ID = 547, 180/180 rows match active
-- SitterRecurringRule (420-434) exactly on (Weekday, StartTime, EndTime, EffectiveRange).

SET NOCOUNT ON;
SET XACT_ABORT ON;
SET QUOTED_IDENTIFIER ON;
SET ANSI_NULLS ON;

IF DB_NAME() <> 'LittleCare_E2E_Isolated'
    THROW 50001, 'Refusing to run: DB_NAME() is not LittleCare_E2E_Isolated!', 1;

IF NOT EXISTS (SELECT 1 FROM dbo.Babysitter WHERE Sitter_ID = 547 AND EmailAddress = 'phy.bs1.hira@example.test')
    THROW 50002, 'Identity check failed for Sitter_ID = 547!', 1;

IF EXISTS (SELECT 1 FROM dbo.Job WHERE AssignedSitter_ID = 547)
    THROW 50003, 'Refusing to soft-delete: Jobs exist for Sitter_ID = 547!', 1;

BEGIN TRANSACTION;

UPDATE sa
SET sa.IsDeleted = 1
FROM dbo.SitterAvailability sa
WHERE sa.Sitter_ID = 547
  AND sa.IsDeleted = 0
  AND (DATEDIFF(DAY, '19000107', sa.AvailableDate) % 7) BETWEEN 1 AND 5
  AND EXISTS (
      SELECT 1
      FROM dbo.TimeSlot ts
      JOIN dbo.SitterRecurringRule rr
        ON rr.Sitter_ID = sa.Sitter_ID
       AND rr.IsDeleted = 0
       AND rr.IsActive = 1
       AND rr.Weekday = (DATEDIFF(DAY, '19000107', sa.AvailableDate) % 7)
       AND rr.StartTime = ts.StartTime
       AND rr.EndTime = ts.EndTime
       AND sa.AvailableDate BETWEEN rr.EffectiveStart AND rr.EffectiveEnd
      WHERE ts.Slot_ID = sa.Slot_ID
        AND ts.IsDeleted = 0
  );

DECLARE @affected INT = @@ROWCOUNT;
PRINT 'Soft-deleted legacy Mon-Fri rows: ' + CAST(@affected AS VARCHAR(20));

IF @affected <> 180
BEGIN
    ROLLBACK TRANSACTION;
    THROW 50004, 'Unexpected affected row count! Rolled back transaction.', 1;
END;

COMMIT TRANSACTION;
