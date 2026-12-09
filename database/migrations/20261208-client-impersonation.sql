SET XACT_ABORT ON;
BEGIN TRANSACTION;
IF OBJECT_ID('dbo.ClientImpersonationSessions', 'U') IS NULL
BEGIN
    CREATE TABLE dbo.ClientImpersonationSessions (
        Id uniqueidentifier NOT NULL CONSTRAINT PK_ClientImpersonationSessions PRIMARY KEY,
        AdminId uniqueidentifier NOT NULL,
        ClientId uniqueidentifier NOT NULL,
        AdminVersion nvarchar(64) NOT NULL,
        CreatedAt datetime2 NOT NULL,
        ExpiresAt datetime2 NOT NULL,
        EndedAt datetime2 NULL,
        CONSTRAINT FK_ClientImpersonationSessions_Admin FOREIGN KEY (AdminId) REFERENCES dbo.Users(Id),
        CONSTRAINT FK_ClientImpersonationSessions_Client FOREIGN KEY (ClientId) REFERENCES dbo.Users(Id)
    );
    CREATE INDEX IX_ClientImpersonationSessions_AdminId ON dbo.ClientImpersonationSessions(AdminId);
    CREATE INDEX IX_ClientImpersonationSessions_ClientId ON dbo.ClientImpersonationSessions(ClientId);
END;
COMMIT TRANSACTION;
