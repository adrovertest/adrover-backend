SET XACT_ABORT ON;
BEGIN TRANSACTION;

IF COL_LENGTH('dbo.DriverPayouts', 'PaymentMonth') IS NULL
BEGIN
	ALTER TABLE [dbo].[DriverPayouts] ADD [PaymentMonth] nvarchar(7) NULL;
END;

EXEC sys.sp_executesql N'
	UPDATE [dbo].[DriverPayouts]
	SET [PaymentMonth] = CONVERT(char(7), [PeriodStart], 126)
	WHERE [PaymentMonth] IS NULL;';

EXEC sys.sp_executesql N'
	ALTER TABLE [dbo].[DriverPayouts] ALTER COLUMN [PaymentMonth] nvarchar(7) NOT NULL;';

IF COL_LENGTH('dbo.DriverPayouts', 'Note') IS NULL
BEGIN
	ALTER TABLE [dbo].[DriverPayouts]
	ADD [Note] nvarchar(2000) NOT NULL CONSTRAINT [DF_DriverPayouts_Note] DEFAULT (N'');
END;

EXEC sys.sp_executesql N'
	UPDATE [dbo].[DriverPayouts]
	SET [Note] = N''''
	WHERE [Note] IS NULL;';

EXEC sys.sp_executesql N'
	ALTER TABLE [dbo].[DriverPayouts] ALTER COLUMN [Note] nvarchar(2000) NOT NULL;';

COMMIT TRANSACTION;
