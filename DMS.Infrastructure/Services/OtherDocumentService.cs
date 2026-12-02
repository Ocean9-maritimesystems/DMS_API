using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using DMS.Application.DTO.Features;
using DMS.Application.DTO.OtherDocument;
using DMS.Application.Interface;
using DMS.Data.EF;
using DMS.Data.EF.Context;
using DMS.Data.EF.Features;
using DMS.Data.EF.Models.OtherDocument;
using DMS.Data.EF.Query.Circulars;

namespace DMS.Application;

public class OtherDocumentService : IOtherDocumentService
{
    private readonly OtherDocumentsContext _dbContext;
    private readonly ILogger<OtherDocumentService> _logger;
    private readonly IMediator _mediator;
    private readonly SqlDb _db;
    private readonly GeneralContext _generalContext;
    private readonly AttachmentStorage _storage;

    public OtherDocumentService(OtherDocumentsContext context, ILogger<OtherDocumentService> logger, IMediator mediator, SqlDb db, GeneralContext generalContext,
        AttachmentStorage storage)
    {
        _storage = storage;
        _dbContext = context;
        _logger = logger;
        _mediator = mediator;
        _db = db;
        _generalContext = generalContext;
    }

    public async Task<List<OtherDocument_Type>> GetDocumentTypesAsync()
    {
        var query = _dbContext.OtherDocument_Type.AsQueryable();

        return await query
            .OrderBy(t => t.SortOrder)
            .ThenBy(t => t.DocumentType)
            .AsNoTracking()
            .ToListAsync();
    }

    public async Task<List<Vw_OtherDocument_MasterBlob>> GetRecentOtherDocumentsAsync(int limit = 10)
    {
        return await _dbContext.Vw_OtherDocument
            .OrderByDescending(v => v.UploadedOn)
            .Take(limit)
            .AsNoTracking()
            .ToListAsync();
    }

    public async Task<List<Vw_OtherDocument_MasterBlob>> GetDocumentsAsync(int? vesselId = null, string? documentType = null)
    {
        var query = _dbContext.Vw_OtherDocument.AsQueryable();

        if (vesselId.HasValue)
        {
            query = query.Where(v => v.VesselID == vesselId.Value || (vesselId.Value == 0 && v.VesselID == 0));
        }

        if (!string.IsNullOrWhiteSpace(documentType))
        {
            query = query.Where(v => v.DocumentType == documentType.Trim());
        }

        return await query
            .OrderByDescending(v => v.UploadedOn)
            .AsNoTracking()
            .ToListAsync();
    }

    public async Task<Vw_OtherDocument_MasterBlob?> GetOtherDocumentDetailsAsync(long otherDocumentMasterID)
    {
        var doc = await _dbContext.Vw_OtherDocument
            .AsNoTracking()
            .FirstOrDefaultAsync(v => v.OtherDocumentMasterID == otherDocumentMasterID);

        // A file kept in a local folder or the cloud is loaded from there (BlobTableSettings).
        if (doc?.OtherDocument_BlobID != null && doc.BlobContents == null && !string.IsNullOrEmpty(doc.FileName))
            doc.BlobContents = await _storage.ReadAsync(AttachmentStorage.OtherDocumentTable, new AttachmentRef(doc.OtherDocument_BlobID.Value,
                doc.FileName, null, doc.HQ_Storage_Option, doc.HQ_Local_Folder, doc.Cloud_ContainerName, doc.Cloud_Directory));
        return doc;
    }

    public async Task<long> InsertOtherDocumentRecordAsync()
    {
        try
        {
            var nextId = await _dbContext.NextIdAsync<OtherDocumentMaster>();

            var entity = new OtherDocumentDto
            {
                OtherDocumentMasterID = nextId,
                DocumentTitle = string.Empty,
                DocumentNumber = string.Empty,
                VesselID = -1,
                UploadedOn = DateTime.UtcNow
            };

            // _dbContext.OtherDocument.Add(entity);
            await _dbContext.SaveChangesAsync();

            return entity.OtherDocumentMasterID;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to insert OtherDocument record.");
            throw;
        }
    }

    public async Task<long> AddOtherDocumentAsync(CreateOtherDocumentDto model)
    {
        if (model is null)
            throw new ArgumentNullException(nameof(model));

        var result = await _mediator.Send(new CreateOtherDocumentCommand(model));
        return result;
    }

