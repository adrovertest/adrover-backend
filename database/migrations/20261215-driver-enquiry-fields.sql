SET XACT_ABORT ON;
BEGIN TRANSACTION;

IF COL_LENGTH('dbo.Drivers', 'LicenseImageBlobName') IS NULL
	ALTER TABLE [dbo].[Drivers] ADD [LicenseImageBlobName] nvarchar(500) NULL;

IF COL_LENGTH('dbo.Drivers', 'EnquiryMessage') IS NULL
	ALTER TABLE [dbo].[Drivers] ADD [EnquiryMessage] nvarchar(2000) NULL;

COMMIT TRANSACTION;
