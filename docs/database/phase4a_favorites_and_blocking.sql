/*
  Little Care - Phase 4A Additive Schema (Isolated DB Only)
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

IF OBJECT_ID('dbo.ParentFavoriteSitter', 'U') IS NULL
BEGIN
    CREATE TABLE dbo.ParentFavoriteSitter (
        Favorite_ID   INT IDENTITY(1,1) NOT NULL PRIMARY KEY,
        Parent_ID     INT NOT NULL,
        Sitter_ID     INT NOT NULL,
        IsActive      BIT NOT NULL CONSTRAINT DF_ParentFavorite_IsActive DEFAULT (1),
        CreatedAtUtc  DATETIME2 NOT NULL CONSTRAINT DF_ParentFavorite_Created DEFAULT (SYSUTCDATETIME()),
        UpdatedAtUtc  DATETIME2 NOT NULL CONSTRAINT DF_ParentFavorite_Updated DEFAULT (SYSUTCDATETIME()),
        CONSTRAINT FK_ParentFavoriteSitter_Parent FOREIGN KEY (Parent_ID) REFERENCES dbo.Parent(Parent_ID),
        CONSTRAINT FK_ParentFavoriteSitter_Sitter FOREIGN KEY (Sitter_ID) REFERENCES dbo.Babysitter(Sitter_ID)
    );
END
GO

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE name = 'UX_ParentFavoriteSitter_Active' AND object_id = OBJECT_ID('dbo.ParentFavoriteSitter')
)
BEGIN
    CREATE UNIQUE NONCLUSTERED INDEX UX_ParentFavoriteSitter_Active
        ON dbo.ParentFavoriteSitter (Parent_ID, Sitter_ID)
        WHERE IsActive = 1;
END
GO

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE name = 'IX_ParentFavoriteSitter_Parent' AND object_id = OBJECT_ID('dbo.ParentFavoriteSitter')
)
BEGIN
    CREATE NONCLUSTERED INDEX IX_ParentFavoriteSitter_Parent
        ON dbo.ParentFavoriteSitter (Parent_ID, IsActive)
        INCLUDE (Sitter_ID, CreatedAtUtc);
END
GO

IF OBJECT_ID('dbo.ParentBlockedSitter', 'U') IS NULL
BEGIN
    CREATE TABLE dbo.ParentBlockedSitter (
        Block_ID      INT IDENTITY(1,1) NOT NULL PRIMARY KEY,
        Parent_ID     INT NOT NULL,
        Sitter_ID     INT NOT NULL,
        Reason        NVARCHAR(300) NULL,
        IsActive      BIT NOT NULL CONSTRAINT DF_ParentBlocked_IsActive DEFAULT (1),
        CreatedAtUtc  DATETIME2 NOT NULL CONSTRAINT DF_ParentBlocked_Created DEFAULT (SYSUTCDATETIME()),
        UpdatedAtUtc  DATETIME2 NOT NULL CONSTRAINT DF_ParentBlocked_Updated DEFAULT (SYSUTCDATETIME()),
        CONSTRAINT FK_ParentBlockedSitter_Parent FOREIGN KEY (Parent_ID) REFERENCES dbo.Parent(Parent_ID),
        CONSTRAINT FK_ParentBlockedSitter_Sitter FOREIGN KEY (Sitter_ID) REFERENCES dbo.Babysitter(Sitter_ID)
    );
END
GO

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE name = 'UX_ParentBlockedSitter_Active' AND object_id = OBJECT_ID('dbo.ParentBlockedSitter')
)
BEGIN
    CREATE UNIQUE NONCLUSTERED INDEX UX_ParentBlockedSitter_Active
        ON dbo.ParentBlockedSitter (Parent_ID, Sitter_ID)
        WHERE IsActive = 1;
END
GO

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE name = 'IX_ParentBlockedSitter_Parent' AND object_id = OBJECT_ID('dbo.ParentBlockedSitter')
)
BEGIN
    CREATE NONCLUSTERED INDEX IX_ParentBlockedSitter_Parent
        ON dbo.ParentBlockedSitter (Parent_ID, IsActive)
        INCLUDE (Sitter_ID, Reason, CreatedAtUtc);
END
GO

SELECT
    DB_NAME() AS TargetDb,
    CASE WHEN OBJECT_ID('dbo.ParentFavoriteSitter', 'U') IS NOT NULL THEN 1 ELSE 0 END AS HasParentFavoriteSitter,
    CASE WHEN OBJECT_ID('dbo.ParentBlockedSitter', 'U') IS NOT NULL THEN 1 ELSE 0 END AS HasParentBlockedSitter;
GO
