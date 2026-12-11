using System.Data;
using System.Data.Common;
using System.IO.Compression;
using System.Security.Cryptography;
using DMS.Data.EF.Context;
using Microsoft.EntityFrameworkCore;

namespace DMS.API.AppUpdates;

/// <summary>One file of a vessel app release: its path in the install folder ("/" separated), SHA-256 and size.</summary>
public sealed record AppReleaseFileInfo(string Path, string Hash, long Size);

/// <summary>What a vessel is offered: the newest release for it that is newer than what it runs, with its full file list.</summary>
public sealed record AppOffer(int ReleaseId, string Version, string? Notes, List<AppReleaseFileInfo> Files);

public sealed record AppReleaseRow(int ReleaseId, string Version, string? Notes, int FileCount, long TotalBytes,
    string? CreatedBy, DateTime CreatedOn, bool IsDisabled, bool AllVessels, List<int> VesselIds);

public sealed record AppVesselRow(int VesselID, string VslName, string? AppVersion, DateTime? LastContactUtc,
    string? TargetVersion, string? Status, string? Message, DateTime? UpdatedUtc);

public sealed record AppUploadResult(int ReleaseId, string Version, int FileCount, long TotalBytes, int NewFiles, long NewBytes);

/// <summary>
/// The vessel app releases (Database\040_VesselAppUpdates.sql), read and written with plain SQL on the general
/// database. A file's contents are stored once (Sync_AppFile, by SHA-256) however many releases use it, so a new
/// release only adds the files that changed; a vessel likewise only downloads the files whose SHA-256 differs from
/// its own.
/// </summary>
public sealed class AppReleaseStore
{
    /// <summary>Files never taken from a package: each ship's own settings and data, and the version file the updater writes.</summary>
    public static bool IsProtectedPath(string path)
    {
        var p = path.Replace('\\', '/').TrimStart('/');
        if (p.StartsWith("App_Data/", StringComparison.OrdinalIgnoreCase)) return true;
        if (p.Contains('/')) return false;
        return p.Equals("appsettings.json", StringComparison.OrdinalIgnoreCase)
               || (p.StartsWith("appsettings.", StringComparison.OrdinalIgnoreCase) && p.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
               || p.Equals("app-version.json", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>"1.4" / "1.4.0" / "2026.12.6.1" as a comparable version; null when it is not numbers and dots.</summary>
    public static Version? ParseVersion(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var t = text.Trim().TrimStart('v', 'V');
        var parts = t.Split('.');
        if (parts.Length is < 1 or > 4 || parts.Any(x => x.Length == 0 || !x.All(char.IsDigit) || x.Length > 9)) return null;
        while (parts.Length < 2) parts = parts.Append("0").ToArray();
        return Version.TryParse(string.Join('.', parts), out var v) ? v : null;
    }

    private const string AppMainFile = "DMS.Vessel.Api.dll";
    private const long MaxFileBytes = 300L * 1024 * 1024;

    private readonly GeneralContext _db;

    public AppReleaseStore(GeneralContext db) => _db = db;

    private async Task<DbConnection> OpenAsync()
    {
        var connection = _db.Database.GetDbConnection();
        if (connection.State != ConnectionState.Open) await connection.OpenAsync();
        return connection;
    }

    private static DbCommand Command(DbConnection connection, string sql, DbTransaction? tx, params (string Name, object? Value)[] ps)
    {
        var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        cmd.CommandTimeout = 300;
        cmd.Transaction = tx;
        foreach (var (name, value) in ps)
        {
            var p = cmd.CreateParameter();
            p.ParameterName = name;
            p.Value = value ?? DBNull.Value;
            if (value is byte[]) p.DbType = DbType.Binary;
            cmd.Parameters.Add(p);
        }
        return cmd;
    }

    public async Task<bool> IsInstalledAsync()
    {
        var connection = await OpenAsync();
        await using var cmd = Command(connection,
            "SELECT CASE WHEN OBJECT_ID(N'dbo.Sync_AppRelease', N'U') IS NULL OR OBJECT_ID(N'dbo.Sync_VesselAppUpdate', N'U') IS NULL THEN 0 ELSE 1 END", null);
        return Convert.ToInt32(await cmd.ExecuteScalarAsync()) == 1;
    }

    // =========================================================================================
    // Office: upload, list, offer
    // =========================================================================================

    /// <summary>
    /// Stores a release from the zip made by publish.bat (the package folder, zipped). The folder name inside the zip,
    /// if any, is ignored. Settings files and App_Data are left out (each ship keeps its own), and so are .pdb files.
    /// </summary>
    public async Task<(AppUploadResult? Result, string? Error)> AddReleaseAsync(string versionText, string? notes, Stream zip, string userId)
    {
        var version = ParseVersion(versionText);
        if (version == null) return (null, "Enter the version as numbers and dots, for example 1.4.0.");
        var versionLabel = versionText.Trim().TrimStart('v', 'V');

        // Read the zip: path -> bytes.
        var files = new List<(string Path, byte[] Bytes)>();
        try
        {
            using var archive = new ZipArchive(zip, ZipArchiveMode.Read);
            var entries = archive.Entries.Where(e => !string.IsNullOrEmpty(e.Name)).ToList();
            var paths = entries.Select(e => e.FullName.Replace('\\', '/').TrimStart('/')).ToList();

            // The package folder zipped as a whole ("DMSVessel/DMS.Vessel.Api.dll"): drop that first folder.
            var prefix = "";
            if (!paths.Any(p => p.Equals(AppMainFile, StringComparison.OrdinalIgnoreCase)))
            {
                var main = paths.FirstOrDefault(p => p.EndsWith("/" + AppMainFile, StringComparison.OrdinalIgnoreCase));
                if (main != null) prefix = main[..^AppMainFile.Length];
            }
            if (!paths.Any(p => p.Equals(prefix + AppMainFile, StringComparison.OrdinalIgnoreCase)))
                return (null, $"This is not a vessel app package: {AppMainFile} is not in the zip. Zip the folder made by publish.bat nosvc.");

            for (var i = 0; i < entries.Count; i++)
            {
                var full = paths[i];
                if (prefix.Length > 0 && !full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                var path = full[prefix.Length..];
                if (path.Length == 0 || path.Length > 400 || path.Contains("..")) continue;
                if (IsProtectedPath(path) || path.EndsWith(".pdb", StringComparison.OrdinalIgnoreCase)) continue;
                if (entries[i].Length > MaxFileBytes) return (null, $"{path} is larger than {MaxFileBytes / 1024 / 1024} MB.");

                await using var s = entries[i].Open();
                using var ms = new MemoryStream((int)Math.Max(0, entries[i].Length));
                await s.CopyToAsync(ms);
                files.Add((path, ms.ToArray()));
            }
        }
        catch (InvalidDataException)
        {
            return (null, "The file is not a valid zip.");
        }
        if (files.Count == 0) return (null, "The zip has no files.");

        var connection = await OpenAsync();

        await using (var exists = Command(connection, "SELECT COUNT(*) FROM dbo.Sync_AppRelease WHERE Version = @v", null, ("@v", versionLabel)))
            if (Convert.ToInt32(await exists.ExecuteScalarAsync()) > 0)
                return (null, $"Version {versionLabel} has been uploaded already. Use a new version number.");

        await using var tx = await connection.BeginTransactionAsync();
        int releaseId;
        await using (var insert = Command(connection,
                         "INSERT INTO dbo.Sync_AppRelease (Version, Notes, FileCount, TotalBytes, CreatedBy) " +
                         "OUTPUT INSERTED.AppReleaseID VALUES (@v, @n, @c, @b, @u)", tx,
                         ("@v", versionLabel), ("@n", string.IsNullOrWhiteSpace(notes) ? null : notes.Trim()[..Math.Min(notes.Trim().Length, 1000)]),
                         ("@c", files.Count), ("@b", files.Sum(f => (long)f.Bytes.Length)), ("@u", userId)))
            releaseId = Convert.ToInt32(await insert.ExecuteScalarAsync());

        var newFiles = 0;
        long newBytes = 0;
        foreach (var (path, bytes) in files)
        {
            var hash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

            bool known;
            await using (var check = Command(connection, "SELECT COUNT(*) FROM dbo.Sync_AppFile WHERE Hash = @h", tx, ("@h", hash)))
                known = Convert.ToInt32(await check.ExecuteScalarAsync()) > 0;
            if (!known)
            {
                await using var add = Command(connection,
                    "INSERT INTO dbo.Sync_AppFile (Hash, Size, GzipBytes) VALUES (@h, @s, @g)", tx,
                    ("@h", hash), ("@s", (long)bytes.Length), ("@g", Gzip(bytes)));
                await add.ExecuteNonQueryAsync();
                newFiles++;
                newBytes += bytes.Length;
            }

            await using var link = Command(connection,
                "INSERT INTO dbo.Sync_AppReleaseFile (AppReleaseID, Path, Hash, Size) VALUES (@r, @p, @h, @s)", tx,
                ("@r", releaseId), ("@p", path), ("@h", hash), ("@s", (long)bytes.Length));
            await link.ExecuteNonQueryAsync();
        }

        await tx.CommitAsync();
        return (new AppUploadResult(releaseId, versionLabel, files.Count, files.Sum(f => (long)f.Bytes.Length), newFiles, newBytes), null);
    }

    private static byte[] Gzip(byte[] bytes)
    {
        using var output = new MemoryStream();
        using (var gz = new GZipStream(output, CompressionLevel.Optimal, leaveOpen: true))
            gz.Write(bytes, 0, bytes.Length);
        return output.ToArray();
    }

    public async Task<List<AppReleaseRow>> ListReleasesAsync()
    {
        var connection = await OpenAsync();
        var offered = new Dictionary<int, List<int>>();
        await using (var cmd = Command(connection, "SELECT AppReleaseID, VesselID FROM dbo.Sync_AppReleaseVessel", null))
        await using (var r = await cmd.ExecuteReaderAsync())
            while (await r.ReadAsync())
            {
                var id = r.GetInt32(0);
                if (!offered.TryGetValue(id, out var list)) offered[id] = list = new List<int>();
                list.Add(r.GetInt32(1));
            }

        var rows = new List<AppReleaseRow>();
        await using (var cmd = Command(connection,
                         "SELECT AppReleaseID, Version, Notes, FileCount, TotalBytes, CreatedBy, CreatedOn, IsDisabled " +
                         "FROM dbo.Sync_AppRelease", null))
        await using (var r = await cmd.ExecuteReaderAsync())
            while (await r.ReadAsync())
            {
                var id = r.GetInt32(0);
                var vessels = offered.GetValueOrDefault(id) ?? new List<int>();
                rows.Add(new AppReleaseRow(id, r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2), r.GetInt32(3), r.GetInt64(4),
                    r.IsDBNull(5) ? null : r.GetString(5), DateTime.SpecifyKind(r.GetDateTime(6), DateTimeKind.Utc), r.GetInt32(7) != 0,
                    vessels.Contains(-1), vessels.Where(v => v > 0).OrderBy(v => v).ToList()));
            }
        // Newest version first.
        return rows.OrderByDescending(x => ParseVersion(x.Version) ?? new Version(0, 0)).ThenByDescending(x => x.CreatedOn).ToList();
    }

    public async Task<List<AppVesselRow>> VesselStatusAsync()
    {
        var vessels = await _db.VVessels.AsNoTracking()
            .Select(v => new { v.VesselID, v.VslName })
            .ToListAsync();

        var connection = await OpenAsync();
        var contact = new Dictionary<int, (string? Version, DateTime? Contact)>();
        await using (var cmd = Command(connection, "SELECT VesselID, AppVersion, LastContactUtc FROM dbo.Sync_Vessel", null))
        await using (var r = await cmd.ExecuteReaderAsync())
            while (await r.ReadAsync())
                contact[r.GetInt32(0)] = (r.IsDBNull(1) ? null : r.GetString(1),
                    r.IsDBNull(2) ? null : DateTime.SpecifyKind(r.GetDateTime(2), DateTimeKind.Utc));

        var updates = new Dictionary<int, (string? Version, string Status, string? Message, DateTime At)>();
        await using (var cmd = Command(connection, "SELECT VesselID, Version, Status, Message, UpdatedUtc FROM dbo.Sync_VesselAppUpdate", null))
        await using (var r = await cmd.ExecuteReaderAsync())
            while (await r.ReadAsync())
                updates[r.GetInt32(0)] = (r.IsDBNull(1) ? null : r.GetString(1), r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3),
                    DateTime.SpecifyKind(r.GetDateTime(4), DateTimeKind.Utc));

        return vessels
            .Where(v => v.VesselID > 0)
            .OrderBy(v => v.VslName)
            .Select(v =>
            {
                var c = contact.GetValueOrDefault(v.VesselID);
                var hasUpdate = updates.TryGetValue(v.VesselID, out var u);
                return new AppVesselRow(v.VesselID, v.VslName ?? $"Vessel {v.VesselID}", c.Version, c.Contact,
                    hasUpdate ? u.Version : null, hasUpdate ? u.Status : null, hasUpdate ? u.Message : null, hasUpdate ? u.At : null);
            })
            .ToList();
    }

    /// <summary>Offers a release to these vessels (or to every vessel), in place of whom it was offered to before.</summary>
    public async Task<string?> OfferAsync(int releaseId, bool allVessels, IReadOnlyCollection<int> vesselIds, string userId)
    {
        var connection = await OpenAsync();
        await using (var check = Command(connection, "SELECT COUNT(*) FROM dbo.Sync_AppRelease WHERE AppReleaseID = @r", null, ("@r", releaseId)))
            if (Convert.ToInt32(await check.ExecuteScalarAsync()) == 0) return "Release not found.";

        await using var tx = await connection.BeginTransactionAsync();
        await using (var clear = Command(connection, "DELETE FROM dbo.Sync_AppReleaseVessel WHERE AppReleaseID = @r", tx, ("@r", releaseId)))
            await clear.ExecuteNonQueryAsync();
        var targets = allVessels ? new List<int> { -1 } : vesselIds.Where(v => v > 0).Distinct().ToList();
        foreach (var v in targets)
        {
            await using var add = Command(connection,
                "INSERT INTO dbo.Sync_AppReleaseVessel (AppReleaseID, VesselID, OfferedBy) VALUES (@r, @v, @u)", tx,
                ("@r", releaseId), ("@v", v), ("@u", userId));
            await add.ExecuteNonQueryAsync();
        }
        await tx.CommitAsync();
        return null;
    }

    /// <summary>Withdraws a release (vessels no longer download it) or puts it back.</summary>
    public async Task<string?> SetDisabledAsync(int releaseId, bool disabled)
    {
        var connection = await OpenAsync();
        await using var cmd = Command(connection, "UPDATE dbo.Sync_AppRelease SET IsDisabled = @d WHERE AppReleaseID = @r", null,
            ("@d", disabled ? 1 : 0), ("@r", releaseId));
        return await cmd.ExecuteNonQueryAsync() == 0 ? "Release not found." : null;
    }

    // =========================================================================================
    // Vessels (api/Sync/App, with the vessel's sync key)
    // =========================================================================================

    /// <summary>The newest release offered to this vessel (or to all) and not withdrawn, if it is newer than <paramref name="currentVersion"/>.</summary>
    public async Task<AppOffer?> GetOfferAsync(int vesselId, string? currentVersion)
    {
        var current = ParseVersion(currentVersion) ?? new Version(0, 0);
        var connection = await OpenAsync();

        var candidates = new List<(int Id, string Version, string? Notes)>();
        await using (var cmd = Command(connection,
                         "SELECT r.AppReleaseID, r.Version, r.Notes FROM dbo.Sync_AppRelease r " +
                         "WHERE r.IsDisabled = 0 AND EXISTS (SELECT 1 FROM dbo.Sync_AppReleaseVessel o " +
                         "WHERE o.AppReleaseID = r.AppReleaseID AND o.VesselID IN (@v, -1))", null, ("@v", vesselId)))
        await using (var r = await cmd.ExecuteReaderAsync())
            while (await r.ReadAsync())
                candidates.Add((r.GetInt32(0), r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2)));

        var best = candidates
            .Select(c => (c.Id, c.Version, c.Notes, Parsed: ParseVersion(c.Version)))
            .Where(c => c.Parsed != null && c.Parsed > current)
            .OrderByDescending(c => c.Parsed)
            .FirstOrDefault();
        if (best.Parsed == null) return null;

        var files = new List<AppReleaseFileInfo>();
        await using (var cmd = Command(connection, "SELECT Path, Hash, Size FROM dbo.Sync_AppReleaseFile WHERE AppReleaseID = @r", null, ("@r", best.Id)))
        await using (var r = await cmd.ExecuteReaderAsync())
            while (await r.ReadAsync())
                files.Add(new AppReleaseFileInfo(r.GetString(0), r.GetString(1).Trim(), r.GetInt64(2)));

        return new AppOffer(best.Id, best.Version, best.Notes, files);
    }

    /// <summary>A file's gzip-compressed contents, only if it is part of a release offered to this vessel.</summary>
    public async Task<byte[]?> GetFileAsync(int vesselId, string hash)
    {
        if (hash.Length != 64 || !hash.All(Uri.IsHexDigit)) return null;
        var connection = await OpenAsync();
        await using var cmd = Command(connection,
            "SELECT f.GzipBytes FROM dbo.Sync_AppFile f WHERE f.Hash = @h AND EXISTS (" +
            " SELECT 1 FROM dbo.Sync_AppReleaseFile rf" +
            " JOIN dbo.Sync_AppRelease r ON r.AppReleaseID = rf.AppReleaseID AND r.IsDisabled = 0" +
            " JOIN dbo.Sync_AppReleaseVessel o ON o.AppReleaseID = rf.AppReleaseID AND o.VesselID IN (@v, -1)" +
            " WHERE rf.Hash = @h)", null, ("@h", hash.ToLowerInvariant()), ("@v", vesselId));
        return await cmd.ExecuteScalarAsync() as byte[];
    }

    public static readonly string[] Statuses = { "Downloading", "Ready", "Installing", "Installed", "RolledBack", "Failed" };

    /// <summary>What the vessel reports about its update (Downloading, Ready, Installing, Installed, RolledBack, Failed).</summary>
    public async Task SetVesselStatusAsync(int vesselId, int? releaseId, string? version, string status, string? message)
    {
        var connection = await OpenAsync();
        await using var cmd = Command(connection,
            "UPDATE dbo.Sync_VesselAppUpdate SET AppReleaseID = @r, Version = @ver, Status = @s, Message = @m, UpdatedUtc = SYSUTCDATETIME() " +
            "WHERE VesselID = @v; " +
            "IF @@ROWCOUNT = 0 INSERT INTO dbo.Sync_VesselAppUpdate (VesselID, AppReleaseID, Version, Status, Message) VALUES (@v, @r, @ver, @s, @m);",
            null, ("@v", vesselId), ("@r", releaseId), ("@ver", version?.Length > 30 ? version[..30] : version), ("@s", status),
            ("@m", message?.Length > 1000 ? message[..1000] : message));
        await cmd.ExecuteNonQueryAsync();
    }
}
