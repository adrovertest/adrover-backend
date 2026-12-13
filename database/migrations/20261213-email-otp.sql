-- Additive, idempotent migration. Apply before enabling email OTP.
IF OBJECT_ID(N'dbo.EmailOtps', N'U') IS NULL
BEGIN
	CREATE TABLE dbo.EmailOtps (
		EmailKey varchar(64) NOT NULL CONSTRAINT PK_EmailOtps PRIMARY KEY,
		Id uniqueidentifier NOT NULL,
		CodeHash varchar(64) NOT NULL,
		ExpiresAt datetime2 NOT NULL,
		Attempts int NOT NULL
	);
END;
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.EmailOtps') AND name = N'IX_EmailOtps_ExpiresAt')
	CREATE INDEX IX_EmailOtps_ExpiresAt ON dbo.EmailOtps(ExpiresAt);
IF OBJECT_ID(N'dbo.EmailOtpSends', N'U') IS NULL
BEGIN
	CREATE TABLE dbo.EmailOtpSends (
		Id uniqueidentifier NOT NULL CONSTRAINT PK_EmailOtpSends PRIMARY KEY,
		EmailKey varchar(64) NOT NULL,
		IpKey varchar(64) NOT NULL,
		CreatedAt datetime2 NOT NULL
	);
	CREATE INDEX IX_EmailOtpSends_EmailKey_CreatedAt ON dbo.EmailOtpSends(EmailKey, CreatedAt);
	CREATE INDEX IX_EmailOtpSends_IpKey_CreatedAt ON dbo.EmailOtpSends(IpKey, CreatedAt);
	CREATE INDEX IX_EmailOtpSends_CreatedAt ON dbo.EmailOtpSends(CreatedAt);
END;
