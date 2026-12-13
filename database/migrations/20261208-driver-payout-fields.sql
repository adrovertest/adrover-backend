SET XACT_ABORT ON;
BEGIN TRANSACTION;

IF COL_LENGTH('dbo.DriverPayouts', 'PaymentMonth') IS NULL
BEGIN
	ALTER TABLE [dbo].[DriverPayouts] ADD [PaymentMonth] nvarchar(7) NULL;
	UPDATE [dbo].[DriverPayouts]
	SET [PaymentMonth] = CONVERT(char(7), [ScheduledAt], 126)
	WHERE [PaymentMonth] IS NULL;
	ALTER TABLE [dbo].[DriverPayouts] ALTER COLUMN [PaymentMonth] nvarchar(7) NOT NULL;
END;

IF COL_LENGTH('dbo.DriverPayouts', 'Note') IS NULL
BEGIN
	ALTER TABLE [dbo].[DriverPayouts]
	ADD [Note] nvarchar(2000) NOT NULL CONSTRAINT [DF_DriverPayouts_Note] DEFAULT (N'');
END;

COMMIT TRANSACTION;
