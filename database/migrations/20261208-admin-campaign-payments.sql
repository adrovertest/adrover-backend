SET XACT_ABORT ON;
BEGIN TRANSACTION;
IF COL_LENGTH('dbo.Payments', 'PaymentLinkId') IS NULL
    ALTER TABLE dbo.Payments ADD PaymentLinkId nvarchar(100) NULL;
IF COL_LENGTH('dbo.Payments', 'PaymentLinkUrl') IS NULL
    ALTER TABLE dbo.Payments ADD PaymentLinkUrl nvarchar(500) NULL;
IF COL_LENGTH('dbo.Payments', 'PaymentLinkStatus') IS NULL
    ALTER TABLE dbo.Payments ADD PaymentLinkStatus nvarchar(32) NULL;
IF COL_LENGTH('dbo.Payments', 'PaymentLinkEmailSentAt') IS NULL
    ALTER TABLE dbo.Payments ADD PaymentLinkEmailSentAt datetime2 NULL;
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID('dbo.Payments') AND name = 'IX_Payments_PaymentLinkId')
    CREATE UNIQUE INDEX IX_Payments_PaymentLinkId ON dbo.Payments(PaymentLinkId) WHERE PaymentLinkId IS NOT NULL;
COMMIT TRANSACTION;