    public async Task RemoveTempOtherDocumentAsync(long otherDocumentMasterID)
    {
        try
        {
            var entity = await _dbContext.OtherDocumentMaster
                            .Where(e => e.OtherDocumentMasterID == otherDocumentMasterID)
                            .FirstOrDefaultAsync();

            if (entity != null)
            {
                _dbContext.OtherDocumentMaster.Remove(entity);
                await _dbContext.SaveChangesAsync();
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to remove OtherDocument record with id {OtherDocumentMasterID}", otherDocumentMasterID);
        }
    }

    /// <summary>
    /// The next document number for a type: {DocumentCode}{n}.0, n being one more than the highest number already used
    /// for that type. Before, it gave the highest number again (so two documents got the same number), failed when the
    /// stored numbers began with the code ("ABC3.0" is not a number), and picked the highest by text ("9.0" above "10.0").
    /// </summary>
    public async Task<string> GetNextDocumentNumberAsync(long typeId)
    {
        var docType = await _dbContext.Set<OtherDocument_Type>()
                        .AsNoTracking()
                        .FirstOrDefaultAsync(t => t.OtherDocument_TypeID == typeId);
        if (docType == null) return "";

        var prefix = (docType.DocumentCode ?? string.Empty).Trim();
        var numbers = await _dbContext.OtherDocumentMaster
                            .AsNoTracking()
                            .Where(x => x.OtherDocument_TypeID == typeId && x.DocumentNumber != null)
                            .Select(x => x.DocumentNumber)
                            .ToListAsync();

        var max = 0;
        foreach (var number in numbers)
        {
            var rest = number.Trim();
            if (prefix.Length > 0)
            {
                if (!rest.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                rest = rest[prefix.Length..].TrimStart();
            }
            var digits = new string(rest.TakeWhile(char.IsDigit).ToArray());
            if (int.TryParse(digits, out var n)) max = Math.Max(max, n);
        }

        var next = $"{prefix}{max + 1}.0";
        return next.Length <= 50 ? next : "";
    }

    // ================================================================== Folders
    //
    // Folders for Other Documents (OtherDocument_Folder); a folder holds Other Documents only (OtherDocumentMaster.OtherDocument_FolderID).
    //   VesselID -1  - every vessel; made by an administrator; synced down to every vessel.
    //   VesselID > 0 - one vessel's folders, made at the office or on board; synced both ways.
    //   VesselID -2  - office only; never sent to a vessel.
    // A sub-folder belongs to the same vessel as its parent.
    //
    // Folders by office role (OtherDocument_FolderRole): a folder given to one or more roles is seen and managed only by
    // users of those roles (and administrators). A folder without roles of its own follows its parent; a top-level folder
    // without roles is open to every role, as before. A folder an administrator adds is open to the roles they choose; a
    // top-level folder another user adds is given to that user's role. Documents in a folder the user cannot see are
    // left out of the lists too.

    private sealed class FolderRow : FolderItem
    {
        public string? Origin { get; set; }
        public string? CreatedBy { get; set; }
        public int? SortOrder { get; set; }
    }

    private static bool IsAdmin(OfficeUser user) => string.Equals(user.Role, "Admin", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Who may change a folder (add documents and sub-folders, rename, move, delete): an administrator, anyone for a
    /// vessel's folders, and whoever made it for the office's own folders.
    /// </summary>
    private static T Rights<T>(T f, OfficeUser user) where T : FolderItem
    {
        if (f is FolderRow row)
            row.CanEdit = IsAdmin(user)
                || (row.Roles.Count > 0 && CanSee(row, user))   // a folder given to the user's role
                || row.VesselID > 0 || (row.Origin == SqlDb.Office && row.CreatedBy == user.UserId);
        return f;
    }

    /// <summary>Whether the user may open the folder: an administrator, a folder open to every role, or one given to the user's role.</summary>
    private static bool CanSee(FolderItem f, OfficeUser user) =>
        IsAdmin(user) || f.Roles.Count == 0
        || (!string.IsNullOrWhiteSpace(user.Role) && f.Roles.Contains(user.Role.Trim(), StringComparer.OrdinalIgnoreCase));

    /// <summary>A folder the user may open (null when it does not exist, is deleted or is not for the user's role).</summary>
    private async Task<FolderRow?> FolderAsync(long id, OfficeUser user)
    {
        var f = (await LoadFolderRowsAsync()).FirstOrDefault(x => x.OtherDocument_FolderID == id);
        return f == null || !CanSee(f, user) ? null : Rights(f, user);
    }

    /// <summary>The folders (not deleted) the user may not open: their documents are left out of the lists.</summary>
    private async Task<HashSet<long>> HiddenFolderIdsAsync(OfficeUser user) =>
        IsAdmin(user) ? new HashSet<long>()
            : (await LoadFolderRowsAsync()).Where(f => !CanSee(f, user)).Select(f => f.OtherDocument_FolderID).ToHashSet();

    /// <summary>
    /// Whether the user may change a document filed in this folder (move it out, delete it): no folder, a deleted folder,
    /// or a folder the user can open and manage.
    /// </summary>
    private async Task<bool> MayChangeDocumentsInAsync(long? folderId, OfficeUser user)
    {
        if (folderId == null) return true;
        var f = (await LoadFolderRowsAsync()).FirstOrDefault(x => x.OtherDocument_FolderID == folderId.Value);
        return f == null || (CanSee(f, user) && Rights(f, user).CanEdit);
    }

    public async Task<List<FolderItem>> GetFolderTreeAsync(OfficeUser user)
    {
        var rows = await LoadFolderRowsAsync();
        return rows
            .Where(f => CanSee(f, user))
            .OrderBy(f => f.VesselID == SqlDb.AllVessels ? 0 : f.VesselID > 0 ? 1 : 2)   // every vessel, a vessel, office only
            .ThenBy(f => f.SortOrder).ThenBy(f => f.FolderName)
            .Select(f => Rights(f, user)).Cast<FolderItem>().ToList();
    }

    /// <summary>Whether OtherDocument_FolderRole is there (Database\038_OtherDocument_FolderRole.sql); without it every folder is open to every role.</summary>
    private async Task<bool> FolderRolesInstalledAsync() =>
        await _dbContext.Database
            .SqlQueryRaw<int>("SELECT CASE WHEN OBJECT_ID(N'dbo.OtherDocument_FolderRole', N'U') IS NULL THEN 0 ELSE 1 END AS [Value]")
            .SingleAsync() == 1;

    /// <summary>Each folder's own roles (active rows only).</summary>
    private async Task<Dictionary<long, List<string>>> FolderRolesAsync()
    {
        if (!await FolderRolesInstalledAsync()) return new Dictionary<long, List<string>>();
        return (await _dbContext.OtherDocument_FolderRole.AsNoTracking()
                .Where(r => (r.IsDisabled ?? 0) == 0)
                .Select(r => new { r.OtherDocument_FolderID, r.UserRole })
                .ToListAsync())
            .Where(r => !string.IsNullOrWhiteSpace(r.UserRole))
            .GroupBy(r => r.OtherDocument_FolderID)
            .ToDictionary(g => g.Key, g => g.Select(r => r.UserRole.Trim()).Distinct(StringComparer.OrdinalIgnoreCase)
                                            .OrderBy(r => r, StringComparer.OrdinalIgnoreCase).ToList());
    }

    /// <summary>
    /// Sets a folder's own roles: rows no longer wanted are switched off (IsDisabled = 1, kept), rows switched off before
    /// are switched back on, new roles are added.
    /// </summary>
    private async Task SetFolderRolesAsync(long folderId, IEnumerable<string> roles, OfficeUser user)
    {
        var wanted = roles.Where(r => !string.IsNullOrWhiteSpace(r)).Select(r => r.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var rows = await _dbContext.OtherDocument_FolderRole.Where(r => r.OtherDocument_FolderID == folderId).ToListAsync();
        foreach (var row in rows)
            row.IsDisabled = wanted.Contains((row.UserRole ?? "").Trim(), StringComparer.OrdinalIgnoreCase) ? 0 : 1;
        // One active row per role (an older duplicate stays switched off).
        foreach (var dup in rows.Where(r => r.IsDisabled == 0).GroupBy(r => r.UserRole.Trim(), StringComparer.OrdinalIgnoreCase).SelectMany(g => g.Skip(1)))
            dup.IsDisabled = 1;
        var missing = wanted.Where(w => !rows.Any(r => string.Equals((r.UserRole ?? "").Trim(), w, StringComparison.OrdinalIgnoreCase))).ToList();
        if (missing.Count > 0)
        {
            var first = await _db.NextIdAsync("OtherDocument_FolderRole", count: missing.Count);
            var now = DateTime.UtcNow;
            for (var i = 0; i < missing.Count; i++)
                _dbContext.OtherDocument_FolderRole.Add(new OtherDocument_FolderRole
                {
                    OtherDocument_FolderRoleID = first + i,
                    Origin = SqlDb.Office,
                    VesselID = -1,
                    OtherDocument_FolderID = folderId,
                    UserRole = missing[i],
                    CreatedBy = user.UserId,
                    CreatedOn = now,
                    IsDisabled = 0,
                });
        }
        await _dbContext.SaveChangesAsync();
    }

    /// <summary>The roles an administrator chose, checked against the office roles (HQ_UserRoles); an error for an unknown one.</summary>
    private async Task<(List<string>? Roles, string? Error)> CheckRolesAsync(List<string>? roles)
    {
        if (roles == null) return (null, null);
        var chosen = roles.Where(r => !string.IsNullOrWhiteSpace(r)).Select(r => r.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (chosen.Count == 0) return (chosen, null);
        var known = await _generalContext.HqUserRoles.AsNoTracking()
            .Where(r => r.UserRole != null && r.UserRole != "")
            .Select(r => r.UserRole).Distinct().ToListAsync();
        var unknown = chosen.FirstOrDefault(c => !known.Contains(c, StringComparer.OrdinalIgnoreCase));
        if (unknown != null) return (null, $"\"{unknown}\" is not an office role.");
        // Stored with the spelling of HQ_UserRoles.
        return (chosen.Select(c => known.First(k => string.Equals(k, c, StringComparison.OrdinalIgnoreCase))).ToList(), null);
    }

    private async Task<List<FolderRow>> LoadFolderRowsAsync()
    {
        var folders = await _dbContext.OtherDocument_Folder.AsNoTracking().Where(f => f.IsDeleted == 0).ToListAsync();
        var folderIds = folders.Select(f => f.OtherDocument_FolderID).ToList();
        var fileCounts = await _dbContext.OtherDocumentMaster.AsNoTracking()
            .Where(d => d.OtherDocument_FolderID.HasValue && folderIds.Contains(d.OtherDocument_FolderID.Value) && (d.IsDeleted == null || d.IsDeleted != 1))
            .GroupBy(d => d.OtherDocument_FolderID!.Value).Select(g => new { g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.Key, x => x.Count);
        var vessels = await _generalContext.VVessels.AsNoTracking().Select(v => new { v.VesselID, v.VslName })
            .ToDictionaryAsync(v => v.VesselID, v => v.VslName);
        var ownRoles = await FolderRolesAsync();
        var rows = folders.Select(f => new FolderRow
        {
            OtherDocument_FolderID = f.OtherDocument_FolderID, Origin = f.Origin, VesselID = f.VesselID,
            VesselName = f.VesselID > 0 ? vessels.GetValueOrDefault(f.VesselID) : f.VesselID == -1 ? "All vessels" : "Office",
            ParentID = f.ParentID, FolderName = f.FolderName, CreatedBy = f.CreatedBy,
            SortOrder = f.SortOrder, FileCount = fileCounts.GetValueOrDefault(f.OtherDocument_FolderID),
            OwnRoles = ownRoles.GetValueOrDefault(f.OtherDocument_FolderID) ?? new List<string>(),
        }).ToList();

        // The roles that apply: the folder's own, else the nearest parent's (a loop in ParentID stops the walk).
        var byId = rows.ToDictionary(r => r.OtherDocument_FolderID);
        foreach (var row in rows)
        {
            var seen = new HashSet<long>();
            var at = row;
            while (at.OwnRoles.Count == 0 && at.ParentID is long p && seen.Add(at.OtherDocument_FolderID) && byId.TryGetValue(p, out var parent))
                at = parent;
            row.Roles = at.OwnRoles;
        }
        return rows;
    }

    public async Task<(long? Id, string? Error)> SaveFolderAsync(long? folderId, SaveFolder request, OfficeUser user)
    {
        var name = (request.Name ?? "").Trim();
        if (name.Length == 0 || name.Length > 150) return (null, "A folder name of up to 150 characters is required.");
        if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return (null, "The folder name has characters that are not allowed.");

        FolderRow? parent = null;
        if (request.ParentId != null)
        {
            parent = await FolderAsync(request.ParentId.Value, user);

            if (parent == null) return (null, "The parent folder was not found.");
            if (!parent.CanEdit) return (null, "You cannot add folders here.");
        }

        if (folderId != null)
        {
            var current = await FolderAsync(folderId.Value, user);
            if (current == null) return (null, "Folder not found.");
            if (!current.CanEdit) return (null, "You cannot change this folder.");

            if (parent != null && parent.VesselID != current.VesselID)
                return (null, "A folder can only move under a folder of the same vessel.");

            if (parent != null && await IsBelowAsync(parent.OtherDocument_FolderID, current.OtherDocument_FolderID))
                return (null, "A folder cannot move into itself.");

            if (await NameTakenAsync(request.ParentId, name, current.VesselID, current.OtherDocument_FolderID))
                return (null, "There is already a folder with this name here.");

            // Roles: administrators only; a change by another user is refused (unchanged roles are fine).
            List<string>? newRoles = null;
            if (request.Roles != null && await FolderRolesInstalledAsync())
            {
                var (checkedRoles, roleError) = await CheckRolesAsync(request.Roles);
                if (roleError != null) return (null, roleError);
                var same = checkedRoles!.Count == current.OwnRoles.Count
                           && checkedRoles.All(r => current.OwnRoles.Contains(r, StringComparer.OrdinalIgnoreCase));
                if (!same)
                {
                    if (!IsAdmin(user)) return (null, "Only an administrator can change the roles of a folder.");
                    newRoles = checkedRoles;
                }
            }

            var entity = await _dbContext.OtherDocument_Folder.FirstAsync(f => f.OtherDocument_FolderID == current.OtherDocument_FolderID);
            entity.FolderName = name;
            entity.ParentID = request.ParentId;
            await _dbContext.SaveChangesAsync();
            if (newRoles != null) await SetFolderRolesAsync(current.OtherDocument_FolderID, newRoles, user);
            return (current.OtherDocument_FolderID, null);
        }

        // Roles of the new folder: chosen by an administrator; a top-level folder another user adds is given to that
        // user's role; a sub-folder follows its parent.
        List<string> roles = new();
        var rolesInstalled = await FolderRolesInstalledAsync();
        if (rolesInstalled)
        {
            if (IsAdmin(user))
            {
                var (checkedRoles, roleError) = await CheckRolesAsync(request.Roles);
                if (roleError != null) return (null, roleError);
                roles = checkedRoles ?? new List<string>();
            }
            else if (request.Roles is { Count: > 0 })
                return (null, "Only an administrator can choose the roles of a folder.");
            else if (parent == null && !string.IsNullOrWhiteSpace(user.Role))
                roles = new List<string> { user.Role.Trim() };
        }

        int vesselId;
        if (parent != null)
            vesselId = parent.VesselID;
        else if (request.VesselId is > 0)
        {
            vesselId = request.VesselId.Value;
            if (!await VesselExistsAsync(vesselId)) return (null, "Vessel not found.");
        }
        else if (request.VesselId == SqlDb.AllVessels)
        {
            if (!IsAdmin(user)) return (null, "Only an administrator can add folders for every vessel.");
            vesselId = SqlDb.AllVessels;
        }
        else
            vesselId = SqlDb.OfficeOnly;

        if (await NameTakenAsync(request.ParentId, name, vesselId, null))
            return (null, "There is already a folder with this name here.");

        var id = await _db.NextIdAsync("OtherDocument_Folder");
        _dbContext.OtherDocument_Folder.Add(new OtherDocument_Folder
        {
            OtherDocument_FolderID = id,
            Origin = SqlDb.Office,
            VesselID = vesselId,
            ParentID = request.ParentId,
            FolderName = name,
            SortOrder = null,
            CreatedBy = user.UserId,
            CreatedOn = DateTime.UtcNow,
            IsDeleted = 0,
        });
        await _dbContext.SaveChangesAsync();
        if (roles.Count > 0) await SetFolderRolesAsync(id, roles, user);
        return (id, null);
    }

    public async Task<string?> DeleteFolderAsync(long folderId, OfficeUser user)
    {
        var f = await FolderAsync(folderId, user);
        if (f == null) return "Folder not found.";
        if (!f.CanEdit) return "You cannot delete this folder.";
        if (await _dbContext.OtherDocument_Folder.AnyAsync(x => x.ParentID == folderId && x.IsDeleted == 0))
            return "Delete or move the sub-folders first.";
        if (f.FileCount > 0) return "Move or delete the documents in it first.";
        await _dbContext.OtherDocument_Folder.Where(x => x.OtherDocument_FolderID == folderId)
            .ExecuteUpdateAsync(u => u.SetProperty(x => x.IsDeleted, 1));
        return null;
    }

    // ------------------------------------------------------------------ Other Documents in folders
    //
    // A document added at the office is office only: IsForOfficeOnly = 1, never sent to a vessel. It keeps the vessel it is
    // about as its VesselID (-2 when added without a vessel), so it is listed under that vessel with the vessel's own documents.

    /// <summary>A folder's documents; folderId null = documents not in a folder (or in a folder that no longer exists).</summary>
    public async Task<List<FolderDocument>> GetFolderDocumentsAsync(long? folderId, int? vesselId, OfficeUser user)
    {
        if (folderId != null)
        {
            if (await FolderAsync(folderId.Value, user) == null) return new List<FolderDocument>();
            var documents = await _dbContext.OtherDocumentMaster.AsNoTracking()
                .Where(d => (d.IsDeleted == null || d.IsDeleted != 1) && d.OtherDocument_FolderID == folderId)
                .ToListAsync();
            return await ProjectDocumentsAsync(documents, vesselId, orderByType: true);
        }
        var unfiled = await _dbContext.OtherDocumentMaster.AsNoTracking()
            .Where(d => (d.IsDeleted == null || d.IsDeleted != 1) && d.OtherDocument_FolderID == null && (vesselId.HasValue || d.VesselID != SqlDb.OfficeOnly))
            .ToListAsync();
        return await ProjectDocumentsAsync(unfiled, vesselId, orderByType: false);
    }

    /// <summary>Every document under a vessel, in any folder or none.</summary>
    public async Task<List<FolderDocument>> GetVesselDocumentsAsync(int vesselId, OfficeUser user)
    {
        var entities = await _dbContext.OtherDocumentMaster.AsNoTracking()
            .Where(d => (d.IsDeleted == null || d.IsDeleted != 1) && (d.VesselID == vesselId || d.VesselID == -1))
            .ToListAsync();
        var hidden = await HiddenFolderIdsAsync(user);
        if (hidden.Count > 0)
            entities = entities.Where(d => d.OtherDocument_FolderID == null || !hidden.Contains(d.OtherDocument_FolderID.Value)).ToList();
        var docs = await ProjectDocumentsAsync(entities, vesselId, orderByType: false);
        foreach (var d in docs)
            if (d.OtherDocument_FolderID != null && d.FolderName == null) d.OtherDocument_FolderID = null; // its folder was deleted
        return docs;
    }

    private async Task<List<FolderDocument>> ProjectDocumentsAsync(List<OtherDocumentMaster> entities, int? vesselId, bool orderByType)
    {
        if (vesselId.HasValue)
            entities = entities.Where(d => d.VesselID == vesselId || d.VesselID == -1).ToList();

        var typeIds = entities.Where(d => d.OtherDocument_TypeID.HasValue).Select(d => d.OtherDocument_TypeID!.Value).Distinct().ToList();
        var folderIds = entities.Where(d => d.OtherDocument_FolderID.HasValue).Select(d => d.OtherDocument_FolderID!.Value).Distinct().ToList();
        var types = await _dbContext.OtherDocument_Type.AsNoTracking().Where(t => typeIds.Contains(t.OtherDocument_TypeID)).ToDictionaryAsync(t => t.OtherDocument_TypeID);
        var folders = await _dbContext.OtherDocument_Folder.AsNoTracking().Where(f => folderIds.Contains(f.OtherDocument_FolderID) && f.IsDeleted == 0).ToDictionaryAsync(f => f.OtherDocument_FolderID);
        var vesselNames = await _generalContext.VVessels.AsNoTracking().Select(v => new { v.VesselID, v.VslName })
            .ToDictionaryAsync(v => v.VesselID, v => v.VslName);
        var documentIds = entities.Select(d => d.OtherDocumentMasterID).ToList();
        // Counted by SQL Server (GROUP BY ... COUNT, MIN): only three numbers per document come back. Before, the
        // GroupBy went straight into ToDictionaryAsync, which EF runs by loading every file row - its contents
        // (BlobContents) included - and grouping in memory: the files of all a vessel's documents, each time the
        // list was opened (about 30 s for vessel 101).
        var blobs = await _dbContext.OtherDocument_Blob.AsNoTracking()
            .Where(b => documentIds.Contains(b.OtherDocumentMasterID))
            .GroupBy(b => b.OtherDocumentMasterID)
            .Select(g => new { g.Key, Count = g.Count(), First = g.Min(b => b.OtherDocument_BlobID) })
            .ToDictionaryAsync(x => x.Key, x => new { x.Count, x.First });

        var result = entities.Take(2000).Select(d =>
        {
            types.TryGetValue(d.OtherDocument_TypeID ?? 0, out var type);
            folders.TryGetValue(d.OtherDocument_FolderID ?? 0, out var folder);
            blobs.TryGetValue(d.OtherDocumentMasterID, out var blob);
            return new FolderDocument { OtherDocumentMasterID = d.OtherDocumentMasterID, VesselID = d.VesselID,
                IsForOfficeOnly = d.IsForOfficeOnly == 1,
                VesselName = d.VesselID > 0 ? vesselNames.GetValueOrDefault(d.VesselID) : d.VesselID == -1 ? "All vessels" : "Office",
                OtherDocument_FolderID = d.OtherDocument_FolderID, FolderName = folder?.FolderName, OtherDocument_TypeID = d.OtherDocument_TypeID,
                DocumentType = type?.DocumentType, DocumentNumber = d.DocumentNumber, DocumentTitle = d.DocumentTitle,
                Status = d.Status, Reference = d.Reference, Comments = d.Comments, UploadedOn = d.UploadedOn,
                UploadedBy = d.UploadedBy, Origin = d.Origin,
                FileCount = blob?.Count ?? 0, FirstFileID = blob?.First };
        });
        return (orderByType ? result.OrderBy(d => d.DocumentType).ThenBy(d => d.DocumentNumber) : result.OrderByDescending(d => d.UploadedOn)).ToList();
    }

    /// <summary>
    /// A document added at the office, in a folder or not. Always office only (IsForOfficeOnly = 1): it is never sent to a
    /// vessel. VesselID = the selected vessel (request.VesselId), or -2 when none was chosen.
    /// </summary>
    /// <summary>Files one new document can have (the New document form allows the same).</summary>
    public const int MaxFilesPerDocument = 3;

    public async Task<(long? Id, string? Error)> CreateDocumentAsync(long? folderId, NewFolderDocument request, OfficeUser user)
    {
        if (folderId != null)
        {
            var folder = await FolderAsync(folderId.Value, user);
            if (folder == null) return (null, "Folder not found.");
            if (!folder.CanEdit) return (null, "You cannot add documents to this folder.");
        }
        var number = (request.DocumentNumber ?? "").Trim();
        var title = (request.Title ?? "").Trim();
        if (number.Length == 0 || number.Length > 50) return (null, "Enter a document number of up to 50 characters.");
        if (title.Length == 0 || title.Length > 500) return (null, "Enter a title of up to 500 characters.");
        if (!await _dbContext.OtherDocument_Type.AnyAsync(t => t.OtherDocument_TypeID == request.TypeId && (t.IsActive ?? 1) == 1))
            return (null, "Choose a document type.");

        // The vessel the document is about: the selected vessel, else -2 (office, no vessel).
        var vesselId = request.VesselId is > 0 ? request.VesselId.Value : SqlDb.OfficeOnly;
        if (vesselId > 0 && !await VesselExistsAsync(vesselId))
            return (null, "Choose a vessel that exists.");
        if (folderId != null && (await FolderAsync(folderId.Value, user))?.VesselID is > 0 and var folderVessel && folderVessel != vesselId)
            return (null, "That folder belongs to another vessel.");

        // Office only (never synced), unless the user chose to send it to the vessel: then the row-sync triggers
        // carry it to that vessel with the next sync, and its files are downloaded on board when first opened.
        var officeOnly = request.SendToVessel ? 0 : 1;
        if (request.SendToVessel)
        {
            if (vesselId <= 0) return (null, "Choose a vessel to send the document to.");
            if (folderId != null && (await FolderAsync(folderId.Value, user))?.VesselID == SqlDb.OfficeOnly)
                return (null, "A document sent to the vessel cannot go into an office-only folder.");
        }

        if (await _dbContext.OtherDocumentMaster.AnyAsync(d => (d.IsDeleted ?? 0) != 1
                && d.OtherDocument_TypeID == request.TypeId && d.DocumentNumber == number
                && d.VesselID == vesselId && d.IsForOfficeOnly == officeOnly))
            return (null, $"A document numbered {number} of this type is already there.");

        var maxBytes = await MaxFileBytesAsync();
        var files = request.Files.Where(f => f.Bytes.Length > 0).ToList();
        if (files.Count > MaxFilesPerDocument) return (null, $"A document can have up to {MaxFilesPerDocument} files.");
        if (files.Any(f => f.Bytes.Length > maxBytes)) return (null, $"Files must be {maxBytes / 1024 / 1024} MB or smaller.");
        var blocked = files.Select(f => FileRules.Problem(f.FileName)).FirstOrDefault(p => p != null);
        if (blocked != null) return (null, blocked);

        var id = await _db.NextIdAsync("OtherDocumentMaster");
        var logId = await _db.NextIdAsync("OtherDocument_Log");
        var blobId = files.Count > 0 ? await _db.NextIdAsync("OtherDocument_Blob", count: files.Count) : 0;

        // Each file goes to the database, a local folder or the cloud, as BlobTableSettings says for OtherDocument_Blob.
        var saved = new List<(long Id, string Name, string Ext, int Size, StoredAttachment Stored)>();
        try
        {
            foreach (var f in files)
            {
                var name = Path.GetFileName(f.FileName);
                var ext = Path.GetExtension(name).TrimStart('.').ToLowerInvariant();
                var fileId = blobId++;
                saved.Add((fileId, name, ext, f.Bytes.Length,
                    await _storage.SaveAsync(AttachmentStorage.OtherDocumentTable, fileId, Cut(name, 150), f.Bytes)));
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not save the files of document {Number}.", number);
            await RemoveSavedFilesAsync(saved);
            return (null, "The files could not be saved: " + ex.Message);
        }

        try
        {
            var now = DateTime.UtcNow;
            _dbContext.OtherDocumentMaster.Add(new OtherDocumentMaster
            {
                OtherDocumentMasterID = id,
                Origin = SqlDb.Office,
                VesselID = vesselId,
                IsForOfficeOnly = officeOnly,
                OtherDocument_TypeID = request.TypeId,
                DocumentNumber = number,
                DocumentTitle = title,
                Status = Cut(request.Status, 50) ?? "Active",
                Reference = Cut(request.Reference, 150),
                Comments = Cut(request.Comments, 500),
                UploadedOn = now,
                UploadedBy = user.UserId,
                IsDeleted = 0,
                OtherDocument_FolderID = folderId,
            });
            foreach (var f in saved)
                _dbContext.OtherDocument_Blob.Add(new OtherDocument_Blob
                {
                    OtherDocument_BlobID = f.Id,
                    OtherDocumentMasterID = id,
                    Origin = SqlDb.Office,
                    VesselID = vesselId,
                    IsForOfficeOnly = officeOnly,
                    Description = Cut(f.Name, 150),
                    FileName = Cut(f.Name, 150),
                    FileType = Cut(f.Ext, 50),
                    OriginalFileType = Cut(f.Ext, 50),
                    BlobSize = f.Size,
                    BlobContents = f.Stored.BlobContents,
                    AddedOn = now,
                    Cloud_ContainerName = f.Stored.Cloud_ContainerName,
                    Cloud_Directory = f.Stored.Cloud_Directory,
                    HQ_Storage_Option = f.Stored.HQ_Storage_Option,
                    HQ_Local_Folder = f.Stored.HQ_Local_Folder,
                    HQ_DatabaseName = f.Stored.HQ_DatabaseName,
                    VSL_Storage_Option = f.Stored.VSL_Storage_Option,
                    VSL_DatabaseName = f.Stored.VSL_DatabaseName,
                    VSL_Local_Folder = f.Stored.VSL_Local_Folder,
                });
            _dbContext.OtherDocument_Log.Add(new OtherDocument_Log
            {
                OtherDocument_LogID = logId,
                Origin = SqlDb.Office,
                VesselID = vesselId,
                OtherDocumentMasterID = id,
                LogDate = DateTime.Now,
                Activity = Cut("New " + number + " Added", 150)!,
                Remarks = Cut($"{number}: {title} ({saved.Count} file(s))", 3000),
                UserId = Cut(user.UserId, 150),
                UserName = Cut(user.UserName, 150),
                UserRank = Cut(user.Role, 50) ?? "",
            });
            await _dbContext.SaveChangesAsync();   // the document, its files and the log row in one transaction
        }
        catch
        {
            await RemoveSavedFilesAsync(saved);
            throw;
        }
        return (id, null);
    }

    /// <summary>Removes files already written to a folder or the cloud when the document could not be saved.</summary>
    private async Task RemoveSavedFilesAsync(IEnumerable<(long Id, string Name, string Ext, int Size, StoredAttachment Stored)> saved)
    {
        foreach (var f in saved)
            await _storage.DeleteAsync(AttachmentStorage.OtherDocumentTable, new AttachmentRef(f.Id, Cut(f.Name, 150), null,
                f.Stored.HQ_Storage_Option, f.Stored.HQ_Local_Folder, f.Stored.Cloud_ContainerName, f.Stored.Cloud_Directory));
    }

    /// <summary>Files a document in a folder (null = take it out of its folder).</summary>
    public async Task<string?> MoveDocumentAsync(long documentId, long? folderId, OfficeUser user)
    {
        var doc = (await ProjectDocumentsAsync(await _dbContext.OtherDocumentMaster.AsNoTracking()
            .Where(d => d.OtherDocumentMasterID == documentId && (d.IsDeleted == null || d.IsDeleted != 1)).ToListAsync(), null, false)).FirstOrDefault();
        if (doc == null) return "Document not found.";
        if (!await MayChangeDocumentsInAsync(doc.OtherDocument_FolderID, user))
            return "You cannot move documents out of its folder.";
        if (folderId != null)
        {
            var target = await FolderAsync(folderId.Value, user);
            if (target == null) return "Folder not found.";
            if (!target.CanEdit) return "You cannot add documents to that folder.";
            if (target.VesselID > 0 && doc.VesselID > 0 && doc.VesselID != target.VesselID)
                return "That folder belongs to another vessel.";
            // A vessel's document in an office-only folder would vanish from the vessel's folders.
            if (!doc.IsForOfficeOnly && target.VesselID == SqlDb.OfficeOnly)
                return "A vessel's document cannot go into an office-only folder.";
        }
        var now = DateTime.UtcNow;
        await _dbContext.OtherDocumentMaster.Where(d => d.OtherDocumentMasterID == documentId)
            .ExecuteUpdateAsync(u => u.SetProperty(d => d.OtherDocument_FolderID, folderId)
                                      .SetProperty(d => d.ModifiedBy, user.UserId)
                                      .SetProperty(d => d.ModifiedDate, now));
        return null;
    }

    /// <summary>Deletes a document added at the office (office only). Documents from or for a vessel are not deleted here.</summary>
    public async Task<string?> DeleteDocumentAsync(long documentId, OfficeUser user)
    {
        var doc = (await ProjectDocumentsAsync(await _dbContext.OtherDocumentMaster.AsNoTracking()
            .Where(d => d.OtherDocumentMasterID == documentId && (d.IsDeleted == null || d.IsDeleted != 1)).ToListAsync(), null, false)).FirstOrDefault();
        if (doc == null) return "Document not found.";
        if (!doc.IsForOfficeOnly) return "Only documents added at the office can be deleted here.";
        if (!await MayChangeDocumentsInAsync(doc.OtherDocument_FolderID, user))
            return "You cannot delete documents in this folder.";
        var now = DateTime.UtcNow;
        await _dbContext.OtherDocumentMaster.Where(d => d.OtherDocumentMasterID == documentId)
            .ExecuteUpdateAsync(u => u.SetProperty(d => d.IsDeleted, 1)
                                      .SetProperty(d => d.ModifiedBy, user.UserId)
                                      .SetProperty(d => d.ModifiedDate, now));
        return null;
    }

    public async Task<FileContent?> GetDocumentFileAsync(long blobId)
    {
        var row = await (
                from b in _dbContext.OtherDocument_Blob.AsNoTracking()
                join d in _dbContext.OtherDocumentMaster on b.OtherDocumentMasterID equals d.OtherDocumentMasterID
                where b.OtherDocument_BlobID == blobId && (d.IsDeleted ?? 0) != 1
                select new { b.FileName, b.FileType, b.BlobContents, b.HQ_Storage_Option, b.HQ_Local_Folder, b.Cloud_ContainerName, b.Cloud_Directory })
            .FirstOrDefaultAsync();
        if (row == null) return null;
        // In the database, a local folder or the cloud (BlobTableSettings).
        var bytes = await _storage.ReadAsync(AttachmentStorage.OtherDocumentTable, new AttachmentRef(blobId, row.FileName, row.BlobContents,
            row.HQ_Storage_Option, row.HQ_Local_Folder, row.Cloud_ContainerName, row.Cloud_Directory));
        if (bytes == null) return null;
        var fileName = string.IsNullOrWhiteSpace(row.FileName) ? $"file-{blobId}" : row.FileName;
        // FileType holds a MIME type or an extension; the file name decides when it is not a MIME type.
        var contentType = row.FileType != null && row.FileType.Contains('/') ? row.FileType : DMS.Infrastructure.Services.ContentTypes.For(fileName);
        return new FileContent(bytes, contentType, fileName);
    }

    public Task<List<FileItem>> GetDocumentFilesAsync(long documentId)
        => _dbContext.OtherDocument_Blob.AsNoTracking()
            .Where(b => b.OtherDocumentMasterID == documentId)
            .OrderBy(b => b.OtherDocument_BlobID)
            .Select(b => new FileItem
            {
                Id = b.OtherDocument_BlobID,
                FolderID = b.OtherDocumentMasterID,
                FileName = b.FileName != null && b.FileName != "" ? b.FileName : b.Description ?? "File",
                FileType = b.FileType,
                BlobSize = b.BlobSize ?? 0,
                UploadedOn = b.AddedOn,
            })
            .ToListAsync();

    /// <summary>True when folderId is ancestorId or lies somewhere below it (deleted folders count, as before).</summary>
    private async Task<bool> IsBelowAsync(long folderId, long ancestorId)
    {
        var parents = await _dbContext.OtherDocument_Folder.AsNoTracking()
            .Select(f => new { f.OtherDocument_FolderID, f.ParentID })
            .ToDictionaryAsync(f => f.OtherDocument_FolderID, f => f.ParentID);
        long? current = folderId;
        for (var depth = 0; current != null && depth <= 50; depth++)
        {
            if (current == ancestorId) return true;
            if (!parents.TryGetValue(current.Value, out current)) return false;
        }
        return false;
    }

    private Task<bool> NameTakenAsync(long? parentId, string name, int vesselId, long? exceptId)
        => _dbContext.OtherDocument_Folder.AnyAsync(f => f.IsDeleted == 0 && f.FolderName == name && f.VesselID == vesselId
                                               && f.ParentID == parentId
                                               && (exceptId == null || f.OtherDocument_FolderID != exceptId));

    private Task<bool> VesselExistsAsync(int vesselId) => _generalContext.VVessels.AnyAsync(v => v.VesselID == vesselId);

    /// <summary>Largest file allowed on a document (DM_Settings FLD_MaxFileSizeMB, default 25 MB).</summary>
    private async Task<long> MaxFileBytesAsync()
    {
        var mb = int.TryParse(await _db.SettingAsync("DM_Settings", "FLD_MaxFileSizeMB"), out var m) && m > 0 ? m : 25;
        return mb * 1024L * 1024L;
    }

    private static string? Cut(string? s, int max) => string.IsNullOrWhiteSpace(s) ? null : s.Trim().Length <= max ? s.Trim() : s.Trim()[..max];
}
