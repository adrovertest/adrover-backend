SET XACT_ABORT ON;
BEGIN TRANSACTION;
IF COL_LENGTH('dbo.Users', 'BusinessName') IS NULL
    ALTER TABLE dbo.Users ADD BusinessName nvarchar(150) NULL;
IF COL_LENGTH('dbo.Users', 'PreferredServiceArea') IS NULL
    ALTER TABLE dbo.Users ADD PreferredServiceArea nvarchar(120) NULL;
COMMIT TRANSACTION;
