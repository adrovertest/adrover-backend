SET XACT_ABORT ON;
BEGIN TRANSACTION;

IF EXISTS (
	SELECT 1
	FROM sys.indexes
	WHERE object_id = OBJECT_ID('dbo.DriverPayouts')
	  AND name = 'IX_DriverPayouts_TransactionId'
)
	DROP INDEX [IX_DriverPayouts_TransactionId] ON [dbo].[DriverPayouts];

CREATE INDEX [IX_DriverPayouts_TransactionId]
	ON [dbo].[DriverPayouts] ([TransactionId]);

COMMIT TRANSACTION;
