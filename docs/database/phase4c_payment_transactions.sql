-- Phase 4C: Simulated Payment & Earnings Ledger
-- Target database: LittleCare_E2E_Isolated ONLY.
-- Additive, idempotent raw SQL script. Never run against BabySitterBooking and BabyMinder.

IF DB_NAME() <> N'LittleCare_E2E_Isolated'
BEGIN
    THROW 51000, 'Safety guard: phase4c_payment_transactions.sql may only execute against LittleCare_E2E_Isolated.', 1;
END
GO

IF OBJECT_ID(N'dbo.PaymentTransaction', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.PaymentTransaction
    (
        Transaction_ID INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_PaymentTransaction PRIMARY KEY,
        Job_ID         INT NOT NULL,
        Parent_ID      INT NOT NULL,
        Sitter_ID      INT NOT NULL,
        Amount         DECIMAL(10, 2) NOT NULL,
        Currency       NVARCHAR(10) NOT NULL CONSTRAINT DF_PaymentTransaction_Currency DEFAULT (N'PKR'),
        PaymentMethod  NVARCHAR(50) NOT NULL CONSTRAINT DF_PaymentTransaction_Method DEFAULT (N'SimulatedCard'),
        Status         NVARCHAR(30) NOT NULL CONSTRAINT DF_PaymentTransaction_Status DEFAULT (N'Completed'),
        IsSimulated    BIT NOT NULL CONSTRAINT DF_PaymentTransaction_IsSimulated DEFAULT (1),
        ReferenceCode  NVARCHAR(64) NOT NULL,
        Notes          NVARCHAR(250) NULL,
        CreatedAtUtc   DATETIME2 NOT NULL CONSTRAINT DF_PaymentTransaction_CreatedAtUtc DEFAULT (SYSUTCDATETIME()),
        CONSTRAINT FK_PaymentTransaction_Job FOREIGN KEY (Job_ID) REFERENCES dbo.Job (Job_ID),
        CONSTRAINT FK_PaymentTransaction_Parent FOREIGN KEY (Parent_ID) REFERENCES dbo.Parent (Parent_ID),
        CONSTRAINT FK_PaymentTransaction_Sitter FOREIGN KEY (Sitter_ID) REFERENCES dbo.Babysitter (Sitter_ID)
    );
END
GO

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE name = N'UX_PaymentTransaction_Job_Completed' AND object_id = OBJECT_ID(N'dbo.PaymentTransaction')
)
BEGIN
    CREATE UNIQUE NONCLUSTERED INDEX UX_PaymentTransaction_Job_Completed
        ON dbo.PaymentTransaction (Job_ID)
        WHERE Status = N'Completed';
END
GO

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE name = N'IX_PaymentTransaction_Parent_Created' AND object_id = OBJECT_ID(N'dbo.PaymentTransaction')
)
BEGIN
    CREATE NONCLUSTERED INDEX IX_PaymentTransaction_Parent_Created
        ON dbo.PaymentTransaction (Parent_ID, CreatedAtUtc DESC);
END
GO

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE name = N'IX_PaymentTransaction_Sitter_Created' AND object_id = OBJECT_ID(N'dbo.PaymentTransaction')
)
BEGIN
    CREATE NONCLUSTERED INDEX IX_PaymentTransaction_Sitter_Created
        ON dbo.PaymentTransaction (Sitter_ID, CreatedAtUtc DESC);
END
GO

SELECT
    DB_NAME() AS TargetDb,
    CASE WHEN OBJECT_ID(N'dbo.PaymentTransaction', N'U') IS NOT NULL THEN 1 ELSE 0 END AS HasPaymentTransaction;
GO
