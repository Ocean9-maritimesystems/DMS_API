-- 040_VesselAppUpdates.sql  (office database)
-- Updating the vessel application through the sync.
--
--   Sync_AppRelease         a version of the vessel app uploaded at the office (the zip made by publish.bat)
--   Sync_AppReleaseFile     the files of a release: path and SHA-256
--   Sync_AppFile            each file's contents, stored once (gzip) however many releases use it
--   Sync_AppReleaseVessel   which vessels a release is offered to (VesselID -1 = every vessel)
--   Sync_VesselAppUpdate    per vessel: the release it is on its way to, and how far it got
--
-- Office only: not in Sync_Table, never sent to the vessels as rows. A vessel only downloads the files that
-- differ from what it has, and installs only when someone on board clicks "Install now".
-- Safe to run again.

IF OBJECT_ID(N'dbo.Sync_AppRelease', N'U') IS NULL
CREATE TABLE dbo.Sync_AppRelease
(
    AppReleaseID int IDENTITY(1,1) NOT NULL CONSTRAINT PK_Sync_AppRelease PRIMARY KEY,
    Version      varchar(30)    NOT NULL,
    Notes        nvarchar(1000) NULL,
    FileCount    int            NOT NULL CONSTRAINT DF_Sync_AppRelease_FileCount DEFAULT (0),
    TotalBytes   bigint         NOT NULL CONSTRAINT DF_Sync_AppRelease_TotalBytes DEFAULT (0),
    CreatedBy    varchar(50)    NULL,
    CreatedOn    datetime2(3)   NOT NULL CONSTRAINT DF_Sync_AppRelease_CreatedOn DEFAULT (SYSUTCDATETIME()),
    IsDisabled   int            NOT NULL CONSTRAINT DF_Sync_AppRelease_IsDisabled DEFAULT (0),
    CONSTRAINT UQ_Sync_AppRelease_Version UNIQUE (Version)
);
GO

IF OBJECT_ID(N'dbo.Sync_AppFile', N'U') IS NULL
CREATE TABLE dbo.Sync_AppFile
(
    Hash        char(64)       NOT NULL CONSTRAINT PK_Sync_AppFile PRIMARY KEY,   -- SHA-256 of the file (hex, lower case)
    Size        bigint         NOT NULL,                                          -- the file's size
    GzipBytes   varbinary(max) NOT NULL,                                          -- its contents, gzip-compressed
    CreatedOn   datetime2(3)   NOT NULL CONSTRAINT DF_Sync_AppFile_CreatedOn DEFAULT (SYSUTCDATETIME())
);
GO

IF OBJECT_ID(N'dbo.Sync_AppReleaseFile', N'U') IS NULL
CREATE TABLE dbo.Sync_AppReleaseFile
(
    AppReleaseID int           NOT NULL,
    Path         nvarchar(400) NOT NULL,   -- relative to the install folder, with "/" (e.g. wwwroot/index.html)
    Hash         char(64)      NOT NULL,
    Size         bigint        NOT NULL,
    CONSTRAINT PK_Sync_AppReleaseFile PRIMARY KEY (AppReleaseID, Path),
    CONSTRAINT FK_Sync_AppReleaseFile_Release FOREIGN KEY (AppReleaseID) REFERENCES dbo.Sync_AppRelease (AppReleaseID),
    CONSTRAINT FK_Sync_AppReleaseFile_File FOREIGN KEY (Hash) REFERENCES dbo.Sync_AppFile (Hash)
);
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_Sync_AppReleaseFile_Hash')
    CREATE INDEX IX_Sync_AppReleaseFile_Hash ON dbo.Sync_AppReleaseFile (Hash);
GO

IF OBJECT_ID(N'dbo.Sync_AppReleaseVessel', N'U') IS NULL
CREATE TABLE dbo.Sync_AppReleaseVessel
(
    AppReleaseID int          NOT NULL,
    VesselID     int          NOT NULL,   -- -1 = every vessel
    OfferedBy    varchar(50)  NULL,
    OfferedOn    datetime2(3) NOT NULL CONSTRAINT DF_Sync_AppReleaseVessel_OfferedOn DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT PK_Sync_AppReleaseVessel PRIMARY KEY (AppReleaseID, VesselID),
    CONSTRAINT FK_Sync_AppReleaseVessel_Release FOREIGN KEY (AppReleaseID) REFERENCES dbo.Sync_AppRelease (AppReleaseID)
);
GO

IF OBJECT_ID(N'dbo.Sync_VesselAppUpdate', N'U') IS NULL
CREATE TABLE dbo.Sync_VesselAppUpdate
(
    VesselID     int            NOT NULL CONSTRAINT PK_Sync_VesselAppUpdate PRIMARY KEY,
    AppReleaseID int            NULL,
    Version      varchar(30)    NULL,
    Status       varchar(30)    NOT NULL,   -- Downloading, Ready, Installing, Installed, RolledBack, Failed
    Message      nvarchar(1000) NULL,
    UpdatedUtc   datetime2(3)   NOT NULL CONSTRAINT DF_Sync_VesselAppUpdate_UpdatedUtc DEFAULT (SYSUTCDATETIME())
);
GO

SELECT 'Vessel app update tables are ready.' AS Result;
GO
