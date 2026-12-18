SET XACT_ABORT ON;
BEGIN TRANSACTION;

IF COL_LENGTH('dbo.Drivers', 'LicenseImageBlobName') IS NULL
BEGIN
	ALTER TABLE [dbo].[Drivers] ADD [LicenseImageBlobName] nvarchar(500) NULL;
END;

COMMIT TRANSACTION;
