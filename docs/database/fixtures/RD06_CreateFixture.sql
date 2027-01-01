-- ============================================================================
-- RD-06 Temporary Reversible Booking Conflict Fixture — CREATE
-- Target database: LittleCare_E2E_Isolated ONLY
-- Sitter: 550 (Zoya Iqbal) | Parent: 6209 (Amina Tariq) | Child: 4273 (Eman Tariq)
-- Date: 2027-01-06 (Wed) | Slot_ID: 3 (14:00–16:00) | Status: Assigned
-- ============================================================================
SET NOCOUNT ON;
SET XACT_ABORT ON;
SET QUOTED_IDENTIFIER ON;
SET ANSI_NULLS ON;

IF DB_NAME() <> N'LittleCare_E2E_Isolated'
BEGIN
    RAISERROR(N'SAFETY ABORT: Connected database is not LittleCare_E2E_Isolated.', 16, 1);
    RETURN;
END

BEGIN TRY
    BEGIN TRANSACTION;

    -- Refuse to insert if an equivalent fixture or booking already exists
    IF EXISTS (
        SELECT 1
        FROM dbo.Job j
        INNER JOIN dbo.JobTimeSlot jts ON jts.Job_ID = j.Job_ID
        WHERE j.AssignedSitter_ID = 550
          AND CAST(j.JobDate AS DATE) = '2027-01-06'
          AND jts.Slot_ID = 3
          AND j.IsDeleted = 0
    )
    BEGIN
        RAISERROR(N'ABORT: A booking or fixture already exists for Sitter 550 on 2027-01-06 Slot_ID 3.', 16, 1);
    END

    -- Verify Slot_ID = 3 is indeed 14:00–16:00
    IF NOT EXISTS (
        SELECT 1
        FROM dbo.TimeSlot
        WHERE Slot_ID = 3
          AND StartTime = CAST('14:00:00' AS TIME)
          AND EndTime = CAST('16:00:00' AS TIME)
    )
    BEGIN
        RAISERROR(N'ABORT: Slot_ID 3 does not match 14:00–16:00.', 16, 1);
    END

    -- Verify parent, child, and sitter exist
    IF NOT EXISTS (SELECT 1 FROM dbo.Parent WHERE Parent_ID = 6209 AND IsDeleted = 0)
        OR NOT EXISTS (SELECT 1 FROM dbo.Child WHERE Child_ID = 4273 AND Parent_ID = 6209 AND IsDeleted = 0)
        OR NOT EXISTS (SELECT 1 FROM dbo.Babysitter WHERE Sitter_ID = 550 AND IsDeleted = 0)
    BEGIN
        RAISERROR(N'ABORT: Parent 6209, Child 4273, or Sitter 550 missing/deleted.', 16, 1);
    END

    DECLARE @NewJobId INT;
    DECLARE @NewJobSlotId INT;

    INSERT INTO dbo.Job (
        Parent_ID,
        Child_ID,
        Title,
        Description,
        JobDate,
        Status,
        AssignedSitter_ID,
        City,
        IsDeleted,
        Latitude,
        Longitude
    )
    VALUES (
        6209,
        4273,
        N'[RD-06 SYNTHETIC FIXTURE]',
        N'Temporary reversible RD-06 booking conflict test fixture. Safe to remove with RD06_CleanupFixture.sql.',
        '2027-01-06',
        N'Assigned',
        550,
        N'Kali Tanki, Rawalpindi',
        0,
        33.6211,
        73.0652
    );
    SET @NewJobId = CAST(SCOPE_IDENTITY() AS INT);

    INSERT INTO dbo.JobTimeSlot (Job_ID, Slot_ID)
    VALUES (@NewJobId, 3);
    SET @NewJobSlotId = CAST(SCOPE_IDENTITY() AS INT);

    -- Verify inserted relationship before committing
    SELECT j.Job_ID, jts.JobSlot_ID, j.Parent_ID, j.Child_ID, j.AssignedSitter_ID,
           j.JobDate, j.Status, j.Title, jts.Slot_ID, ts.StartTime, ts.EndTime
    FROM dbo.Job j
    INNER JOIN dbo.JobTimeSlot jts ON jts.Job_ID = j.Job_ID
    INNER JOIN dbo.TimeSlot ts ON ts.Slot_ID = jts.Slot_ID
    WHERE j.Job_ID = @NewJobId
      AND jts.JobSlot_ID = @NewJobSlotId;

    COMMIT TRANSACTION;
END TRY
BEGIN CATCH
    IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;
    DECLARE @ErrMsg NVARCHAR(4000) = ERROR_MESSAGE();
    RAISERROR(@ErrMsg, 16, 1);
END CATCH;
