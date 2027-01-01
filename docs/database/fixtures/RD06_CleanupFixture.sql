-- ============================================================================
-- RD-06 Temporary Reversible Booking Conflict Fixture — CLEANUP
-- Target database: LittleCare_E2E_Isolated ONLY
-- Exact synthetic IDs: Job_ID = 11733, JobSlot_ID = 3682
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

DECLARE @FixtureJobId INT = 11733;
DECLARE @FixtureJobSlotId INT = 3682;

BEGIN TRY
    BEGIN TRANSACTION;

    -- Verify the Job row still corresponds exactly to this synthetic RD-06 fixture
    IF NOT EXISTS (
        SELECT 1
        FROM dbo.Job
        WHERE Job_ID = @FixtureJobId
          AND Parent_ID = 6209
          AND Child_ID = 4273
          AND AssignedSitter_ID = 550
          AND CAST(JobDate AS DATE) = '2027-01-06'
          AND Status = N'Assigned'
          AND Title = N'[RD-06 SYNTHETIC FIXTURE]'
          AND IsDeleted = 0
    )
    BEGIN
        RAISERROR(N'ABORT: Job_ID 11733 does not match the expected RD-06 synthetic fixture.', 16, 1);
    END

    -- Verify the JobTimeSlot row matches exactly
    IF NOT EXISTS (
        SELECT 1
        FROM dbo.JobTimeSlot
        WHERE JobSlot_ID = @FixtureJobSlotId
          AND Job_ID = @FixtureJobId
          AND Slot_ID = 3
    )
    BEGIN
        RAISERROR(N'ABORT: JobSlot_ID 3682 does not match the expected RD-06 synthetic fixture.', 16, 1);
    END

    -- Refuse cleanup if unexpected extra JobTimeSlot rows were attached
    IF (SELECT COUNT(*) FROM dbo.JobTimeSlot WHERE Job_ID = @FixtureJobId) <> 1
    BEGIN
        RAISERROR(N'ABORT: Job_ID 11733 has unexpected additional JobTimeSlot rows.', 16, 1);
    END

    -- Delete only the exact synthetic JobTimeSlot and Job rows
    DELETE FROM dbo.JobTimeSlot
    WHERE JobSlot_ID = @FixtureJobSlotId
      AND Job_ID = @FixtureJobId;

    DELETE FROM dbo.Job
    WHERE Job_ID = @FixtureJobId
      AND Title = N'[RD-06 SYNTHETIC FIXTURE]';

    -- Post-delete verification
    IF EXISTS (SELECT 1 FROM dbo.JobTimeSlot WHERE JobSlot_ID = @FixtureJobSlotId)
       OR EXISTS (SELECT 1 FROM dbo.Job WHERE Job_ID = @FixtureJobId)
    BEGIN
        RAISERROR(N'ABORT: Cleanup verification failed; synthetic rows still present.', 16, 1);
    END

    COMMIT TRANSACTION;
    PRINT N'SUCCESS: Removed RD-06 fixture Job_ID=11733 and JobSlot_ID=3682.';
END TRY
BEGIN CATCH
    IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;
    DECLARE @ErrMsg NVARCHAR(4000) = ERROR_MESSAGE();
    RAISERROR(@ErrMsg, 16, 1);
END CATCH;
